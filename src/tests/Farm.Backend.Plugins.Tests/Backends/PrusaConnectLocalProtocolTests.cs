// <copyright file="PrusaConnectLocalProtocolTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Text;
using System.Text.Json;
using Farm.Backend.Plugin.PrusaConnectLocal;
using Farm.Infrastructure.Services.Printers;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>
/// Tests for Prusa Connect Local URL identity, state mapping, the SSE parser and telemetry decoding.
/// All fixtures are synthetic.
/// </summary>
public sealed class PrusaConnectLocalProtocolTests
{
    private const string DeviceId = "11111111-2222-4333-8444-555555555555";

    [Theory]
    [InlineData("http://192.0.2.10:8080/api/v1/devices/" + DeviceId, "http://192.0.2.10:8080/")]
    [InlineData("https://pcl.example.invalid/api/v1/devices/" + DeviceId + "/", "https://pcl.example.invalid/")]
    public void DeviceUrl_ValidDeviceUrl_ParsesOriginAndDevice(string url, string expectedOrigin)
    {
        bool parsed = PrusaConnectLocalDeviceUrl.TryParse(url, out Uri? origin, out Guid deviceId);

        parsed.Should().BeTrue();
        origin!.ToString().Should().Be(expectedOrigin);
        deviceId.Should().Be(Guid.Parse(DeviceId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("192.0.2.10:8080")]
    [InlineData("http://192.0.2.10:8080")]
    [InlineData("http://192.0.2.10:8080/api/v1/devices/")]
    [InlineData("http://192.0.2.10:8080/api/v1/devices/not-a-uuid")]
    [InlineData("http://192.0.2.10:8080/api/v1/devices/00000000-0000-0000-0000-000000000000")]
    [InlineData("http://192.0.2.10:8080/api/v1/devices/" + DeviceId + "/jobs")]
    [InlineData("http://192.0.2.10:8080/api/v1/devices/" + DeviceId + "?x=1")]
    [InlineData("http://user:pw@192.0.2.10:8080/api/v1/devices/" + DeviceId)]
    [InlineData("ftp://192.0.2.10/api/v1/devices/" + DeviceId)]
    [InlineData("http://192.0.2.10:8080/other/api/v1/devices/" + DeviceId)]
    public void DeviceUrl_InvalidUrl_IsRejected(string? url)
    {
        PrusaConnectLocalDeviceUrl.TryParse(url, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void DeviceUrl_BuildRoundTrips()
    {
        string url = PrusaConnectLocalDeviceUrl.Build(new Uri("http://192.0.2.10:8080/ignored"), Guid.Parse(DeviceId));

        url.Should().Be("http://192.0.2.10:8080/api/v1/devices/" + DeviceId);
        PrusaConnectLocalDeviceUrl.TryParse(url, out _, out Guid id).Should().BeTrue();
        id.Should().Be(Guid.Parse(DeviceId));
    }

    [Theory]
    [InlineData("IDLE", "idle")]
    [InlineData("ready", "ready")]
    [InlineData("BUSY", "busy")]
    [InlineData("PRINTING", "printing")]
    [InlineData("PAUSED", "paused")]
    [InlineData("FINISHED", "finished")]
    [InlineData("STOPPED", "stopped")]
    [InlineData("ERROR", "error")]
    [InlineData("ATTENTION", "attention")]
    [InlineData("SOMETHING_NEW", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void MapState_KnownStatesMapAndUnknownStaysUnknown(string? raw, string? expected)
    {
        PrusaConnectLocalStateMapper.MapState(raw).Should().Be(expected);
    }

    [Fact]
    public void MapComposite_UnknownState_IsOnlineWithoutAnIdleClaim()
    {
        Dictionary<string, JsonElement> state = State("""{"/state":"FUTURE_STATE"}""");

        PrinterCompositeStatus status = PrusaConnectLocalStateMapper.MapComposite(true, state, null, null);

        status.IsOnline.Should().BeTrue();
        status.State.Should().BeNull();
        status.RawActivityState.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public void MapComposite_NotConnected_IsOffline(bool? connected)
    {
        Dictionary<string, JsonElement> state = State("""{"/state":"IDLE"}""");

        PrinterCompositeStatus status = PrusaConnectLocalStateMapper.MapComposite(connected, state, null, null);

        status.IsOnline.Should().BeFalse();
        status.State.Should().BeNull();
    }

    [Fact]
    public void MapComposite_PrintingJob_ReportsProgressAndJobName()
    {
        Dictionary<string, JsonElement> state = State("""{"/state":"PRINTING","/tools/0/nozzle_temp":215.0,"/tool_count":1}""");
        var job = new PclJob
        {
            Id = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
            State = "PRINTING",
            Progress = 42,
            TimeRemainingMs = 60_000,
            Path = "/usb/SYNTH~1.GCO",
            DisplayName = "synthetic part.gcode",
        };

        PrinterCompositeStatus status = PrusaConnectLocalStateMapper.MapComposite(true, state, job, "http://192.0.2.10/thumb");

        status.State.Should().Be("printing");
        status.Progress.Should().Be(42);
        status.PrintTimeLeftSeconds.Should().Be(60);
        status.JobName.Should().Be("synthetic part.gcode");
        status.ThumbnailUrl.Should().Be("http://192.0.2.10/thumb");
        status.HotendTemp.Should().Be(215.0);
    }

    [Fact]
    public void SseParser_DispatchesMultiLineDataAndTracksIdAndRetry()
    {
        var parser = new PrusaConnectLocalSseParser();

        parser.ProcessLine(": keep-alive comment").Should().BeNull();
        parser.ProcessLine("retry: 2000").Should().BeNull();
        parser.ProcessLine("id: 7").Should().BeNull();
        parser.ProcessLine("event: custom").Should().BeNull();
        parser.ProcessLine("data: first").Should().BeNull();
        parser.ProcessLine("data:second").Should().BeNull();
        PrusaConnectLocalSseEvent? evt = parser.ProcessLine(string.Empty);

        evt.Should().Be(new PrusaConnectLocalSseEvent("custom", "first\nsecond", "7"));
        parser.Retry.Should().Be(TimeSpan.FromSeconds(2));
        parser.LastEventId.Should().Be("7");
    }

    [Fact]
    public void SseParser_IgnoresInvalidRetryAndBlankEvents()
    {
        var parser = new PrusaConnectLocalSseParser();

        parser.ProcessLine("retry: 2s");
        parser.ProcessLine("event: no-data");
        PrusaConnectLocalSseEvent? evt = parser.ProcessLine(string.Empty);
        parser.ProcessLine("data: x");
        PrusaConnectLocalSseEvent? next = parser.ProcessLine(string.Empty);

        parser.Retry.Should().BeNull();
        evt.Should().BeNull();
        next!.EventType.Should().Be("message", "the event type resets after each dispatch");
    }

    [Fact]
    public async Task SseParser_ReadsCrLfStreamWithBom()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("\uFEFFid: 1\r\nevent: a\r\ndata: one\r\n\r\ndata: two\n\n");
        using var stream = new MemoryStream(bytes);
        var parser = new PrusaConnectLocalSseParser();

        List<PrusaConnectLocalSseEvent> events = [];
        await foreach (PrusaConnectLocalSseEvent evt in parser.ReadEventsAsync(stream))
        {
            events.Add(evt);
        }

        events.Should().Equal(
            new PrusaConnectLocalSseEvent("a", "one", "1"),
            new PrusaConnectLocalSseEvent("message", "two", "1"));
    }

    [Fact]
    public async Task SseParser_OversizedLine_IsRejected()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("data: " + new string('x', 200) + "\n\n");
        using var stream = new MemoryStream(bytes);
        var parser = new PrusaConnectLocalSseParser(maxLineBytes: 64, maxEventChars: 1024);

        Func<Task> act = async () =>
        {
            await foreach (PrusaConnectLocalSseEvent _ in parser.ReadEventsAsync(stream))
            {
            }
        };

        await act.Should().ThrowAsync<PrusaConnectLocalSseException>();
    }

    [Fact]
    public void SseParser_OversizedEvent_IsRejected()
    {
        var parser = new PrusaConnectLocalSseParser(maxLineBytes: 1024, maxEventChars: 16);

        parser.ProcessLine("data: 1234567890");
        Action act = () => parser.ProcessLine("data: 1234567890");

        act.Should().Throw<PrusaConnectLocalSseException>();
    }

    [Fact]
    public void TryParseTelemetry_DecodesDeviceDelta()
    {
        string data = $$$"""
            {"specversion":"1.0","id":"e1","source":"synthetic","type":"com.prusa.connect.device.telemetry.sampled",
             "time":"2024-01-01T00:00:00Z","subject":"device:{{{DeviceId}}}","sequence":1,"epoch":1,
             "evclass":"telemetry","data":{"path":"/temperature/bed","value":60.5}}
            """;

        bool parsed = PrusaConnectLocalTelemetryService.TryParseTelemetry(data, out Guid deviceId, out string path, out JsonElement value);

        parsed.Should().BeTrue();
        deviceId.Should().Be(Guid.Parse(DeviceId));
        path.Should().Be("/temperature/bed");
        value.GetDouble().Should().Be(60.5);
    }

    [Theory]
    [InlineData("""{"type":"com.prusa.connect.device.other","subject":"device:11111111-2222-4333-8444-555555555555","data":{"path":"/state","value":"IDLE"}}""")]
    [InlineData("""{"type":"com.prusa.connect.device.telemetry.sampled","subject":"server:x","data":{"path":"/state","value":"IDLE"}}""")]
    [InlineData("""{"type":"com.prusa.connect.device.telemetry.sampled","subject":"device:not-a-uuid","data":{"path":"/state","value":"IDLE"}}""")]
    [InlineData("""{"type":"com.prusa.connect.device.telemetry.sampled","subject":"device:11111111-2222-4333-8444-555555555555","data":{"path":"state","value":"IDLE"}}""")]
    [InlineData("""{"type":"com.prusa.connect.device.telemetry.sampled","subject":"device:11111111-2222-4333-8444-555555555555","data":{"path":"/state"}}""")]
    [InlineData("not json")]
    public void TryParseTelemetry_RejectsUnknownOrMalformedEvents(string data)
    {
        PrusaConnectLocalTelemetryService.TryParseTelemetry(data, out _, out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("succeeded", false, BackendControlCompletion.Completed)]
    [InlineData("failed", false, BackendControlCompletion.Failed)]
    [InlineData("refused", false, BackendControlCompletion.Failed)]
    [InlineData("unauthorized", false, BackendControlCompletion.Failed)]
    [InlineData("timed_out", true, BackendControlCompletion.Unknown)]
    [InlineData("abandoned", true, BackendControlCompletion.Unknown)]
    [InlineData("server_restarted", true, BackendControlCompletion.Unknown)]
    [InlineData("succeeded", true, BackendControlCompletion.Unknown)]
    public void TryParseCommandSettled_MapsOnlyExplicitFailuresToFailed(string status, bool outcomeUnknown, BackendControlCompletion expected)
    {
        string data = $$$"""
            {"specversion":"1.0","id":"e2","source":"synthetic","type":"com.prusa.connect.device.command.settled",
             "time":"2024-01-01T00:00:00Z","subject":"device:{{{DeviceId}}}","causationid":"01J0CMD","evclass":"state",
             "data":{"command_id":"01J0CMD","verb":"core.command.pause_print","status":"{{{status}}}",
                     "outcome_unknown":{{{(outcomeUnknown ? "true" : "false")}}},"ok":true,"elapsed_ms":40}}
            """;

        bool parsed = PrusaConnectLocalTelemetryService.TryParseCommandSettled(
            data, out Guid deviceId, out string commandId, out BackendControlCompletion settled);

        parsed.Should().BeTrue();
        deviceId.Should().Be(Guid.Parse(DeviceId));
        commandId.Should().Be("01J0CMD");
        settled.Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"type":"com.prusa.connect.device.telemetry.sampled","subject":"device:11111111-2222-4333-8444-555555555555","data":{"command_id":"c","status":"failed"}}""")]
    [InlineData("""{"type":"com.prusa.connect.device.command.settled","subject":"server:x","data":{"command_id":"c","status":"failed"}}""")]
    [InlineData("""{"type":"com.prusa.connect.device.command.settled","subject":"device:11111111-2222-4333-8444-555555555555","data":{"status":"failed"}}""")]
    [InlineData("not json")]
    public void TryParseCommandSettled_RejectsUnknownOrMalformedEvents(string data)
    {
        PrusaConnectLocalTelemetryService.TryParseCommandSettled(data, out _, out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("paused", ObservedPrintActivity.Paused)]
    [InlineData("printing", ObservedPrintActivity.Printing)]
    [InlineData("stopped", ObservedPrintActivity.Stopped)]
    [InlineData("idle", ObservedPrintActivity.Stopped)]
    [InlineData("ready", ObservedPrintActivity.Stopped)]
    [InlineData("finished", ObservedPrintActivity.Other)]
    [InlineData("attention", ObservedPrintActivity.Other)]
    [InlineData(null, ObservedPrintActivity.Other)]
    public void MapActivity_OnlyReportsStatesThatCanConfirmAControl(string? state, ObservedPrintActivity expected)
    {
        PrusaConnectLocalTelemetryService.MapActivity(state).Should().Be(expected);
    }

    [Fact]
    public void EventsUri_SubscribesToTelemetryAndSettledCommands()
    {
        PrusaConnectLocalApi.EventsUri(new Uri("http://pcl.local/")).Query.Should().Be(
            "?types=com.prusa.connect.device.telemetry.sampled,com.prusa.connect.device.command.settled");
    }

    [Theory]
    [InlineData(1, null, 5)]
    [InlineData(2, null, 10)]
    [InlineData(3, null, 20)]
    [InlineData(10, null, 60)]
    [InlineData(1, 30, 30)]
    [InlineData(1, 2, 5)]
    [InlineData(1, 600, 60)]
    public void ReconnectDelay_BacksOffAndHonoursServerRetryWithinCap(int failures, int? retrySeconds, int expectedSeconds)
    {
        TimeSpan? retry = retrySeconds is int s ? TimeSpan.FromSeconds(s) : null;

        PrusaConnectLocalTelemetryService.ReconnectDelay(failures, retry).Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public async Task GetJsonAsync_BodyNeverCompletes_FailsAsUnreachableWithinRequestTimeout()
    {
        using var handler = new StalledBodyHandler();
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var api = new PrusaConnectLocalApi(http, TimeSpan.FromMilliseconds(200));

        Func<Task> act = async () =>
        {
            using JsonDocument document = await api.GetJsonAsync<JsonDocument>(
                new Uri("http://192.0.2.10:8080/api/v1/devices/" + DeviceId), null, CancellationToken.None);
        };

        // Headers arrive immediately; only the shared deadline can end the stalled body read.
        PrusaConnectLocalApiException ex = (await act.Should().ThrowAsync<PrusaConnectLocalApiException>()
            .Where(e => e.Kind == PrusaConnectLocalFailureKind.Unreachable)).Which;
        ex.InnerException.Should().BeAssignableTo<OperationCanceledException>();
        handler.BodyReadStarted.Should().BeTrue();
    }

    [Fact]
    public async Task GetJsonAsync_CallerCancellation_PropagatesAsCancellationNotFailure()
    {
        using var handler = new StalledBodyHandler();
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var api = new PrusaConnectLocalApi(http, TimeSpan.FromMinutes(5));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        Func<Task> act = async () =>
        {
            using JsonDocument document = await api.GetJsonAsync<JsonDocument>(
                new Uri("http://192.0.2.10:8080/api/v1/devices/" + DeviceId), null, cts.Token);
        };

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static Dictionary<string, JsonElement> State(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private sealed class StalledBodyHandler : HttpMessageHandler
    {
        private volatile bool _bodyReadStarted;

        public bool BodyReadStarted => _bodyReadStarted;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StreamContent(new StalledStream(() => _bodyReadStarted = true)),
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return Task.FromResult(response);
        }
    }

    private sealed class StalledStream(Action onRead) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onRead();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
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
