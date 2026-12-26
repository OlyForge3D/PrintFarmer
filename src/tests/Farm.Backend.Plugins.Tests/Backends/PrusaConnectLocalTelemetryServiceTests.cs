// <copyright file="PrusaConnectLocalTelemetryServiceTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using Farm.Backend.Plugin.PrusaConnectLocal;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Spoolman;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>
/// Behavioural tests for <see cref="PrusaConnectLocalTelemetryService"/> failure handling, stream
/// supervision and printer-to-device ownership. Timings are shortened; all fixtures are synthetic.
/// </summary>
public sealed class PrusaConnectLocalTelemetryServiceTests : IAsyncDisposable
{
    private const string Origin = "http://192.0.2.10:8080";
    private const string DeviceA = "11111111-2222-4333-8444-555555555555";
    private const string DeviceB = "11111111-2222-4333-8444-666666666666";

    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

    private static readonly PrusaConnectLocalTelemetryTimings FastTimings = new()
    {
        ReconcileInterval = TimeSpan.FromMilliseconds(50),
        TickInterval = TimeSpan.FromMilliseconds(10),
        DeviceRefreshInterval = TimeSpan.FromMilliseconds(20),
        ActiveJobRefreshInterval = TimeSpan.FromMilliseconds(20),
        PollingFallbackInterval = TimeSpan.FromMilliseconds(20),
        MinReconnectDelay = TimeSpan.FromMilliseconds(20),
        MaxReconnectDelay = TimeSpan.FromMilliseconds(50),
        StreamIdleTimeout = TimeSpan.FromMinutes(5),
        StreamDrainTimeout = TimeSpan.FromSeconds(1),
        PollingRequestTimeout = TimeSpan.FromSeconds(5),
    };

    private readonly ConcurrentQueue<PrinterStatusDto> _published = new();
    private readonly ConcurrentQueue<PrinterStatusUpdate> _broadcasts = new();
    private readonly PrusaConnectLocalTemperatureHistory _temperatureHistory = new();
    private readonly ManualTimeProvider _clock = new();
    private readonly PrusaConnectLocalHomingEvidence _homing;
    private DeviceReply _reply = new(Connected: true, State: "IDLE", Epoch: 1, Unreachable: false);

    public PrusaConnectLocalTelemetryServiceTests() => _homing = new PrusaConnectLocalHomingEvidence(_clock);
    private readonly RoutingHandler _handler = new();
    private List<Printer> _printers = [];
    private PrusaConnectLocalTelemetryService? _service;

    public async ValueTask DisposeAsync()
    {
        if (_service is not null)
        {
            await _service.StopAsync(CancellationToken.None);
            _service.Dispose();
        }

        _handler.Dispose();
    }

    [Fact]
    public async Task UnexpectedRefreshException_DoesNotStopTelemetry_AndNeverLeavesOnlineCached()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        int calls = 0;
        _handler.Device = (_, _) =>
        {
            // Online, then an unexpected (non-HTTP) fault on every refresh for a while, then online again.
            int call = Interlocked.Increment(ref calls);
            return call is > 1 and <= 6
                ? throw new InvalidOperationException("synthetic unexpected failure")
                : Json(DeviceJson(DeviceA, connected: true, "IDLE"));
        };

        await StartAsync(FastTimings);

        await WaitUntilAsync(() => OnlineSequence(printer.Id).SkipWhile(o => o).Any(o => o));

