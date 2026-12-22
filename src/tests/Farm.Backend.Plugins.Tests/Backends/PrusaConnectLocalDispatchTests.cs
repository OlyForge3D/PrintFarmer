// <copyright file="PrusaConnectLocalDispatchTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Farm.Backend.Plugin.Core;
using Farm.Backend.Plugin.PrusaConnectLocal;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>
/// Contract tests for Prusa Connect Local queue dispatch (upload, then one start command) over an
/// emulated PCL v0.1.0-beta.4 transport. All fixtures are synthetic; no real server is contacted.
/// </summary>
public sealed class PrusaConnectLocalDispatchTests
{
    private const string DeviceId = "11111111-2222-4333-8444-555555555555";
    private const string Origin = "http://192.0.2.10:8080/";
    private const string DeviceUrl = Origin + "api/v1/devices/" + DeviceId;
    private const string DevicePath = "/api/v1/devices/" + DeviceId;
    private const string StoragesJson =
        """{"items":[{"mountpoint":"/internal","name":"internal","type":"INTERNAL","free_space":null,"read_only":false},{"mountpoint":"/usb","name":"usb","type":"USB","free_space":1000000,"read_only":false}],"reported":true}""";

    private static readonly byte[] Gcode = Encoding.ASCII.GetBytes("M104 S215\nM140 S60\nG28\n");

    public static TheoryData<HttpStatusCode> UploadRefusals => new()
    {
        HttpStatusCode.BadRequest,
        HttpStatusCode.Unauthorized,
        HttpStatusCode.Forbidden,
        HttpStatusCode.NotFound,
        HttpStatusCode.Conflict,
        HttpStatusCode.LengthRequired,
        HttpStatusCode.RequestEntityTooLarge,
        HttpStatusCode.UnprocessableEntity,
        HttpStatusCode.InternalServerError,
        HttpStatusCode.GatewayTimeout,
    };

    public static TheoryData<HttpStatusCode> UncertainStartStatuses => new()
    {
        HttpStatusCode.Accepted,
        HttpStatusCode.RequestTimeout,
        HttpStatusCode.TooManyRequests,
        HttpStatusCode.InternalServerError,
        HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.GatewayTimeout,
    };

    [Fact]
    public async Task Dispatch_UploadsToUsbWithReplace_ThenSendsOneStartPrint_AndReportsFileIdentity()
    {
        using var handler = new PclHandler();
        using var client = CreateClient(handler);
        var stages = new List<UploadAndPrintStage>();

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(
            DeviceUrl,
            "part.bgcode",
            new MemoryStream(Gcode),
            new PrinterCredential { ApiKey = "synthetic-token" },
            new SynchronousProgress(stages));

        result.Should().Be(UploadAndPrintResult.Ok(backendFileIdentity: "usb/part.bgcode"));
        stages.Should().Equal(UploadAndPrintStage.Uploading, UploadAndPrintStage.StartingPrint, UploadAndPrintStage.Completed);
        handler.Requests.Select(r => (r.Method.Method, r.Uri.AbsolutePath)).Should().Equal(
            ("GET", DevicePath + "/storages"),
            ("GET", DevicePath),
            ("PUT", DevicePath + "/files/content"),
            ("POST", DevicePath + "/commands"));
        handler.Requests.Should().OnlyContain(r => Equals(r.Authorization, new AuthenticationHeaderValue("Bearer", "synthetic-token")));

        RecordedRequest put = handler.Requests[2];
        put.Uri.Query.Should().Be("?path=usb%2Fpart.bgcode&replace=true");
        put.ContentType.Should().Be("application/octet-stream");
        put.ContentLength.Should().Be(Gcode.Length);
        put.Body.Should().Equal(Gcode);

        using JsonDocument command = JsonDocument.Parse(handler.Requests[3].Body);
        command.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("verb", "key", "args");
        command.RootElement.GetProperty("verb").GetString().Should().Be("core.command.start_print");
        command.RootElement.GetProperty("key").GetString().Should().MatchRegex("^[0-9a-f]{32}$");
        command.RootElement.GetProperty("args").EnumerateObject()
            .Select(p => (p.Name, p.Value.GetString())).Should().Equal(("path", "usb/part.bgcode"));
    }

