using System.Net;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;

namespace Farm.Infrastructure.Tests.Services.Cameras;

/// <summary>
/// Unit tests for <see cref="Go2RtcService"/>.
/// </summary>
public class Go2RtcServiceTests : IDisposable
{
    private readonly List<HttpClient> _httpClientsToDispose = new();
    private readonly List<HttpResponseMessage> _responsesToDispose = new();

    public void Dispose()
    {
        foreach (HttpClient client in _httpClientsToDispose)
        {
            client.Dispose();
        }

        foreach (HttpResponseMessage response in _responsesToDispose)
        {
            response.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    private Go2RtcService CreateService(
        Go2RtcSettings? settings,
        HttpMessageHandler? httpHandler = null,
        Mock<ILogger<Go2RtcService>>? loggerMock = null)
    {
        var settingsService = new Mock<ISettingsService>(MockBehavior.Strict);
        settingsService.Setup(s => s.Get<Go2RtcSettings>()).Returns(settings!);

        var factory = new Mock<IHttpClientFactory>(MockBehavior.Loose);
        if (httpHandler is not null)
        {
            // disposeHandler: false — httpHandler may be a Strict-mode Moq mock with no
            // Dispose(bool) setup; disposing it via the HttpClient would throw.
            HttpClient httpClient = new(httpHandler, disposeHandler: false);
            _httpClientsToDispose.Add(httpClient);
            factory.Setup(f => f.CreateClient(It.IsAny<string>()))
                   .Returns(httpClient);
        }

        var logger = loggerMock ?? new Mock<ILogger<Go2RtcService>>(MockBehavior.Loose);

        return new Go2RtcService(settingsService.Object, factory.Object, logger.Object);
    }

    /// <summary>
    /// Captures every message logged through <paramref name="loggerMock"/> by formatting the
    /// log state the same way the default console/logging providers would.
    /// </summary>
    private static List<string> CaptureLoggedMessages(Mock<ILogger<Go2RtcService>> loggerMock)
    {
        var messages = new List<string>();
        loggerMock
            .Setup(l => l.Log(
                It.IsAny<LogLevel>(),
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(invocation =>
            {
                object state = invocation.Arguments[2];
                var formatter = invocation.Arguments[4];
                string message = (string)formatter.GetType()
                    .GetMethod("Invoke")!
                    .Invoke(formatter, new[] { state, invocation.Arguments[3] })!;
                messages.Add(message);
            }));
        return messages;
    }

    #region IsEnabled

    [Fact]
    public void IsEnabled_WhenEnabledAndBaseUrlSet_ReturnsTrue()
    {
        var service = CreateService(new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" });

        service.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void IsEnabled_WhenDisabled_ReturnsFalse()
    {
        var service = CreateService(new Go2RtcSettings { Enabled = false, BaseUrl = "http://go2rtc:1984" });

        service.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void IsEnabled_WhenBaseUrlEmpty_ReturnsFalse()
    {
        var service = CreateService(new Go2RtcSettings { Enabled = true, BaseUrl = string.Empty });

        service.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void IsEnabled_WhenBaseUrlWhitespace_ReturnsFalse()
    {
        var service = CreateService(new Go2RtcSettings { Enabled = true, BaseUrl = "   " });

        service.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void IsEnabled_WhenSettingsNull_ReturnsFalse()
    {
        var service = CreateService(settings: null);

        service.IsEnabled.Should().BeFalse();
    }

    #endregion

    #region GetSnapshotUrl

    [Fact]
    public void GetSnapshotUrl_WhenEnabled_ReturnsExpectedUrl()
    {
        var cameraId = Guid.NewGuid();
        var service = CreateService(new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" });

        string? url = service.GetSnapshotUrl(cameraId);

        url.Should().Be($"http://go2rtc:1984/api/frame.jpeg?src={cameraId}");
    }

    [Fact]
    public void GetSnapshotUrl_WhenDisabled_ReturnsNull()
    {
        var service = CreateService(new Go2RtcSettings { Enabled = false, BaseUrl = "http://go2rtc:1984" });

        service.GetSnapshotUrl(Guid.NewGuid()).Should().BeNull();
    }

    [Fact]
    public void GetSnapshotUrl_TrimsTrailingSlashFromBaseUrl()
    {
        var cameraId = Guid.NewGuid();
        var service = CreateService(new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984/" });

        string? url = service.GetSnapshotUrl(cameraId);

        url.Should().NotContain("//api/");
        url.Should().Be($"http://go2rtc:1984/api/frame.jpeg?src={cameraId}");
    }

    #endregion

    #region AddStreamAsync

    [Fact]
    public async Task AddStreamAsync_WhenEnabled_ReturnsSnapshotUrl()
    {
        var cameraId = Guid.NewGuid();
        var handler = CreateSuccessHandler();
        var service = CreateService(
            new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" },
            handler);

        RelayRegistration result = await service.AddStreamAsync(cameraId, "rtsp://cam:554/stream", CancellationToken.None);

        result.Should().Be(new RelayRegistration(true, $"http://go2rtc:1984/api/frame.jpeg?src={cameraId}"));
    }

    [Fact]
    public async Task AddStreamAsync_PatchesNamedStreamWithEncodedSourceInQuery()
    {
        var cameraId = Guid.NewGuid();
        const string source = "rtsp://viewer:pa%24s@cam.example:554/live?channel=1&subtype=0";
        HttpMethod? method = null;
        Uri? requestUri = null;
        bool hadBody = true;
        var handlerMock = new Mock<HttpMessageHandler>();
        HttpResponseMessage response = new(HttpStatusCode.OK);
        _responsesToDispose.Add(response);
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                method = request.Method;
                requestUri = request.RequestUri;
                hadBody = request.Content is not null;
            })
            .ReturnsAsync(response);
        var service = CreateService(
            new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" },
            handlerMock.Object);

        await service.AddStreamAsync(cameraId, source, CancellationToken.None);

        // go2rtc v1.9.8 reads the source from "src" (the body is ignored); PATCH keeps it in memory only.
        method.Should().Be(HttpMethod.Patch);
        requestUri!.AbsolutePath.Should().Be("/api/streams");
        System.Collections.Specialized.NameValueCollection query = System.Web.HttpUtility.ParseQueryString(requestUri.Query);
        query["name"].Should().Be(cameraId.ToString());
        query["src"].Should().Be(source);
        hadBody.Should().BeFalse();
    }

    [Fact]
    public async Task AddStreamAsync_WhenDisabled_SkipsRegistration()
    {
        var service = CreateService(new Go2RtcSettings { Enabled = false, BaseUrl = "http://go2rtc:1984" });

        RelayRegistration result = await service.AddStreamAsync(Guid.NewGuid(), "rtsp://cam:554/stream", CancellationToken.None);

        result.Should().Be(new RelayRegistration(false, null));
    }

    [Fact]
    public async Task AddStreamAsync_WhenHttpFails_ReportsUnconfirmedAttempt()
    {
        var handler = CreateFailureHandler(HttpStatusCode.InternalServerError);
        var service = CreateService(
            new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" },
            handler);

        RelayRegistration result = await service.AddStreamAsync(Guid.NewGuid(), "rtsp://cam:554/stream", CancellationToken.None);

        result.Should().Be(new RelayRegistration(true, null));
    }

    [Fact]
    public async Task AddStreamAsync_WhenRtspUrlIsUnsafe_SkipsRegistrationWithoutSendingRequest()
    {
        var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        var service = CreateService(
            new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" },
            handlerMock.Object);

        RelayRegistration result = await service.AddStreamAsync(Guid.NewGuid(), "rtsp://[64:ff9b::7f00:1]/stream", CancellationToken.None);

        result.Should().Be(new RelayRegistration(false, null));
        handlerMock.Protected().Verify(
            "SendAsync",
            Times.Never(),
            ItExpr.IsAny<HttpRequestMessage>(),
            ItExpr.IsAny<CancellationToken>());
    }

    #endregion

    #region RemoveStreamAsync

    [Fact]
    public async Task RemoveStreamAsync_WhenEnabled_SendsDeleteRequest()
    {
        var cameraId = Guid.NewGuid();
        var handlerMock = new Mock<HttpMessageHandler>();
        HttpResponseMessage response = new(HttpStatusCode.OK);
        _responsesToDispose.Add(response);
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(response);

        var service = CreateService(
            new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" },
            handlerMock.Object);

        await service.RemoveStreamAsync(cameraId, CancellationToken.None);

        handlerMock.Protected().Verify(
            "SendAsync",
            Times.Once(),
            ItExpr.Is<HttpRequestMessage>(r =>
                r.Method == HttpMethod.Delete &&
                r.RequestUri!.ToString().Contains(cameraId.ToString())),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task RemoveStreamAsync_WhenRemoved_ReturnsTrue()
    {
        var service = CreateService(
            new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" },
            CreateSuccessHandler());

        (await service.RemoveStreamAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task RemoveStreamAsync_WhenDisabledButConfigured_AttemptsRemoval()
    {
        var cameraId = Guid.NewGuid();
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));
        var service = CreateService(
            new Go2RtcSettings { Enabled = false, BaseUrl = "http://go2rtc:1984" },
            handlerMock.Object);

        bool removed = await service.RemoveStreamAsync(cameraId, CancellationToken.None);

        removed.Should().BeTrue();
        handlerMock.Protected().Verify(
            "SendAsync",
            Times.Once(),
            ItExpr.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Delete && r.RequestUri!.ToString().Contains(cameraId.ToString())),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task RemoveStreamAsync_WhenRelayAddressMissing_ReportsUnconfirmedRemoval()
    {
        var service = CreateService(new Go2RtcSettings { Enabled = false, BaseUrl = "" });

        (await service.RemoveStreamAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task RemoveStreamAsync_WhenRelayRefuses_ReportsFailureWithoutThrowing()
    {
        var handler = CreateFailureHandler(HttpStatusCode.InternalServerError);
        var service = CreateService(
            new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" },
            handler);

        bool removed = await service.RemoveStreamAsync(Guid.NewGuid(), CancellationToken.None);

        removed.Should().BeFalse("the source, and any credentials in it, may still be registered");
    }

    [Fact]
    public async Task RemoveStreamAsync_WhenRelayIsUnreachable_ReportsFailureWithoutThrowing()
    {
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("connection refused"));
        var service = CreateService(
            new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" },
            handlerMock.Object);

        (await service.RemoveStreamAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task AddStreamAsync_RedactsCredentialsFromRtspUrlBeforeLogging()
    {
        var cameraId = Guid.NewGuid();
        var handler = CreateSuccessHandler();
        var loggerMock = new Mock<ILogger<Go2RtcService>>(MockBehavior.Loose);
        List<string> loggedMessages = CaptureLoggedMessages(loggerMock);
        var service = CreateService(
            new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" },
            handler,
            loggerMock);

        await service.AddStreamAsync(cameraId, "rtsp://admin:hunter2@cam.local:554/stream", CancellationToken.None);

        loggedMessages.Should().NotBeEmpty();
        loggedMessages.Should().NotContain(m => m.Contains("admin:hunter2"));
        loggedMessages.Should().Contain(m => m.Contains("cam.local"));
    }

    #endregion

    private HttpMessageHandler CreateSuccessHandler()
    {
        var handlerMock = new Mock<HttpMessageHandler>();
        HttpResponseMessage response = new(HttpStatusCode.OK);
        _responsesToDispose.Add(response);
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(response);
        return handlerMock.Object;
    }

    private HttpMessageHandler CreateFailureHandler(HttpStatusCode statusCode)
    {
        var handlerMock = new Mock<HttpMessageHandler>();
        HttpResponseMessage response = new(statusCode);
        _responsesToDispose.Add(response);
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(response);
        return handlerMock.Object;
    }
}