        List<bool> sequence = OnlineSequence(printer.Id);
        int firstOffline = sequence.IndexOf(false);
        firstOffline.Should().BePositive("the printer was online before the faults began");
        sequence.Take(firstOffline).Should().OnlyContain(online => online);
        sequence.Skip(firstOffline).Should().Contain(true, "refreshes must continue after the unexpected exception");
        Volatile.Read(ref calls).Should().BeGreaterThan(6);
    }

    [Fact]
    public async Task NeverReachablePrinter_IsPublishedOfflineAfterFailureThreshold()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        _handler.Device = (_, _) => throw new HttpRequestException("synthetic unreachable");

        await StartAsync(FastTimings);

        await WaitUntilAsync(() => OnlineSequence(printer.Id).Count > 0);
        OnlineSequence(printer.Id).Should().OnlyContain(online => !online);
        _published.Where(s => s.Id == printer.Id).Should().OnlyContain(s => s.State == null);
        _handler.DeviceRequests(DeviceA).Should().BeGreaterThanOrEqualTo(PrusaConnectLocalTelemetryService.OfflineFailureThreshold);
    }

    [Fact]
    public async Task SilentEventStream_IsCancelledAndReconnectedWithLastEventId()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        _handler.Device = (_, _) => Json(DeviceJson(DeviceA, connected: true, "IDLE"));
        ConcurrentQueue<StallingEventStream> streams = new();
        _handler.Events = _ =>
        {
            StallingEventStream stream = new("id: 42\nevent: com.example.unrelated\ndata: {}\n\n"u8.ToArray());
            streams.Enqueue(stream);
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return response;
        };

        await StartAsync(FastTimings with { StreamIdleTimeout = TimeSpan.FromMilliseconds(150) });

        await WaitUntilAsync(() => _handler.EventRequests.Count >= 2);

        StallingEventStream first = streams.First();
        await first.Cancelled.WaitAsync(WaitTimeout);
        _handler.EventRequests.First().Should().BeNull("the first connection has no event id yet");
        _handler.EventRequests.Skip(1).First().Should().Be("42", "reconnects resume from the last event id");
        _handler.Methods.Should().OnlyContain(m => m == HttpMethod.Get, "Prusa Connect Local telemetry is read-only");
    }

    [Fact]
    public async Task ResumedStream_DoesNotMakeUntimedOrOlderTemperaturesLookCurrent()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        _handler.Device = (id, _) => Json(DeviceJson(id, connected: true, "IDLE"));
        Pipe firstStream = new();
        _handler.Events = request => request.Headers.Contains("Last-Event-ID")
            ? EventStream(new StallingEventStream(Encoding.UTF8.GetBytes(
                Delta(43, "/temperature/bed", "98") +
                Delta(44, "/temperature/bed", "99", DateTime.UtcNow.AddMinutes(-1)) +
                Delta(45, "/temperature/bed_target", "100") +
                Delta(46, "/tools/1/nozzle_temp", "215") +
                Delta(47, "/tool_count", "2") +
                Delta(48, "/state", "\"PRINTING\""))))
            : EventStream(firstStream.Reader.AsStream());

        await firstStream.Writer.WriteAsync("id: 42\nevent: unrelated\ndata: {}\n\n"u8.ToArray());
        await StartAsync(FastTimings with { DeviceRefreshInterval = TimeSpan.FromSeconds(5) });
        await WaitUntilAsync(() => OnlineSequence(printer.Id).Contains(true));
        await firstStream.Writer.CompleteAsync();
        await WaitUntilAsync(() => _published.Any(s => s.Id == printer.Id && s.RawActivityState == "PRINTING"));

        _handler.EventRequests.Should().Contain("42");
        _published.Where(s => s.Id == printer.Id && s.IsOnline).Should().OnlyContain(s => s.BedTemp == 24 && s.BedTarget == null);
        PrinterStatusDto replay = _published.Last(s => s.Id == printer.Id && s.RawActivityState == "PRINTING");
        replay.DetectedExtruderCount.Should().Be(2);
        replay.Sensors.Should().NotContain(s => s.Id == "extruder1", "a tool-count change cannot promote an untimed replay");
        (await ReadHistoryAsync(printer)).Series.Single().Temperatures.Should().OnlyContain(value => value == 24);
    }

    [Fact]
    public async Task MeasurementOverlappingPoll_DoesNotReplaceTheSnapshotOrEnterHistory()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        TaskCompletionSource pollStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releasePoll = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int deviceReads = 0;
        _handler.DeviceAsync = async (id, ct) =>
        {
            int read = Interlocked.Increment(ref deviceReads);
            if (read == 2)
            {
                pollStarted.SetResult();
                await releasePoll.Task.WaitAsync(ct);
            }

            return Json(DeviceJson(id, connected: true, "IDLE", read == 1 ? 24 : 35));
        };
        Pipe events = new();
        _handler.Events = _ => EventStream(events.Reader.AsStream());
        await using Stream writer = events.Writer.AsStream();
        await StartAsync(FastTimings with
        {
            DeviceRefreshInterval = TimeSpan.FromSeconds(1),
            PollingFallbackInterval = TimeSpan.FromSeconds(1),
        });
        await pollStarted.Task.WaitAsync(WaitTimeout);
        DateTime afterRequest = DateTime.UtcNow.AddMilliseconds(1);
        await WaitUntilAsync(() => DateTime.UtcNow >= afterRequest);
        await writer.WriteAsync(Encoding.UTF8.GetBytes(Delta(1, "/temperature/bed", "30", DateTime.UtcNow) +
            Delta(2, "/state", "\"PRINTING\"")));
        releasePoll.SetResult();
        await WaitUntilAsync(() => _published.Any(s => s.Id == printer.Id && s.RawActivityState == "PRINTING"));

        PrinterTemperatureHistorySeriesDto bed = (await ReadHistoryAsync(printer)).Series.Single();
        bed.Temperatures.Take(2).Should().Equal(24, 35);
        bed.Temperatures.Should().NotContain(30);
        _published.Last(s => s.Id == printer.Id && s.RawActivityState == "PRINTING").BedTemp.Should().Be(35);
    }

    [Fact]
    public async Task MeasurementQueuedBeforeDuePoll_IsRetainedBeforeTheNewSnapshotWinsLive()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        int deviceReads = 0;
        _handler.Device = (id, _) => Json(DeviceJson(id, connected: true, "IDLE",
            Interlocked.Increment(ref deviceReads) == 1 ? 24 : 35));
        TaskCompletionSource jobStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseJob = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releasePatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Jobs = async ct =>
        {
            jobStarted.TrySetResult();
            await releaseJob.Task.WaitAsync(ct);
            return Json("""{"last":null}""");
        };
        StallingEventStream stream = new(Encoding.UTF8.GetBytes(Delta(1, "/temperature/bed", "30")), releasePatch.Task);
        _handler.Events = _ => EventStream(stream);

        await StartAsync(FastTimings with { DeviceRefreshInterval = TimeSpan.Zero, PollingFallbackInterval = TimeSpan.Zero });
        await jobStarted.Task.WaitAsync(WaitTimeout);
        DateTime nextMillisecond = DateTime.UtcNow.AddMilliseconds(1);
        await WaitUntilAsync(() => DateTime.UtcNow >= nextMillisecond);
        DateTime earliest = DateTime.UtcNow;
        releasePatch.SetResult();
        await stream.Stalled.WaitAsync(WaitTimeout);
        DateTime latest = DateTime.UtcNow;
        releaseJob.SetResult();
        await WaitUntilAsync(() => _published.Any(s => s.Id == printer.Id && s.BedTemp == 35));

        PrinterTemperatureHistorySeriesDto bed = (await ReadHistoryAsync(printer)).Series.Single();
        bed.Temperatures.Take(3).Should().Equal(24, 30, 35);
        bed.SampleTimesUtc![1].Should().BeOnOrAfter(earliest.AddMilliseconds(-1)).And.BeOnOrBefore(latest);
        bed.SampleTimesUtc[2].Should().BeOnOrAfter(latest.AddMilliseconds(-1));
        _published.Where(s => s.Id == printer.Id).Should().NotContain(s => s.BedTemp == 30);
    }

    [Fact]
    public async Task ImmediatelyFailingEventStream_ReconnectBackoffGrowsToCap()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        _handler.Device = (_, _) => Json(DeviceJson(DeviceA, connected: true, "IDLE"));
        _handler.Events = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        ConcurrentQueue<TimeSpan> delays = new();

        await StartAsync(
            FastTimings with { MinReconnectDelay = TimeSpan.FromMilliseconds(10), MaxReconnectDelay = TimeSpan.FromMilliseconds(80) },
            delays.Enqueue);

        await WaitUntilAsync(() => delays.Count >= 5);
        delays.Take(5).Select(d => d.TotalMilliseconds).Should().Equal(
            [10, 20, 40, 80, 80],
            "a stream that fails before delivering any event must not reset the backoff");
    }

    [Fact]
    public async Task EventStreamThatDeliveredAnEvent_ResetsReconnectBackoff()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        _handler.Device = (_, _) => Json(DeviceJson(DeviceA, connected: true, "IDLE"));
        _handler.Events = _ =>
        {
            HttpResponseMessage response = new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("id: 7\nevent: com.example.unrelated\ndata: {}\n\n"u8.ToArray()),
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return response;
        };
        ConcurrentQueue<TimeSpan> delays = new();

        await StartAsync(
            FastTimings with { MinReconnectDelay = TimeSpan.FromMilliseconds(10), MaxReconnectDelay = TimeSpan.FromMilliseconds(80) },
            delays.Enqueue);

        await WaitUntilAsync(() => delays.Count >= 3);
        delays.Take(3).Should().OnlyContain(d => d == TimeSpan.FromMilliseconds(10));
    }

    [Fact]
    public async Task DisabledPrinter_IsNotPolledAndIsPublishedOffline()
    {
        Printer disabled = CreatePrinter(1, DeviceA);
        disabled.IsEnabled = false;
        Printer enabled = CreatePrinter(2, DeviceB);
        _printers = [disabled, enabled];
        _handler.Device = (id, _) => Json(DeviceJson(id, connected: true, "IDLE"));

        await StartAsync(FastTimings);

        await WaitUntilAsync(() => OnlineSequence(enabled.Id).Contains(true) && OnlineSequence(disabled.Id).Count > 0);
        OnlineSequence(disabled.Id).Should().OnlyContain(online => !online);
        _handler.DeviceRequests(DeviceA).Should().Be(0);
    }

    [Fact]
    public async Task DuplicateDeviceMapping_LowestIdOwnsDevice_OthersArePublishedOffline()
    {
        Printer owner = CreatePrinter(1, DeviceA);
        Printer duplicate = CreatePrinter(2, DeviceA);

        // A different credential must not create a second owner for the same physical device.
        duplicate.Credential = new PrinterCredential { ApiKey = "synthetic-other-token" };
        _printers = [duplicate, owner];
        _handler.Device = (id, _) => Json(DeviceJson(id, connected: true, "IDLE"));

        await StartAsync(FastTimings);

        await WaitUntilAsync(() => OnlineSequence(owner.Id).Contains(true) && OnlineSequence(duplicate.Id).Count > 0);
        OnlineSequence(duplicate.Id).Should().OnlyContain(online => !online);
        _handler.Authorizations.Should().NotContain("Bearer synthetic-other-token");
    }

    [Fact]
    public async Task StoredTemperatures_RequireTheEnabledAssignedPrinterRecordAndCurrentDeviceAndCredential()
    {
        Printer owner = CreatePrinter(1, DeviceA);
        Printer duplicate = CreatePrinter(2, DeviceA);
        _printers = [owner, duplicate];
        _handler.Device = (id, _) => Json(DeviceJson(id, connected: true, "IDLE"));
        await StartAsync(FastTimings);
        await WaitUntilAsync(() => OnlineSequence(owner.Id).Contains(true) && OnlineSequence(duplicate.Id).Count > 0);

        (await ReadHistoryAsync(owner)).Series.Should().NotBeEmpty();
        (await ReadHistoryAsync(duplicate)).Series.Should().BeEmpty("an identical device URL and credential do not transfer access");
        Printer disabled = CreatePrinter(1, DeviceA);
        disabled.IsEnabled = false;
        (await ReadHistoryAsync(disabled)).Series.Should().BeEmpty("the current record is disabled even before reconcile");
        (await ReadHistoryAsync(CreatePrinter(1, DeviceB))).Series.Should().BeEmpty("the current record has been remapped");
        Printer rotated = CreatePrinter(1, DeviceA);
        rotated.Credential = PrinterCredential.FromApiKey("synthetic-new-key");
        (await ReadHistoryAsync(rotated)).Series.Should().BeEmpty("the new credential cannot read old samples");

        _printers = [disabled, duplicate];
        await WaitUntilAsync(() => OnlineSequence(duplicate.Id).Contains(true));
        (await ReadHistoryAsync(owner)).Series.Should().BeEmpty("reconciliation removes the former owner's record");
        (await ReadHistoryAsync(duplicate)).Series.Should().NotBeEmpty("the newly assigned owner collects fresh samples");
    }

    [Fact]
    public async Task RemovedPrinter_IsPublishedOfflineAfterBeingOnline()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        _handler.Device = (id, _) => Json(DeviceJson(id, connected: true, "PRINTING"));

        await StartAsync(FastTimings);
        await WaitUntilAsync(() => OnlineSequence(printer.Id).Contains(true));

        _printers = [];

        await WaitUntilAsync(() => OnlineSequence(printer.Id).SkipWhile(o => !o).Contains(false));
        OnlineSequence(printer.Id).Last().Should().BeFalse();
    }

    [Fact]
    public async Task PrinterDisabledAfterBeingOnline_IsPublishedOfflineAndNoLongerPolled()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        _handler.Device = (id, _) => Json(DeviceJson(id, connected: true, "IDLE"));

        await StartAsync(FastTimings);
        await WaitUntilAsync(() => OnlineSequence(printer.Id).Contains(true));

        Printer disabled = CreatePrinter(1, DeviceA);
        disabled.IsEnabled = false;
        _printers = [disabled];

        await WaitUntilAsync(() => OnlineSequence(printer.Id).SkipWhile(o => !o).Contains(false));
        await Task.Delay(200);
        int requestsAfterDisable = _handler.DeviceRequests(DeviceA);
        await Task.Delay(200);
        _handler.DeviceRequests(DeviceA).Should().Be(requestsAfterDisable);
        OnlineSequence(printer.Id).Last().Should().BeFalse();
    }

    [Fact]
    public async Task ActivePrint_PublishesElapsedSinceTheServerFirstSawIt_ForQueueReconciliation()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        _handler.Device = (id, _) => Json(DeviceJson(id, connected: true, "PRINTING"));
        DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-20);
        _handler.Jobs = _ => Task.FromResult(Json($$"""
            {"current":{"id":"0199e3a4-5bb5-7aac-8a2c-9c3982e6373f","device_id":"{{DeviceA}}","device_job_id":"41",
             "path":"/usb/part.gcode","display_name":"part.gcode","state":"PRINTING","progress":37,
             "started":"{{started:O}}"},"last":null}
            """));

        await StartAsync(FastTimings);

        await WaitUntilAsync(() => _published.Any(s => s.Id == printer.Id && s.IsOnline && s.FileName == "part.gcode"));
        PrinterStatusDto status = _published.First(s => s.Id == printer.Id && s.IsOnline && s.FileName == "part.gcode");
        status.ActiveJobElapsedSeconds.Should().NotBeNull("reconciliation cannot credit an uncertain start without it");
        DateTime estimatedStart = status.ObservationStartedAtUtc!.Value.AddSeconds(-status.ActiveJobElapsedSeconds!.Value);
        estimatedStart.Should().BeOnOrBefore(started.UtcDateTime, "the estimate may only make the print look older")
            .And.BeCloseTo(started.UtcDateTime, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ObservationTime_IsCapturedBeforeTheDeviceRead_AndNotAdvancedByDeltas()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        ConcurrentQueue<DateTime> arrivals = new();
        _handler.Device = (id, _) =>
        {
            arrivals.Enqueue(DateTime.UtcNow);
            Thread.Sleep(150);
            return Json(DeviceJson(id, connected: true, "IDLE"));
        };
        string sample = $$$"""{"type":"{{{PrusaConnectLocalApi.TelemetryEventType}}}","subject":"device:{{{DeviceA}}}","data":{"path":"/temperature/bed","value":30.0}}""";
        _handler.Events = _ =>
        {
            // Deltas only apply to a seeded snapshot, so connect after the first device read.
            Thread.Sleep(500);
            byte[] events = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(1, 20).Select(
                i => $"id: {i}\nevent: {PrusaConnectLocalApi.TelemetryEventType}\ndata: {sample}\n\n")));
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(new StallingEventStream(events)) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return response;
        };

        await StartAsync(FastTimings with { DeviceRefreshInterval = TimeSpan.FromHours(1), ActiveJobRefreshInterval = TimeSpan.FromHours(1) });

        await WaitUntilAsync(() => _published.Any(s => s.Id == printer.Id && s.IsOnline && s.BedTemp == 30.0));
        List<PrinterStatusDto> online = _published.Where(s => s.Id == printer.Id && s.IsOnline).ToList();
        DateTime firstArrival = arrivals.First();
        online[0].ObservationStartedAtUtc.Should().NotBeNull().And.BeOnOrBefore(firstArrival, "the stamp precedes the device read");
        arrivals.Should().ContainSingle("the device is not refreshed again within the test");
        online.Select(s => s.ObservationStartedAtUtc).Distinct().Should().ContainSingle(
            "event-stream deltas republish the cached state without making it look newer");
        PrinterSensorDto firstBed = online[0].Sensors.Should().ContainSingle(s => s.Kind == PrinterSensorKind.Bed).Subject;
        PrinterSensorDto laterBed = online.First(s => s.BedTemp == 30.0).Sensors.Should()
            .ContainSingle(s => s.Kind == PrinterSensorKind.Bed).Subject;
        laterBed.LastUpdated.Should().BeAfter(firstBed.LastUpdated!.Value);
        laterBed.Readings.Should().Contain(r => r.Quantity == PrinterSensorQuantity.Temperature && r.Value.Number == 30.0);
    }

    [Fact]
    public async Task ChamberTemperatureDelta_AdvancesOnlyTheChamberObservationTime()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        string[] chamberCapabilities = ["core.command.set_chamber_target_temp", "core.command.set_chamber_target_temp#chamber.target_temp"];
        _handler.Device = (id, _) => Json(ChamberDeviceJson(id, chamberCapabilities, callerVerbs: null));
        _handler.Capabilities = id => Json(PrusaConnectLocalControlFixtures.CapabilityDescriptor(55, id: id));
        string sample = $$$"""{"type":"{{{PrusaConnectLocalApi.TelemetryEventType}}}","subject":"device:{{{DeviceA}}}","data":{"path":"/temperature/chamber","value":33.0}}""";
        _handler.Events = _ =>
        {
            // Deltas only apply to a seeded snapshot, so connect after the first device read.
            Thread.Sleep(500);
            byte[] events = Encoding.UTF8.GetBytes(
                $"id: 1\nevent: {PrusaConnectLocalApi.TelemetryEventType}\ndata: {sample}\n\n");
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(new StallingEventStream(events)) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return response;
        };

        await StartAsync(FastTimings with { DeviceRefreshInterval = TimeSpan.FromHours(1), ActiveJobRefreshInterval = TimeSpan.FromHours(1) });

        static bool IsDelta(PrinterStatusDto s) =>
            s.Sensors.Count == 1 &&
            s.Sensors[0].Readings.Any(r => r.Quantity == PrinterSensorQuantity.Temperature && r.Value == PrinterSensorValue.FromNumber(33.0));
        await WaitUntilAsync(() => _published.Any(s => s.Id == printer.Id && s.IsOnline && IsDelta(s)));
        PrinterStatusDto seeded = _published.First(s => s.Id == printer.Id && s.IsOnline && s.SensorsReported);
        PrinterStatusDto delta = _published.First(s => s.Id == printer.Id && s.IsOnline && IsDelta(s));
        delta.ObservationStartedAtUtc.Should().Be(seeded.ObservationStartedAtUtc, "a chamber delta does not make other cached state look newer");
        delta.Sensors[0].LastUpdated.Should().BeAfter(
            seeded.Sensors[0].LastUpdated!.Value, "the chamber reading itself is a new observation");
    }

    [Fact]
    public async Task ChamberState_IsPublishedAsSensor_WritableOnlyWhenTheDeviceAndCallerAcceptTheTarget()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        string[] chamberCapabilities = ["core.command.set_chamber_target_temp", "core.command.set_chamber_target_temp#chamber.target_temp"];
        int phase = 0;
        _handler.Device = (id, _) => Json(Volatile.Read(ref phase) == 0
            ? ChamberDeviceJson(id, chamberCapabilities, callerVerbs: null)
            : ChamberDeviceJson(id, chamberCapabilities, callerVerbs: ["core.command.pause_print"]));
        _handler.Capabilities = id => Json(PrusaConnectLocalControlFixtures.CapabilityDescriptor(55, id: id));

        await StartAsync(FastTimings);

        await WaitUntilAsync(() => _published.Any(s => s.Id == printer.Id && s.IsOnline && s.SensorsReported));
        PrinterStatusDto first = _published.First(s => s.Id == printer.Id && s.IsOnline && s.SensorsReported);
        PrinterSensorDto chamber = first.Sensors.Should().ContainSingle().Subject;
        chamber.Id.Should().Be("chamber");
        chamber.Kind.Should().Be(PrinterSensorKind.Chamber);
        chamber.Readings.Should().Equal(
            new PrinterSensorReadingDto(PrinterSensorQuantity.Temperature, PrinterSensorValue.FromNumber(31.5), PrinterSensorUnit.Celsius),
            new PrinterSensorReadingDto(PrinterSensorQuantity.TargetTemperature, PrinterSensorValue.FromNumber(40), PrinterSensorUnit.Celsius));
        chamber.Writable.Should().Equal(new PrinterSensorWritableDto(PrinterSensorQuantity.TargetTemperature, 0, 55, 1, PrinterSensorUnit.Celsius));
        chamber.LastUpdated.Should().Be(first.ObservationStartedAtUtc);
        await WaitUntilAsync(() => _broadcasts.Any(u => u.Id == printer.Id && u.Sensors.Count == 1));
        await WaitUntilAsync(() => _handler.DeviceRequests(DeviceA) >= 3);
        _handler.CapabilityRequests.Should().ContainSingle("the descriptor is read once per capability epoch");

        Volatile.Write(ref phase, 1);
        await WaitUntilAsync(() => _published.Any(s => s.Id == printer.Id && s.SensorsReported && s.Sensors.Count == 1 && s.Sensors[0].Writable.Count == 0));
    }

    [Fact]
    public async Task ChamberTarget_IsReadOnly_WhenTheCapabilityDescriptorIsUnavailable()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        string[] chamberCapabilities = ["core.command.set_chamber_target_temp", "core.command.set_chamber_target_temp#chamber.target_temp"];
        _handler.Device = (id, _) => Json(ChamberDeviceJson(id, chamberCapabilities, callerVerbs: null));

        await StartAsync(FastTimings);

        await WaitUntilAsync(() => _published.Any(s => s.Id == printer.Id && s.IsOnline && s.SensorsReported));
        PrinterStatusDto first = _published.First(s => s.Id == printer.Id && s.IsOnline && s.SensorsReported);
        first.Sensors.Should().ContainSingle().Which.Writable.Should().BeEmpty("no range is assumed without the live descriptor");
    }

    [Fact]
    public async Task OfflinePrinter_LeavesCachedSensorsToBeMarkedUnavailable()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        _handler.Device = (_, _) => throw new HttpRequestException("synthetic unreachable");

        await StartAsync(FastTimings);

        await WaitUntilAsync(() => OnlineSequence(printer.Id).Count > 0);
        _published.Where(s => s.Id == printer.Id).Should().OnlyContain(s => !s.SensorsReported);
    }

    [Fact]
    public async Task HomingEvidence_IsBroadcastWhileIdle_AndDroppedWhenThePrinterStartsPrinting()
    {
        (Printer printer, Uri origin, Guid device) = await StartHomedAsync();
        _published.Should().OnlyContain(s => s.HomedAxes == null && s.SafetyTelemetry == null,
            "homing evidence enables jogs only and is never cached as verified safety telemetry");

        SetReply(Reply() with { State = "PRINTING" });

        await WaitUntilAsync(() => string.IsNullOrEmpty(LastBroadcast(printer).HomedAxes) && LastBroadcast(printer).HomedAxes is not null &&
            string.Equals(LastBroadcast(printer).State, "printing", StringComparison.OrdinalIgnoreCase));
        _homing.GetHomedAxes(origin, device).Should().BeNull();
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("reconnect")]
    [InlineData("epoch-missing")]
    [InlineData("unreachable")]
    public async Task HomingEvidence_IsDropped_WhenTheDeviceMayHaveLostItsAxes(string trigger)
    {
        (Printer printer, Uri origin, Guid device) = await StartHomedAsync();

        SetReply(trigger switch
        {
            "disconnect" => Reply() with { Connected = false },
            "reconnect" => Reply() with { Epoch = 2 },
            "epoch-missing" => Reply() with { Epoch = null },
            "unreachable" => Reply() with { Unreachable = true },
            _ => throw new ArgumentOutOfRangeException(nameof(trigger)),
        });

        bool expectedOnline = trigger is "reconnect" or "epoch-missing";
        await WaitUntilAsync(() =>
            string.IsNullOrEmpty(LastBroadcast(printer).HomedAxes) && LastBroadcast(printer).HomedAxes is not null &&
            LastBroadcast(printer).IsOnline == expectedOnline &&
            _homing.GetHomedAxes(origin, device) == null);
        if (trigger is "reconnect" or "epoch-missing")
        {
            LastBroadcast(printer).IsOnline.Should().BeTrue("the printer stays online; only the evidence is withdrawn");
        }
        else
        {
            _published.Last(s => s.Id == printer.Id && !s.IsOnline).ForClientReplay().HomedAxes.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task HomingEvidence_IsNeverPublished_WithoutACapabilityEpoch()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        SetReply(Reply() with { Epoch = null });
        _handler.Device = (id, _) => ReplyFor(id);
        await StartAsync(FastTimings);
        await WaitUntilAsync(() => _broadcasts.Any(u => u.Id == printer.Id && u.IsOnline));
        PrusaConnectLocalDeviceUrl.TryParse(printer.BackendUrl, out Uri? origin, out Guid device).Should().BeTrue();

        SeedHomed(origin!, device, "xyz");

        await WaitUntilAsync(() => _homing.GetHomedAxes(origin!, device) == null);
        _broadcasts.Should().OnlyContain(u => u.HomedAxes == string.Empty);
    }

    [Fact]
    public async Task HomingEvidence_IsDropped_WhenAnotherPrinterTakesOverTheDevice()
    {
        (_, Uri origin, Guid device) = await StartHomedAsync();
        Printer successor = CreatePrinter(2, DeviceA);

        Volatile.Write(ref _printers, [successor]);

        await WaitUntilAsync(() => _broadcasts.Any(u => u.Id == successor.Id && u.IsOnline));
        _broadcasts.Where(u => u.Id == successor.Id).Should().OnlyContain(u => u.HomedAxes == string.Empty);
        _homing.GetHomedAxes(origin, device).Should().BeNull();
    }

    [Fact]
    public async Task HomingEvidence_ExpiryIsBroadcast()
    {
        (Printer printer, _, _) = await StartHomedAsync();

        _clock.Advance(PrusaConnectLocalHomingEvidence.Lifetime);

        await WaitUntilAsync(() => string.IsNullOrEmpty(LastBroadcast(printer).HomedAxes) && LastBroadcast(printer).HomedAxes is not null);
        LastBroadcast(printer).IsOnline.Should().BeTrue();
    }

    [Fact]
    public async Task CachedStatus_WhenInteractiveAxesExpire_ReplaysOnlyCurrentAxes()
    {
        (Printer printer, Uri origin, Guid device) = await StartHomedAsync();
        PrinterStatusDto cached = _published.Last(s => s.Id == printer.Id);

        cached.HomedAxes.Should().BeNull();
        cached.SafetyTelemetry.Should().BeNull();
        cached.ForClientReplay().HomedAxes.Should().Be("xy");
        cached.ForClientReplay().SafetyTelemetry.Should().BeNull();

        _clock.Advance(PrusaConnectLocalHomingEvidence.Lifetime);
        cached.ForClientReplay().HomedAxes.Should().BeEmpty("the same cached observation may be replayed before another telemetry tick");

        _homing.Invalidate(origin, device);
        SeedHomed(origin, device, "xyz");
        cached.ForClientReplay().HomedAxes.Should().BeEmpty("an old cached observation cannot attribute evidence from a new generation");
    }

    private async Task<(Printer Printer, Uri Origin, Guid Device)> StartHomedAsync()
    {
        Printer printer = CreatePrinter(1, DeviceA);
        _printers = [printer];
        _handler.Device = (id, _) => ReplyFor(id);
        await StartAsync(FastTimings);
        await WaitUntilAsync(() => _broadcasts.Any(u => u.Id == printer.Id && u.IsOnline));
        PrusaConnectLocalDeviceUrl.TryParse(printer.BackendUrl, out Uri? origin, out Guid device).Should().BeTrue();
        SeedHomed(origin!, device, "XY");
        await WaitUntilAsync(() => _broadcasts.Any(u => u.Id == printer.Id && u.HomedAxes == "xy"));
        return (printer, origin!, device);
    }

    private void SeedHomed(Uri origin, Guid device, string axes)
    {
        _homing.RecordHomeAccepted(origin, device, axes, _homing.CaptureGeneration(origin, device));
        _homing.ObserveState(origin, device, "busy");
        _homing.ObserveState(origin, device, "idle");
    }

    private PrinterStatusUpdate LastBroadcast(Printer printer) => _broadcasts.Last(u => u.Id == printer.Id);

    private DeviceReply Reply() => Volatile.Read(ref _reply);

    private void SetReply(DeviceReply reply) => Volatile.Write(ref _reply, reply);

    private HttpResponseMessage ReplyFor(string id)
    {
        DeviceReply reply = Reply();
        if (reply.Unreachable)
        {
            throw new HttpRequestException("synthetic unreachable");
        }

        return Json(System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["kind"] = "printer",
            ["id"] = id,
            ["connected"] = reply.Connected,
            ["capability_epoch"] = reply.Epoch,
            ["state"] = new Dictionary<string, object> { ["/state"] = reply.State, ["/temperature/bed"] = 24.0 },
        }));
    }

    private sealed record DeviceReply(bool Connected, string State, long? Epoch, bool Unreachable);

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero).UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private static Printer CreatePrinter(int ordinal, string deviceId) => new()
    {
        Id = new Guid($"00000000-0000-0000-0000-{ordinal:D12}"),
        Name = $"Synthetic PCL {ordinal}",
        ServerUrl = $"{Origin}/api/v1/devices/{deviceId}",
        Backend = (int)PrinterBackend.PrusaConnectLocal,
    };

    private static string DeviceJson(string id, bool connected, string state, int bed = 24) =>
        $$$"""
        {"kind":"printer","id":"{{{id}}}","connected":{{{(connected ? "true" : "false")}}},"state":{"/state":"{{{state}}}","/temperature/bed":{{{bed}}}}}
        """;

    private static string Delta(int id, string path, string value, DateTime? observedAt = null)
    {
        string time = observedAt is { } at ? $",\"time\":\"{at:O}\"" : "";
        return string.Create(CultureInfo.InvariantCulture,
            $"id: {id}\nevent: com.prusa.connect.device.telemetry.sampled\ndata: {{\"type\":\"com.prusa.connect.device.telemetry.sampled\",\"subject\":\"device:{DeviceA}\"{time},\"data\":{{\"path\":\"{path}\",\"value\":{value}}}}}\n\n");
    }

    private static string ChamberDeviceJson(string id, string[] capabilities, string[]? callerVerbs) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["kind"] = "printer",
            ["id"] = id,
            ["connected"] = true,
            ["capability_epoch"] = 1,
            ["capabilities"] = capabilities,
            ["verbs"] = callerVerbs,
            ["state"] = new Dictionary<string, object>
            {
                ["/state"] = "IDLE",
                ["/temperature/chamber"] = 31.5,
                ["/temperature/chamber_target"] = 40,
            },
        });

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage EventStream(Stream stream) =>
        new(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream)
            {
                Headers = { ContentType = new("text/event-stream") },
            },
        };

    private async Task<PrinterTemperatureHistoryDto> ReadHistoryAsync(Printer printer)
    {
        using HttpClient http = new(_handler, disposeHandler: false);
        using PrusaConnectLocalClient client = new(http, NullLogger<PrusaConnectLocalClient>.Instance)
        {
            TemperatureHistory = _temperatureHistory,
        };
        return await client.GetTemperatureHistoryAsync(printer);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource timeout = new(WaitTimeout);
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private List<bool> OnlineSequence(Guid printerId) =>
        _published.Where(s => s.Id == printerId).Select(s => s.IsOnline).ToList();

    private Task StartAsync(PrusaConnectLocalTelemetryTimings timings, Action<TimeSpan>? reconnectScheduled = null)
    {
        Mock<IPrintersRepository> printers = new(MockBehavior.Loose);
        printers
            .Setup(r => r.GetByBackendWithToolheadsAsync(PrinterBackend.PrusaConnectLocal, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [.. Volatile.Read(ref _printers)]);
        Mock<IUnitOfWork> unitOfWork = new(MockBehavior.Loose);
        unitOfWork.Setup(u => u.Printers).Returns(printers.Object);

        ManagedSpoolProviderHelper spoolProvider = new(
            new Mock<ISpoolmanStatusCache>(MockBehavior.Loose).Object,
            NullLogger<ManagedSpoolProviderHelper>.Instance);
        Mock<IServiceProvider> serviceProvider = new(MockBehavior.Loose);
        serviceProvider.Setup(p => p.GetService(typeof(IUnitOfWork))).Returns(unitOfWork.Object);
        serviceProvider.Setup(p => p.GetService(typeof(ManagedSpoolProviderHelper))).Returns(spoolProvider);
        Mock<IServiceScope> scope = new(MockBehavior.Loose);
        scope.Setup(s => s.ServiceProvider).Returns(serviceProvider.Object);
        Mock<IServiceScopeFactory> scopeFactory = new(MockBehavior.Loose);
        scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);

        Mock<IHubClients> clients = new();
        Mock<IClientProxy> proxy = new(MockBehavior.Loose);
        proxy
            .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((_, args, _) =>
            {
                if (args is [PrinterStatusUpdate update])
                {
                    _broadcasts.Enqueue(update);
                }
            })
            .Returns(Task.CompletedTask);
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(proxy.Object);
        Mock<IHubContext<PrinterHub>> hub = new();
        hub.Setup(h => h.Clients).Returns(clients.Object);

        Mock<IHttpClientFactory> httpClientFactory = new();
        httpClientFactory
            .Setup(f => f.CreateClient("VettedEgress"))
            .Returns(() => new HttpClient(_handler, disposeHandler: false));

        Mock<IPrinterStatusCacheWriter> cacheWriter = new(MockBehavior.Loose);
        cacheWriter
            .Setup(w => w.UpdateStatus(It.IsAny<PrinterStatusDto>(), It.IsAny<long?>()))
            .Callback<PrinterStatusDto, long?>((status, _) => _published.Enqueue(status));

        _service = new PrusaConnectLocalTelemetryService(
            hub.Object,
            scopeFactory.Object,
            httpClientFactory.Object,
            NullLogger<PrusaConnectLocalTelemetryService>.Instance,
            cacheWriter.Object,
            temperatureHistory: _temperatureHistory)
        {
            Timings = timings,
            StreamReconnectScheduled = reconnectScheduled,
            HomingEvidence = _homing,
        };
        return _service.StartAsync(CancellationToken.None);
    }

    /// <summary>Routes synthetic Prusa Connect Local endpoints and records what was requested.</summary>
    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, int> _deviceRequests = new(StringComparer.Ordinal);

        public Func<string, HttpRequestMessage, HttpResponseMessage> Device { get; set; } =
            (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound);

        public Func<string, CancellationToken, Task<HttpResponseMessage>>? DeviceAsync { get; set; }

        public Func<CancellationToken, Task<HttpResponseMessage>> Jobs { get; set; } =
            _ => Task.FromResult(Json("""{"last":null}"""));

        /// <summary>Gets or sets the capability descriptor responder; by default the endpoint is missing.</summary>
        public Func<string, HttpResponseMessage> Capabilities { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        public ConcurrentQueue<string> CapabilityRequests { get; } = new();

        /// <summary>Gets or sets the event-stream responder; by default the stream is unsupported.</summary>
        public Func<HttpRequestMessage, HttpResponseMessage> Events { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        /// <summary>Gets the <c>Last-Event-ID</c> header sent with each event-stream request.</summary>
        public ConcurrentQueue<string?> EventRequests { get; } = new();

        public ConcurrentQueue<string?> Authorizations { get; } = new();

        public ConcurrentQueue<HttpMethod> Methods { get; } = new();

        public int DeviceRequests(string deviceId) => _deviceRequests.GetValueOrDefault(deviceId);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Enqueue(request.Method);
            Authorizations.Enqueue(request.Headers.Authorization?.ToString());
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/events")
            {
                EventRequests.Enqueue(request.Headers.TryGetValues("Last-Event-ID", out IEnumerable<string>? ids) ? ids.Single() : null);
                return Task.FromResult(Events(request));
            }

            if (path.EndsWith("/jobs", StringComparison.Ordinal))
            {
                return Jobs(cancellationToken);
            }

            if (path.EndsWith("/capabilities", StringComparison.Ordinal))
            {
                string owner = path[..path.LastIndexOf('/')];
                owner = owner[(owner.LastIndexOf('/') + 1)..];
                CapabilityRequests.Enqueue(owner);
                return Task.FromResult(Capabilities(owner));
            }

            string deviceId = path[(path.LastIndexOf('/') + 1)..];
            _deviceRequests.AddOrUpdate(deviceId, 1, (_, count) => count + 1);
            return DeviceAsync is { } device
                ? device(deviceId, cancellationToken)
                : Task.FromResult(Device(deviceId, request));
        }
    }

    /// <summary>An event stream that sends a prefix and then never produces another byte.</summary>
    private sealed class StallingEventStream(byte[] prefix, Task? ready = null) : Stream
    {
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _offset;

        public Task Cancelled => _cancelled.Task;

        public Task Stalled => _stalled.Task;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < prefix.Length)
            {
                if (ready is not null)
                {
                    await ready.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                int count = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                return count;
            }

            try
            {
                _stalled.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _cancelled.TrySetResult();
                throw;
            }

            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