    [Fact]
    public async Task Dispatch_PrinterWithoutSequentialUpload_StagesOnServer_ThenSendsFile_ThenOneStartPrint()
    {
        // Reproduces #4299: Buddy printers lack core.feature.file_upload_sequential, so Prusa Connect
        // Local refuses PUT /devices/{id}/files/content with 409 core.printer/CAPABILITY_NOT_SUPPORTED.
        using var handler = new PclHandler
        {
            TakesFileStraight = false,
            Upload = _ => Problem(HttpStatusCode.Conflict, "core.printer/CAPABILITY_NOT_SUPPORTED"),
        };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(
            DeviceUrl, "part.gcode", new MemoryStream(Gcode), new PrinterCredential { ApiKey = "synthetic-token" });

        result.Should().Be(UploadAndPrintResult.Ok(backendFileIdentity: "usb/part.gcode"));
        handler.Requests.Select(r => (r.Method.Method, r.Uri.AbsolutePath)).Should().Equal(
            ("GET", DevicePath + "/storages"),
            ("GET", DevicePath),
            ("GET", "/api/v1/storages"),
            ("PUT", "/api/v1/storages/local/content"),
            ("POST", DevicePath + "/files"),
            ("POST", DevicePath + "/commands"));
        handler.Requests.Should().OnlyContain(r => Equals(r.Authorization, new AuthenticationHeaderValue("Bearer", "synthetic-token")));

        RecordedRequest staged = handler.Requests[3];
        staged.Uri.Query.Should().Be("?path=part.gcode&temporary=true");
        staged.ContentType.Should().Be("application/octet-stream");
        staged.ContentLength.Should().Be(Gcode.Length);
        staged.Body.Should().Equal(Gcode);

        using JsonDocument send = JsonDocument.Parse(handler.Requests[4].Body);
        send.RootElement.GetProperty("path").GetString().Should().Be("usb/part.gcode");
        send.RootElement.GetProperty("source").GetString().Should().Be(".incoming/01J0/part.gcode");
        send.RootElement.GetProperty("storage").GetString().Should().Be("local");
        send.RootElement.GetProperty("replace").GetBoolean().Should().BeTrue();
        handler.CommandCount.Should().Be(1);
    }

