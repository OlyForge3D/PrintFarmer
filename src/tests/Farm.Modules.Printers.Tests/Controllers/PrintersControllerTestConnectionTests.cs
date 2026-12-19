using System.Net;
using System.Security.Claims;
using System.Text;
using Farm.Infrastructure.Discovery;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Network;
using Farm.Infrastructure.Services.Printers;
using Farm.Modules.Printers.Controllers;
using Farm.Modules.Printers.Controllers.Requests;
using Farm.Modules.PrintQueue.Controllers.Responses;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;

namespace Farm.Modules.Printers.Tests.Controllers;

/// <summary>
/// Unit tests proving that <see cref="PrintersController.TestConnectionAsync"/> is wired through
/// the egress guard so a denied destination short-circuits before any backend call is made, and
/// an allowed/pinned destination reuses the exact IP the guard vetted for the real outbound
/// connection rather than letting it be re-resolved independently at connect time.
/// See GitHub issue OlyForge3D/PrintFarmer#1430.
/// </summary>
public class PrintersControllerTestConnectionTests
{
    [Fact]
    public async Task TestConnectionAsync_WhenEgressGuardDenies_ShortCircuitsWithZeroBackendCalls()
    {
        Mock<IHttpClientFactory> httpClientFactory = new(MockBehavior.Strict);
        Mock<IEgressGuard> egressGuard = new(MockBehavior.Strict);
        egressGuard
            .Setup(guard => guard.CheckAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, CancellationToken _) =>
                EgressCheckResult.Deny("Destination resolves to a loopback, link-local, or multicast address", new Uri(url)));

        PrintersController controller = CreateController(httpClientFactory.Object, egressGuard.Object);

        var request = new TestConnectionRequest(
            ServerUrl: "http://169.254.169.254/",
            Backend: PrinterBackend.Moonraker);

        ActionResult<TestConnectionResponse> result = await controller.TestConnectionAsync(request, CancellationToken.None);

        BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        TestConnectionResponse response = Assert.IsType<TestConnectionResponse>(badRequest.Value);
        response.Success.Should().BeFalse();
        response.Message.Should().Be("The requested server address is not allowed.");
        response.Message.Should().NotContain("loopback", "the specific deny reason must not be echoed to the caller");

