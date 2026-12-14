using System.Text.Json;
using System.Threading.Channels;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.Authentication;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Farm.Testing.Shared;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Farm.Web.Api.Tests.Contracts;

/// <summary>
/// Wire-contract corpus for the <c>PrinterHub</c> SignalR event family. Issue #2238: the
/// captured payload is the exact bytes the real <c>PrinterHub</c> sends over a real
/// <c>HubConnection</c> against the in-process <c>TestServer</c> — never a hand-built
/// <see cref="PrinterStatusDto"/> serialized locally. The hub's wire method name
/// (<c>"RequestPrinterStatus"</c>, via <c>[HubMethodName]</c>) and its lowercase
/// <c>"printerupdated"</c> event are exercised exactly as a real client would invoke/subscribe
/// to them. The replay-source test also checks the bulk <c>"printerstatusesreplayed"</c>
/// event; it is not a stored corpus fixture.
/// </summary>
public sealed class PrinterStatusContractTests : IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory = CustomWebApplicationFactory.CreateWithIsolatedDatabase();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task SubscribeToPrinters_CachedHeaterReadings_AreNotBackendObservations()
    {
        Guid id = Guid.NewGuid();
        DateTime measuredAt = DateTime.UtcNow.AddMinutes(-2);
        PrinterStatusUpdate measurement = new(id, true, "idle", null, null, null, null, null, null, null,
            194, 62, null, 0, null, null, HotendObservedAtUtc: measuredAt, BedObservedAtUtc: measuredAt.AddSeconds(-1));
        _factory.Services.GetRequiredService<IPrinterStatusCacheWriter>().UpdateStatus(measurement.ToStatusDto());
        IHubContext<PrinterHub> hub = _factory.Services.GetRequiredService<IHubContext<PrinterHub>>();
        await using HubConnection connection = BuildHubConnection(await CreateFarmAdminTokenAsync());
        Channel<JsonElement> events = Channel.CreateUnbounded<JsonElement>();
        using IDisposable batch = connection.On<JsonElement>("printerstatusesreplayed", payload => events.Writer.TryWrite(payload[0]));
        using IDisposable single = connection.On<JsonElement>("printerupdated", payload => events.Writer.TryWrite(payload));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await connection.StartAsync(timeout.Token);
        await connection.InvokeAsync("SubscribeToPrintersAsync", new[] { id.ToString() }, timeout.Token);
        await connection.InvokeAsync("RequestPrinterStatus", id.ToString(), timeout.Token);
        await connection.InvokeAsync("SubscribeToPrinterAsync", id.ToString(), timeout.Token);
        for (int i = 0; i < 3; i++)
        {
            JsonElement replay = await events.Reader.ReadAsync(timeout.Token);
            Assert.Equal(194, replay.GetProperty("hotendTemp").GetDouble());
            Assert.Equal(measuredAt, replay.GetProperty("hotendObservedAtUtc").GetDateTime());
            Assert.Equal(measuredAt.AddSeconds(-1), replay.GetProperty("bedObservedAtUtc").GetDateTime());
            Assert.False(replay.TryGetProperty("isBackendUpdate", out _));
        }

        await hub.Clients.Group(AuthorizedHubGroups.Printer(id)).SendAsync("printerupdated", measurement, timeout.Token);
        JsonElement live = await events.Reader.ReadAsync(timeout.Token);
        Assert.True(live.GetProperty("isBackendUpdate").GetBoolean());
        Assert.Equal(194, live.GetProperty("hotendTemp").GetDouble());
    }

    [Fact]
    public async Task SensorBroadcaster_RefreshesOnlyMeasuredHeaters_NotPartialTargetsOrSubscriptionReplay()
    {
        static PrinterSensorDto Sensor(string id, PrinterSensorKind kind, PrinterSensorQuantity quantity, double value, DateTime? time = null) =>
            new(id, id, kind) { LastUpdated = time, Readings = [new(quantity, PrinterSensorValue.FromNumber(value), PrinterSensorUnit.Celsius)] };
        static DateTime Time(JsonElement frame, string id) => frame.GetProperty("sensors").EnumerateArray()
            .Single(s => s.GetProperty("id").GetString() == id).GetProperty("lastUpdated").GetDateTime();
        Guid id = Guid.NewGuid();
        DateTime old = DateTime.UtcNow.AddMinutes(-2);
        var nozzle = Sensor("tool0", PrinterSensorKind.Nozzle, PrinterSensorQuantity.Temperature, 195, old);
        var bed = Sensor("bed", PrinterSensorKind.Bed, PrinterSensorQuantity.Temperature, 60, old);
        _factory.Services.GetRequiredService<IPrinterStatusCacheWriter>().UpdateStatus(new PrinterStatusDto(id, true, "printing"));
        using IServiceScope scope = _factory.Services.CreateScope();
        IPrinterStatusBroadcaster source = scope.ServiceProvider.GetRequiredService<IPrinterStatusBroadcaster>();
        await using HubConnection connection = BuildHubConnection(await CreateFarmAdminTokenAsync());
        Channel<JsonElement> events = Channel.CreateUnbounded<JsonElement>();
        using IDisposable single = connection.On<JsonElement>("printerupdated", p => events.Writer.TryWrite(p));
        using IDisposable batch = connection.On<JsonElement>("printerstatusesreplayed", p => events.Writer.TryWrite(p[0]));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken ct = timeout.Token;
        await connection.StartAsync(ct);
        await connection.InvokeAsync("SubscribeToPrinterAsync", id.ToString(), ct);
        _ = await events.Reader.ReadAsync(ct);
        Assert.True(await source.BroadcastSensorChangeAsync(id, [nozzle, bed], true, ct));
        JsonElement frame = await events.Reader.ReadAsync(ct);
        Assert.Equal(old, Time(frame, "bed"));
        Assert.Equal(old, Time(frame, "tool0"));

        var target = Sensor("tool0", PrinterSensorKind.Nozzle, PrinterSensorQuantity.TargetTemperature, 210, DateTime.UtcNow);
        Assert.True(await source.BroadcastSensorChangeAsync(id, [target], false, ct));
        frame = await events.Reader.ReadAsync(ct);
        Assert.Equal(old, Time(frame, "bed"));
        Assert.Equal(old, Time(frame, "tool0"));
        Assert.True(await source.BroadcastSensorChangeAsync(id, [bed with { LastUpdated = null }], false, ct));
        frame = await events.Reader.ReadAsync(ct);
        DateTime newBed = Time(frame, "bed");
        Assert.True(newBed > old.AddMinutes(1));
        Assert.Equal(old, Time(frame, "tool0"));
        var changed = Sensor("tool0", PrinterSensorKind.Nozzle, PrinterSensorQuantity.Temperature, 196);
        Assert.True(await source.BroadcastSensorChangeAsync(id, [changed], false, ct));
        frame = await events.Reader.ReadAsync(ct);
        DateTime newNozzle = Time(frame, "tool0");
        Assert.True(newNozzle > old.AddMinutes(1));
        Assert.Equal(newBed, Time(frame, "bed"));
        Assert.False(frame.TryGetProperty("isBackendUpdate", out _));
        await connection.StopAsync(ct);
        await connection.StartAsync(ct);
        await connection.InvokeAsync("SubscribeToPrinterAsync", id.ToString(), ct);
        await connection.InvokeAsync("SubscribeToPrintersAsync", new[] { id.ToString() }, ct);
        for (int i = 0; i < 2; i++)
        {
            JsonElement replay = await events.Reader.ReadAsync(ct);
            Assert.Equal(newNozzle, Time(replay, "tool0"));
            Assert.Equal(newBed, Time(replay, "bed"));
        }
    }

    [Fact]
    public async Task SubscribeToPrinter_RecordedDisconnect_ReplaysSameUtcTimeAsLiveWireEvent()
    {
        Guid id = Guid.NewGuid();
        var disconnected = new DateTime(2026, 3, 12, 8, 3, 0, DateTimeKind.Utc);
        IPrinterStatusCacheWriter cache = _factory.Services.GetRequiredService<IPrinterStatusCacheWriter>();
        IHubContext<PrinterHub> hub = _factory.Services.GetRequiredService<IHubContext<PrinterHub>>();
        cache.UpdateStatus(new PrinterStatusDto(id, true, "idle"));
        await using HubConnection connection = BuildHubConnection(await CreateFarmAdminTokenAsync());
        Channel<JsonElement> events = Channel.CreateUnbounded<JsonElement>();
        using IDisposable subscription = connection.On<JsonElement>("printerupdated", payload => events.Writer.TryWrite(payload));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await connection.StartAsync(timeout.Token);
        await connection.InvokeAsync("SubscribeToPrinterAsync", id.ToString(), timeout.Token);
        Assert.True((await events.Reader.ReadAsync(timeout.Token)).GetProperty("isOnline").GetBoolean());

        PrinterStatusUpdate offline = new(id, false, "offline", null, null, null, null, null, null, null,
            null, null, null, null, null, null, LastDisconnectedUtc: disconnected);
        cache.UpdateStatus(offline.ToStatusDto());
        await hub.Clients.Group(AuthorizedHubGroups.Printer(id)).SendAsync("printerupdated", offline, timeout.Token);
        JsonElement live = await events.Reader.ReadAsync(timeout.Token);
        await connection.InvokeAsync("RequestPrinterStatus", id.ToString(), timeout.Token);
        JsonElement replay = await events.Reader.ReadAsync(timeout.Token);

        Assert.Equal("2026-03-12T08:03:00Z", live.GetProperty("lastDisconnectedUtc").GetString());
        Assert.Equal(live.GetProperty("lastDisconnectedUtc").GetString(), replay.GetProperty("lastDisconnectedUtc").GetString());
    }

    [Fact]
    public async Task SubscribeToPrinter_Reconnect_ReplaysCurrentFactorsAndExplicitUnknowns()
    {
        Guid id = Guid.NewGuid();
        IPrinterStatusCacheWriter writer = _factory.Services.GetRequiredService<IPrinterStatusCacheWriter>();
        string token = await CreateFarmAdminTokenAsync();
        foreach ((double? speed, double? flow) in new (double?, double?)[] { (125, 87.5), (80, 95), (null, null) })
        {
            writer.UpdateStatus(new PrinterStatusDto(id, true, "printing", SpeedFactorPercent: speed, FlowFactorPercent: flow));
            var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using HubConnection connection = BuildHubConnection(token);
            _ = connection.On<JsonElement>("printerupdated", payload => received.TrySetResult(payload));
            await connection.StartAsync();
            await connection.InvokeAsync("SubscribeToPrinterAsync", id.ToString());
            JsonElement payload = await WaitForEventAsync(received);
            Assert.Equal(speed, payload.GetProperty("speedFactorPercent").Deserialize<double?>());
            Assert.Equal(flow, payload.GetProperty("flowFactorPercent").Deserialize<double?>());
            Assert.False(payload.TryGetProperty("SpeedFactorPercent", out _));
            Assert.False(payload.TryGetProperty("FlowFactorPercent", out _));
        }
    }

    /// <summary>
    /// Populated variant of the single-printer <c>"printerupdated"</c> event, produced by
    /// invoking the hub's real wire method name <c>"RequestPrinterStatus"</c> (not the C#
    /// method name <c>RequestPrinterStatusAsync</c>) against a status seeded through the real
    /// <see cref="IPrinterStatusCacheWriter"/> used by production polling services.
    /// </summary>
    [Fact]
    public async Task RequestPrinterStatus_CachedStatus_SendsPrinterUpdatedEventMatchingCorpus()
    {
        Guid printerId = Guid.NewGuid();

        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            IPrinterStatusCacheWriter statusWriter = scope.ServiceProvider.GetRequiredService<IPrinterStatusCacheWriter>();
            statusWriter.UpdateStatus(new PrinterStatusDto(
                printerId,
                IsOnline: true,
                State: "printing",
                Progress: 42.5,
                JobName: "wire-contract-fixture.gcode",
                HotendTemp: 215.4,
                BedTemp: 60.2,
                HotendTarget: 220,
                BedTarget: 60,
                SpeedMultiplier: 100,
                SpeedFactorPercent: 125,
                FlowFactorPercent: 87.5));
        }

        string token = await CreateFarmAdminTokenAsync();

        var receivedTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using HubConnection connection = BuildHubConnection(token);
        _ = connection.On<JsonElement>("printerupdated", payload => receivedTcs.TrySetResult(payload));

        await connection.StartAsync();
        await connection.InvokeAsync("RequestPrinterStatus", printerId.ToString());

        JsonElement received = await WaitForEventAsync(receivedTcs);

        JsonContractAssertions.AssertProperty(received, "isOnline", JsonValueKind.True);
        JsonContractAssertions.AssertProperty(received, "state", JsonValueKind.String);
        JsonContractAssertions.AssertProperty(received, "progress", JsonValueKind.Number);
        Assert.Equal(125, received.GetProperty("speedFactorPercent").GetDouble());
        Assert.Equal(87.5, received.GetProperty("flowFactorPercent").GetDouble());
        JsonContractAssertions.AssertMissingKey(received, "thumbnailUrl");
        JsonContractAssertions.AssertMissingKey(received, "cameraStreamUrl");
        JsonContractAssertions.AssertMissingKey(received, "cameraSnapshotUrl");
        JsonContractAssertions.AssertMissingKey(received, "spoolInfo");
        JsonContractAssertions.AssertMissingKey(received, "mmuStatus");

        string json = received.GetRawText();
        var volatilePaths = new HashSet<string>
        {
            "$.id",
            "$.safetyTelemetry.measuredHotendTemperatureC.observedAtUtc",
            "$.safetyTelemetry.targetHotendTemperatureC.observedAtUtc",
        };
        await WireContractFixtureWriter.CaptureOrVerifyAsync(
            WireContractCorpusPaths.ApiRoot,
            "printer-status/printerupdated.populated.json",
            endpoint: "SignalR PrinterHub \"printerupdated\" (RequestPrinterStatus)",
            producingTest: $"{nameof(PrinterStatusContractTests)}.{nameof(RequestPrinterStatus_CachedStatus_SendsPrinterUpdatedEventMatchingCorpus)}",
            schemaVersion: "1.0",
            actualJson: json,
            volatilePaths: volatilePaths);
    }

    /// <summary>
    /// Missing-key variant: only the required <c>Id</c>/<c>IsOnline</c> fields are set on the
    /// cached status, so every optional <see cref="PrinterStatusDto"/> property is null and,
    /// per the real production <c>WhenWritingNull</c> policy, entirely absent from the wire
    /// payload — not an explicit JSON <c>null</c>.
    /// </summary>
    [Fact]
    public async Task RequestPrinterStatus_MinimalStatus_OmitsOptionalKeys()
    {
        Guid printerId = Guid.NewGuid();

        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            IPrinterStatusCacheWriter statusWriter = scope.ServiceProvider.GetRequiredService<IPrinterStatusCacheWriter>();
            statusWriter.UpdateStatus(new PrinterStatusDto(printerId, IsOnline: false, State: null));
        }

        string token = await CreateFarmAdminTokenAsync();
        var receivedTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using HubConnection connection = BuildHubConnection(token);
        _ = connection.On<JsonElement>("printerupdated", payload => receivedTcs.TrySetResult(payload));

        await connection.StartAsync();
        await connection.InvokeAsync("RequestPrinterStatus", printerId.ToString());

        JsonElement received = await WaitForEventAsync(receivedTcs);

        JsonContractAssertions.AssertProperty(received, "isOnline", JsonValueKind.False);
        JsonContractAssertions.AssertProperty(received, "speedFactorPercent", JsonValueKind.Null);
        JsonContractAssertions.AssertProperty(received, "flowFactorPercent", JsonValueKind.Null);
        JsonContractAssertions.AssertMissingKey(received, "state");
        JsonContractAssertions.AssertMissingKey(received, "progress");
        JsonContractAssertions.AssertMissingKey(received, "jobName");
        JsonContractAssertions.AssertMissingKey(received, "fileName");
        JsonContractAssertions.AssertMissingKey(received, "hotendTemp");
        JsonContractAssertions.AssertMissingKey(received, "bedTemp");

        string json = received.GetRawText();
        var volatilePaths = new HashSet<string> { "$.id" };
        await WireContractFixtureWriter.CaptureOrVerifyAsync(
            WireContractCorpusPaths.ApiRoot,
            "printer-status/printerupdated.missing-key.json",
            endpoint: "SignalR PrinterHub \"printerupdated\" (RequestPrinterStatus)",
            producingTest: $"{nameof(PrinterStatusContractTests)}.{nameof(RequestPrinterStatus_MinimalStatus_OmitsOptionalKeys)}",
            schemaVersion: "1.0",
            actualJson: json,
            volatilePaths: volatilePaths);
    }

    [Fact]
    public async Task RequestPrinterStatus_ActiveThumbnail_EmitsOnlyRelativeProxyUrlAsync()
    {
        Guid printerId = Guid.NewGuid();
        const string internalThumbnailUrl =
            "http://printer.internal:7125/server/files/gcodes/.thumbs/benchy.png";

        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            IPrinterStatusCacheWriter statusWriter = scope.ServiceProvider.GetRequiredService<IPrinterStatusCacheWriter>();
            statusWriter.UpdateStatus(new PrinterStatusDto(
                printerId,
                IsOnline: true,
                State: "printing",
                JobName: "benchy.gcode",
                ThumbnailUrl: internalThumbnailUrl));
        }

        string token = await CreateFarmAdminTokenAsync();
        var receivedTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using HubConnection connection = BuildHubConnection(token);
        _ = connection.On<JsonElement>("printerupdated", payload => receivedTcs.TrySetResult(payload));

        await connection.StartAsync();
        await connection.InvokeAsync("RequestPrinterStatus", printerId.ToString());

        JsonElement received = await WaitForEventAsync(receivedTcs);
        JsonContractAssertions.AssertMissingKey(received, "thumbnailUrl");
        string proxyUrl = received.GetProperty("currentJobThumbnailUrl").GetString()!;
        proxyUrl.Should().StartWith($"/api/printers/{printerId:D}/current-job/thumbnail?v=");
        received.GetRawText().Should().NotContain("printer.internal");
    }

    [Fact]
    public async Task MoonrakerPrimarySnapshot_InvalidReadingsAndUnknownTool_PreserveAuthoritativeWireShape()
    {
        Guid id = Guid.NewGuid();
        using IServiceScope scope = _factory.Services.CreateScope();
        IPrinterStatusCacheWriter cache = scope.ServiceProvider.GetRequiredService<IPrinterStatusCacheWriter>();
        IHubContext<PrinterHub> hub = scope.ServiceProvider.GetRequiredService<IHubContext<PrinterHub>>();
        cache.UpdateStatus(new PrinterStatusDto(id, true, "idle"));
        string token = await CreateFarmAdminTokenAsync();
        Channel<JsonElement> events = Channel.CreateUnbounded<JsonElement>();
        await using HubConnection connection = BuildHubConnection(token);
        using IDisposable subscription = connection.On<JsonElement>(
            "printerupdated", payload => events.Writer.TryWrite(payload));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await connection.StartAsync(timeout.Token);
        await connection.InvokeAsync("SubscribeToPrinterAsync", id.ToString(), timeout.Token);
        _ = await events.Reader.ReadAsync(timeout.Token);

        var nozzle = new PrinterSensorDto("extruder3", "Extruder 3", PrinterSensorKind.Nozzle)
        {
            Readings =
            [
                new(PrinterSensorQuantity.Temperature, PrinterSensorValue.FromNumber(213), PrinterSensorUnit.Celsius),
                new(PrinterSensorQuantity.TargetTemperature, PrinterSensorValue.FromNumber(220), PrinterSensorUnit.Celsius),
            ],
            Writable = [new(PrinterSensorQuantity.TargetTemperature, 10, 270, null, PrinterSensorUnit.Celsius) { AllowZero = true }],
        };
        PrinterStatusUpdate known = new(
            id, true, "Idle", null, null, null, null, null, null, null,
            213, 60, 220, 65, null, null, ActiveExtruderId: "extruder3")
        {
            Sensors = [nozzle],
        };
        PrinterStatusUpdate invalid = known with
        {
            HotendTemp = null,
            HotendTarget = null,
            Sensors = [nozzle with { Readings = [] }],
        };
        PrinterStatusUpdate unknown = invalid with { ActiveExtruderId = null, BedTemp = null, BedTarget = null };
        foreach ((string name, PrinterStatusUpdate update) in new[] { ("known", known), ("invalid", invalid), ("unknown", unknown) })
        {
            await hub.Clients.Group(AuthorizedHubGroups.Printer(id)).SendAsync("printerupdated", update, timeout.Token);
            JsonElement received = await events.Reader.ReadAsync(timeout.Token);
            received.GetProperty("sensors").GetArrayLength().Should().Be(1);
            if (name == "known")
            {
                received.GetProperty("activeExtruderId").GetString().Should().Be("extruder3");
                received.GetProperty("hotendTemp").GetDouble().Should().Be(213);
            }
            else
            {
                JsonContractAssertions.AssertMissingKey(received, "hotendTemp");
                JsonContractAssertions.AssertMissingKey(received, "hotendTarget");
            }

            if (name == "unknown")
            {
                JsonContractAssertions.AssertMissingKey(received, "activeExtruderId");
                JsonContractAssertions.AssertMissingKey(received, "bedTemp");
                JsonContractAssertions.AssertMissingKey(received, "bedTarget");
            }

            await WireContractFixtureWriter.CaptureOrVerifyAsync(
                WireContractCorpusPaths.ApiRoot,
                $"printer-status/moonraker-primary.{name}.json",
                endpoint: "SignalR PrinterHub \"printerupdated\" (Moonraker complete heater snapshot)",
                producingTest: $"{nameof(PrinterStatusContractTests)}.{nameof(MoonrakerPrimarySnapshot_InvalidReadingsAndUnknownTool_PreserveAuthoritativeWireShape)}",
                schemaVersion: "1.0",
                actualJson: received.GetRawText(),
                volatilePaths: new HashSet<string> { "$.id" });
        }
    }

    [Fact]
    public async Task SensorChanges_BroadcastMergedSnapshotsAndReplayAfterReconnect()
    {
        Guid printerId = Guid.NewGuid();
        using IServiceScope scope = _factory.Services.CreateScope();
        IPrinterStatusCacheWriter cache = scope.ServiceProvider.GetRequiredService<IPrinterStatusCacheWriter>();
        IPrinterStatusBroadcaster broadcaster = scope.ServiceProvider.GetRequiredService<IPrinterStatusBroadcaster>();
        cache.UpdateStatus(new PrinterStatusDto(printerId, IsOnline: true, State: "idle"));
        string token = await CreateFarmAdminTokenAsync();
        Channel<JsonElement> events = Channel.CreateUnbounded<JsonElement>();
        await using HubConnection connection = BuildHubConnection(token);
        using IDisposable subscription = connection.On<JsonElement>(
            "printerupdated", payload => events.Writer.TryWrite(payload));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await connection.StartAsync(timeout.Token);
        await connection.InvokeAsync("SubscribeToPrinterAsync", printerId.ToString(), timeout.Token);
        JsonElement initial = await events.Reader.ReadAsync(timeout.Token);
        Assert.Empty(initial.GetProperty("sensors").EnumerateArray());

        var chamber = new PrinterSensorDto("temperature_sensor chamber", "Chamber", PrinterSensorKind.Chamber)
        {
            Readings =
            [
                new(PrinterSensorQuantity.Temperature, PrinterSensorValue.FromNumber(35), PrinterSensorUnit.Celsius),
                new(PrinterSensorQuantity.Humidity, PrinterSensorValue.FromNumber(42), PrinterSensorUnit.Percent),
            ],
        };
        var filament = new PrinterSensorDto("filament_switch_sensor runout", "Runout", PrinterSensorKind.FilamentRunout)
        {
            Readings = [new(PrinterSensorQuantity.FilamentDetected, PrinterSensorValue.FromBoolean(true), PrinterSensorUnit.None)],
        };

        Assert.True(await broadcaster.BroadcastSensorChangeAsync(printerId, [chamber, filament], replaceAll: true, timeout.Token));
        JsonElement first = await events.Reader.ReadAsync(timeout.Token);
        Assert.Equal(printerId, first.GetProperty("id").GetGuid());
        Assert.Equal("idle", first.GetProperty("state").GetString());
        JsonElement[] sensors = first.GetProperty("sensors").EnumerateArray().ToArray();
        Assert.Equal(2, sensors.Length);
        Assert.Equal("filament_switch_sensor runout", sensors[0].GetProperty("id").GetString());
        Assert.Equal("FilamentRunout", sensors[0].GetProperty("kind").GetString());
        Assert.True(sensors[0].GetProperty("readings")[0].GetProperty("value").GetBoolean());
        Assert.Equal("None", sensors[0].GetProperty("readings")[0].GetProperty("unit").GetString());
        Assert.Equal(chamber.Id, sensors[1].GetProperty("id").GetString());
        Assert.True(sensors[1].GetProperty("available").GetBoolean());
        Assert.Equal("Temperature", sensors[1].GetProperty("readings")[0].GetProperty("quantity").GetString());
        Assert.Equal(35, sensors[1].GetProperty("readings")[0].GetProperty("value").GetDouble());
        Assert.Equal("Celsius", sensors[1].GetProperty("readings")[0].GetProperty("unit").GetString());

        PrinterSensorDto partial = chamber with
        {
            Readings = [new(PrinterSensorQuantity.Temperature, PrinterSensorValue.FromNumber(36), PrinterSensorUnit.Celsius)],
        };
        Assert.True(await broadcaster.BroadcastSensorChangeAsync(printerId, [partial], replaceAll: false, timeout.Token));
        JsonElement merged = await events.Reader.ReadAsync(timeout.Token);
        JsonElement mergedChamber = merged.GetProperty("sensors")[1];
        Assert.Equal(chamber.Id, mergedChamber.GetProperty("id").GetString());
        Assert.Equal(2, mergedChamber.GetProperty("readings").GetArrayLength());
        JsonElement temperature = mergedChamber.GetProperty("readings").EnumerateArray()
            .Single(reading => reading.GetProperty("quantity").GetString() == "Temperature");
        JsonElement humidity = mergedChamber.GetProperty("readings").EnumerateArray()
            .Single(reading => reading.GetProperty("quantity").GetString() == "Humidity");
        Assert.Equal(36, temperature.GetProperty("value").GetDouble());
        Assert.Equal(42, humidity.GetProperty("value").GetDouble());
        Assert.Equal("Percent", humidity.GetProperty("unit").GetString());
        Assert.Equal(filament.Id, merged.GetProperty("sensors")[0].GetProperty("id").GetString());

        Assert.True(await broadcaster.BroadcastSensorChangeAsync(
            printerId, [partial with { Available = false }], replaceAll: false, timeout.Token));
        JsonElement unavailable = await events.Reader.ReadAsync(timeout.Token);
        Assert.False(unavailable.GetProperty("sensors")[1].GetProperty("available").GetBoolean());
        Assert.False(await broadcaster.BroadcastSensorChangeAsync(
            printerId, [partial with { Available = false }], replaceAll: false, timeout.Token));

        await connection.StopAsync(timeout.Token);
        await connection.StartAsync(timeout.Token);
        await connection.InvokeAsync("SubscribeToPrinterAsync", printerId.ToString(), timeout.Token);
        JsonElement replay = await events.Reader.ReadAsync(timeout.Token);
        Assert.Equal(unavailable.GetProperty("sensors").GetRawText(), replay.GetProperty("sensors").GetRawText());
        Assert.Equal(printerId, replay.GetProperty("id").GetGuid());
    }

    private HubConnection BuildHubConnection(string token) =>
        new HubConnectionBuilder()
            .WithUrl(
                new Uri(_factory.Server.BaseAddress, "/hubs/printers"),
                options =>
                {
                    options.AccessTokenProvider = () => Task.FromResult<string?>(token);
                    options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                    options.Transports = HttpTransportType.WebSockets;
                    options.SkipNegotiation = true;
                    options.WebSocketFactory = async (context, cancellationToken) =>
                    {
                        string? accessToken = await context.Options.AccessTokenProvider!();
                        string authenticatedUrl = QueryHelpers.AddQueryString(
                            context.Uri.ToString(),
                            "access_token",
                            accessToken!);
                        return await _factory.Server
                            .CreateWebSocketClient()
                            .ConnectAsync(new Uri(authenticatedUrl), cancellationToken);
                    };
                })
            .Build();

    private static async Task<JsonElement> WaitForEventAsync(TaskCompletionSource<JsonElement> tcs)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using CancellationTokenRegistration registration = cts.Token.Register(
            () => tcs.TrySetException(new TimeoutException("Timed out waiting for the SignalR event to arrive.")));

