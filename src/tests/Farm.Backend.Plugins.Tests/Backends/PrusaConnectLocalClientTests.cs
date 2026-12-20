// <copyright file="PrusaConnectLocalClientTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Farm.Backend.Plugin.PrusaConnectLocal;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.PrusaConnectLocal;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>
/// Contract tests for the read-only Prusa Connect Local client. All fixtures are synthetic.
/// </summary>
public sealed class PrusaConnectLocalClientTests
{
    private const string DeviceId = "11111111-2222-4333-8444-555555555555";
    private const string OtherDeviceId = "66666666-7777-4888-9999-aaaaaaaaaaaa";
    private const string JobId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    private const string Origin = "http://192.0.2.10:8080/";
    private const string DeviceUrl = Origin + "api/v1/devices/" + DeviceId;

    private const string IdleDeviceJson = """
        {"kind":"printer","id":"11111111-2222-4333-8444-555555555555","name":"Synthetic MK","vendor":"Prusa",
         "model":"MK3.5","firmware":"9.9.9","serial":"SYNTHETIC0001","connected":true,"capabilities":[],
         "state":{"/state":"IDLE","/temperature/bed":24.5,"/temperature/bed_target":0.0,
                  "/tools/0/nozzle_temp":25.5,"/tools/0/nozzle_target_temp":0,"/tool_count":1,
                  "/network/hostname":"synthetic.example.invalid"},
         "unexpected_key":{"nested":true}}
        """;

