// <copyright file="PrusaConnectLocalCameraTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Farm.Backend.Plugin.PrusaConnectLocal;
using Farm.Infrastructure.Domain;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>
/// Contract tests for Prusa Connect Local camera discovery and snapshots. All fixtures are synthetic.
/// </summary>
public sealed class PrusaConnectLocalCameraTests
{
    private const string DeviceId = "11111111-2222-4333-8444-555555555555";
    private const string OtherDeviceId = "66666666-7777-4888-9999-aaaaaaaaaaaa";
    private const string Origin = "http://192.0.2.10:8080/";
    private const string DeviceUrl = Origin + "api/v1/devices/" + DeviceId;

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];

    private static readonly PrinterCredential Credential = new() { ApiKey = "synthetic-token" };

    private static readonly string CameraListJson = $$"""
        {"items":[
          {"device_id":"{{DeviceId}}","name":"Bed cam/1","type":"usb","formats":["jpeg"],"snapshot":true,
           "stream":true,"watch":false,"serving":true,"min_interval_ms":1000,
           "url":"rtsp://user:secret@192.0.2.50/stream"},
          {"device_id":"{{DeviceId}}","name":"Idle cam","type":"usb","snapshot":true,"serving":false},
          {"device_id":"{{DeviceId}}","name":"Watch only","type":"webrtc","snapshot":false,"watch":true,"serving":true},
          {"device_id":"{{OtherDeviceId}}","name":"Foreign cam","snapshot":true,"serving":true},
          {"name":"Unowned cam","snapshot":true,"serving":true},
          {"device_id":"{{DeviceId}}","name":"..","snapshot":true,"serving":true},
          {"device_id":"{{DeviceId}}","name":"Bed cam/1","snapshot":false,"serving":false}
        ]}
        """;

    [Fact]
    public async Task ListCamerasAsync_KeepsOnlyValidCamerasOwnedByTheDevice()
    {
        using var handler = new RecordingHandler(_ => Json(CameraListJson));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraListResult result = await client.ListCamerasAsync(DeviceUrl, Credential);

        result.Status.Should().Be(PrusaConnectLocalCameraListStatus.Available);
        result.Cameras.Select(c => c.Name).Should().Equal("Bed cam/1", "Idle cam", "Watch only");
        result.Cameras[0].Should().Be(new PrusaConnectLocalCameraSummary("Bed cam/1", "usb", true, true, false, true, 1000));
        result.Cameras[2].SupportsWebRtc.Should().BeTrue();
        result.Cameras[2].SupportsSnapshot.Should().BeFalse();
        result.ToString().Should().NotContain("secret").And.NotContain("rtsp");

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Get);
        handler.Requests[0].Uri.AbsoluteUri.Should().Be($"{Origin}api/v1/cameras?device={DeviceId}");
        handler.Requests[0].Authorization.Should().Be(new AuthenticationHeaderValue("Bearer", "synthetic-token"));
    }

    [Fact]
    public async Task ListCamerasAsync_OversizedMinInterval_IsClampedInsteadOfFailingTheList()
    {
        string json = $$"""{"items":[{"device_id":"{{DeviceId}}","name":"cam","snapshot":true,"min_interval_ms":99999999999}]}""";
        using var handler = new RecordingHandler(_ => Json(json));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraListResult result = await client.ListCamerasAsync(DeviceUrl, Credential);

        result.Status.Should().Be(PrusaConnectLocalCameraListStatus.Available);
        result.Cameras.Should().ContainSingle().Which.MinIntervalMs.Should().Be(int.MaxValue);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, PrusaConnectLocalCameraListStatus.ModuleUnavailable)]
    [InlineData(HttpStatusCode.Unauthorized, PrusaConnectLocalCameraListStatus.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError, PrusaConnectLocalCameraListStatus.Unreachable)]
    [InlineData(HttpStatusCode.UnprocessableEntity, PrusaConnectLocalCameraListStatus.Failed)]
    public async Task ListCamerasAsync_MapsFailuresToStatusWithoutCameras(
        HttpStatusCode status,
        PrusaConnectLocalCameraListStatus expected)
    {
        using var handler = new RecordingHandler(_ => Problem(status));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraListResult result = await client.ListCamerasAsync(DeviceUrl, Credential);

        result.Status.Should().Be(expected);
        result.Cameras.Should().BeEmpty();
    }

    [Fact]
    public async Task ListCamerasAsync_EmptyList_IsAvailableWithNoCameras()
    {
        using var handler = new RecordingHandler(_ => Json("""{"items":[]}"""));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraListResult result = await client.ListCamerasAsync(DeviceUrl, credential: null);

        result.Status.Should().Be(PrusaConnectLocalCameraListStatus.Available);
        result.Cameras.Should().BeEmpty();
        handler.Requests[0].Authorization.Should().BeNull();
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_ListedCamera_ReturnsJpegFromEscapedSnapshotPath()
    {
        using var handler = new RecordingHandler(request => Route(request, _ => JpegResponse(Jpeg)));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraSnapshotResult result = await client.GetCameraSnapshotAsync(DeviceUrl, "Bed cam/1", Credential);

        result.Status.Should().Be(PrusaConnectLocalCameraSnapshotStatus.Image);
        result.Content.Should().Equal(Jpeg);
        handler.Requests.Should().HaveCount(2);
        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
        handler.Requests.Should().OnlyContain(r => r.Authorization!.Parameter == "synthetic-token");
        handler.Requests[1].Uri.AbsoluteUri.Should().Be($"{Origin}api/v1/cameras/Bed%20cam%2F1/snapshot");
    }

    [Theory]
    [InlineData("Foreign cam")]
    [InlineData("Unknown cam")]
    [InlineData("bed cam/1")]
    public async Task GetCameraSnapshotAsync_CameraNotAssociatedWithDevice_IsNotFoundWithoutSnapshotRequest(string name)
    {
        using var handler = new RecordingHandler(request => Route(request, _ => JpegResponse(Jpeg)));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraSnapshotResult result = await client.GetCameraSnapshotAsync(DeviceUrl, name, Credential);

        result.Status.Should().Be(PrusaConnectLocalCameraSnapshotStatus.NotFound);
        result.Content.Should().BeNull();
        handler.Requests.Should().OnlyContain(r => !r.Uri.AbsolutePath.EndsWith("/snapshot", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData(" padded")]
    [InlineData("line\nbreak")]
    public async Task GetCameraSnapshotAsync_InvalidName_IsNotFoundWithoutAnyRequest(string name)
    {
        using var handler = new RecordingHandler(_ => throw new InvalidOperationException("No request expected."));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraSnapshotResult result = await client.GetCameraSnapshotAsync(DeviceUrl, name, Credential);

        result.Status.Should().Be(PrusaConnectLocalCameraSnapshotStatus.NotFound);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_CameraWithoutSnapshots_IsUnsupportedWithoutSnapshotRequest()
    {
        using var handler = new RecordingHandler(request => Route(request, _ => JpegResponse(Jpeg)));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraSnapshotResult result = await client.GetCameraSnapshotAsync(DeviceUrl, "Watch only", Credential);

        result.Status.Should().Be(PrusaConnectLocalCameraSnapshotStatus.Unsupported);
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_CameraModuleMissing_IsModuleUnavailable()
    {
        using var handler = new RecordingHandler(_ => Problem(HttpStatusCode.NotFound));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraSnapshotResult result = await client.GetCameraSnapshotAsync(DeviceUrl, "Bed cam/1", Credential);

        result.Status.Should().Be(PrusaConnectLocalCameraSnapshotStatus.ModuleUnavailable);
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, PrusaConnectLocalCameraSnapshotStatus.NoFrameYet)]
    [InlineData(HttpStatusCode.BadGateway, PrusaConnectLocalCameraSnapshotStatus.Unreachable)]
    [InlineData(HttpStatusCode.Unauthorized, PrusaConnectLocalCameraSnapshotStatus.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound, PrusaConnectLocalCameraSnapshotStatus.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity, PrusaConnectLocalCameraSnapshotStatus.Unsupported)]
    [InlineData(HttpStatusCode.Accepted, PrusaConnectLocalCameraSnapshotStatus.Failed)]
    public async Task GetCameraSnapshotAsync_MapsSnapshotResponses(
        HttpStatusCode status,
        PrusaConnectLocalCameraSnapshotStatus expected)
    {
        using var handler = new RecordingHandler(request => Route(
            request,
            _ => status == HttpStatusCode.NoContent ? new HttpResponseMessage(status) : Problem(status)));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraSnapshotResult result = await client.GetCameraSnapshotAsync(DeviceUrl, "Bed cam/1", Credential);

        result.Status.Should().Be(expected);
        result.Content.Should().BeNull();
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_NonJpegContentType_Fails()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        using var handler = new RecordingHandler(request => Route(request, _ => Image(png, "image/png")));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraSnapshotResult result = await client.GetCameraSnapshotAsync(DeviceUrl, "Bed cam/1", Credential);

        result.Status.Should().Be(PrusaConnectLocalCameraSnapshotStatus.Failed);
        result.Content.Should().BeNull();
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_JpegTypeWithoutJpegSignature_Fails()
    {
        using var handler = new RecordingHandler(request => Route(request, _ => JpegResponse("<html>"u8.ToArray())));
        using var client = CreateClient(handler);

        PrusaConnectLocalCameraSnapshotResult result = await client.GetCameraSnapshotAsync(DeviceUrl, "Bed cam/1", Credential);

        result.Status.Should().Be(PrusaConnectLocalCameraSnapshotStatus.Failed);
    }

    [Fact]
    public async Task GetTriggeredCameraSnapshotAsync_PrefersServingSnapshotCamera()
    {
        const string list = $$"""
            {"items":[
              {"device_id":"{{DeviceId}}","name":"A idle","snapshot":true,"serving":false},
              {"device_id":"{{DeviceId}}","name":"B watch","snapshot":false,"serving":true},
              {"device_id":"{{DeviceId}}","name":"C live","snapshot":true,"serving":true}
            ]}
            """;
        using var handler = new RecordingHandler(request => Route(request, _ => JpegResponse(Jpeg), list));
        using var client = CreateClient(handler);

        byte[]? image = await client.GetTriggeredCameraSnapshotAsync(DeviceUrl, Credential);

        image.Should().Equal(Jpeg);
        handler.Requests[^1].Uri.AbsoluteUri.Should().Be($"{Origin}api/v1/cameras/C%20live/snapshot");
    }

    [Theory]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"items":[{"device_id":"66666666-7777-4888-9999-aaaaaaaaaaaa","name":"Foreign","snapshot":true}]}""")]
    public async Task GetTriggeredCameraSnapshotAsync_NoUsableCamera_ReturnsNullWithoutSnapshotRequest(string list)
    {
        using var handler = new RecordingHandler(request => Route(request, _ => JpegResponse(Jpeg), list));
        using var client = CreateClient(handler);

        byte[]? image = await client.GetTriggeredCameraSnapshotAsync(DeviceUrl, Credential);

        image.Should().BeNull();
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task GetTriggeredCameraSnapshotAsync_ModuleMissingOrInvalidUrl_ReturnsNull()
    {
        using var handler = new RecordingHandler(_ => Problem(HttpStatusCode.NotFound));
        using var client = CreateClient(handler);

        (await client.GetTriggeredCameraSnapshotAsync(DeviceUrl, Credential)).Should().BeNull();
        (await client.GetTriggeredCameraSnapshotAsync("http://192.0.2.10:8080/not-a-device", Credential)).Should().BeNull();
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public void CameraProfile_StoresNoUrlsAndTriggersOnlyWithoutConfiguredSnapshot()
    {
        using var handler = new RecordingHandler(_ => throw new InvalidOperationException("No request expected."));
        using var client = CreateClient(handler);
        Printer printer = new() { Name = "synthetic", ServerUrl = DeviceUrl };

        client.GetDefaultCameraUrls(printer).Should().Be(((string?)null, (string?)null));
        client.ShouldTriggerSnapshot(printer, null).Should().BeTrue();
        client.ShouldTriggerSnapshot(printer, " ").Should().BeTrue();
        client.ShouldTriggerSnapshot(printer, "http://192.0.2.60/snapshot.jpg").Should().BeFalse();
    }

    private static PrusaConnectLocalClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true);

    private static HttpResponseMessage Route(
        HttpRequestMessage request,
        Func<HttpRequestMessage, HttpResponseMessage> snapshot,
        string? list = null) =>
        request.RequestUri!.AbsolutePath.EndsWith("/snapshot", StringComparison.Ordinal)
            ? snapshot(request)
            : Json(list ?? CameraListJson);

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage JpegResponse(byte[] content) => Image(content, "image/jpeg");

    private static HttpResponseMessage Image(byte[] content, string mediaType)
    {
        ByteArrayContent body = new(content);
        body.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
    }

    private static HttpResponseMessage Problem(HttpStatusCode status) =>
        new(status)
        {
            Content = new StringContent(
                $$"""{"type":"about:blank","title":"Synthetic problem","status":{{(int)status}}}""",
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