    [Fact]
    public async Task Dispatch_PrinterWithoutSequentialUpload_AndNoWritableServerStorage_FailsBeforeStart()
    {
        using var handler = new PclHandler
        {
            TakesFileStraight = false,
            ServerStoragesJson = """{"items":[{"name":"archive","write":false,"allowed_extensions":[]},{"name":"models","write":true,"allowed_extensions":[".stl"]}]}""",
        };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        result.FailedStage.Should().Be(UploadAndPrintStage.Uploading);
        result.ErrorMessage.Should().Contain("no writable server storage");
        result.FailureReason.Should().Be(UploadAndPrintFailureReason.NoStagingStorage);
        handler.Requests.Should().NotContain(r => r.Method == HttpMethod.Put || r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "core.auth/FORBIDDEN", "refused the upload", UploadAndPrintFailureReason.NotPermitted)]
    [InlineData(HttpStatusCode.Unauthorized, "core.auth/UNAUTHENTICATED", "update the token under Edit server", UploadAndPrintFailureReason.CredentialRejected)]
    [InlineData(HttpStatusCode.Conflict, "core.printer/TRANSFER_REFUSED", "check that its storage has room", UploadAndPrintFailureReason.PrinterStorageFull)]
    public async Task StagingRefusal_FailsBeforeStart_WithoutSendingOrStarting(HttpStatusCode status, string code, string wording, UploadAndPrintFailureReason reason)
    {
        using var handler = new PclHandler { TakesFileStraight = false, StagingUpload = _ => Problem(status, code) };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        result.FailedStage.Should().Be(UploadAndPrintStage.Uploading);
        result.ErrorMessage.Should().Contain(code).And.Contain(wording);
        result.FailureReason.Should().Be(reason);
        handler.Requests.Should().NotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SendFileRefusal_FailsBeforeStart_WithoutStartCommand()
    {
        using var handler = new PclHandler
        {
            TakesFileStraight = false,
            SendFile = _ => Problem(HttpStatusCode.Forbidden, "core.auth/FORBIDDEN"),
        };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        result.ErrorMessage.Should().Contain("core.auth/FORBIDDEN").And.Contain("refused the upload");
        result.FailureReason.Should().Be(UploadAndPrintFailureReason.NotPermitted);
        handler.CommandCount.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, UploadAndPrintFailureReason.NotPermitted)]
    [InlineData(HttpStatusCode.Unauthorized, UploadAndPrintFailureReason.CredentialRejected)]
    public async Task ServerStorageListRefusal_FailsBeforeStart_WithPermissionReason(
        HttpStatusCode status, UploadAndPrintFailureReason reason)
    {
        using var handler = new PclHandler
        {
            TakesFileStraight = false,
            ServerStorageList = _ => Problem(status, "core.auth/FORBIDDEN"),
        };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        result.FailureReason.Should().Be(reason);
        handler.Requests.Should().NotContain(r => r.Method == HttpMethod.Put || r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task DeviceReadFailure_FailsBeforeStart_WithoutUploadOrStart()
    {
        using var handler = new PclHandler { Device = _ => new HttpResponseMessage(HttpStatusCode.BadGateway) };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        handler.Requests.Should().NotContain(r => r.Method == HttpMethod.Put || r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("""{"bytes":22,"path":".incoming/01J0/part.gcode","sha256":"00"}""")]
    [InlineData("""{"bytes":23,"sha256":"00"}""")]
    public async Task UnreadableStagingAnswer_FailsBeforeStart_WithoutSendingOrStarting(string answer)
    {
        using var handler = new PclHandler { TakesFileStraight = false, StagingUpload = _ => Json(answer) };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        result.FailedStage.Should().Be(UploadAndPrintStage.Processing);
        handler.Requests.Should().NotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SendFileDeadline_FailsBeforeStart_WithoutStartCommand()
    {
        using var handler = new PclHandler { TakesFileStraight = false, HangOnSendFile = true };
        using var client = CreateClient(handler, new BackendTimeoutSettings { FileUploadTimeoutSeconds = 1 });

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        result.ErrorMessage.Should().Contain("timed out");
        handler.CommandCount.Should().Be(0);
    }

    [Fact]
    public async Task Dispatch_BuffersNonSeekableContent_SoContentLengthIsExact()
    {
        using var handler = new PclHandler();
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(
            DeviceUrl, "part.gcode", new NonSeekableStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.Accepted);
        handler.Requests[2].ContentLength.Should().Be(Gcode.Length);
        handler.Requests[2].Body.Should().Equal(Gcode);
    }

    [Theory]
    [MemberData(nameof(UploadRefusals))]
    public async Task UploadRefusal_FailsBeforeStart_WithoutStartCommand(HttpStatusCode status)
    {
        using var handler = new PclHandler { Upload = _ => Problem(status, "core.printer/FILE_NAME_TAKEN") };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        result.FailedStage.Should().Be(UploadAndPrintStage.Uploading);
        result.ErrorMessage.Should().Contain("core.printer/FILE_NAME_TAKEN");
        handler.CommandCount.Should().Be(0);
    }

    [Theory]
    [InlineData("""{"path":"usb/part.gcode","transfer":{"state":"failed","bytes_total":23,"bytes_sent":10}}""")]
    [InlineData("""{"path":"usb/part.gcode","transfer":{"state":"interrupted","bytes_total":23,"bytes_sent":23}}""")]
    [InlineData("""{"path":"usb/part.gcode","transfer":{"state":"sending","bytes_total":23,"bytes_sent":23}}""")]
    [InlineData("""{"path":"usb/part.gcode","transfer":{"state":"done","bytes_total":23,"bytes_sent":22}}""")]
    [InlineData("""{"path":"usb/part.gcode","transfer":{"state":"done","bytes_total":24,"bytes_sent":24}}""")]
    [InlineData("""{"path":"usb/part[1].gcode","transfer":{"state":"done","bytes_total":23,"bytes_sent":23}}""")]
    [InlineData("""{"path":"usb/part.gcode"}""")]
    [InlineData("""{"transfer":{"state":"done","bytes_total":23,"bytes_sent":23}}""")]
    [InlineData("not json")]
    public async Task UnverifiedTransfer_FailsBeforeStart_WithoutStartCommand(string body)
    {
        using var handler = new PclHandler { Upload = _ => Json(body) };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        result.FailedStage.Should().Be(UploadAndPrintStage.Processing);
        handler.CommandCount.Should().Be(0);
    }

    [Fact]
    public async Task TransferWarning_IsANote_NotAFailure()
    {
        using var handler = new PclHandler
        {
            Upload = _ => Json("""{"path":"/usb/part.gcode","transfer":{"state":"done","bytes_total":23,"bytes_sent":23,"warning":"cannot confirm"}}"""),
        };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.Accepted);
        result.BackendFileIdentity.Should().Be("usb/part.gcode");
    }

    [Fact]
    public async Task UploadTransportFailure_FailsBeforeStart_WithoutStartCommand()
    {
        using var handler = new PclHandler { Upload = _ => throw new HttpRequestException("synthetic") };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        handler.CommandCount.Should().Be(0);
    }

    [Fact]
    public async Task UnexpectedUploadException_Escapes_InsteadOfReleasingTheClaim()
    {
        using var handler = new PclHandler { Upload = _ => throw new InvalidOperationException("synthetic") };
        using var client = CreateClient(handler);

        Func<Task> act = async () => await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        await act.Should().ThrowAsync<InvalidOperationException>();
        handler.CommandCount.Should().Be(0);
    }

    [Fact]
    public async Task UploadDeadline_FailsBeforeStart_WithoutStartCommand()
    {
        using var handler = new PclHandler { HangOnUpload = true };
        using var client = CreateClient(handler, new BackendTimeoutSettings { FileUploadTimeoutSeconds = 1 });

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        result.ErrorMessage.Should().Contain("timed out");
        handler.CommandCount.Should().Be(0);
    }

    [Theory]
    [InlineData("""{"items":[{"mountpoint":"/internal","name":"internal","type":"INTERNAL","read_only":true}],"reported":true}""")]
    [InlineData("""{"items":[],"reported":false}""")]
    [InlineData("""{"items":[{"mountpoint":"/usb","name":"usb","type":"USB","free_space":10,"read_only":false}],"reported":true}""")]
    public async Task NoUsableStorage_FailsBeforeStart_WithoutUpload(string storages)
    {
        using var handler = new PclHandler { Storages = _ => Json(storages) };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        handler.Requests.Should().ContainSingle(r => r.Method == HttpMethod.Get);
        handler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task StorageListingFailure_FailsBeforeStart_WithoutUpload()
    {
        using var handler = new PclHandler { Storages = _ => Problem(HttpStatusCode.ServiceUnavailable, "core.server/BUSY") };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        handler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task OnlyNonUsbWritableStorage_IsUsed()
    {
        using var handler = new PclHandler
        {
            Storages = _ => Json("""{"items":[{"mountpoint":"/local","name":"local","type":"LOCAL","free_space":null,"read_only":false}],"reported":true}"""),
            UploadedPath = "local/part.gcode",
        };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.BackendFileIdentity.Should().Be("local/part.gcode");
        handler.Requests[2].Uri.Query.Should().Be("?path=local%2Fpart.gcode&replace=true");
    }

    [Theory]
    [MemberData(nameof(UncertainStartStatuses))]
    public async Task UncertainStartStatus_IsUnknown_AndNeverRetried(HttpStatusCode status)
    {
        using var handler = new PclHandler { Command = _ => Problem(status, "core.server/TIMEOUT") };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.Unknown);
        result.FailedStage.Should().Be(UploadAndPrintStage.StartingPrint);
        handler.CommandCount.Should().Be(1);
    }

    [Theory]
    [InlineData("""{"ok":false,"fault_code":"core.printer/TIMED_OUT"}""")]
    [InlineData("""{"ok":false,"fault_code":"core.printer/OUTCOME_UNKNOWN"}""")]
    [InlineData("""{"ok":false,"fault_code":"core.printer/SOMETHING_NEW","machine_reason":"link lost"}""")]
    [InlineData("""{"ok":false}""")]
    [InlineData("""{"ok":false,"fault_code":"extension.vendor/COMMAND_REFUSED"}""")]
    [InlineData("""{"ok":false,"pending":true,"fault_code":"core.printer/COMMAND_REFUSED"}""")]
    [InlineData("""{"ok":false,"duplicate":true}""")]
    [InlineData("{}")]
    [InlineData("not json")]
    public async Task UncertainStartAnswer_IsUnknown(string body)
    {
        using var handler = new PclHandler { Command = _ => Json(body) };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.Unknown);
        handler.CommandCount.Should().Be(1);
    }

    [Fact]
    public async Task StartTransportFailure_IsUnknown_AndNeverRetried()
    {
        using var handler = new PclHandler { Command = _ => throw new IOException("synthetic") };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.Unknown);
        handler.CommandCount.Should().Be(1);
    }

    [Fact]
    public async Task StartDeadline_IsUnknown()
    {
        using var handler = new PclHandler { HangOnCommand = true };
        using var client = CreateClient(handler, new BackendTimeoutSettings { PrintControlTimeoutSeconds = 1 });

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.Unknown);
        handler.CommandCount.Should().Be(1);
    }

    [Theory]
    [InlineData("""{"ok":false,"command_id":"cmd-1","fault_code":"core.printer/COMMAND_REFUSED","machine_reason":"not ready"}""")]
    [InlineData("""{"ok":false,"fault_code":"core.printer/COMMAND_REFUSED_WITHOUT_REASON"}""")]
    [InlineData("""{"ok":false,"fault_code":"core.printer/CAPABILITY_NOT_SUPPORTED"}""")]
    public async Task PrinterRefusal_IsRejected_OnlyForProvenRefusalCodes(string body)
    {
        using var handler = new PclHandler { Command = _ => Json(body) };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.Rejected);
        result.FailedStage.Should().Be(UploadAndPrintStage.StartingPrint);
        handler.CommandCount.Should().Be(1);
    }

