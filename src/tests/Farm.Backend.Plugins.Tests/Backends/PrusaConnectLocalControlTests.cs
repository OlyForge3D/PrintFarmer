// <copyright file="PrusaConnectLocalControlTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Farm.Backend.Plugin.PrusaConnectLocal;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Services.Printers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>
/// Contract tests for Prusa Connect Local lifecycle controls (PCL v0.1.0-beta.4) over an emulated
/// transport. All fixtures are synthetic; no real server is contacted.
/// </summary>
public sealed class PrusaConnectLocalControlTests
{
    private const string DeviceId = "11111111-2222-4333-8444-555555555555";
    private const string Origin = "http://192.0.2.10:8080/";
    private const string DeviceUrl = Origin + "api/v1/devices/" + DeviceId;
    private const string CommandsPath = "/api/v1/devices/" + DeviceId + "/commands";

    public static TheoryData<string, string> Operations => new()
    {
        { "pause", "core.command.pause_print" },
        { "resume", "core.command.resume_print" },
        { "cancel", "core.command.stop_print" },
    };

    public static TheoryData<HttpStatusCode> NotSentStatuses => new()
    {
        HttpStatusCode.BadRequest,
        HttpStatusCode.Unauthorized,
        HttpStatusCode.Forbidden,
        HttpStatusCode.NotFound,
        HttpStatusCode.Conflict,
        HttpStatusCode.UnprocessableEntity,
    };

    public static TheoryData<HttpStatusCode> UncertainStatuses => new()
    {
        HttpStatusCode.InternalServerError,
        HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.GatewayTimeout,
        HttpStatusCode.RequestTimeout,
        HttpStatusCode.TooManyRequests,
        HttpStatusCode.Accepted,
    };

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Operation_PostsOnlyItsLifecycleVerbOnce_WithFreshKeyAndBearer(string operation, string verb)
    {
        using var handler = new RecordingHandler(_ => Json("""{"ok":true,"command_id":"cmd-1"}"""));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await InvokeAsync(client, operation, new PrinterCredential { ApiKey = " synthetic-token " });

        outcome.Status.Should().Be(BackendControlStatus.Accepted);
        RecordedRequest request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.Should().Be(new Uri(Origin + CommandsPath.TrimStart('/')));
        request.Authorization.Should().Be(new AuthenticationHeaderValue("Bearer", "synthetic-token"));
        using JsonDocument body = JsonDocument.Parse(request.Body!);
        body.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("verb", "key");
        body.RootElement.GetProperty("verb").GetString().Should().Be(verb);
        body.RootElement.GetProperty("key").GetString().Should().MatchRegex("^[0-9a-f]{32}$");
    }

    [Fact]
    public async Task RepeatedSubmissions_UseDistinctIdempotencyKeys_AndNoBearerWithoutApiKey()
    {
        using var handler = new RecordingHandler(_ => Json("""{"ok":true}"""));
        using var client = CreateClient(handler);

        await client.PauseWithOutcomeAsync(DeviceUrl);
        await client.PauseWithOutcomeAsync(DeviceUrl, new PrinterCredential { ApiKey = "  " });

        handler.Requests.Should().HaveCount(2).And.OnlyContain(r => r.Authorization == null);
        string?[] keys = handler.Requests
            .Select(r => JsonDocument.Parse(r.Body!).RootElement.GetProperty("key").GetString())
            .ToArray();
        keys[0].Should().NotBe(keys[1]);
    }

    [Fact]
    public async Task AcceptedResult_ReportsCommandIdAndPending_ForPhysicalCompletionLookup()
    {
        using var handler = new RecordingHandler(_ => Json("""{"ok":true,"command_id":"cmd-42","pending":true}"""));
        using var client = CreateClient(handler);

        PrusaConnectLocalCommandSubmission submission =
            await client.SendLifecycleCommandAsync(DeviceUrl, PrusaConnectLocalLifecycleVerb.StopPrint);

        submission.Outcome.Status.Should().Be(BackendControlStatus.Accepted);
        submission.CommandId.Should().Be("cmd-42");
        submission.Pending.Should().BeTrue();
    }

