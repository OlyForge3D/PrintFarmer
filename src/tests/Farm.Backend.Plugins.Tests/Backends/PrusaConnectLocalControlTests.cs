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

    [Fact]
    public async Task PrinterRefusalWithoutReason_IsRejected_WithDefaultCode()
    {
        using var handler = new RecordingHandler(_ => Json("""{"ok":false}"""));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.PauseWithOutcomeAsync(DeviceUrl);

        outcome.Status.Should().Be(BackendControlStatus.Rejected);
        outcome.ErrorCode.Should().Be("core.printer/COMMAND_REFUSED_WITHOUT_REASON");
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
    public async Task UnreadableOkResult_IsUnknown(string body)
    {
        using var handler = new RecordingHandler(_ => Json(body));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.PauseWithOutcomeAsync(DeviceUrl);

        outcome.Status.Should().Be(BackendControlStatus.Unknown);
        outcome.ErrorDetail.Should().Contain("unreadable");
        outcome.ProviderCommandId.Should().BeNull();
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("""{"ok":false,"command_id":"cmd-9","pending":true,"fault_code":"core.printer/COMMAND_REFUSED"}""", true)]
    [InlineData("""{"ok":false,"command_id":"cmd-9","duplicate":true,"fault_code":"core.printer/COMMAND_REFUSED"}""", false)]
    public async Task ContradictoryRefusal_IsUnknown_AndKeepsItsCommandId(string body, bool pending)
    {
        using var handler = new RecordingHandler(_ => Json(body));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.PauseWithOutcomeAsync(DeviceUrl);

        outcome.Status.Should().Be(BackendControlStatus.Unknown);
        outcome.ErrorDetail.Should().Contain("both refused and still in progress").And.NotContain("unreadable");
        outcome.ProviderCommandId.Should().Be("cmd-9");
        outcome.CompletionPending.Should().Be(pending);
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task TypedAcceptedOutcome_CarriesCommandIdForCompletionRead()
    {
        using var handler = new RecordingHandler(_ => Json("""{"ok":true,"command_id":"cmd-42","pending":true}"""));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.CancelWithOutcomeAsync(DeviceUrl);

        outcome.Status.Should().Be(BackendControlStatus.Accepted);
        outcome.ProviderCommandId.Should().Be("cmd-42");
        outcome.CompletionPending.Should().BeTrue();
    }

    [Fact]
    public async Task TypedAcceptedOutcome_WithoutCommandId_StaysAcceptedWithoutCompletionRead()
    {
        using var handler = new RecordingHandler(_ => Json("""{"ok":true}"""));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.PauseWithOutcomeAsync(DeviceUrl);

        outcome.Status.Should().Be(BackendControlStatus.Accepted, "the printer explicitly accepted the command");
        outcome.ProviderCommandId.Should().BeNull();
    }

    [Fact]
    public async Task TypedRefusal_DoesNotOfferCompletionRead()
    {
        using var handler = new RecordingHandler(_ => Json("""{"ok":false,"command_id":"cmd-7"}"""));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.ResumeWithOutcomeAsync(DeviceUrl);

        outcome.Status.Should().Be(BackendControlStatus.Rejected);
        outcome.ProviderCommandId.Should().BeNull();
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
        using var handler = new RecordingHandler(_ => Json($$"""{"ok":false,"fault_code":"c","machine_reason":"{{reason}}"}"""));
        using var client = CreateClient(handler);

        BackendControlOutcome outcome = await client.PauseWithOutcomeAsync(DeviceUrl);

        outcome.ErrorDetail.Should().HaveLength(200);
    }

    [Theory]
    [InlineData("""{"command_id":"cmd/1"}""", PrusaConnectLocalCommandCompletion.Open)]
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

    [Theory]
    [InlineData("""{"command_id":"cmd-1"}""", BackendControlCompletion.Pending)]
    [InlineData("""{"command_id":"cmd-1","status":"succeeded"}""", BackendControlCompletion.Completed)]
    [InlineData("""{"command_id":"cmd-1","status":"refused"}""", BackendControlCompletion.Failed)]
    [InlineData("""{"command_id":"cmd-1","status":"timed_out"}""", BackendControlCompletion.Unknown)]
    [InlineData("""{"command_id":"cmd-other","status":"succeeded"}""", BackendControlCompletion.Unknown)]
    public async Task ControlCompletion_MapsRecord_AndIgnoresAnotherCommandsRecord(string json, BackendControlCompletion expected)
    {
        using var handler = new RecordingHandler(_ => Json(json));
        using var client = CreateClient(handler);

        BackendControlCompletion completion = await client.GetControlCompletionAsync(DeviceUrl, "cmd-1");

        completion.Should().Be(expected);
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ControlCompletion_IsUnknown_WhenTransportFails()
    {
        using var handler = new RecordingHandler(_ => throw new HttpRequestException("synthetic"));
        using var client = CreateClient(handler);

        BackendControlCompletion completion = await client.GetControlCompletionAsync(DeviceUrl, "cmd-1");

        completion.Should().Be(BackendControlCompletion.Unknown);
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public void Client_ExposesTypedLifecycleControl_ButNoMotionOrGcode()
    {
        Type[] interfaces = typeof(PrusaConnectLocalClient).GetInterfaces();

        interfaces.Should().Contain([typeof(ISupportsControlOperations), typeof(ISupportsControlOutcomes), typeof(ISupportsControlCompletion)]);
        interfaces.Should().NotContain([typeof(ISupportsGcodeExecution), typeof(ISupportsMovement), typeof(ISupportsStartPrint)]);
    }

    [Fact]
    public async Task Capabilities_ReportLifecycleControls_WithoutEmergencyStopOrMotorControls()
    {
        using var handler = new RecordingHandler(_ => throw new InvalidOperationException("No request expected."));
        using var client = CreateClient(handler);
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

        PrinterBackendCapabilitiesDto dto = (await service.GetByPrinterIdAsync(printer.Id, CancellationToken.None))!;

        dto.SupportsControlOperations.Should().BeTrue();
        dto.SupportsEmergencyStop.Should().BeFalse("PCL has no emergency-stop command; Reset Printer is not a substitute");
        dto.SupportsDisableMotors.Should().BeFalse();
        dto.SupportsMovement.Should().BeFalse();
        dto.SupportsTemperatureControl.Should().BeFalse();
        typeof(PrusaConnectLocalClient).GetInterfaces().Should().NotContain(typeof(ISupportsEmergencyStop));
    }

    private static Task<BackendControlOutcome> InvokeAsync(PrusaConnectLocalClient client, string operation, PrinterCredential credential) =>
        operation switch
        {
            "pause" => client.PauseWithOutcomeAsync(DeviceUrl, credential),
            "resume" => client.ResumeWithOutcomeAsync(DeviceUrl, credential),
            "cancel" => client.CancelWithOutcomeAsync(DeviceUrl, credential),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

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

    private sealed class DelayingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