    [Fact]
    public async Task ProvenRefusalWithStalledProblemBody_StaysRejected()
    {
        using var handler = new PclHandler
        {
            Command = _ =>
            {
                HttpResponseMessage response = new(HttpStatusCode.Conflict) { Content = new StreamContent(new StallingStream()) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/problem+json");
                return response;
            },
        };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.Rejected);
        result.ErrorMessage.Should().Contain("pcl_http_409");
    }

    [Fact]
    public async Task Dispatch_LeavesTheCallersStreamOpen()
    {
        using var handler = new PclHandler();
        using var client = CreateClient(handler);
        using var content = new MemoryStream(Gcode);

        await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", content);

        content.CanRead.Should().BeTrue();
    }

    [Fact]
    public void JobIdentity_UsesThePrinterPath_NotTheDisplayName()
    {
        var job = new PclJob
        {
            Id = "11111111-0000-4000-8000-000000000001",
            Path = "/usb/part.bgcode",
            DisplayName = "Benchy",
            State = "PRINTING",
            Started = DateTimeOffset.UtcNow.AddMinutes(-5),
        };
        var state = new Dictionary<string, JsonElement> { ["/state"] = JsonSerializer.SerializeToElement("PRINTING") };

        PrinterCompositeStatus status = PrusaConnectLocalStateMapper.MapComposite(true, state, job, null);
        var history = PrusaConnectLocalClient.MapHistoryJob(new Uri(Origin), Guid.Parse(DeviceId), job);

        status.JobName.Should().Be("Benchy");
        status.JobFileName.Should().Be("part.bgcode");
        history!.Filename.Should().Be("part.bgcode");

        var aliased = new PclJob { Path = "/usb/PARTLO~1.BGC", DisplayName = "part long name.bgcode" };
        PrusaConnectLocalStateMapper.JobFileName(aliased).Should().Be("part long name.bgcode");
    }