        // Strict mock with no CreateClient setup: any attempt to build an HttpClient (i.e. any
        // attempt to actually connect to the backend) would throw, proving the guard short-circuited.
        httpClientFactory.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("ftp://printer.local")]
    [InlineData("http://embedded-user:embedded-password@printer.local")]
    public async Task TestConnectionAsync_WhenServerUrlIsUnsafe_RejectsBeforeEgressCheck(string serverUrl)
    {
        Mock<IHttpClientFactory> httpClientFactory = new(MockBehavior.Strict);
        Mock<IEgressGuard> egressGuard = new(MockBehavior.Strict);
        PrintersController controller = CreateController(httpClientFactory.Object, egressGuard.Object);
        var request = new TestConnectionRequest(
            ServerUrl: serverUrl,
            Backend: PrinterBackend.Moonraker);

        ActionResult<TestConnectionResponse> result = await controller.TestConnectionAsync(request, CancellationToken.None);

        BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        TestConnectionResponse response = Assert.IsType<TestConnectionResponse>(badRequest.Value);
        response.Success.Should().BeFalse();
        response.Message.Should().Be("Server URL must be an HTTP/HTTPS URL without embedded credentials.");
        egressGuard.VerifyNoOtherCalls();
        httpClientFactory.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TestConnectionAsync_WhenEgressGuardResolvesAnAddress_ConnectionTargetsThePinnedIpNotTheHostname()
    {
        HttpRequestMessage? capturedRequest = null;
        Mock<IHttpClientFactory> httpClientFactory = new(MockBehavior.Strict);
        httpClientFactory
            .Setup(factory => factory.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient(new RecordingHandler(request =>
            {
                capturedRequest = request;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"result\":{\"state_message\":\"Ready\",\"klipper_path\":\"/klipper\",\"hostname\":\"printer-1\"}}",
                        Encoding.UTF8,
                        "application/json")
                };
            })));

        Mock<IEgressGuard> egressGuard = new(MockBehavior.Strict);
        egressGuard
            .Setup(guard => guard.CheckAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, CancellationToken _) =>
                EgressCheckResult.Allow(new Uri(url), IPAddress.Parse("203.0.113.5")));

        PrintersController controller = CreateController(httpClientFactory.Object, egressGuard.Object);

        var request = new TestConnectionRequest(
            ServerUrl: "http://printer.local:7125/",
            Backend: PrinterBackend.Moonraker);

        ActionResult<TestConnectionResponse> result = await controller.TestConnectionAsync(request, CancellationToken.None);

        OkObjectResult okResult = Assert.IsType<OkObjectResult>(result.Result);
        TestConnectionResponse response = Assert.IsType<TestConnectionResponse>(okResult.Value);
        response.Success.Should().BeTrue();

        capturedRequest.Should().NotBeNull();
        capturedRequest!.RequestUri.Should().NotBeNull();
        capturedRequest.RequestUri!.Host.Should().Be("203.0.113.5", "the connection must target the vetted IP, not re-resolve the hostname");
        capturedRequest.Headers.Host.Should().Be("printer.local:7125", "the original hostname must be preserved via the Host header for virtual-hosting/SNI");
    }

    private const string PclDeviceId = "11111111-2222-4333-8444-555555555555";

    [Fact]
    public async Task TestConnectionAsync_PrusaConnectLocal_SendsApiKeyAsBearerToken_NotPassword()
    {
        List<HttpRequestMessage> requests = [];
        PrintersController controller = CreatePclController(requests, PclDeviceResponse);
        var request = new TestConnectionRequest(
            ServerUrl: $"http://192.0.2.10:8080/api/v1/devices/{PclDeviceId}",
            Backend: PrinterBackend.PrusaConnectLocal,
            ApiKey: "synthetic-api-key",
            Password: "synthetic-password");

        TestConnectionResponse response = await RunOkAsync(controller, request);

        response.Success.Should().BeTrue();
        HttpRequestMessage sent = requests.Should().ContainSingle().Subject;
        sent.Method.Should().Be(HttpMethod.Get);
        sent.Headers.Authorization.Should().NotBeNull();
        sent.Headers.Authorization!.Scheme.Should().Be("Bearer");
        sent.Headers.Authorization.Parameter.Should().Be("synthetic-api-key");
    }

    [Fact]
    public async Task TestConnectionAsync_PrusaConnectLocal_PasswordOnly_IsNotSentAsBearerToken()
    {
        List<HttpRequestMessage> requests = [];
        PrintersController controller = CreatePclController(requests, PclDeviceResponse);
        var request = new TestConnectionRequest(
            ServerUrl: $"http://192.0.2.10:8080/api/v1/devices/{PclDeviceId}",
            Backend: PrinterBackend.PrusaConnectLocal,
            Password: "synthetic-password");

        await RunOkAsync(controller, request);

        HttpRequestMessage sent = requests.Should().ContainSingle().Subject;
        sent.Headers.Authorization.Should().BeNull("the runtime client authenticates with the API key only");
    }

    [Fact]
    public async Task TestConnectionAsync_PrusaConnectLocal_BodyNeverCompletes_ReportsTimeout()
    {
        List<HttpRequestMessage> requests = [];
        PrintersController controller = CreatePclController(
            requests,
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NeverEndingStream()) });
        controller.PrusaConnectLocalRequestTimeout = TimeSpan.FromMilliseconds(100);
        var request = new TestConnectionRequest(
            ServerUrl: $"http://192.0.2.10:8080/api/v1/devices/{PclDeviceId}",
            Backend: PrinterBackend.PrusaConnectLocal);

        TestConnectionResponse response = await RunOkAsync(controller, request).WaitAsync(TimeSpan.FromSeconds(10));

        response.Success.Should().BeFalse();
        response.Message.Should().Be("Connection timed out");
    }

    [Fact]
    public async Task TestConnectionAsync_PrusaConnectLocal_AppliesBackendPortWhenUrlHasNoPort()
    {
        List<HttpRequestMessage> requests = [];
        PrintersController controller = CreatePclController(requests, PclDeviceResponse);
        var request = new TestConnectionRequest(
            ServerUrl: $"http://192.0.2.10/api/v1/devices/{PclDeviceId}",
            Backend: PrinterBackend.PrusaConnectLocal,
            BackendPort: 8080);

        TestConnectionResponse response = await RunOkAsync(controller, request);

        response.Success.Should().BeTrue();
        HttpRequestMessage sent = requests.Should().ContainSingle().Subject;
        sent.RequestUri!.Port.Should().Be(8080);
        sent.RequestUri.AbsolutePath.Should().Be($"/api/v1/devices/{PclDeviceId}");
    }

    [Fact]
    public async Task TestConnectionAsync_PrusaConnectLocal_RejectsBackendPortMismatchWithoutSending()
    {
        List<HttpRequestMessage> requests = [];
        PrintersController controller = CreatePclController(requests, PclDeviceResponse);
        var request = new TestConnectionRequest(
            ServerUrl: $"http://192.0.2.10:8080/api/v1/devices/{PclDeviceId}",
            Backend: PrinterBackend.PrusaConnectLocal,
            BackendPort: 9090);

        TestConnectionResponse response = await RunOkAsync(controller, request);

        response.Success.Should().BeFalse();
        response.Message.Should().Be("The backend port does not match the port in the Prusa Connect Local URL");
        requests.Should().BeEmpty();
    }

    [Fact]
    public async Task TestConnectionAsync_PrusaConnectLocal_RejectsOversizedDeviceResponse()
    {
        List<HttpRequestMessage> requests = [];
        PrintersController controller = CreatePclController(
            requests,
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[(4 * 1024 * 1024) + 1]),
            });
        var request = new TestConnectionRequest(
            ServerUrl: $"http://192.0.2.10:8080/api/v1/devices/{PclDeviceId}",
            Backend: PrinterBackend.PrusaConnectLocal);

        TestConnectionResponse response = await RunOkAsync(controller, request);

        response.Success.Should().BeFalse();
        response.Message.Should().Be("The Prusa Connect Local device response was too large");
    }

    private static HttpResponseMessage PclDeviceResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            $"{{\"kind\":\"printer\",\"id\":\"{PclDeviceId}\",\"connected\":true}}",
            Encoding.UTF8,
            "application/json"),
    };

    private static async Task<TestConnectionResponse> RunOkAsync(PrintersController controller, TestConnectionRequest request)
    {
        ActionResult<TestConnectionResponse> result = await controller.TestConnectionAsync(request, CancellationToken.None);
        OkObjectResult okResult = Assert.IsType<OkObjectResult>(result.Result);
        return Assert.IsType<TestConnectionResponse>(okResult.Value);
    }

    private static PrintersController CreatePclController(List<HttpRequestMessage> requests, Func<HttpResponseMessage> responder)
    {
        Mock<IHttpClientFactory> httpClientFactory = new(MockBehavior.Strict);
        httpClientFactory
            .Setup(factory => factory.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new RecordingHandler(request =>
            {
                requests.Add(request);
                return responder();
            })));

        Mock<IEgressGuard> egressGuard = new(MockBehavior.Strict);
        egressGuard
            .Setup(guard => guard.CheckAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, CancellationToken _) =>
                EgressCheckResult.Allow(new Uri(url), IPAddress.Parse("192.0.2.10")));

        return CreateController(httpClientFactory.Object, egressGuard.Object);
    }

    private static PrintersController CreateController(IHttpClientFactory httpClientFactory, IEgressGuard egressGuard)
    {
        var controller = new PrintersController(
            logger: Mock.Of<ILogger<PrintersController>>(),
            printersService: Mock.Of<IPrintersService>(),
            catalogService: Mock.Of<Farm.Modules.Printers.Services.Catalog.ICatalogService>(),
            validator: Mock.Of<IValidator<CreatePrinterFromDiscoveryDto>>(),
            discoveryProxyService: Mock.Of<Farm.Infrastructure.Services.Discovery.IDiscoveryProxyService>(),
            discoverySessions: Mock.Of<Farm.Infrastructure.Services.Discovery.IDiscoverySessionRegistry>(),
            printerBackendCapabilitiesService: Mock.Of<IPrinterBackendCapabilitiesService>(),
            backendClientFactory: Mock.Of<IBackendClientFactory>(),
            httpClientFactory: httpClientFactory,
            egressGuard: egressGuard,
            telemetryService: Mock.Of<Farm.Infrastructure.Telemetry.IPrintFarmerTelemetryService>(),
            bedTypeService: Mock.Of<Farm.Infrastructure.Services.BedTypes.IBedTypeService>());

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                ], "test")),
            },
        };
        return controller;
    }

    /// <summary>A response body that never yields a byte until cancelled.</summary>
    private sealed class NeverEndingStream : Stream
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

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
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

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_responder(request));
        }
    }
}