    [Fact]
    public async Task EveryClientOperation_OnlyIssuesGetRequests()
    {
        using var handler = new RecordingHandler(request => Route(request));
        using var client = CreateClient(handler);
        PrinterCredential credential = new() { ApiKey = "synthetic-token" };

        await client.GetCompositeStatusAsync(DeviceUrl);
        await client.GetPrinterInformationAsync(DeviceUrl, credential);
        await client.GetJobAsync(DeviceUrl, credential);
        await client.GetHistoryListAsync(DeviceUrl, credential: credential);
        await client.GetHistoryJobAsync(DeviceUrl, JobId, credential);
        await client.GetFileListAsync(DeviceUrl, credential);
        await client.TestConnectionAsync(DeviceUrl);
        await client.ListDevicesAsync(new Uri(Origin), credential);
        await client.DeleteHistoryJobAsync(DeviceUrl, JobId, credential);

        handler.Requests.Should().NotBeEmpty();
        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task DeleteHistoryJobAsync_ReturnsFalseWithoutSendingAnyRequest()
    {
        using var handler = new RecordingHandler(_ => throw new InvalidOperationException("No request expected."));
        using var client = CreateClient(handler);

        bool deleted = await client.DeleteHistoryJobAsync(DeviceUrl, JobId, new PrinterCredential { ApiKey = "t" });

        deleted.Should().BeFalse();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Requests_CarryBearerToken_OnlyWhenApiKeyIsSet()
    {
        using var handler = new RecordingHandler(request => Route(request));
        using var client = CreateClient(handler);

        await client.GetPrinterInformationAsync(DeviceUrl, new PrinterCredential { ApiKey = "synthetic-token" });
        await client.GetPrinterInformationAsync(DeviceUrl, new PrinterCredential { ApiKey = "  " });
        await client.GetPrinterInformationAsync(DeviceUrl);

        handler.Requests.Should().HaveCount(3);
        handler.Requests[0].Authorization.Should().Be(new AuthenticationHeaderValue("Bearer", "synthetic-token"));
        handler.Requests[1].Authorization.Should().BeNull();
        handler.Requests[2].Authorization.Should().BeNull();
    }

    [Fact]
    public async Task GetCompositeStatusAsync_ConnectedIdleDevice_MapsTelemetryAndOmitsNetworkData()
    {
        using var handler = new RecordingHandler(request => Route(request));
        using var client = CreateClient(handler);

        PrinterCompositeStatus status = await client.GetCompositeStatusAsync(DeviceUrl);

        status.IsOnline.Should().BeTrue();
        status.State.Should().Be("idle");
        status.BedTemp.Should().Be(24.5);
        status.HotendTemp.Should().Be(25.5);
        status.Progress.Should().BeNull();
        status.CameraStreamUrl.Should().BeNull();
        status.ToString().Should().NotContain("synthetic.example.invalid");
    }

    [Fact]
    public async Task GetCompositeStatusAsync_DisconnectedDevice_IsOfflineNotIdle()
    {
        const string disconnected = """
            {"kind":"printer","id":"11111111-2222-4333-8444-555555555555","connected":false,
             "state":{"/state":"IDLE"}}
            """;
        using var handler = new RecordingHandler(_ => Json(disconnected));
        using var client = CreateClient(handler);

        PrinterCompositeStatus status = await client.GetCompositeStatusAsync(DeviceUrl);

        status.IsOnline.Should().BeFalse();
        status.State.Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task GetCompositeStatusAsync_ServerFailure_IsOffline(HttpStatusCode status)
    {
        using var handler = new RecordingHandler(_ => Problem(status));
        using var client = CreateClient(handler);

        PrinterCompositeStatus result = await client.GetCompositeStatusAsync(DeviceUrl);

        result.IsOnline.Should().BeFalse();
        result.State.Should().BeNull();
    }

    [Fact]
    public async Task GetCompositeStatusAsync_TransportFailure_IsOffline()
    {
        using var handler = new RecordingHandler(_ => throw new HttpRequestException("synthetic"));
        using var client = CreateClient(handler);

        PrinterCompositeStatus result = await client.GetCompositeStatusAsync(DeviceUrl);

        result.IsOnline.Should().BeFalse();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Auth")]
    [InlineData(HttpStatusCode.Forbidden, "Auth")]
    [InlineData(HttpStatusCode.NotFound, "NotFound")]
    [InlineData(HttpStatusCode.BadGateway, "Unreachable")]
    [InlineData(HttpStatusCode.BadRequest, "Protocol")]
    public async Task ProblemResponses_AreTypedFailures(HttpStatusCode status, string expectedKind)
    {
        using var handler = new RecordingHandler(_ => Problem(status));
        using var client = CreateClient(handler);

        Func<Task> act = async () => await client.GetPrinterInformationAsync(DeviceUrl);

        PrusaConnectLocalApiException ex = (await act.Should().ThrowAsync<PrusaConnectLocalApiException>()).Which;
        ex.Kind.ToString().Should().Be(expectedKind);
        ex.StatusCode.Should().Be(status);
        ex.ProblemTitle.Should().Be("Synthetic problem");

        // Shared controllers translate HttpRequestException into 502 rather than a generic 500.
        ex.Should().BeAssignableTo<HttpRequestException>();
    }

    [Fact]
    public async Task GetHistoryListAsync_FollowsCursorUntilEmpty_AndMapsJobs()
    {
        const string page1 = """
            {"items":[{"id":"aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee","device_job_id":159,
              "device_id":"11111111-2222-4333-8444-555555555555","path":"/usb/SYNTH~1.GCO",
              "display_name":"synthetic part.gcode","state":"FINISHED","progress":100,
              "started":"2024-01-01T10:00:00Z","ended":"2024-01-01T11:00:00Z","outcome":"finished"}],
             "cursor":"next-1","limit":100}
            """;
        const string page2 = """
            {"items":[{"id":"bbbbbbbb-cccc-4ddd-8eee-ffffffffffff","device_job_id":"158",
              "device_id":"11111111-2222-4333-8444-555555555555","path":"/usb/other.gcode",
              "state":"STOPPED","started":"2023-12-31T10:00:00Z","ended":"2023-12-31T10:30:00Z","outcome":"stopped"},
              {"id":"cccccccc-dddd-4eee-8fff-000000000000","path":"/usb/nostart.gcode","state":"FINISHED"}],
             "cursor":"","limit":100}
            """;
        using var handler = new RecordingHandler(request =>
            request.RequestUri!.Query.Contains("cursor=next-1", StringComparison.Ordinal) ? Json(page2) : Json(page1));
        using var client = CreateClient(handler);

        HistoryListResponse? history = await client.GetHistoryListAsync(DeviceUrl);

        handler.Requests.Should().HaveCount(2);
        handler.Requests[1].Uri.Query.Should().Contain("cursor=next-1");
        history.Should().NotBeNull();
        history!.AuthorityEvidence.Should().BeNull("PCL history is not authoritative for queue reconciliation");
        history.Jobs.Should().HaveCount(2);

        HistoryJob first = history.Jobs[0];
        first.JobId.Should().Be(JobId);
        first.Filename.Should().Be("synthetic part.gcode");
        first.Status.Should().Be("completed");
        first.PrintDuration.Should().Be(3600);
        first.Metadata.Should().Contain("device_job_id", "159");
        history.Jobs[1].Status.Should().Be("cancelled");
        history.Jobs[1].Filename.Should().Be("other.gcode");
    }

    [Theory]
    [InlineData("exploded", "FINISHED", "2024-01-01T11:00:00Z", "unknown")]
    [InlineData(null, "SOMETHING_NEW", "2024-01-01T11:00:00Z", "unknown")]
    [InlineData(null, null, null, "unknown")]
    [InlineData("finished", "FINISHED", "2024-01-01T11:00:00Z", "completed")]
    [InlineData(null, "PRINTING", null, "in_progress")]
    public void MapHistoryStatus_UnknownVocabulary_IsExplicitUnknownNotPassedThrough(
        string? outcome, string? state, string? ended, string expected)
    {
        PclJob job = new()
        {
            Outcome = outcome,
            State = state,
            Ended = ended is null ? null : DateTimeOffset.Parse(ended, System.Globalization.CultureInfo.InvariantCulture),
        };

        PrusaConnectLocalClient.MapHistoryStatus(job).Should().Be(expected);
    }

    [Fact]
    public async Task GetHistoryJobAsync_JobOfAnotherDevice_IsNotReturned()
    {
        string json = $$"""
            {"id":"{{JobId}}","device_id":"{{OtherDeviceId}}","path":"/usb/a.gcode","state":"FINISHED",
             "started":"2024-01-01T10:00:00Z","outcome":"finished"}
            """;
        using var handler = new RecordingHandler(_ => Json(json));
        using var client = CreateClient(handler);

        HistoryJob? job = await client.GetHistoryJobAsync(DeviceUrl, JobId);

        job.Should().BeNull();
    }

    [Fact]
    public async Task GetFileListAsync_RecursesFoldersSkipsNonPrintableAndNeverRefreshes()
    {
        using var handler = new RecordingHandler(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            string query = Uri.UnescapeDataString(request.RequestUri.Query);
            if (path.EndsWith("/storages", StringComparison.Ordinal))
            {
                return Json("""{"items":[{"mountpoint":"/usb","name":"usb","type":"USB","read_only":false}],"reported":true}""");
            }

            return query == "?path=/usb"
                ? Json("""
                    {"directory":{},"stale":true,"items":[
                      {"path":"usb/sub","name":"sub","folder":true},
                      {"path":"usb/SYNTH~1.GCO","name":"SYNTH~1.GCO","display_name":"synthetic part.gcode","folder":false,"size":1234,"modified":"2024-01-01T00:00:00Z"},
                      {"path":"usb/firmware.bbf","name":"firmware.bbf","folder":false,"size":10}]}
                    """)
                : Json("""
                    {"items":[{"path":"usb/sub/nested.bgcode","name":"nested.bgcode","folder":false,"size":5}],"stale":false}
                    """);
        });
        using var client = CreateClient(handler);

        List<PrinterFileInfo> files = await client.GetFileListAsync(DeviceUrl);

        files.Select(f => f.Path).Should().BeEquivalentTo(["usb/SYNTH~1.GCO", "usb/sub/nested.bgcode"]);
        files[0].Name.Should().Be("synthetic part.gcode");
        files[0].Size.Should().Be(1234);
        handler.Requests.Should().HaveCount(3);
        handler.Requests.Should().OnlyContain(r => !r.Uri.Query.Contains("refresh", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ListDevicesAsync_PaginatesByOffsetAndBuildsDeviceUrls()
    {
        using var handler = new RecordingHandler(request =>
            request.RequestUri!.Query.Contains("offset=0", StringComparison.Ordinal)
                ? Json($$"""{"items":[{"kind":"printer","id":"{{DeviceId}}","name":"A","model":"MK4","serial":"SYNTHETIC0001","connected":true}],"total":2,"limit":1,"offset":0}""")
                : Json($$"""{"items":[{"kind":"printer","id":"{{OtherDeviceId}}","name":"B","connected":false}],"total":2,"limit":1,"offset":1}"""));
        using var client = CreateClient(handler);

        PrusaConnectLocalDeviceList list = await client.ListDevicesAsync(new Uri(Origin));
        IReadOnlyList<PrusaConnectLocalDeviceSummary> devices = list.Devices;

        handler.Requests.Should().HaveCount(2);
        list.Completeness.Should().Be(PrusaConnectLocalListingCompleteness.Complete);
        devices.Should().HaveCount(2);
        devices[0].DeviceUrl.Should().Be(DeviceUrl);
        devices[0].Serial.Should().Be("SYNTHETIC0001");
        devices[1].Connected.Should().BeFalse();
    }

    [Fact]
    public async Task ListDevicesAsync_NonPrinterItems_AreSkippedWithoutBreakingCompleteness()
    {
        using var handler = new RecordingHandler(_ => Json(
            $$"""{"items":[{"kind":"printer","id":"{{DeviceId}}"},{"kind":"camera","id":"not-a-uuid"}],"total":2}"""));
        using var client = CreateClient(handler);

        PrusaConnectLocalDeviceList list = await client.ListDevicesAsync(new Uri(Origin));

        list.Completeness.Should().Be(PrusaConnectLocalListingCompleteness.Complete);
        list.Devices.Should().ContainSingle().Which.DeviceId.Should().Be(Guid.Parse(DeviceId));
    }

    [Theory]
    [InlineData("\"not-a-uuid\"")]
    [InlineData("\"00000000-0000-0000-0000-000000000000\"")]
    [InlineData("null")]
    public async Task ListDevicesAsync_PrinterWithUnreadableId_IsInconsistent(string idJson)
    {
        using var handler = new RecordingHandler(_ => Json(
            $$"""{"items":[{"kind":"printer","id":"{{DeviceId}}"},{"kind":"printer","id":{{idJson}}}],"total":2}"""));
        using var client = CreateClient(handler);

        PrusaConnectLocalDeviceList list = await client.ListDevicesAsync(new Uri(Origin));

        list.Completeness.Should().Be(PrusaConnectLocalListingCompleteness.Inconsistent);
        list.Devices.Should().ContainSingle();
    }

    [Fact]
    public async Task ListDevicesAsync_EmptyListingWithZeroTotal_IsComplete()
    {
        using var handler = new RecordingHandler(_ => Json("""{"items":[],"total":0}"""));
        using var client = CreateClient(handler);

        PrusaConnectLocalDeviceList list = await client.ListDevicesAsync(new Uri(Origin));

        list.Devices.Should().BeEmpty();
        list.Completeness.Should().Be(PrusaConnectLocalListingCompleteness.Complete);
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"items":[{"kind":"printer","id":"11111111-2222-4333-8444-555555555555"}]}""")]
    public async Task ListDevicesAsync_TotalNotReported_IsNotComplete(string page)
    {
        using var handler = new RecordingHandler(_ => Json(page));
        using var client = CreateClient(handler);

        PrusaConnectLocalDeviceList list = await client.ListDevicesAsync(new Uri(Origin));

        list.Completeness.Should().Be(PrusaConnectLocalListingCompleteness.TotalNotReported);
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ListDevicesAsync_PageCapReachedBeforeTotal_IsNotComplete()
    {
        using var handler = new RecordingHandler(request =>
        {
            int offset = OffsetOf(request);
            return Json($$"""{"items":[{"kind":"printer","id":"{{SyntheticDeviceId(offset + 1)}}"}],"total":5000}""");
        });
        using var client = CreateClient(handler);

        PrusaConnectLocalDeviceList list = await client.ListDevicesAsync(new Uri(Origin));

        list.Completeness.Should().Be(PrusaConnectLocalListingCompleteness.PageLimitReached);
        list.Devices.Should().HaveCount(PrusaConnectLocalClient.MaxDevicePages);
        handler.Requests.Should().HaveCount(PrusaConnectLocalClient.MaxDevicePages);
    }

    [Fact]
    public async Task ListDevicesAsync_EmptyPageBeforeTotal_IsNotComplete()
    {
        using var handler = new RecordingHandler(request => OffsetOf(request) == 0
            ? Json($$"""{"items":[{"kind":"printer","id":"{{DeviceId}}"}],"total":3}""")
            : Json("""{"items":[],"total":3}"""));
        using var client = CreateClient(handler);

        PrusaConnectLocalDeviceList list = await client.ListDevicesAsync(new Uri(Origin));

        list.Completeness.Should().Be(PrusaConnectLocalListingCompleteness.EndedBeforeTotal);
        list.Devices.Should().ContainSingle();
        handler.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(2, 3, false)]
    [InlineData(-1, -1, false)]
    [InlineData(2, 2, true)]
    public async Task ListDevicesAsync_ShiftingTotalOrRepeatedDevice_IsInconsistent(int firstTotal, int secondTotal, bool repeatDevice)
    {
        string secondId = repeatDevice ? DeviceId : OtherDeviceId;
        using var handler = new RecordingHandler(request => OffsetOf(request) == 0
            ? Json($$"""{"items":[{"kind":"printer","id":"{{DeviceId}}"}],"total":{{firstTotal}}}""")
            : Json($$"""{"items":[{"kind":"printer","id":"{{secondId}}"}],"total":{{secondTotal}}}"""));
        using var client = CreateClient(handler);

        PrusaConnectLocalDeviceList list = await client.ListDevicesAsync(new Uri(Origin));

        list.Completeness.Should().Be(PrusaConnectLocalListingCompleteness.Inconsistent);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ListDevicesAsync_MoreItemsThanReportedTotal_IsInconsistent(int total)
    {
        using var handler = new RecordingHandler(_ => Json(
            $$"""{"items":[{"kind":"printer","id":"{{DeviceId}}"},{"kind":"printer","id":"{{OtherDeviceId}}"}],"total":{{total}}}"""));
        using var client = CreateClient(handler);

        PrusaConnectLocalDeviceList list = await client.ListDevicesAsync(new Uri(Origin));

        list.Completeness.Should().Be(PrusaConnectLocalListingCompleteness.Inconsistent);
        list.Devices.Should().HaveCount(2);
    }

    [Fact]
    public async Task DeviceDirectory_EnumeratesOverEmulatedTransportWithBearerKey()
    {
        using var handler = new RecordingHandler(_ =>
            Json($$"""{"items":[{"kind":"printer","id":"{{DeviceId}}","name":"A","model":"MK4","serial":"SYNTHETIC0001","firmware":"6.2.0","connected":true}],"total":1}"""));
        using var client = CreateClient(handler);
        var directory = new PrusaConnectLocalDeviceDirectory(client);

        Farm.Infrastructure.Services.PrusaConnectLocal.PrusaConnectLocalDeviceListing listing =
            await directory.ListDevicesAsync(new Uri(Origin), "synthetic-token", CancellationToken.None);

        listing.IsComplete.Should().BeTrue();
        listing.Devices.Should().ContainSingle().Which.Should().Be(
            new Farm.Infrastructure.Services.PrusaConnectLocal.PrusaConnectLocalDeviceInfo(
                Guid.Parse(DeviceId), "A", "MK4", "SYNTHETIC0001", "6.2.0", true));
        handler.Requests.Should().ContainSingle().Which.Method.Should().Be(HttpMethod.Get);
        handler.Requests[0].Authorization.Should().Be(new AuthenticationHeaderValue("Bearer", "synthetic-token"));
    }

    [Fact]
    public async Task DeviceDirectory_PropagatesServerFailures()
    {
        using var handler = new RecordingHandler(_ => Problem(HttpStatusCode.Unauthorized));
        using var client = CreateClient(handler);
        var directory = new PrusaConnectLocalDeviceDirectory(client);

        Func<Task> act = async () => await directory.ListDevicesAsync(new Uri(Origin), null, CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
        handler.Requests[0].Authorization.Should().BeNull();
    }

    [Fact]
    public async Task GetPrinterInformationAsync_ReportsDeviceSerial()
    {
        using var handler = new RecordingHandler(request => Route(request));
        using var client = CreateClient(handler);

        StandardPrinterInfo info = await client.GetPrinterInformationAsync(DeviceUrl);

        info.Serial.Should().Be("SYNTHETIC0001");
    }

    [Fact]
    public async Task GetCurrentJobThumbnailAsync_RejectsUrlsOutsideDeviceThumbnailEndpoint()
    {
        using var handler = new RecordingHandler(_ => throw new InvalidOperationException("No request expected."));
        using var client = CreateClient(handler);

        HistoryThumbnailContent? crossOrigin = await client.GetCurrentJobThumbnailAsync(
            DeviceUrl, $"http://192.0.2.99:8080/api/v1/devices/{DeviceId}/files/thumbnail?path=usb%2Fa.gcode");
        HistoryThumbnailContent? otherDevice = await client.GetCurrentJobThumbnailAsync(
            DeviceUrl, $"{Origin}api/v1/devices/{OtherDeviceId}/files/thumbnail?path=usb%2Fa.gcode");

        crossOrigin.Should().BeNull();
        otherDevice.Should().BeNull();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task GetCurrentJobThumbnailAsync_ValidatesImageSignature()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        bool spoof = false;
        using var handler = new RecordingHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(spoof ? Encoding.ASCII.GetBytes("<html>") : png),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        using var client = CreateClient(handler);
        string url = $"{Origin}api/v1/devices/{DeviceId}/files/thumbnail?path=usb%2Fa.gcode";

        HistoryThumbnailContent? ok = await client.GetCurrentJobThumbnailAsync(DeviceUrl, url);
        spoof = true;
        Func<Task> act = async () => await client.GetCurrentJobThumbnailAsync(DeviceUrl, url);

        ok.Should().NotBeNull();
        ok!.ContentType.Should().Be("image/png");
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public void ControlCapabilities_AreAllDisabled()
    {
        using var handler = new RecordingHandler(_ => Json("{}"));
        using var client = CreateClient(handler);

        IEnumerable<bool> flags = typeof(PrinterControlCapabilities).GetProperties()
            .Where(p => p.PropertyType == typeof(bool))
            .Select(p => (bool)p.GetValue(client.ControlCapabilities)!);

        flags.Should().NotBeEmpty().And.OnlyContain(flag => !flag);
    }

    [Fact]
    public void Client_DoesNotImplementAnyMutatingCapability()
    {
        Type[] interfaces = typeof(PrusaConnectLocalClient).GetInterfaces();

        interfaces.Should().NotContain(
            [
                typeof(ISupportsFileUpload),
                typeof(ISupportsFileDelete),
                typeof(ISupportsGcodeExecution),
                typeof(ISupportsTemperatureControl),
                typeof(ISupportsMovement),
                typeof(ISupportsFileInventory),
                typeof(ISupportsPrinterFileCopy),
            ]);
    }

    [Fact]
    public void Plugin_DeclaresBackendIdentity()
    {
        var plugin = new PrusaConnectLocalBackendPlugin();

        plugin.BackendType.Should().Be("prusaconnectlocal");
        plugin.DisplayName.Should().Be("Prusa Connect Local");
        plugin.ClientType.Should().Be<PrusaConnectLocalClient>();
        ((int)PrinterBackend.PrusaConnectLocal).Should().Be(6);
    }

    private static PrusaConnectLocalClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true);

    private static HttpResponseMessage Route(HttpRequestMessage request)
    {
        string path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/jobs", StringComparison.Ordinal))
        {
            return Json("""{"last":null}""");
        }

        if (path.EndsWith("/jobs/history", StringComparison.Ordinal))
        {
            return Json("""{"items":[],"cursor":""}""");
        }

        if (path.StartsWith("/api/v1/jobs/", StringComparison.Ordinal))
        {
            return Json($$"""{"id":"{{JobId}}","device_id":"{{DeviceId}}","started":"2024-01-01T00:00:00Z"}""");
        }

        if (path.EndsWith("/storages", StringComparison.Ordinal))
        {
            return Json("""{"items":[{"mountpoint":"/usb"}]}""");
        }

        if (path.EndsWith("/files", StringComparison.Ordinal))
        {
            return Json("""{"items":[]}""");
        }

        if (path == "/api/v1/devices")
        {
            return Json($$"""{"items":[{"kind":"printer","id":"{{DeviceId}}"}],"total":1}""");
        }

        return Json(IdleDeviceJson);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static int OffsetOf(HttpRequestMessage request) =>
        int.Parse(
            request.RequestUri!.Query.TrimStart('?').Split('&').Single(p => p.StartsWith("offset=", StringComparison.Ordinal))["offset=".Length..],
            System.Globalization.CultureInfo.InvariantCulture);

    private static string SyntheticDeviceId(int index) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{index:D8}-0000-4000-8000-000000000000");

    private static HttpResponseMessage Problem(HttpStatusCode status) =>
        new(status)
        {
            Content = new StringContent(
                $$"""{"type":"about:blank","title":"Synthetic problem","status":{{(int)status}},"detail":"synthetic detail"}""",
                Encoding.UTF8,
                "application/problem+json"),
        };

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, AuthenticationHeaderValue? Authorization);

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Authorization));
            return Task.FromResult(respond(request));
        }
    }
}