    [Fact]
    public async Task PrinterRefusal_IsRejected_WithRegisteredFaultCodeAndReason()
    {
        using var handler = new RecordingHandler(_ => Json(
            """{"ok":false,"command_id":"cmd-7","fault_code":"core.printer/COMMAND_REFUSED","machine_reason":"not printing"}"""));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.ResumeWithOutcomeAsync(DeviceUrl);
        bool legacy = await client.ResumeAsync(DeviceUrl);

        outcome.Should().Be(BackendControlOutcome.Rejected("core.printer/COMMAND_REFUSED", "not printing"));
        legacy.Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"ok":false}""")]
    [InlineData("""{"ok":false,"fault_code":"core.printer/TIMED_OUT"}""")]
    [InlineData("""{"ok":false,"fault_code":"core.printer/OUTCOME_UNKNOWN"}""")]
    [InlineData("""{"ok":false,"fault_code":"extension.vendor/COMMAND_REFUSED"}""")]
    public async Task UnprovenPrinterRefusal_IsUnknown(string body)
    {
        using var handler = new RecordingHandler(_ => Json(body));
        using var client = CreateClient(handler);

        PrusaConnectLocalCommandSubmission submission = await client.SendControlCommandAsync(
            DeviceUrl, PrusaConnectLocalControlVerb.Home, null);

        submission.Outcome.Status.Should().Be(BackendControlStatus.Unknown);
        (await client.HomeAsync(DeviceUrl)).Should().BeFalse();
        (await client.PauseWithOutcomeAsync(DeviceUrl)).Status.Should().Be(BackendControlStatus.Unknown);
        handler.Requests.Should().HaveCount(3, "the typed control, manual control, and lifecycle call each send once");
    }

    [Theory]
    [MemberData(nameof(NotSentStatuses))]
    public async Task ValidationStatuses_AreRejected_WithProblemCode_AndNotRetried(HttpStatusCode status)
    {
        using var handler = new RecordingHandler(_ => Problem(status, "core.device/NOT_FOUND"));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.CancelWithOutcomeAsync(DeviceUrl);

        outcome.Should().Be(BackendControlOutcome.Rejected("core.device/NOT_FOUND", "synthetic detail"));
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ValidationStatusWithoutProblemDocument_IsRejected_WithStatusCode()
    {
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.PauseWithOutcomeAsync(DeviceUrl);

        outcome.Status.Should().Be(BackendControlStatus.Rejected);
        outcome.ErrorCode.Should().Be("pcl_http_409");
    }

    [Theory]
    [MemberData(nameof(UncertainStatuses))]
    public async Task UncertainStatuses_AreUnknown_AndNeverRetried(HttpStatusCode status)
    {
        using var handler = new RecordingHandler(_ => Problem(status, "core.server/INTERNAL"));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.CancelWithOutcomeAsync(DeviceUrl);
        bool legacy = await client.CancelAsync(DeviceUrl);

        outcome.Status.Should().Be(BackendControlStatus.Unknown);
        legacy.Should().BeFalse();
        handler.Requests.Should().HaveCount(2, "each call submits exactly once");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"ok":"maybe"}""")]
    [InlineData("null")]
    [InlineData("""{"ok":false,"pending":true,"fault_code":"core.printer/COMMAND_REFUSED"}""")]
    [InlineData("""{"ok":false,"duplicate":true,"fault_code":"core.printer/COMMAND_REFUSED"}""")]
    public async Task UnreadableOkResult_IsUnknown(string body)
    {
        using var handler = new RecordingHandler(_ => Json(body));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.PauseWithOutcomeAsync(DeviceUrl);

        outcome.Status.Should().Be(BackendControlStatus.Unknown);
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task TransportFailures_AreUnknown_AndNeverRetried()
    {
        int calls = 0;
        Exception[] failures =
        [
            new HttpRequestException("synthetic"),
            new IOException("synthetic"),
            new TaskCanceledException("synthetic timeout"),
        ];
        using var handler = new RecordingHandler(_ => throw failures[calls++]);
        using var client = CreateClient(handler);

        foreach (Exception _ in failures)
        {
            BackendControlOutcome outcome = await client.CancelWithOutcomeAsync(DeviceUrl);
            outcome.Status.Should().Be(BackendControlStatus.Unknown);
        }

        handler.Requests.Should().HaveCount(failures.Length);
    }

    [Fact]
    public async Task RequestDeadline_IsUnknown()
    {
        using var handler = new DelayingHandler();
        using var client = new PrusaConnectLocalClient(
            new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(50) },
            NullLogger<PrusaConnectLocalClient>.Instance,
            ownsHttpClient: true);

        BackendControlOutcome outcome = await client.PauseWithOutcomeAsync(DeviceUrl);

        outcome.Status.Should().Be(BackendControlStatus.Unknown);
        handler.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData("http://192.0.2.10:8080/")]
    [InlineData("http://192.0.2.10:8080/api/v1/devices/not-a-uuid")]
    [InlineData("ftp://example.invalid/api/v1/devices/11111111-2222-4333-8444-555555555555")]
    public async Task InvalidDeviceUrl_IsRejected_WithoutAnyRequest(string url)
    {
        using var handler = new RecordingHandler(_ => throw new InvalidOperationException("No request expected."));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.PauseWithOutcomeAsync(url);

        outcome.Status.Should().Be(BackendControlStatus.Rejected);
        outcome.ErrorCode.Should().Be("invalid_device_url");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task CallerCancellation_Propagates_WithoutSending()
    {
        using var handler = new RecordingHandler(_ => Json("""{"ok":true}"""));
        using var client = CreateClient(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task> act = async () => await client.PauseWithOutcomeAsync(DeviceUrl, ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task LongFaultText_IsBounded()
    {
        string reason = new('x', 5000);
        using var handler = new RecordingHandler(_ => Json($$"""{"ok":false,"fault_code":"core.printer/COMMAND_REFUSED","machine_reason":"{{reason}}"}"""));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.PauseWithOutcomeAsync(DeviceUrl);

        outcome.ErrorDetail.Should().HaveLength(200);
    }

    [Theory]
    [InlineData("""{"command_id":"cmd-1"}""", PrusaConnectLocalCommandCompletion.Open)]
    [InlineData("""{"status":"succeeded"}""", PrusaConnectLocalCommandCompletion.Succeeded)]
    [InlineData("""{"status":"failed"}""", PrusaConnectLocalCommandCompletion.Failed)]
    [InlineData("""{"status":"refused"}""", PrusaConnectLocalCommandCompletion.Failed)]
    [InlineData("""{"status":"unauthorized"}""", PrusaConnectLocalCommandCompletion.Failed)]
    [InlineData("""{"status":"timed_out"}""", PrusaConnectLocalCommandCompletion.Unknown)]
    [InlineData("""{"status":"abandoned"}""", PrusaConnectLocalCommandCompletion.Unknown)]
    [InlineData("""{"status":"server_restarted"}""", PrusaConnectLocalCommandCompletion.Unknown)]
    [InlineData("""{"status":"future_status"}""", PrusaConnectLocalCommandCompletion.Unknown)]
    [InlineData("""{"status":"succeeded","outcome_unknown":true}""", PrusaConnectLocalCommandCompletion.Unknown)]
    public async Task CommandCompletion_MapsDurableRecord_WithSingleGet(string json, PrusaConnectLocalCommandCompletion expected)
    {
        using var handler = new RecordingHandler(_ => Json(json));
        using var client = CreateClient(handler);

        PrusaConnectLocalCommandCompletion completion = await client.GetCommandCompletionAsync(
            DeviceUrl, "cmd/1", new PrinterCredential { ApiKey = "synthetic-token" });

        completion.Should().Be(expected);
        RecordedRequest request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.Uri.AbsoluteUri.Should().Be(Origin + "api/v1/commands/cmd%2F1");
        request.Authorization.Should().Be(new AuthenticationHeaderValue("Bearer", "synthetic-token"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.NotImplemented)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task CommandCompletion_IsUnknown_WhenRecordIsUnavailable(HttpStatusCode status)
    {
        using var handler = new RecordingHandler(_ => Problem(status, "core.server/UNAVAILABLE"));
        using var client = CreateClient(handler);

        PrusaConnectLocalCommandCompletion completion = await client.GetCommandCompletionAsync(DeviceUrl, "cmd-1");

        completion.Should().Be(PrusaConnectLocalCommandCompletion.Unknown);
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public void Client_ExposesTypedControls_ButNoGcodeOrStandaloneStart()
    {
        Type[] interfaces = typeof(PrusaConnectLocalClient).GetInterfaces();

        interfaces.Should().Contain([typeof(ISupportsControlOperations), typeof(ISupportsControlOutcomes), typeof(ISupportsControlCapabilityDiscovery)]);
        interfaces.Should().NotContain([typeof(ISupportsGcodeExecution), typeof(ISupportsStartPrint), typeof(ISupportsMotorControl)]);
    }

    [Fact]
    public async Task Capabilities_OfferNoPrinterControls_WhenDeviceRecordIsUnreadable()
    {
        using var handler = new RecordingHandler(request => request.Method == HttpMethod.Get
            ? Problem(HttpStatusCode.ServiceUnavailable, "core.server/UNAVAILABLE")
            : throw new InvalidOperationException("No command expected."));
        using var client = CreateClient(handler);

        PrinterBackendCapabilitiesDto dto = await GetCapabilitiesAsync(client);

        dto.SupportsControlOperations.Should().BeTrue();
        dto.SupportsEmergencyStop.Should().BeFalse("PCL has no emergency-stop command; Reset Printer is not a substitute");
        dto.SupportsDisableMotors.Should().BeFalse();
        dto.SupportsMovement.Should().BeFalse();
        dto.MovementSupportStatus.Should().Be(PrinterMovementSupportStatus.Unknown);
        dto.SupportsHoming.Should().BeFalse();
        dto.SupportsTemperatureControl.Should().BeFalse();
        dto.SupportsHotendTemperature.Should().BeFalse();
        dto.SupportsExtrusion.Should().BeFalse();
        dto.SupportsSpeedFactorControl.Should().BeFalse();
        dto.SupportsFlowFactorControl.Should().BeFalse();
        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
        typeof(PrusaConnectLocalClient).GetInterfaces().Should().NotContain(typeof(ISupportsEmergencyStop));
    }

    [Fact]
    public async Task Capabilities_AdvertiseEveryControl_ForPublishedCoreOneRecord()
    {
        using var handler = new RecordingHandler(_ => Json(PrusaConnectLocalControlFixtures.DeviceRecord(
            PrusaConnectLocalControlFixtures.CoreOneCapabilities, PrusaConnectLocalControlFixtures.CoreOneCapabilities.Where(c => !c.Contains('#')))));
        using var client = CreateClient(handler);

        PrinterBackendCapabilitiesDto dto = await GetCapabilitiesAsync(client);

        dto.MovementSupportStatus.Should().Be(PrinterMovementSupportStatus.Supported);
        dto.SupportsMovement.Should().BeTrue();
        dto.SupportsRelativeMovement.Should().BeTrue();
        dto.SupportsAbsoluteMovement.Should().BeFalse("PCL has no absolute-move verb");
        dto.SupportsHoming.Should().BeTrue();
        dto.SupportsHomingXY.Should().BeTrue();
        dto.SupportsHomingZ.Should().BeTrue();
        dto.SupportedAxes.Should().Equal("x", "y", "z");
        dto.SupportsExtrusion.Should().BeTrue();
        dto.SupportsTemperatureControl.Should().BeTrue();
        dto.SupportsHotendTemperature.Should().BeTrue();
        dto.SupportsBedTemperature.Should().BeTrue();
        dto.SupportsSpeedFactorControl.Should().BeTrue();
        dto.SupportsFlowFactorControl.Should().BeTrue();
        dto.RuntimeFactorMinimumPercent.Should().Be(20);
        dto.SupportsTemperatureControlDuringPrint.Should().BeTrue();
        dto.SupportsDisableMotors.Should().BeFalse();
        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task Capabilities_HomeOnly_AdvertisesHomeButNotRelativeMovement()
    {
        using var handler = new RecordingHandler(_ => Json(PrusaConnectLocalControlFixtures.DeviceRecord(
            ["core.command.home"])));
        using var client = CreateClient(handler);

        PrinterBackendCapabilitiesDto dto = await GetCapabilitiesAsync(client);

        dto.SupportsMovement.Should().BeTrue();
        dto.SupportsHoming.Should().BeTrue();
        dto.SupportsRelativeMovement.Should().BeFalse();
        dto.SupportedAxes.Should().BeEmpty();
        dto.SupportsTemperatureControlDuringPrint.Should().BeFalse("no heater verb is declared");
    }

    [Fact]
    public async Task Capabilities_AdvertiseOnlyListedVerbs()
    {
        using var handler = new RecordingHandler(_ => Json(PrusaConnectLocalControlFixtures.DeviceRecord(
        [
            "core.command.pause_print",
            "core.command.set_nozzle_temperature",
            "core.command.set_nozzle_temperature#nozzle_temperature",
            "core.command.set_flow",
            "core.command.set_flow#flow",
            "core.command.send_gcode",
            "core.command.send_gcode#gcode",
        ])));
        using var client = CreateClient(handler);

        PrinterBackendCapabilitiesDto dto = await GetCapabilitiesAsync(client);

        dto.MovementSupportStatus.Should().Be(PrinterMovementSupportStatus.Unsupported);
        dto.SupportsMovement.Should().BeFalse();
        dto.SupportsHoming.Should().BeFalse();
        dto.SupportedAxes.Should().BeEmpty();
        dto.SupportsExtrusion.Should().BeFalse();
        dto.SupportsTemperatureControl.Should().BeTrue();
        dto.SupportsHotendTemperature.Should().BeTrue();
        dto.SupportsBedTemperature.Should().BeFalse();
        dto.SupportsSpeedFactorControl.Should().BeFalse();
        dto.SupportsFlowFactorControl.Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"kind":"printer","id":"11111111-2222-4333-8444-555555555555","connected":true}""")]
    [InlineData("""{"kind":"printer","id":"99999999-2222-4333-8444-555555555555","capabilities":["core.command.home"]}""")]
    [InlineData("not json")]
    public async Task Discovery_IsInconclusive_ForMissingCapabilitiesOrForeignDevice(string json)
    {
        using var handler = new RecordingHandler(_ => Json(json));
        using var client = CreateClient(handler);

        PrinterControlCapabilities? discovered = await client.DiscoverControlCapabilitiesAsync(DeviceUrl, null);

        discovered.Should().BeNull();
    }

    [Fact]
    public async Task Discovery_WithEmptyCapabilities_OffersNothing()
    {
        using var handler = new RecordingHandler(_ => Json(PrusaConnectLocalControlFixtures.DeviceRecord([])));
        using var client = CreateClient(handler);

        PrinterControlCapabilities? discovered = await client.DiscoverControlCapabilitiesAsync(
            DeviceUrl, new PrinterCredential { ApiKey = "synthetic-token" });

        discovered.Should().BeEquivalentTo(new PrinterControlCapabilities());
        RecordedRequest request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.Uri.Should().Be(new Uri(DeviceUrl));
        request.Authorization.Should().Be(new AuthenticationHeaderValue("Bearer", "synthetic-token"));
    }

    public static TheoryData<string, string, string> ControlWireContract => new()
    {
        { "home", "core.command.home", "{}" },
        { "home-xy", "core.command.home", """{"axis":"XY"}""" },
        { "home-z", "core.command.home", """{"axis":"Z"}""" },
        { "move-x", "core.command.move", """{"feedrate":"3000","x":"10"}""" },
        { "move-xy-feed", "core.command.move", """{"feedrate":"1200","x":"-0.1","y":"2.5"}""" },
        { "move-z", "core.command.move_z", """{"distance":"-0.05","feedrate":"600"}""" },
        { "extrude", "core.command.move_e", """{"feedrate":"300","length":"-5"}""" },
        { "nozzle", "core.command.set_nozzle_temperature", """{"nozzle_temperature":"215"}""" },
        { "bed", "core.command.set_bed_temperature", """{"bed_temperature":"60"}""" },
        { "speed", "core.command.set_speed", """{"speed":"150"}""" },
        { "flow", "core.command.set_flow", """{"flow":"95"}""" },
        { "chamber", "core.command.set_chamber_target_temp", """{"chamber.target_temp":"45"}""" },
    };

    [Theory]
    [MemberData(nameof(ControlWireContract))]
    public async Task Control_PostsOnlyItsVerbOnce_WithTextArgsFreshKeyAndBearer(string control, string verb, string expectedArgs)
    {
        using var handler = new RecordingHandler(WithChamberDescriptor(_ => Json("""{"ok":true,"command_id":"cmd-1"}""")));
        using var client = CreateClient(handler);

        bool accepted = await InvokeControlAsync(client, control, new PrinterCredential { ApiKey = " synthetic-token " });

        accepted.Should().BeTrue();
        RecordedRequest request = handler.Requests.Where(r => r.Method == HttpMethod.Post).Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.Should().Be(new Uri(Origin + CommandsPath.TrimStart('/')));
        request.Authorization.Should().Be(new AuthenticationHeaderValue("Bearer", "synthetic-token"));
        using JsonDocument body = JsonDocument.Parse(request.Body!);
        body.RootElement.GetProperty("verb").GetString().Should().Be(verb);
        body.RootElement.GetProperty("key").GetString().Should().MatchRegex("^[0-9a-f]{32}$");
        using JsonDocument expected = JsonDocument.Parse(expectedArgs);
        Dictionary<string, string?> expectedMap = expected.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
        if (expectedMap.Count == 0)
        {
            body.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("verb", "key");
        }
        else
        {
            body.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("verb", "key", "args");
            body.RootElement.GetProperty("args").EnumerateObject()
                .ToDictionary(p => p.Name, p => p.Value.GetString())
                .Should().Equal(expectedMap, "every argument is sent as invariant text");
        }
    }

    [Theory]
    [MemberData(nameof(ControlWireContract))]
    public async Task Control_PrinterRefusal_IsReportedAsRejected_AndNotRetried(string control, string verb, string expectedArgs)
    {
        _ = verb;
        _ = expectedArgs;
        using var handler = new RecordingHandler(WithChamberDescriptor(_ => Json("""{"ok":false,"fault_code":"core.printer/COMMAND_REFUSED","machine_reason":"Printer is busy"}""")));
        using var client = CreateClient(handler);

        Func<Task> act = async () => await InvokeControlAsync(client, control, new PrinterCredential());

        (await act.Should().ThrowAsync<PrinterBackendRejectedException>("the printer answered and refused"))
            .Which.Should().Match<PrinterBackendRejectedException>(e =>
                e.Code == "core.printer/COMMAND_REFUSED" && e.Message.Contains("Printer is busy", StringComparison.Ordinal));
        handler.Requests.Where(r => r.Method == HttpMethod.Post).Should().ContainSingle();
    }

    [Fact]
    public async Task ControlCommand_ReportsTypedOutcomes_AndNeverRetries()
    {
        HttpResponseMessage[] responses =
        [
            Json("""{"ok":true,"command_id":"cmd-9","pending":true}"""),
            Json("""{"ok":false,"fault_code":"core.printer/COMMAND_REFUSED","machine_reason":"busy"}"""),
            Problem(HttpStatusCode.UnprocessableEntity, "core.command/INVALID_ARGUMENT"),
            Problem(HttpStatusCode.BadGateway, "core.server/INTERNAL"),
        ];
        int call = 0;
        using var handler = new RecordingHandler(_ => responses[call++]);
        using var client = CreateClient(handler);
        var args = new Dictionary<string, string> { ["speed"] = "120" };

        PrusaConnectLocalCommandSubmission accepted = await client.SendControlCommandAsync(DeviceUrl, PrusaConnectLocalControlVerb.SetSpeed, args);
        PrusaConnectLocalCommandSubmission refused = await client.SendControlCommandAsync(DeviceUrl, PrusaConnectLocalControlVerb.SetSpeed, args);
        PrusaConnectLocalCommandSubmission invalid = await client.SendControlCommandAsync(DeviceUrl, PrusaConnectLocalControlVerb.SetSpeed, args);
        PrusaConnectLocalCommandSubmission unknown = await client.SendControlCommandAsync(DeviceUrl, PrusaConnectLocalControlVerb.SetSpeed, args);

        accepted.Should().Be(new PrusaConnectLocalCommandSubmission(BackendControlOutcome.Accepted(), "cmd-9", true));
        refused.Outcome.Should().Be(BackendControlOutcome.Rejected("core.printer/COMMAND_REFUSED", "busy"));
        invalid.Outcome.Should().Be(BackendControlOutcome.Rejected("core.command/INVALID_ARGUMENT", "synthetic detail"));
        unknown.Outcome.Status.Should().Be(BackendControlStatus.Unknown);
        handler.Requests.Should().HaveCount(4);
        handler.Requests.Select(r => JsonDocument.Parse(r.Body!).RootElement.GetProperty("key").GetString())
            .Should().OnlyHaveUniqueItems("every submission uses a fresh key");
    }

    [Fact]
    public async Task ControlTransportFailure_IsUnknown_AndFalse()
    {
        using var handler = new RecordingHandler(_ => throw new HttpRequestException("synthetic"));
        using var client = CreateClient(handler);

        bool homed = await client.HomeAsync(DeviceUrl);

        homed.Should().BeFalse();
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ControlsThatCannotBeExpressed_AreRejected_WithoutBeingSent()
    {
        using var handler = new RecordingHandler(_ => throw new InvalidOperationException("No request expected."));
        using var client = CreateClient(handler);
        Func<Task<bool>>[] unsendable =
        [
            async () => await client.MoveAsync(DeviceUrl, x: 1, z: 1), // XY and Z are separate verbs; a split move could half-complete
            async () => await client.MoveAsync(DeviceUrl),
            async () => await client.MoveAsync(DeviceUrl, x: double.NaN),
            async () => await client.MoveAsync(DeviceUrl, x: 1, f: 0),
            async () => await client.MoveToAsync(DeviceUrl, x: 1), // PCL has no absolute-move verb
            async () => await client.SetTemperaturesAsync(DeviceUrl),
            async () => await client.SetTemperaturesAsync(DeviceUrl, hotendTemp: 215.5),
            async () => await client.SetSpeedFactorAsync(DeviceUrl, 99.5, null),
            async () => await client.SetFlowFactorAsync(DeviceUrl, double.PositiveInfinity, null),
            async () => await client.ExtrudeAsync(DeviceUrl, 5, 0, null),
            async () => await client.HomeAsync("http://192.0.2.10:8080/"),
            async () => await client.SetSensorValueAsync(DeviceUrl, "fan", PrinterSensorQuantity.TargetTemperature, 40, null),
            async () => await client.SetSensorValueAsync(DeviceUrl, "chamber", PrinterSensorQuantity.FanSpeed, 40, null),
            async () => await client.SetSensorValueAsync(DeviceUrl, "chamber", PrinterSensorQuantity.TargetTemperature, 40.5, null),
        ];

        for (int i = 0; i < unsendable.Length; i++)
        {
            await unsendable[i].Should().ThrowAsync<PrinterBackendRejectedException>($"case {i} cannot be expressed, so its outcome is known");
        }

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Capabilities_AdvertiseSensorControl_ForTheChamberTarget()
    {
        using var handler = new RecordingHandler(_ => Json(PrusaConnectLocalControlFixtures.DeviceRecord([])));
        using var client = CreateClient(handler);

        PrinterBackendCapabilitiesDto dto = await GetCapabilitiesAsync(client);

        dto.SupportsSensorTelemetry.Should().BeTrue();
        dto.SupportsSensorControl.Should().BeTrue("per-sensor writability is decided by the published chamber descriptor");
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, true)]
    [InlineData(true, "core.command.pause_print", true)]
    [InlineData(true, null, false)]
    public void ChamberSensor_IsWritable_OnlyWhenTheDeviceAndCallerAcceptTheTargetArgument(bool withArgument, string? onlyCallerVerb, bool rangeKnown)
    {
        string[] capabilities = PrusaConnectLocalControlFixtures.CoreOneCapabilities
            .Where(c => withArgument || c != "core.command.set_chamber_target_temp#chamber.target_temp")
            .ToArray();
        DateTime observedAt = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

        IReadOnlyList<PrinterSensorDto> sensors = PrusaConnectLocalSensors.Build(
            ChamberState(31.5, 40),
            capabilities,
            onlyCallerVerb is null ? null : [onlyCallerVerb],
            rangeKnown ? new PrusaConnectLocalChamberTargetRange(0, 55, 1) : null,
            observedAt);

        PrinterSensorDto chamber = sensors.Should().ContainSingle().Subject;
        chamber.Should().BeEquivalentTo(new PrinterSensorDto("chamber", "Chamber", PrinterSensorKind.Chamber)
        {
            Readings =
            [
                new(PrinterSensorQuantity.Temperature, PrinterSensorValue.FromNumber(31.5), PrinterSensorUnit.Celsius),
                new(PrinterSensorQuantity.TargetTemperature, PrinterSensorValue.FromNumber(40), PrinterSensorUnit.Celsius),
            ],
            LastUpdated = observedAt,
            Writable = withArgument && onlyCallerVerb is null && rangeKnown
                ? [new PrinterSensorWritableDto(PrinterSensorQuantity.TargetTemperature, 0, 55, 1, PrinterSensorUnit.Celsius)]
                : [],
        });
    }

    public static TheoryData<string, ulong?, int?, int?> ChamberDescriptorRanges => new()
    {
        // descriptor JSON, expected epoch, expected min, expected max (null = no range)
        { PrusaConnectLocalControlFixtures.CapabilityDescriptor(55), 1UL, 0, 55 }, // CORE One profile
        { PrusaConnectLocalControlFixtures.CapabilityDescriptor(60), 1UL, 0, 60 }, // CORE One L profile
        { PrusaConnectLocalControlFixtures.CapabilityDescriptor(80, chamberMinimum: -80), null, 0, 80 }, // magnitude-only baseline
        { PrusaConnectLocalControlFixtures.CapabilityDescriptor(55.5, chamberMinimum: 0.5), 1UL, 1, 55 },
        { PrusaConnectLocalControlFixtures.CapabilityDescriptor(55, epoch: 2), 1UL, null, null }, // another session
        { PrusaConnectLocalControlFixtures.CapabilityDescriptor(null), 1UL, null, null }, // argument not described
        { PrusaConnectLocalControlFixtures.CapabilityDescriptor(55).Replace("\"maximum\":55,", "", StringComparison.Ordinal), 1UL, null, null },
        { PrusaConnectLocalControlFixtures.CapabilityDescriptor(55).Replace("celsius", "percent", StringComparison.Ordinal), 1UL, null, null },
        { PrusaConnectLocalControlFixtures.CapabilityDescriptor(55).Replace(",\"capability_epoch\":1", "", StringComparison.Ordinal), null, null, null },
        { PrusaConnectLocalControlFixtures.CapabilityDescriptor(80, profileMatched: false), 1UL, null, null }, // driver baseline only
        { PrusaConnectLocalControlFixtures.CapabilityDescriptor(80, profileMatched: null), 1UL, null, null },
    };

    [Theory]
    [MemberData(nameof(ChamberDescriptorRanges))]
    public void ChamberTargetRange_ComesOnlyFromTheLiveDescriptorOfTheCurrentEpoch(string json, ulong? expectedEpoch, int? min, int? max)
    {
        PclDeviceCapabilities descriptor = JsonSerializer.Deserialize<PclDeviceCapabilities>(json, PclJson.Options)!;

        PrusaConnectLocalChamberTargetRange? range = PrusaConnectLocalSensors.ReadChamberTargetRange(descriptor, expectedEpoch);

        if (max is null)
        {
            range.Should().BeNull();
        }
        else
        {
            range.Should().NotBeNull();
            range!.Minimum.Should().Be(min);
            range.Maximum.Should().Be(max);
        }
    }

    [Theory]
    [InlineData(56, false)]
    [InlineData(55, true)]
    [InlineData(-1, false)]
    public async Task SetChamberTarget_IsSentOnlyWithinTheLiveDescriptorRange(double value, bool sent)
    {
        using var handler = new RecordingHandler(WithChamberDescriptor(_ => Json("""{"ok":true}""")));
        using var client = CreateClient(handler);

        Func<Task<bool>> act = async () => await client.SetSensorValueAsync(DeviceUrl, "chamber", PrinterSensorQuantity.TargetTemperature, value, null);

        if (sent)
        {
            (await act()).Should().BeTrue();
        }
        else
        {
            (await act.Should().ThrowAsync<PrinterBackendRejectedException>())
                .Which.Message.Should().Contain("0 to 55");
        }

        handler.Requests.Select(r => r.Method).Should().Equal(sent ? [HttpMethod.Get, HttpMethod.Post] : [HttpMethod.Get]);
        handler.Requests[0].Uri.AbsolutePath.Should().EndWith("/capabilities");
    }

    [Fact]
    public async Task SetChamberTarget_WithoutADescriptor_IsNotSent()
    {
        using var handler = new RecordingHandler(r => r.Method == HttpMethod.Get
            ? Problem(HttpStatusCode.NotFound, "core.http/NOT_FOUND")
            : throw new InvalidOperationException("No command expected."));
        using var client = CreateClient(handler);

        Func<Task> act = async () => await client.SetSensorValueAsync(DeviceUrl, "chamber", PrinterSensorQuantity.TargetTemperature, 40, null);

        await act.Should().ThrowAsync<PrinterBackendRejectedException>();
        handler.Requests.Should().ContainSingle().Which.Method.Should().Be(HttpMethod.Get);
    }

    [Fact]
    public void TemperatureSensors_UseStableToolIdsAndOnlyMeasuredObservations()
    {
        var state = new Dictionary<string, JsonElement>
        {
            ["/tool_count"] = JsonSerializer.SerializeToElement(2),
            ["/tools/0/nozzle_temp"] = JsonSerializer.SerializeToElement(91),
            ["/tools/0/nozzle_target_temp"] = JsonSerializer.SerializeToElement(215),
            ["/tools/1/nozzle_target_temp"] = JsonSerializer.SerializeToElement(0),
            ["/temperature/bed"] = JsonSerializer.SerializeToElement(86.6),
            ["/temperature/bed_target"] = JsonSerializer.SerializeToElement(90),
        };
        DateTime snapshot = DateTime.UtcNow.AddSeconds(-2);
        DateTime bedPatch = snapshot.AddSeconds(1);
        var sensors = PrusaConnectLocalSensors.Build(state, null, null, null, snapshot,
            new Dictionary<string, DateTime> { ["/temperature/bed"] = bedPatch });

        PrinterSensorDto nozzle = sensors.Single(s => s.Id == "extruder");
        nozzle.LastUpdated.Should().Be(snapshot);
        nozzle.Readings.Select(r => r.Value.Number).Should().BeEquivalentTo(new double?[] { 91, 215 });
        sensors.Single(s => s.Id == "extruder1").LastUpdated.Should().BeNull("a target alone is not a measurement");
        sensors.Single(s => s.Kind == PrinterSensorKind.Bed).LastUpdated.Should().Be(bedPatch);
    }

    [Fact]
    public void TemperatureHistory_StoresOnlyNewMeasurementsAndExpiresThem()
    {
        var history = new PrusaConnectLocalTemperatureHistory();
        Uri origin = new("https://pcl.example");
        Guid device = Guid.NewGuid();
        Guid printer = Guid.NewGuid();
        object assignment = new();
        history.Assign(printer, origin, device, null, assignment);
        DateTime now = DateTime.UnixEpoch.AddHours(1);
        var state = new Dictionary<string, JsonElement>
        {
            ["/temperature/bed"] = JsonSerializer.SerializeToElement(82),
            ["/temperature/bed_target"] = JsonSerializer.SerializeToElement(90),
        };

        void Record(DateTime at) =>
            history.Record(printer, assignment, PrusaConnectLocalSensors.Build(state, null, null, null, at), now);

        DateTime first = now.AddSeconds(-45);
        Record(first);
        state["/temperature/bed_target"] = JsonSerializer.SerializeToElement(95);
        Record(first.AddTicks(1));
        state["/temperature/bed"] = JsonSerializer.SerializeToElement(86);
        Record(now);

        PrinterTemperatureHistorySeriesDto bed = history.Read(printer, origin, device, null, now).Series.Should().ContainSingle().Subject;
        bed.SampleTimesUtc.Should().Equal(first, now);
        bed.Temperatures.Should().Equal(82, 86);
        bed.Targets.Should().Equal(90, 95);
        history.Read(printer, origin, device, null, now.AddMinutes(31)).Series.Should().BeEmpty();
        history.Remove(printer);
        history.Assign(printer, origin, device, "rotated", new object());
        Record(now);
        history.Read(printer, origin, device, null, now).Series.Should().BeEmpty();
        history.Read(printer, origin, device, "rotated", now).Series.Should().BeEmpty(
            "a publish from the previous assignment cannot populate the replacement");
    }

    [Fact]
    public void ChamberSensor_IsAbsent_WhenTheDeviceReportsNoChamber()
    {
        PrusaConnectLocalSensors.Build(
                new Dictionary<string, JsonElement> { ["/temperature/bed"] = JsonSerializer.SerializeToElement(60) },
                PrusaConnectLocalControlFixtures.CoreOneCapabilities,
                null,
                new PrusaConnectLocalChamberTargetRange(0, 55, 1),
                DateTime.UtcNow)
            .Should().ContainSingle().Which.Kind.Should().Be(PrinterSensorKind.Bed);
        PrusaConnectLocalSensors.Build(null, PrusaConnectLocalControlFixtures.CoreOneCapabilities, null, new PrusaConnectLocalChamberTargetRange(0, 55, 1), DateTime.UtcNow)
            .Should().BeEmpty();
    }

    [Fact]
    public async Task AcceptedHome_RecordsHomingEvidence_ForThatDeviceOnly_AndARefusedHomeDropsIt()
    {
        var clock = new ManualTimeProvider();
        var evidence = new PrusaConnectLocalHomingEvidence(clock);
        bool accept = true;
        using var handler = new RecordingHandler(_ => Json(accept ? """{"ok":true}""" : """{"ok":false,"fault_code":"core.printer/COMMAND_REFUSED"}"""));
        using var client = new PrusaConnectLocalClient(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true)
        {
            HomingEvidence = evidence,
        };
        Uri origin = new(Origin);
        Guid device = Guid.Parse(DeviceId);

        (await client.HomeZAsync(DeviceUrl)).Should().BeTrue();
        evidence.GetHomedAxes(origin, device).Should().BeNull("acceptance arrives while G28 is still running");
        CompleteHome(evidence, origin, device);
        evidence.GetHomedAxes(origin, device).Should().Be("z");
        (await client.HomeXYAsync(DeviceUrl)).Should().BeTrue();
        evidence.GetHomedAxes(origin, device).Should().Be("z");
        CompleteHome(evidence, origin, device);
        evidence.GetHomedAxes(origin, device).Should().Be("xyz");
        evidence.GetHomedAxes(origin, Guid.NewGuid()).Should().BeNull("evidence is scoped to the homed device");
        evidence.GetHomedAxes(new Uri("http://192.0.2.11:8080/"), device).Should().BeNull("evidence is scoped to the server origin");

        accept = false;
        Func<Task> refusedHome = async () => await client.HomeAsync(DeviceUrl);
        await refusedHome.Should().ThrowAsync<PrinterBackendRejectedException>();
        evidence.GetHomedAxes(origin, device).Should().BeNull("a refused home may have left the axes in any state");
    }

    [Fact]
    public void RuntimeFactorStep_IsWholePercent()
    {
        using var client = new PrusaConnectLocalClient(new HttpClient(), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true);

        ((ISupportsRuntimeFactorControl)client).RuntimeFactorStepPercent.Should().Be(1);
        ((ISupportsRuntimeFactorControl)client).RuntimeFactorMinimumPercent.Should().Be(20);
    }

    [Theory]
    [InlineData("speed")]
    [InlineData("flow")]
    public async Task RuntimeFactorBelowTwentyPercent_IsRejected_WithoutBeingSent(string factor)
    {
        using var handler = new RecordingHandler(_ => throw new InvalidOperationException("No request expected."));
        using var client = CreateClient(handler);

        Func<Task<bool>> act = factor == "speed"
            ? async () => await client.SetSpeedFactorAsync(DeviceUrl, 19, null)
            : async () => await client.SetFlowFactorAsync(DeviceUrl, 19, null);

        (await act.Should().ThrowAsync<PrinterBackendRejectedException>())
            .Which.Should().Match<PrinterBackendRejectedException>(e =>
                e.Code == "pcl_command_not_sendable" && e.Message.Contains("whole percents from 20 to 200", StringComparison.Ordinal));
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("speed", 20, "20")]
    [InlineData("speed", 200, "200")]
    [InlineData("flow", 20, "20")]
    [InlineData("flow", 200, "200")]
    public async Task RuntimeFactorAtTheRangeEdges_IsSent(string factor, double percent, string expectedArg)
    {
        using var handler = new RecordingHandler(_ => Json("""{"ok":true}"""));
        using var client = CreateClient(handler);

        bool sent = factor == "speed"
            ? await client.SetSpeedFactorAsync(DeviceUrl, percent, null)
            : await client.SetFlowFactorAsync(DeviceUrl, percent, null);

        sent.Should().BeTrue();
        RecordedRequest post = handler.Requests.Should().ContainSingle(r => r.Method == HttpMethod.Post).Subject;
        using JsonDocument body = JsonDocument.Parse(post.Body!);
        body.RootElement.GetProperty("args").GetProperty(factor).GetString().Should().Be(expectedArg);
    }

    [Fact]
    public async Task HomingEvidence_IsDroppedWhenHomeDeliveryIsUnknown()
    {
        var evidence = new PrusaConnectLocalHomingEvidence(new ManualTimeProvider());
        using var handler = new RecordingHandler(_ => throw new HttpRequestException("synthetic"));
        using var client = new PrusaConnectLocalClient(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true)
        {
            HomingEvidence = evidence,
        };
        SeedHomed(evidence, new Uri(Origin), Guid.Parse(DeviceId));

        (await client.HomeAsync(DeviceUrl)).Should().BeFalse();

        evidence.GetHomedAxes(new Uri(Origin), Guid.Parse(DeviceId)).Should().BeNull();
    }

    [Fact]
    public async Task HomingEvidence_IsDroppedWhenTheCallerCancelsAHomeInFlight()
    {
        var evidence = new PrusaConnectLocalHomingEvidence(new ManualTimeProvider());
        using var cts = new CancellationTokenSource();
        using var handler = new DelayingHandler(cts.Cancel);
        using var client = new PrusaConnectLocalClient(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true)
        {
            HomingEvidence = evidence,
        };
        SeedHomed(evidence, new Uri(Origin), Guid.Parse(DeviceId));

        Func<Task> act = async () => await client.HomeAsync(DeviceUrl, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Calls.Should().Be(1, "the home was in flight when it was cancelled");
        evidence.GetHomedAxes(new Uri(Origin), Guid.Parse(DeviceId)).Should().BeNull("its delivery is unknown");
    }

    [Fact]
    public async Task HomeAsync_AcceptanceAfterInvalidation_DoesNotRestoreOldAxes()
    {
        var evidence = new PrusaConnectLocalHomingEvidence(new ManualTimeProvider());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new AwaitingHomeHandler(entered, released);
        using var client = new PrusaConnectLocalClient(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true)
        {
            HomingEvidence = evidence,
        };
        Uri origin = new(Origin);
        Guid device = Guid.Parse(DeviceId);

        Task<bool> home = client.HomeAsync(DeviceUrl);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        evidence.Invalidate(origin, device);
        evidence.ObserveState(origin, device, "idle");
        SeedHomed(evidence, origin, device, "z");
        released.SetResult();

        (await home).Should().BeTrue("the command was accepted even though its evidence is stale");
        evidence.GetHomedAxes(origin, device).Should().Be("z", "the old response must not restore X and Y in the new generation");
    }

    [Theory]
    [InlineData("idle", true)]
    [InlineData("ready", true)]
    [InlineData("finished", true)]
    [InlineData("stopped", true)]
    [InlineData("printing", false)]
    [InlineData("paused", false)]
    [InlineData("error", false)]
    [InlineData("attention", false)]
    [InlineData(null, false)]
    public void HomingEvidence_SurvivesOnlyQuiescentStates(string? state, bool kept)
    {
        var evidence = new PrusaConnectLocalHomingEvidence(new ManualTimeProvider());
        Uri origin = new(Origin);
        Guid device = Guid.Parse(DeviceId);
        SeedHomed(evidence, origin, device);

        evidence.ObserveState(origin, device, state);

        evidence.GetHomedAxes(origin, device).Should().Be(kept ? "xyz" : null);
    }

    [Fact]
    public void HomingEvidence_ToleratesBusyOnlyWithinTheGraceOfOwnMotion_AndExpiresAfterItsLifetime()
    {
        var clock = new ManualTimeProvider();
        var evidence = new PrusaConnectLocalHomingEvidence(clock);
        Uri origin = new(Origin);
        Guid device = Guid.Parse(DeviceId);
        SeedHomed(evidence, origin, device);

        clock.Advance(PrusaConnectLocalHomingEvidence.CommandGrace - TimeSpan.FromSeconds(1));
        evidence.ObserveState(origin, device, "busy");
        evidence.GetHomedAxes(origin, device).Should().Be("xyz", "the home itself makes the printer busy");

        evidence.RecordMotion(origin, device);
        clock.Advance(PrusaConnectLocalHomingEvidence.CommandGrace - TimeSpan.FromSeconds(1));
        evidence.ObserveState(origin, device, "busy");
        evidence.GetHomedAxes(origin, device).Should().Be("xyz", "a jog PrintFarmer sent explains the busy state");

        clock.Advance(PrusaConnectLocalHomingEvidence.Lifetime);
        evidence.GetHomedAxes(origin, device).Should().BeNull("evidence is bounded because PCL reports no motors-off signal");

        SeedHomed(evidence, origin, device);
        clock.Advance(PrusaConnectLocalHomingEvidence.CommandGrace + TimeSpan.FromSeconds(1));
        evidence.ObserveState(origin, device, "busy");
        evidence.GetHomedAxes(origin, device).Should().BeNull("an unexplained busy state may be motion PrintFarmer did not send");
    }

    [Fact]
    public void ObserveState_WhenNewHomeReplacesInspectedEntry_DoesNotRemoveIt()
    {
        var clock = new ManualTimeProvider();
        var evidence = new PrusaConnectLocalHomingEvidence(clock);
        Uri origin = new(Origin);
        Guid device = Guid.Parse(DeviceId);
        SeedHomed(evidence, origin, device, "z");
        clock.Advance(PrusaConnectLocalHomingEvidence.CommandGrace + TimeSpan.FromSeconds(1));
        clock.OnNextRead = () => SeedHomed(evidence, origin, device, "xy");

        evidence.ObserveState(origin, device, "busy");

        evidence.GetHomedAxes(origin, device).Should().Be("xyz", "only the old entry was evaluated as unexplained motion");
    }

    [Fact]
    public void ObserveState_WhenMotionUpdateReplacesInspectedEntry_ReevaluatesTheReplacement()
    {
        var clock = new ManualTimeProvider();
        var evidence = new PrusaConnectLocalHomingEvidence(clock);
        Uri origin = new(Origin);
        Guid device = Guid.Parse(DeviceId);
        SeedHomed(evidence, origin, device);
        clock.Advance(PrusaConnectLocalHomingEvidence.CommandGrace + TimeSpan.FromSeconds(1));
        clock.OnNextRead = () =>
        {
            evidence.RecordMotion(origin, device);
            clock.Advance(PrusaConnectLocalHomingEvidence.CommandGrace + TimeSpan.FromSeconds(1));
        };

        evidence.ObserveState(origin, device, "busy");

        evidence.GetHomedAxes(origin, device).Should().BeNull(
            "a failed conditional removal must retry against the replacement, which is also unexplained motion");
    }

    [Fact]
    public async Task HomeAsync_BusyTelemetryBeforeTheResponse_KeepsTheGenerationTheHomeRecordsInto()
    {
        var evidence = new PrusaConnectLocalHomingEvidence(new ManualTimeProvider());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new GatedResponseHandler(entered, response);
        using var client = new PrusaConnectLocalClient(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true)
        {
            HomingEvidence = evidence,
        };
        Uri origin = new(Origin);
        Guid device = Guid.Parse(DeviceId);

        Task<bool> home = client.HomeAsync(DeviceUrl);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        evidence.ObserveState(origin, device, "busy");
        response.SetResult("""{"ok":true}""");

        (await home).Should().BeTrue();
        CompleteHome(evidence, origin, device);
        evidence.GetHomedAxes(origin, device).Should().Be("xyz", "the busy state was the home PrintFarmer had in flight");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoveAsync_BusyTelemetryBeforeTheResponse_IsAttributedOnlyWhileTheJogIsInFlight(bool accepted)
    {
        var clock = new ManualTimeProvider();
        var evidence = new PrusaConnectLocalHomingEvidence(clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new GatedResponseHandler(entered, response);
        using var client = new PrusaConnectLocalClient(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true)
        {
            HomingEvidence = evidence,
        };
        Uri origin = new(Origin);
        Guid device = Guid.Parse(DeviceId);
        SeedHomed(evidence, origin, device);
        clock.Advance(PrusaConnectLocalHomingEvidence.CommandGrace + TimeSpan.FromSeconds(1));

        Task<bool> jog = client.MoveAsync(DeviceUrl, x: 1);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        evidence.ObserveState(origin, device, "busy");
        evidence.GetHomedAxes(origin, device).Should().Be("xyz", "the jog in flight explains the busy state");
        response.SetResult(accepted ? """{"ok":true}""" : """{"ok":false,"fault_code":"core.printer/COMMAND_REFUSED"}""");

        bool rejected = false;
        try
        {
            await jog;
        }
        catch (PrinterBackendRejectedException)
        {
            rejected = true;
        }

        rejected.Should().Be(!accepted);

        evidence.ObserveState(origin, device, "busy");
        evidence.GetHomedAxes(origin, device).Should().Be(
            accepted ? "xyz" : null,
            "only an accepted jog starts a grace; a refused one stops explaining motion");
    }

    [Fact]
    public async Task HomeAsync_PendingAcceptance_IsAcceptedButClearsHomingEvidence()
    {
        var evidence = new PrusaConnectLocalHomingEvidence(new ManualTimeProvider());
        using var handler = new RecordingHandler(_ => Json("""{"ok":true,"pending":true}"""));
        using var client = new PrusaConnectLocalClient(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true)
        {
            HomingEvidence = evidence,
        };
        Uri origin = new(Origin);
        Guid device = Guid.Parse(DeviceId);
        SeedHomed(evidence, origin, device);

        (await client.HomeAsync(DeviceUrl)).Should().BeTrue();

        evidence.GetHomedAxes(origin, device).Should().BeNull("a pending home is still moving the axes");
    }

    private static void SeedHomed(PrusaConnectLocalHomingEvidence evidence, Uri origin, Guid device, string axes = "xyz")
    {
        evidence.RecordHomeAccepted(origin, device, axes, evidence.CaptureGeneration(origin, device));
        CompleteHome(evidence, origin, device);
    }

    private static void CompleteHome(PrusaConnectLocalHomingEvidence evidence, Uri origin, Guid device)
    {
        evidence.ObserveState(origin, device, "busy");
        evidence.ObserveState(origin, device, "idle");
    }

    private static Dictionary<string, JsonElement> ChamberState(double temperature, double target) => new(StringComparer.Ordinal)
    {
        ["/state"] = JsonSerializer.SerializeToElement("IDLE"),
        ["/temperature/chamber"] = JsonSerializer.SerializeToElement(temperature),
        ["/temperature/chamber_target"] = JsonSerializer.SerializeToElement(target),
    };

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

        public Action? OnNextRead { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            Action? onRead = OnNextRead;
            OnNextRead = null;
            onRead?.Invoke();
            return _now;
        }

        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task SetTemperatures_SendsBedOnlyAfterNozzleIsAccepted()
    {
        using var handler = new RecordingHandler(_ => Json("""{"ok":false,"fault_code":"core.printer/COMMAND_REFUSED"}"""));
        using var client = CreateClient(handler);

        Func<Task> act = async () => await client.SetTemperaturesAsync(DeviceUrl, hotendTemp: 215, bedTemp: 60);

        (await act.Should().ThrowAsync<PrinterBackendRejectedException>())
            .Which.Should().Match<PrinterBackendRejectedException>(e =>
                !e.PartiallyApplied && !e.Message.Contains("nozzle target was applied", StringComparison.Ordinal));
        JsonDocument.Parse(handler.Requests.Should().ContainSingle().Subject.Body!)
            .RootElement.GetProperty("verb").GetString().Should().Be("core.command.set_nozzle_temperature");
    }

    [Fact]
    public async Task SetTemperatures_RefusedBed_AfterAcceptedNozzle_IsUnknownNotPartiallyApplied()
    {
        int call = 0;
        using var handler = new RecordingHandler(_ => Json(call++ == 0
            ? """{"ok":true}"""
            : """{"ok":false,"fault_code":"core.printer/COMMAND_REFUSED","machine_reason":"Bed fault"}"""));
        using var client = CreateClient(handler);

        (await client.SetTemperaturesAsync(DeviceUrl, hotendTemp: 215, bedTemp: 60))
            .Should().BeFalse("the nozzle G-code settles on acceptance, so whether it applied is unknown");
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public void AcceptedHome_IsConfirmedOnlyByBusyThenQuiescentTelemetry_AndAFailureDropsIt()
    {
        var evidence = new PrusaConnectLocalHomingEvidence(new ManualTimeProvider());
        Uri origin = new(Origin);
        Guid device = Guid.Parse(DeviceId);

        evidence.RecordHomeAccepted(origin, device, "xyz", evidence.CaptureGeneration(origin, device));
        evidence.ObserveState(origin, device, "idle");
        evidence.GetHomedAxes(origin, device).Should().BeNull("idle before any busy sample may predate G28");
        evidence.ObserveState(origin, device, "busy");
        evidence.GetHomedAxes(origin, device).Should().BeNull("G28 is still running");
        evidence.ObserveState(origin, device, "finished");
        evidence.GetHomedAxes(origin, device).Should().Be("xyz");

        evidence.RecordHomeAccepted(origin, device, "z", evidence.CaptureGeneration(origin, device));
        evidence.GetHomedAxes(origin, device).Should().Be("xy", "the re-homed axis is unconfirmed until its home completes");
        evidence.ObserveState(origin, device, "busy");
        evidence.ObserveState(origin, device, "error");
        evidence.GetHomedAxes(origin, device).Should().BeNull("a home that fails drops all evidence");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("xy", "xy")]
    public void UnconfirmedHome_IsNotConfirmedByALaterMotionsBusyCycle(string? laterHome, string? expected)
    {
        var evidence = new PrusaConnectLocalHomingEvidence(new ManualTimeProvider());
        Uri origin = new(Origin);
        Guid device = Guid.Parse(DeviceId);
        evidence.RecordHomeAccepted(origin, device, "z", evidence.CaptureGeneration(origin, device));

        object generation = evidence.BeginMotion(origin, device);
        if (laterHome is null)
        {
            evidence.RecordMotion(origin, device);
        }
        else
        {
            evidence.RecordHomeAccepted(origin, device, laterHome, generation);
        }

        evidence.EndMotion(origin, device, generation);
        CompleteHome(evidence, origin, device);

        evidence.GetHomedAxes(origin, device).Should().Be(expected, "Z never had its own confirmed busy cycle");
    }

    [Fact]
    public async Task SetTemperatures_RefusedBed_AfterPendingNozzle_IsUnknownNotRejected()
    {
        int call = 0;
        using var handler = new RecordingHandler(_ => Json(call++ == 0
            ? """{"ok":true,"pending":true}"""
            : """{"ok":false,"fault_code":"core.printer/COMMAND_REFUSED","machine_reason":"Bed fault"}"""));
        using var client = CreateClient(handler);

        (await client.SetTemperaturesAsync(DeviceUrl, hotendTemp: 215, bedTemp: 60)).Should().BeFalse();
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task SetTemperatures_LostBed_AfterAcceptedNozzle_IsUnknownNotRejected()
    {
        int call = 0;
        using var handler = new RecordingHandler(_ => call++ == 0
            ? Json("""{"ok":true}""")
            : throw new HttpRequestException("synthetic"));
        using var client = CreateClient(handler);

        (await client.SetTemperaturesAsync(DeviceUrl, hotendTemp: 215, bedTemp: 60)).Should().BeFalse();
    }

    [Fact]
    public async Task SetTemperatures_SendsBothTargets_WhenNozzleIsAccepted()
    {
        using var handler = new RecordingHandler(_ => Json("""{"ok":true}"""));
        using var client = CreateClient(handler);

        bool accepted = await client.SetTemperaturesAsync(DeviceUrl, hotendTemp: 0, bedTemp: 0);

        accepted.Should().BeTrue();
        handler.Requests.Select(r => JsonDocument.Parse(r.Body!).RootElement.GetProperty("verb").GetString())
            .Should().Equal("core.command.set_nozzle_temperature", "core.command.set_bed_temperature");
    }

    [Fact]
    public async Task ControlRequests_MatchWireSnapshot()
    {
        using var handler = new RecordingHandler(WithChamberDescriptor(_ => Json("""{"ok":true}""")));
        using var client = CreateClient(handler);
        List<string> lines = [];

        foreach (object[] row in ControlWireContract)
        {
            string control = (string)row[0];
            (await InvokeControlAsync(client, control, new PrinterCredential())).Should().BeTrue();
            string body = System.Text.RegularExpressions.Regex.Replace(
                handler.Requests[^1].Body!, "\"key\":\"[0-9a-f]{32}\"", "\"key\":\"<key>\"");
            lines.Add($"{control}: {body}");
        }

        string.Join("\n", lines).Should().Be(PrusaConnectLocalControlFixtures.ControlWireSnapshot.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Mapping_WithholdsVerbsTheCallerMayNotSend()
    {
        string[] callerVerbs = ["core.command.pause_print", "core.command.set_bed_temperature", "core.command.home"];

        PrinterControlCapabilities controls = PrusaConnectLocalClient.MapControlCapabilities(
            PrusaConnectLocalControlFixtures.CoreOneCapabilities, callerVerbs);

        controls.Should().BeEquivalentTo(new PrinterControlCapabilities
        {
            SupportsHoming = true,
            SupportsHomingXY = true,
            SupportsHomingZ = true,
            SupportsBedTemperature = true,
            SupportsTemperatureControlDuringPrint = true,
        });
    }

    [Fact]
    public void Mapping_RequiresEveryArgumentAControlSends()
    {
        string[] withoutArguments = PrusaConnectLocalControlFixtures.CoreOneCapabilities
            .Where(c => c is not "core.command.home#axis" and not "core.command.move#y" and not "core.command.move_z#feedrate"
                and not "core.command.move_e#length" and not "core.command.set_speed#speed")
            .ToArray();

        PrinterControlCapabilities controls = PrusaConnectLocalClient.MapControlCapabilities(withoutArguments);

        controls.SupportsHoming.Should().BeTrue("home without an axis takes no argument");
        controls.SupportsHomingXY.Should().BeFalse();
        controls.SupportsHomingZ.Should().BeFalse();
        controls.SupportedAxes.Should().Equal("x");
        controls.SupportsExtrusion.Should().BeFalse();
        controls.SupportsSpeedFactor.Should().BeFalse();
        controls.SupportsFlowFactor.Should().BeTrue();
        controls.SupportsHotendTemperature.Should().BeTrue();
    }

    private static async Task<PrinterBackendCapabilitiesDto> GetCapabilitiesAsync(PrusaConnectLocalClient client)
    {
        var clients = new Mock<IBackendClientFactory>();
        clients.Setup(f => f.GetClient(It.IsAny<PrinterBackend>())).Returns(client);
        var factory = new BackendCapabilityFactory(clients.Object, NullLogger<BackendCapabilityFactory>.Instance);
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "pcl-capabilities",
            Backend = (int)PrinterBackend.PrusaConnectLocal,
            ServerUrl = DeviceUrl,
        };
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(r => r.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        var service = new PrinterBackendCapabilitiesService(repo.Object, factory, clients.Object);
        return (await service.GetByPrinterIdAsync(printer.Id, CancellationToken.None))!;
    }

    private static Task<bool> InvokeControlAsync(PrusaConnectLocalClient client, string control, PrinterCredential credential) =>
        control switch
        {
            "home" => client.HomeAsync(DeviceUrl, credential),
            "home-xy" => client.HomeXYAsync(DeviceUrl, credential),
            "home-z" => client.HomeZAsync(DeviceUrl, credential),
            "move-x" => client.MoveAsync(DeviceUrl, x: 10, credential: credential),
            "move-xy-feed" => client.MoveAsync(DeviceUrl, x: -0.1, y: 2.5, f: 1200, credential: credential),
            "move-z" => client.MoveAsync(DeviceUrl, z: -0.05, credential: credential),
            "extrude" => client.ExtrudeAsync(DeviceUrl, -5, 300, credential),
            "nozzle" => client.SetTemperaturesAsync(DeviceUrl, hotendTemp: 215, credential: credential),
            "bed" => client.SetTemperaturesAsync(DeviceUrl, bedTemp: 60, credential: credential),
            "speed" => client.SetSpeedFactorAsync(DeviceUrl, 150, credential),
            "flow" => client.SetFlowFactorAsync(DeviceUrl, 95, credential),
            "chamber" => client.SetSensorValueAsync(DeviceUrl, "chamber", PrinterSensorQuantity.TargetTemperature, 45, credential),
            _ => throw new ArgumentOutOfRangeException(nameof(control)),
        };

    private static Task<BackendControlOutcome> InvokeAsync(PrusaConnectLocalClient client, string operation, PrinterCredential credential) =>
        operation switch
        {
            "pause" => client.PauseWithOutcomeAsync(DeviceUrl, credential),
            "resume" => client.ResumeWithOutcomeAsync(DeviceUrl, credential),
            "cancel" => client.CancelWithOutcomeAsync(DeviceUrl, credential),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

    /// <summary>Answers capability descriptor reads with a CORE One chamber range (0-55 °C); everything else goes to <paramref name="respond"/>.</summary>
    private static Func<HttpRequestMessage, HttpResponseMessage> WithChamberDescriptor(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/capabilities", StringComparison.Ordinal)
            ? Json(PrusaConnectLocalControlFixtures.CapabilityDescriptor(55))
            : respond(request);

    private static PrusaConnectLocalClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true);

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Problem(HttpStatusCode status, string code) =>
        new(status)
        {
            Content = new StringContent(
                $$"""{"type":"about:blank","title":"Synthetic problem","status":{{(int)status}},"code":"{{code}}","detail":"synthetic detail"}""",
                Encoding.UTF8,
                "application/problem+json"),
        };

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, AuthenticationHeaderValue? Authorization, string? Body);

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Authorization, body));
            return respond(request);
        }
    }

    private sealed class DelayingHandler(Action? onEntered = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            onEntered?.Invoke();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class AwaitingHomeHandler(TaskCompletionSource entered, TaskCompletionSource released) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            entered.SetResult();
            await released.Task.WaitAsync(cancellationToken);
            return Json("""{"ok":true}""");
        }
    }

    private sealed class GatedResponseHandler(TaskCompletionSource entered, TaskCompletionSource<string> response) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            return Json(await response.Task.WaitAsync(cancellationToken));
        }
    }
}