    [Fact]
    public async Task PrinterRefusal_ReportsFaultCodeAndReason()
    {
        using var handler = new PclHandler
        {
            Command = _ => Json("""{"ok":false,"command_id":"cmd-1","fault_code":"core.printer/COMMAND_REFUSED","machine_reason":"not ready"}"""),
        };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.Rejected);
        result.FailedStage.Should().Be(UploadAndPrintStage.StartingPrint);
        result.ErrorMessage.Should().Contain("core.printer/COMMAND_REFUSED").And.Contain("not ready");
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task ServerValidationRefusal_IsRejected(HttpStatusCode status)
    {
        using var handler = new PclHandler { Command = _ => Problem(status, "core.printer/NOT_CONNECTED") };
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.Rejected);
        handler.CommandCount.Should().Be(1);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" part.gcode")]
    [InlineData("part.gcode ")]
    [InlineData("part.")]
    [InlineData("dir/part.gcode")]
    [InlineData("part\u0001.gcode")]
    public async Task InvalidFileName_FailsBeforeStart_WithoutAnyRequest(string fileName)
    {
        using var handler = new PclHandler();
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(DeviceUrl, fileName, new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task InvalidDeviceUrl_FailsBeforeStart_WithoutAnyRequest()
    {
        using var handler = new PclHandler();
        using var client = CreateClient(handler);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(Origin, "part.gcode", new MemoryStream(Gcode));

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void Plugin_AdvertisesTelemetryCadence_SoFreshnessGatesCanPass()
    {
        var plugin = new PrusaConnectLocalBackendPlugin();
        var registry = new BackendPluginRegistry();
        registry.Register(plugin);

        var policy = new PrinterTelemetryFreshnessPolicy(registry);

        policy.TryGetMaximumObservationAge((int)PrinterBackend.PrusaConnectLocal, out TimeSpan maximum).Should().BeTrue();
        maximum.Should().Be(TimeSpan.FromSeconds(60));
        maximum.Should().BeGreaterThan(plugin.TelemetryCadence.ExpectedUpdateInterval);
    }

    [Fact]
    public void Client_ExposesDispatch_ButNoStandaloneUploadOrStart()
    {
        Type[] interfaces = typeof(PrusaConnectLocalClient).GetInterfaces();

        interfaces.Should().Contain(typeof(ISupportsUploadAndPrint));
        interfaces.Should().NotContain([typeof(ISupportsFileUpload), typeof(ISupportsStartPrint)]);
    }

    private static PrusaConnectLocalClient CreateClient(HttpMessageHandler handler, BackendTimeoutSettings? timeouts = null) =>
        new(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true, timeouts);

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

    private sealed record RecordedRequest(
        HttpMethod Method,
        Uri Uri,
        AuthenticationHeaderValue? Authorization,
        string? ContentType,
        long? ContentLength,
        byte[] Body);

    private sealed class SynchronousProgress(List<UploadAndPrintStage> stages) : IProgress<UploadAndPrintStage>
    {
        public void Report(UploadAndPrintStage value) => stages.Add(value);
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NonSeekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }

    /// <summary>Emulates the storages, upload and command routes of one device.</summary>
    private sealed class PclHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? Storages { get; init; }

        public Func<HttpRequestMessage, HttpResponseMessage>? Upload { get; init; }

        public Func<HttpRequestMessage, HttpResponseMessage>? Command { get; init; }

        public Func<HttpRequestMessage, HttpResponseMessage>? StagingUpload { get; init; }

        public Func<HttpRequestMessage, HttpResponseMessage>? SendFile { get; init; }

        public Func<HttpRequestMessage, HttpResponseMessage>? ServerStorageList { get; init; }

        public Func<HttpRequestMessage, HttpResponseMessage>? Device { get; init; }

        public bool HangOnSendFile { get; init; }

        public bool TakesFileStraight { get; init; } = true;

        public string ServerStoragesJson { get; init; } =
            """{"items":[{"name":"archive","write":true,"allowed_extensions":[".stl"]},{"name":"local","write":true,"allowed_extensions":[".gcode",".bgcode"]}]}""";

        public string UploadedPath { get; init; } = "usb/part.gcode";

        public bool HangOnUpload { get; init; }

        public bool HangOnCommand { get; init; }

        public List<RecordedRequest> Requests { get; } = [];

        public int CommandCount => Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == DevicePath + "/commands");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!,
                request.Headers.Authorization,
                request.Content?.Headers.ContentType?.MediaType,
                request.Content?.Headers.ContentLength,
                body));

            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == DevicePath)
            {
                if (Device is not null)
                {
                    return Device(request);
                }

                string capabilities = TakesFileStraight
                    ? """["core.feature.file_upload","core.feature.file_upload_sequential","core.command.start_print"]"""
                    : """["core.feature.file_upload","core.command.start_print"]""";
                return Json($$"""{"id":"{{DeviceId}}","kind":"prusa.xbuddy","capabilities":{{capabilities}}}""");
            }

            if (request.Method == HttpMethod.Get && path == "/api/v1/storages")
            {
                return ServerStorageList?.Invoke(request) ?? Json(ServerStoragesJson);
            }

            if (request.Method == HttpMethod.Put && path.StartsWith("/api/v1/storages/", StringComparison.Ordinal))
            {
                return StagingUpload?.Invoke(request) ?? Json(
                    $$"""{"bytes":{{body.Length}},"path":".incoming/01J0/part.gcode","sha256":"00"}""");
            }

            if (request.Method == HttpMethod.Post && path == DevicePath + "/files")
            {
                if (HangOnSendFile)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                return SendFile?.Invoke(request) ?? Json(
                    $$$"""{"path":"{{{UploadedPath}}}","transfer":{"transfer_id":"t-2","state":"done","bytes_total":{{{Gcode.Length}}},"bytes_sent":{{{Gcode.Length}}}}}""");
            }

            if (request.Method == HttpMethod.Get && path == DevicePath + "/storages")
            {
                return Storages?.Invoke(request) ?? Json(StoragesJson);
            }

            if (request.Method == HttpMethod.Put && path == DevicePath + "/files/content")
            {
                if (HangOnUpload)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                string landed = request.RequestUri.Query.Contains("part.bgcode", StringComparison.Ordinal)
                    ? "usb/part.bgcode"
                    : UploadedPath;
                return Upload?.Invoke(request) ?? Json(
                    $$$"""{"path":"{{{landed}}}","transfer":{"transfer_id":"t-1","state":"done","bytes_total":{{{body.Length}}},"bytes_sent":{{{body.Length}}}}}""");
            }

            if (request.Method == HttpMethod.Post && path == DevicePath + "/commands")
            {
                if (HangOnCommand)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                return Command?.Invoke(request) ?? Json("""{"ok":true,"command_id":"cmd-1"}""");
            }

            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        }
    }
}
