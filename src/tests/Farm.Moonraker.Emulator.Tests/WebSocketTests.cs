using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Farm.Moonraker.Emulator.Domain;
using Farm.Moonraker.Emulator.Endpoints;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Farm.Moonraker.Emulator.Tests;

public sealed class WebSocketTests : IClassFixture<ReadyPrinterFactory>
{
    private readonly ReadyPrinterFactory _factory;

    public WebSocketTests(ReadyPrinterFactory factory) => _factory = factory;

    private async Task<WebSocket> ConnectAsync()
    {
        WebSocketClient wsClient = _factory.Server.CreateWebSocketClient();
        return await wsClient.ConnectAsync(new Uri("ws://localhost/websocket"), CancellationToken.None);
    }

    private static async Task SendAsync(WebSocket socket, string json) =>
        await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonDocument> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken = default)
    {
        byte[] buffer = new byte[32 * 1024];
        using var stream = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, cancellationToken);
            stream.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return JsonDocument.Parse(stream.ToArray());
    }

    private async Task ResetPrinterAsync()
    {
        using HttpClient client = _factory.CreateClient();
        using HttpResponseMessage response = await client.PostAsync("/__emulator/printer/reset", content: null);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task ConnectionIdentify_ReturnsResultAndEchoesId()
    {
        using WebSocket socket = await ConnectAsync();
        await SendAsync(socket, """{"jsonrpc":"2.0","method":"server.connection.identify","params":{"client_name":"test","version":"1.0","type":"web_client"},"id":100}""");
        using JsonDocument doc = await ReceiveAsync(socket);

        doc.RootElement.GetProperty("id").GetInt32().Should().Be(100);
        doc.RootElement.GetProperty("result").GetProperty("connection_id").GetInt32().Should().Be(1);
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ServerInfo_ValidHeartbeatRequest_ReturnsSuccessfulResponse()
    {
        using WebSocket socket = await ConnectAsync();
        await SendAsync(socket, """{"jsonrpc":"2.0","method":"server.info","id":-1}""");
        using JsonDocument doc = await ReceiveAsync(socket);

        doc.RootElement.GetProperty("id").GetInt32().Should().Be(-1);
        doc.RootElement.GetProperty("result").GetProperty("klippy_connected").GetBoolean().Should().BeTrue();
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ObjectsList_ReturnsKnownKlipperObjectNames()
    {
        using WebSocket socket = await ConnectAsync();
        await SendAsync(socket, """{"jsonrpc":"2.0","method":"printer.objects.list","params":{},"id":102}""");
        using JsonDocument doc = await ReceiveAsync(socket);

        string[] objects = doc.RootElement.GetProperty("result").GetProperty("objects")
            .EnumerateArray().Select(e => e.GetString()!).ToArray();
        objects.Should().Contain(["print_stats", "toolhead", "extruder", "heater_bed", "exclude_object", "webhooks"]);
    }

    [Fact]
    public async Task ObjectsSubscribe_ReturnsInitialStatusForRequestedObjectsOnly()
    {
        await ResetPrinterAsync();
        using WebSocket socket = await ConnectAsync();
        await SendAsync(
            socket,
            """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"print_stats":null,"extruder":["temperature"]}},"id":101}""");
        using JsonDocument doc = await ReceiveAsync(socket);

        JsonElement status = doc.RootElement.GetProperty("result").GetProperty("status");
        status.GetProperty("print_stats").GetProperty("state").GetString().Should().Be("standby");
        status.GetProperty("extruder").TryGetProperty("temperature", out _).Should().BeTrue();
        status.GetProperty("extruder").TryGetProperty("target", out _).Should().BeFalse();
        status.TryGetProperty("heater_bed", out _).Should().BeFalse();
        doc.RootElement.GetProperty("result").GetProperty("eventtime").GetDouble().Should().BeGreaterThanOrEqualTo(0);
    }

    [Theory]
    [InlineData("/__emulator/reset", false)]
    [InlineData("/__emulator/printer/reset", false)]
    [InlineData("/__emulator/reset", true)]
    [InlineData("/__emulator/printer/reset", true)]
    public async Task Reset_UnchangedReadyPrinterPublishesFreshSubscribedFields(string route, bool suppressNotifications)
    {
        await ResetPrinterAsync();
        using WebSocket socket = await ConnectAsync();
        await SendAsync(socket,
            """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"toolhead":["homed_axes"],"print_stats":["state"]}},"id":101}""");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using JsonDocument baseline = await ReceiveAsync(socket, timeout.Token);
        baseline.RootElement.GetProperty("result").GetProperty("status").GetProperty("toolhead")
            .GetProperty("homed_axes").GetString().Should().Be("xyz");

        using HttpClient client = _factory.CreateClient();
        if (suppressNotifications)
        {
            using HttpResponseMessage rule = await client.PostAsync(
                "/__emulator/rules",
                TestRequests.Json("""{"printerId":"ready","target":"WebSocket","effect":"StaleNotifications","rpcMethod":"printer.objects.query","staleSeconds":30,"repeating":false,"remainingUses":1}"""),
                timeout.Token);
            rule.EnsureSuccessStatusCode();
            await SendAsync(socket,
                """{"jsonrpc":"2.0","method":"printer.objects.query","params":{"objects":{"toolhead":["homed_axes"]}},"id":102}""");
            using JsonDocument query = await ReceiveAsync(socket, timeout.Token);
            query.RootElement.GetProperty("result").GetProperty("status").GetProperty("toolhead")
                .GetProperty("homed_axes").GetString().Should().Be("xyz");
        }

        using HttpResponseMessage response = await client.PostAsync(route, null, timeout.Token);
        response.EnsureSuccessStatusCode();
        using JsonDocument notification = await ReceiveAsync(socket, timeout.Token);
        notification.RootElement.GetProperty("method").GetString().Should().Be("notify_status_update");
        JsonElement status = notification.RootElement.GetProperty("params")[0];
        status.GetProperty("print_stats").GetProperty("state").GetString().Should().Be("standby");
        status.GetProperty("toolhead").GetProperty("homed_axes").GetString().Should().Be("xyz");
        status.GetProperty("toolhead").TryGetProperty("position", out _).Should().BeFalse();
        status.TryGetProperty("extruder", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Reset_WaitsForSocketGateBeforeReplacingTheActiveBaseline()
    {
        await ResetPrinterAsync();
        using HttpClient client = _factory.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        PrinterAggregate printer = _factory.Services.GetRequiredService<PrinterRegistry>().Printer;
        var publishEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socket = new Mock<WebSocket>(MockBehavior.Strict);
        socket.SetupGet(peer => peer.State).Returns(() =>
        {
            publishEntered.TrySetResult();
            return WebSocketState.Open;
        });
        string? payload = null;
        socket.Setup(peer => peer.SendAsync(It.IsAny<ArraySegment<byte>>(), WebSocketMessageType.Text, true, It.IsAny<CancellationToken>()))
            .Callback<ArraySegment<byte>, WebSocketMessageType, bool, CancellationToken>((bytes, _, _, _) =>
                payload = Encoding.UTF8.GetString(bytes.AsSpan()))
            .Returns(Task.CompletedTask);
        DateTimeOffset suppressedUntil = printer.Clock.UtcNow.AddHours(1);
        var subscription = new WsSubscription
        {
            Socket = socket.Object,
            NotificationSuppression = (printer.NotificationGeneration, suppressedUntil),
        };
        subscription.ReplaceObjects(new Dictionary<string, string[]?> { ["print_stats"] = ["state"] });
        subscription.LastFieldValues["print_stats"] = new Dictionary<string, string> { ["state"] = "\"standby\"" };
        double beforeReset = printer.Clock.NextEventTime();
        Guid id = Guid.NewGuid();

        await subscription.SendGate.WaitAsync(timeout.Token);
        printer.Connections[id] = subscription;
        try
        {
            Task<HttpResponseMessage> reset = client.PostAsync("/__emulator/reset", null, timeout.Token);
            try
            {
                await publishEntered.Task.WaitAsync(timeout.Token);
                (subscription.NotificationSuppression?.Until).Should().Be(suppressedUntil);
                subscription.LastFieldValues["print_stats"]["state"].Should().Be("\"standby\"");
                payload.Should().BeNull();
            }
            finally
            {
                subscription.SendGate.Release();
            }

            using HttpResponseMessage response = await reset;
            response.EnsureSuccessStatusCode();
            subscription.NotificationSuppression.Should().BeNull();
            using JsonDocument notification = JsonDocument.Parse(payload!);
            notification.RootElement.GetProperty("method").GetString().Should().Be("notify_status_update");
            JsonElement parameters = notification.RootElement.GetProperty("params");
            parameters[0].GetProperty("print_stats").GetProperty("state").GetString().Should().Be("standby");
            parameters[1].GetDouble().Should().BeGreaterThan(beforeReset);
        }
        finally
        {
            printer.Connections.TryRemove(id, out _);
        }
    }

    [Theory]
    [InlineData("/__emulator/reset")]
    [InlineData("/__emulator/printer/reset")]
    public async Task Reset_SkipsBusyInactivePeerAndInvalidatesItsSuppression(string route)
    {
        await ResetPrinterAsync();
        using HttpClient client = _factory.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using HttpResponseMessage scenario = await client.PostAsync(
            "/__emulator/printer/scenario", TestRequests.Json("""{"scenario":"Shutdown"}"""), timeout.Token);
        scenario.EnsureSuccessStatusCode();

        const string subscribe = """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"temperature_sensor endstop":["humidity"]}},"id":1}""";
        using WebSocket live = await ConnectAsync();
        await SendAsync(live, subscribe);
        using JsonDocument original = await ReceiveAsync(live, timeout.Token);
        double originalEventTime = original.RootElement.GetProperty("result").GetProperty("eventtime").GetDouble();

        using WebSocket inactive = await ConnectAsync();
        using HttpResponseMessage rule = await client.PostAsync(
            "/__emulator/rules",
            TestRequests.Json("""{"printerId":"ready","target":"WebSocket","effect":"StaleNotifications","rpcMethod":"server.info","staleSeconds":30,"repeating":false,"remainingUses":1}"""),
            timeout.Token);
        rule.EnsureSuccessStatusCode();
        await SendAsync(inactive, """{"jsonrpc":"2.0","method":"server.info","id":2}""");
        using JsonDocument heartbeat = await ReceiveAsync(inactive, timeout.Token);
        heartbeat.RootElement.GetProperty("id").GetInt32().Should().Be(2);
        PrinterAggregate printer = _factory.Services.GetRequiredService<PrinterRegistry>().Printer;
        WsSubscription stalled = printer.Connections.Values.Single(sub => sub.NotificationSuppression is not null);
        stalled.Objects.Should().BeEmpty();

        await stalled.SendGate.WaitAsync(timeout.Token);
        try
        {
            using HttpResponseMessage reset = await client.PostAsync(route, null, timeout.Token);
            reset.EnsureSuccessStatusCode();
            using JsonDocument ready = await ReceiveAsync(live, timeout.Token);
            ready.RootElement.GetProperty("method").GetString().Should().Be("notify_klippy_ready");
            using JsonDocument refreshed = await ReceiveAsync(live, timeout.Token);
            JsonElement parameters = refreshed.RootElement.GetProperty("params");
            refreshed.RootElement.GetProperty("method").GetString().Should().Be("notify_status_update");
            parameters[0].GetProperty("temperature_sensor endstop").GetProperty("humidity").GetDouble().Should().Be(42);
            parameters[1].GetDouble().Should().BeGreaterThan(originalEventTime);

            using HttpResponseMessage update = await client.PostAsync(
                "/__emulator/printer/sensor",
                TestRequests.Json("""{"objectName":"temperature_sensor endstop","fields":{"humidity":50}}"""),
                timeout.Token);
            update.EnsureSuccessStatusCode();
            using JsonDocument liveDelta = await ReceiveAsync(live, timeout.Token);
            liveDelta.RootElement.GetProperty("params")[0].GetProperty("temperature_sensor endstop")
                .GetProperty("humidity").GetDouble().Should().Be(50);
        }
        finally
        {
            stalled.SendGate.Release();
        }

        await SendAsync(inactive, subscribe);
        using JsonDocument ack = await ReceiveAsync(inactive, timeout.Token);
        ack.RootElement.GetProperty("id").GetInt32().Should().Be(1);
        using HttpResponseMessage next = await client.PostAsync(
            "/__emulator/printer/sensor",
            TestRequests.Json("""{"objectName":"temperature_sensor endstop","fields":{"humidity":54.2}}"""),
            timeout.Token);
        next.EnsureSuccessStatusCode();
        using JsonDocument delta = await ReceiveAsync(inactive, timeout.Token);
        delta.RootElement.GetProperty("method").GetString().Should().Be("notify_status_update");
        delta.RootElement.GetProperty("params")[0].GetProperty("temperature_sensor endstop")
            .GetProperty("humidity").GetDouble().Should().Be(54.2);
        delta.RootElement.GetProperty("params")[1].GetDouble()
            .Should().BeGreaterThan(ack.RootElement.GetProperty("result").GetProperty("eventtime").GetDouble());
    }

    [Fact]
    public async Task StatusNotifications_ContainOnlyFieldsChangedSincePriorSnapshot()
    {
        await ResetPrinterAsync();
        using WebSocket socket = await ConnectAsync();
        await SendAsync(
            socket,
            """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"print_stats":null,"extruder":null}},"id":101}""");
        _ = await ReceiveAsync(socket);

        using HttpClient client = _factory.CreateClient();
        (await client.PostAsync(
            "/__emulator/printer/scenario",
            TestRequests.Json("""{"scenario":"Printing"}"""))).EnsureSuccessStatusCode();
        _ = await ReceiveAsync(socket);

        (await client.PostAsync(
            "/__emulator/time/advance",
            TestRequests.Json("""{"seconds":5}"""))).EnsureSuccessStatusCode();
        using JsonDocument delta = await ReceiveAsync(socket);

        JsonElement status = delta.RootElement.GetProperty("params")[0];
        status.TryGetProperty("extruder", out _).Should().BeFalse();
        JsonElement printStats = status.GetProperty("print_stats");
        printStats.TryGetProperty("print_duration", out _).Should().BeTrue();
        printStats.TryGetProperty("filament_used", out _).Should().BeTrue();
        printStats.TryGetProperty("filename", out _).Should().BeFalse();
        printStats.TryGetProperty("state", out _).Should().BeFalse();
    }

    [Fact]
    public async Task TimeReset_DuringActivePrint_BroadcastsZeroTelemetryImmediately()
    {
        await ResetPrinterAsync();
        using WebSocket socket = await ConnectAsync();
        await SendAsync(
            socket,
            """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"print_stats":null}},"id":101}""");
        _ = await ReceiveAsync(socket);

        using HttpClient client = _factory.CreateClient();
        (await client.PostAsync(
            "/__emulator/time/advance",
            TestRequests.Json("""{"seconds":120}"""))).EnsureSuccessStatusCode();
        (await client.PostAsync(
            "/printer/print/start",
            TestRequests.Json("""{"filename":"benchy.gcode"}"""))).EnsureSuccessStatusCode();
        _ = await ReceiveAsync(socket);

        (await client.PostAsync(
            "/__emulator/time/advance",
            TestRequests.Json("""{"seconds":60}"""))).EnsureSuccessStatusCode();
        _ = await ReceiveAsync(socket);

        (await client.PostAsync("/__emulator/time/reset", content: null)).EnsureSuccessStatusCode();
        using JsonDocument resetNotification = await ReceiveAsync(socket);

        resetNotification.RootElement.GetProperty("method").GetString().Should().Be("notify_status_update");
        JsonElement stats = resetNotification.RootElement.GetProperty("params")[0].GetProperty("print_stats");
        stats.GetProperty("print_duration").GetDouble().Should().Be(0);
        stats.GetProperty("total_duration").GetDouble().Should().Be(0);
        stats.GetProperty("filament_used").GetDouble().Should().Be(0);

        await client.PostAsync("/__emulator/printer/reset", content: null);
    }

    [Fact]
    public async Task ObjectsQuery_ReturnsFilteredSnapshotWithoutPersistingSubscription()
    {
        await ResetPrinterAsync();
        using WebSocket socket = await ConnectAsync();
        await SendAsync(
            socket,
            """{"jsonrpc":"2.0","method":"printer.objects.query","params":{"objects":{"print_stats":null}},"id":5}""");
        using JsonDocument doc = await ReceiveAsync(socket);

        doc.RootElement.GetProperty("result").GetProperty("status").GetProperty("print_stats").GetProperty("state")
            .GetString().Should().Be("standby");
    }

    [Fact]
    public async Task CameraStartAndStopMonitor_ReturnEmptyResult()
    {
        using WebSocket socket = await ConnectAsync();

        await SendAsync(socket, """{"jsonrpc":"2.0","method":"camera.start_monitor","id":3}""");
        using JsonDocument startDoc = await ReceiveAsync(socket);
        startDoc.RootElement.GetProperty("id").GetInt32().Should().Be(3);
        startDoc.RootElement.GetProperty("result").ValueKind.Should().Be(JsonValueKind.Object);

        await SendAsync(socket, """{"jsonrpc":"2.0","method":"camera.stop_monitor","id":4}""");
        using JsonDocument stopDoc = await ReceiveAsync(socket);
        stopDoc.RootElement.GetProperty("id").GetInt32().Should().Be(4);
    }

    [Fact]
    public async Task UnknownMethod_ReturnsJsonRpcMethodNotFoundError()
    {
        using WebSocket socket = await ConnectAsync();
        await SendAsync(socket, """{"jsonrpc":"2.0","method":"totally.unknown.method","id":42}""");
        using JsonDocument doc = await ReceiveAsync(socket);

        doc.RootElement.GetProperty("id").GetInt32().Should().Be(42);
        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32601);
        doc.RootElement.TryGetProperty("result", out _).Should().BeFalse();
    }

    [Fact]
    public async Task MalformedClientJson_ReturnsParseError()
    {
        using WebSocket socket = await ConnectAsync();
        await SendAsync(socket, "{ not valid json ");
        using JsonDocument doc = await ReceiveAsync(socket);

        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32700);
    }

    [Fact]
    public async Task NotifyStatusUpdate_BroadcastsAfterGcodeMutation_ToSubscribedConnectionOnly()
    {
        await ResetPrinterAsync();
        using HttpClient client = _factory.CreateClient();
        await client.PostAsync("/__emulator/printer/scenario", TestRequests.Json("""{"scenario":"Printing"}"""));

        using WebSocket subscribed = await ConnectAsync();
        await SendAsync(
            subscribed,
            """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"exclude_object":null}},"id":1}""");
        _ = await ReceiveAsync(subscribed); // initial subscribe response

        using WebSocket unsubscribed = await ConnectAsync();
        await SendAsync(unsubscribed, """{"jsonrpc":"2.0","method":"server.connection.identify","id":2}""");
        _ = await ReceiveAsync(unsubscribed); // identify response only, never subscribes

        using HttpResponseMessage gcode = await client.PostAsync(
            "/printer/gcode/script",
            TestRequests.Json("""{"script":"EXCLUDE_OBJECT NAME=benchy_cabin"}"""));
        gcode.EnsureSuccessStatusCode();

        using JsonDocument notification = await ReceiveAsync(subscribed);
        notification.RootElement.GetProperty("method").GetString().Should().Be("notify_status_update");
        notification.RootElement.TryGetProperty("id", out _).Should().BeFalse();
        JsonElement paramsArray = notification.RootElement.GetProperty("params");
        paramsArray[0].GetProperty("exclude_object").GetProperty("excluded_objects")
            .EnumerateArray().Select(e => e.GetString()).Should().Contain("benchy_cabin");

        await ResetPrinterAsync();
    }

    [Theory]
    [InlineData("/__emulator/reset", true, false)]
    [InlineData("/__emulator/printer/reset", true, false)]
    [InlineData("/__emulator/reset", false, false)]
    [InlineData("/__emulator/printer/reset", false, false)]
    [InlineData("/__emulator/reset", false, true)]
    [InlineData("/__emulator/printer/reset", false, true)]
    public async Task Reset_WithDifferentMmuTopologyReconnectsDespiteAStalledInactivePeer(string route, bool gateHeld, bool peerCanceledClose)
    {
        await ResetPrinterAsync();
        using HttpClient client = _factory.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using HttpResponseMessage mode = await client.PostAsync(
            "/__emulator/printer/mmu", TestRequests.Json("""{"mode":"HappyHare"}"""), timeout.Token);
        mode.EnsureSuccessStatusCode();

        using WebSocket live = await ConnectAsync();
        const string subscribe = """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"mmu":null,"temperature_sensor endstop":["humidity"]}},"id":1}""";
        await SendAsync(live, subscribe);
        using JsonDocument initial = await ReceiveAsync(live, timeout.Token);
        initial.RootElement.GetProperty("result").GetProperty("status").TryGetProperty("mmu", out _).Should().BeTrue();

        WebSocketState peerState = WebSocketState.Open;
        var stalled = new Mock<WebSocket>(MockBehavior.Strict);
        stalled.SetupGet(peer => peer.State).Returns(() => peerState);
        stalled.Setup(peer => peer.Abort()).Verifiable();
        if (!gateHeld)
        {
            stalled.Setup(peer => peer.CloseOutputAsync(
                    WebSocketCloseStatus.EndpointUnavailable, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((WebSocketCloseStatus _, string _, CancellationToken ct) =>
                {
                    if (!peerCanceledClose)
                    {
                        return Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }

                    peerState = WebSocketState.Aborted;
                    return Task.FromCanceled(new CancellationToken(canceled: true));
                })
                .Verifiable();
        }

        var inactive = new WsSubscription { Socket = stalled.Object };
        PrinterAggregate printer = _factory.Services.GetRequiredService<PrinterRegistry>().Printer;
        Guid id = Guid.NewGuid();
        if (gateHeld)
        {
            await inactive.SendGate.WaitAsync(timeout.Token);
        }

        printer.Connections[id] = inactive;
        try
        {
            using HttpResponseMessage reset = await client.PostAsync(route, null, timeout.Token);
            reset.EnsureSuccessStatusCode();
            stalled.Verify();
            using JsonDocument refreshed = await ReceiveAsync(live, timeout.Token);
            refreshed.RootElement.GetProperty("method").GetString().Should().Be("notify_status_update");
            WebSocketReceiveResult close = await live.ReceiveAsync(new byte[256], timeout.Token);
            close.MessageType.Should().Be(WebSocketMessageType.Close);
            close.CloseStatus.Should().Be(WebSocketCloseStatus.EndpointUnavailable);

            using WebSocket reconnected = await ConnectAsync();
            await SendAsync(reconnected, """{"jsonrpc":"2.0","method":"printer.objects.list","id":2}""");
            using JsonDocument discovered = await ReceiveAsync(reconnected, timeout.Token);
            discovered.RootElement.GetProperty("result").GetProperty("objects").EnumerateArray()
                .Select(element => element.GetString()).Should().Contain("temperature_sensor endstop").And.NotContain("mmu");

            await SendAsync(reconnected, subscribe);
            using JsonDocument baseline = await ReceiveAsync(reconnected, timeout.Token);
            baseline.RootElement.GetProperty("result").GetProperty("status").TryGetProperty("mmu", out _).Should().BeFalse();
            using HttpResponseMessage update = await client.PostAsync(
                "/__emulator/printer/sensor",
                TestRequests.Json("""{"objectName":"temperature_sensor endstop","fields":{"humidity":54.2}}"""),
                timeout.Token);
            update.EnsureSuccessStatusCode();
            using JsonDocument delta = await ReceiveAsync(reconnected, timeout.Token);
            delta.RootElement.GetProperty("params")[0].GetProperty("temperature_sensor endstop")
                .GetProperty("humidity").GetDouble().Should().Be(54.2);
        }
        finally
        {
            printer.Connections.TryRemove(id, out _);
            if (gateHeld)
            {
                inactive.SendGate.Release();
            }
        }
    }

    [Fact]
    public async Task UploadWithPrint_BroadcastsPrintingStatusToSubscribers()
    {
        await ResetPrinterAsync();
        using WebSocket socket = await ConnectAsync();
        await SendAsync(
            socket,
            """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"print_stats":null}},"id":1}""");
        _ = await ReceiveAsync(socket);

        using HttpClient client = _factory.CreateClient();
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent("; websocket upload\nG28\n"u8.ToArray());
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(fileContent, "file", "websocket-upload.gcode");
        form.Add(new StringContent("gcodes"), "root");
        form.Add(new StringContent("true"), "print");

        using HttpResponseMessage upload = await client.PostAsync("/server/files/upload", form);
        upload.EnsureSuccessStatusCode();

        using JsonDocument notification = await ReceiveAsync(
            socket,
            new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token);
        JsonElement printStats = notification.RootElement.GetProperty("params")[0].GetProperty("print_stats");
        printStats.GetProperty("state").GetString().Should().Be("printing");
        printStats.GetProperty("filename").GetString().Should().Be("websocket-upload.gcode");

        await ResetPrinterAsync();
    }

    [Fact]
    public async Task NotifyKlippyShutdown_BroadcastsWhenScenarioTransitionsToShutdown()
    {
        await ResetPrinterAsync();
        using HttpClient client = _factory.CreateClient();

        using WebSocket socket = await ConnectAsync();
        await SendAsync(socket, """{"jsonrpc":"2.0","method":"server.connection.identify","id":1}""");
        _ = await ReceiveAsync(socket);

        using HttpResponseMessage scenario = await client.PostAsync(
            "/__emulator/printer/scenario",
            TestRequests.Json("""{"scenario":"Shutdown"}"""));
        scenario.EnsureSuccessStatusCode();

        using JsonDocument notification = await ReceiveAsync(socket);
        notification.RootElement.GetProperty("method").GetString().Should().Be("notify_klippy_shutdown");

        // restore for other tests sharing this printer
        await ResetPrinterAsync();
    }

    [Theory]
    [InlineData("scenario", "notify_klippy_shutdown")]
    [InlineData("reset", "notify_status_update")]
    public async Task PrinterControl_PeerDisposedDuringSend_NotifiesLiveSubscriber(string action, string expectedMethod)
    {
        using HttpClient client = _factory.CreateClient();
        using HttpResponseMessage setup = await client.PostAsync(
            "/__emulator/printer/scenario", TestRequests.Json("""{"scenario":"Printing"}"""));
        setup.EnsureSuccessStatusCode();

        using WebSocket live = await ConnectAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await SendAsync(live, """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"print_stats":["state"]}},"id":1}""");
        using JsonDocument baseline = await ReceiveAsync(live, timeout.Token);
        baseline.RootElement.GetProperty("result").GetProperty("status").GetProperty("print_stats")
            .GetProperty("state").GetString().Should().Be("printing");

        // TestHost can still report Open after the peer disposes its receive buffer.
        var stale = new Mock<WebSocket>(MockBehavior.Strict);
        stale.SetupGet(socket => socket.State).Returns(WebSocketState.Open);
        stale.Setup(socket => socket.SendAsync(It.IsAny<ArraySegment<byte>>(), WebSocketMessageType.Text, true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("The remote end closed the connection.", new ObjectDisposedException("TestWebSocket")))
            .Verifiable();
        var subscription = new WsSubscription { Socket = stale.Object };
        if (action == "reset")
        {
            subscription.ReplaceObjects(new Dictionary<string, string[]?> { ["print_stats"] = ["state"] });
        }

        PrinterAggregate printer = _factory.Services.GetRequiredService<PrinterRegistry>().Printer;
        Guid id = Guid.NewGuid();
        printer.Connections[id] = subscription;
        try
        {
            using HttpResponseMessage response = await client.PostAsync(
                $"/__emulator/printer/{action}", action == "reset" ? null : TestRequests.Json("""{"scenario":"Shutdown"}"""));
            response.EnsureSuccessStatusCode();
            stale.Verify();
            using JsonDocument notification = await ReceiveAsync(live, timeout.Token);
            notification.RootElement.GetProperty("method").GetString().Should().Be(expectedMethod);
            if (action == "reset")
            {
                notification.RootElement.GetProperty("params")[0].GetProperty("print_stats")
                    .GetProperty("state").GetString().Should().Be("standby");
            }
        }
        finally
        {
            printer.Connections.TryRemove(id, out _);
            await ResetPrinterAsync();
        }
    }

    [Fact]
    public async Task SensorControl_SkipsUnsubscribedSocketBusyWithAnRpcSend()
    {
        await ResetPrinterAsync();
        using HttpClient client = _factory.CreateClient();
        using WebSocket live = await ConnectAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await SendAsync(live, """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"temperature_sensor endstop":["humidity"]}},"id":1}""");
        using JsonDocument baseline = await ReceiveAsync(live, timeout.Token);
        baseline.RootElement.GetProperty("result").GetProperty("status").GetProperty("temperature_sensor endstop")
            .GetProperty("humidity").GetDouble().Should().Be(42);

        var inactive = new Mock<WebSocket>(MockBehavior.Strict);
        inactive.SetupGet(peer => peer.State).Returns(WebSocketState.Open);
        var subscription = new WsSubscription { Socket = inactive.Object };
        PrinterAggregate printer = _factory.Services.GetRequiredService<PrinterRegistry>().Printer;
        Guid id = Guid.NewGuid();
        await subscription.SendGate.WaitAsync(timeout.Token);
        printer.Connections[id] = subscription;
        try
        {
            using HttpResponseMessage response = await client.PostAsync(
                "/__emulator/printer/sensor",
                TestRequests.Json("""{"objectName":"temperature_sensor endstop","fields":{"humidity":54.2}}"""),
                timeout.Token);
            response.EnsureSuccessStatusCode();
            using JsonDocument notification = await ReceiveAsync(live, timeout.Token);
            notification.RootElement.GetProperty("method").GetString().Should().Be("notify_status_update");
            notification.RootElement.GetProperty("params")[0].GetProperty("temperature_sensor endstop")
                .GetProperty("humidity").GetDouble().Should().Be(54.2);
        }
        finally
        {
            printer.Connections.TryRemove(id, out _);
            subscription.SendGate.Release();
            await ResetPrinterAsync();
        }
    }

    [Fact]
    public async Task QueuedStatusPublishers_ReadCurrentSensorSnapshotBeforeSending()
    {
        await ResetPrinterAsync();
        using WebSocket socket = await ConnectAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await SendAsync(socket, """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"temperature_sensor endstop":["humidity"]}},"id":1}""");
        using JsonDocument baseline = await ReceiveAsync(socket, timeout.Token);

        PrinterAggregate printer = _factory.Services.GetRequiredService<PrinterRegistry>().Printer;
        WsSubscription subscription = printer.Connections.Values.Single(sub => sub.Objects.ContainsKey("temperature_sensor endstop"));
        Task earlier;
        Task later;
        await subscription.SendGate.WaitAsync(timeout.Token);
        try
        {
            using JsonDocument earlierFields = JsonDocument.Parse("45.6");
            printer.UpdateSensor("temperature_sensor endstop", new Dictionary<string, JsonElement> { ["humidity"] = earlierFields.RootElement });
            earlier = BroadcastService.NotifyStatusUpdateAsync(printer);
            using JsonDocument laterFields = JsonDocument.Parse("54.2");
            printer.UpdateSensor("temperature_sensor endstop", new Dictionary<string, JsonElement> { ["humidity"] = laterFields.RootElement });
            later = BroadcastService.NotifyStatusUpdateAsync(printer);
        }
        finally
        {
            subscription.SendGate.Release();
        }

        await Task.WhenAll(earlier, later).WaitAsync(timeout.Token);
        using JsonDocument notification = await ReceiveAsync(socket, timeout.Token);
        JsonElement parameters = notification.RootElement.GetProperty("params");
        parameters[0].GetProperty("temperature_sensor endstop").GetProperty("humidity").GetDouble().Should().Be(54.2);
        parameters[1].GetDouble().Should().BeGreaterThan(baseline.RootElement.GetProperty("result").GetProperty("eventtime").GetDouble());

        await SendAsync(socket, """{"jsonrpc":"2.0","method":"server.info","id":2}""");
        using JsonDocument after = await ReceiveAsync(socket, timeout.Token);
        after.RootElement.GetProperty("id").GetInt32().Should().Be(2, "neither queued publisher should send the superseded reading");
    }

    [Fact]
    public async Task IndependentSubscribers_EachReceiveOnlyTheirOwnFilteredFields()
    {
        await ResetPrinterAsync();
        using HttpClient client = _factory.CreateClient();
        await client.PostAsync("/__emulator/printer/scenario", TestRequests.Json("""{"scenario":"Printing"}"""));

        using WebSocket subA = await ConnectAsync();
        await SendAsync(subA, """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"extruder":null}},"id":1}""");
        _ = await ReceiveAsync(subA);

        using WebSocket subB = await ConnectAsync();
        await SendAsync(subB, """{"jsonrpc":"2.0","method":"printer.objects.subscribe","params":{"objects":{"heater_bed":null}},"id":1}""");
        _ = await ReceiveAsync(subB);

        using HttpResponseMessage extruder = await client.PostAsync(
            "/printer/gcode/script",
            TestRequests.Json("""{"script":"M104 S205"}"""));
        extruder.EnsureSuccessStatusCode();
        using HttpResponseMessage bed = await client.PostAsync(
            "/printer/gcode/script",
            TestRequests.Json("""{"script":"M140 S55"}"""));
        bed.EnsureSuccessStatusCode();

        using JsonDocument notifyA = await ReceiveAsync(subA);
        using JsonDocument notifyB = await ReceiveAsync(subB);

        notifyA.RootElement.GetProperty("params")[0].TryGetProperty("extruder", out _).Should().BeTrue();
        notifyA.RootElement.GetProperty("params")[0].TryGetProperty("heater_bed", out _).Should().BeFalse();
        notifyB.RootElement.GetProperty("params")[0].TryGetProperty("heater_bed", out _).Should().BeTrue();
        notifyB.RootElement.GetProperty("params")[0].TryGetProperty("extruder", out _).Should().BeFalse();

        await ResetPrinterAsync();
    }
}