#pragma warning disable VSTHRD003 // tcs is a TaskCompletionSource this test controls, completed by a real HubConnection event handler registered above; not a foreign/UI-thread task.
        return await tcs.Task;
#pragma warning restore VSTHRD003
    }

    /// <summary>
    /// Creates a fresh user, assigns the <c>farm_admin</c> role (mirroring
    /// <c>CustomWebApplicationFactory.CreateAdminClientAsync</c>'s role-creation logic, which
    /// only exposes a pre-authenticated <see cref="HttpClient"/> and never the raw JWT a
    /// <see cref="HubConnection"/> needs), and returns a real bearer token via
    /// <see cref="IAuthenticationService"/> — so <c>PrintFarmerPermissions.IsFarmAdmin</c>
    /// bypasses per-printer authorization inside <c>PrinterHub.EnsurePrinterAccessAsync</c>
    /// without seeding printer-group ownership.
    /// </summary>
    private async Task<string> CreateFarmAdminTokenAsync()
    {
        string username = $"wire-contract-printer-admin-{Guid.NewGuid():N}";
        string email = $"{username}@example.test";
        const string password = "WireContractPassword123!";
        Guid userId = Guid.NewGuid();

        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            IPasswordHashingService passwordHasher = scope.ServiceProvider.GetRequiredService<IPasswordHashingService>();

            db.Users.Add(new User
            {
                Id = userId,
                Username = username,
                Email = email,
                PasswordHash = passwordHasher.HashPassword(password),
                FirstName = "Wire",
                LastName = "Contract",
                IsActive = true,
                EmailConfirmed = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            _ = await db.SaveChangesAsync();

            Role? adminRole = await db.Roles.FirstOrDefaultAsync(r => r.Name == "farm_admin");
            if (adminRole is null)
            {
                adminRole = new Role
                {
                    Id = Guid.NewGuid(),
                    Name = "farm_admin",
                    Description = "Farm administrator",
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                };
                db.Roles.Add(adminRole);
                _ = await db.SaveChangesAsync();
            }

            db.UserRoles.Add(new UserRole
            {
                UserId = userId,
                RoleId = adminRole.Id,
                IsActive = true,
                AssignedAt = DateTime.UtcNow,
            });
            _ = await db.SaveChangesAsync();
        }

        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            IAuthenticationService auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            AuthenticationResult result = await auth.AuthenticateAsync(username, password);
            if (!result.Success || string.IsNullOrWhiteSpace(result.Token))
            {
                throw new InvalidOperationException("Failed to authenticate the wire-contract farm_admin test user.");
            }

            return result.Token;
        }
    }
}
