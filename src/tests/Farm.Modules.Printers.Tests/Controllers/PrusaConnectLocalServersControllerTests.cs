using System.Reflection;
using Farm.Infrastructure.Authorization;
using Farm.Infrastructure.Services.PrusaConnectLocal;
using Farm.Modules.Printers.Controllers;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace Farm.Modules.Printers.Tests.Controllers;

public class PrusaConnectLocalServersControllerTests
{
    private readonly Mock<IPrusaConnectLocalServerSyncService> _sync = new();
    private readonly Mock<IPrusaConnectLocalDeviceResolutionService> _resolution = new();
    private readonly PrusaConnectLocalServersController _controller;

    public PrusaConnectLocalServersControllerTests()
    {
        _controller = new PrusaConnectLocalServersController(Mock.Of<IPrusaConnectLocalServerService>(), _sync.Object, _resolution.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() },
        };
    }

    [Fact]
    public async Task Resolve_MapsRefusalToConflictAndMissingDeviceToNotFound()
    {
        Guid server = Guid.NewGuid();
        Guid refused = Guid.NewGuid();
        Guid missing = Guid.NewGuid();
        ResolvePrusaConnectLocalDeviceRequest request = new() { AddAsNew = true };
        _ = _resolution.Setup(r => r.ResolveAsync(server, refused, request, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrusaConnectLocalResolutionResult(null, "\"col1\" cannot be switched now."));
        _ = _resolution.Setup(r => r.ResolveAsync(server, missing, request, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrusaConnectLocalResolutionResult(null, null, NotFound: true));

        (await _controller.ResolveDeviceAsync(server, refused, request, default)).Result.Should().BeOfType<ConflictObjectResult>();
        (await _controller.ResolveDeviceAsync(server, missing, request, default)).Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task AddedButUnlinked_RefusalCarriesItsCode()
    {
        Guid server = Guid.NewGuid();
        Guid device = Guid.NewGuid();
        ResolvePrusaConnectLocalDeviceRequest request = new() { AddAsNew = true };
        _ = _resolution.Setup(r => r.ResolveAsync(server, device, request, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrusaConnectLocalResolutionResult(null, "added", ErrorCode: PrusaConnectLocalResolutionResult.AddedButUnlinked));

        ConflictObjectResult conflict = (await _controller.ResolveDeviceAsync(server, device, request, default)).Result
            .Should().BeOfType<ConflictObjectResult>().Subject;

        System.Text.Json.JsonSerializer.Serialize(conflict.Value).Should().Be("{\"error\":\"added\",\"code\":\"addedButUnlinked\"}");
    }

    [Fact]
    public async Task CommittedChange_WhoseDeviceCannotBeReRead_IsNoContentNotNotFound()
    {
        Guid server = Guid.NewGuid();
        Guid device = Guid.NewGuid();
        _ = _resolution.Setup(r => r.UndoAsync(server, device, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrusaConnectLocalResolutionResult(null, null));

        (await _controller.UndoResolveDeviceAsync(server, device, default)).Result.Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public void Controller_RequiresPrintersAdmin()
    {
        RequirePermissionAttribute attribute = typeof(PrusaConnectLocalServersController).GetCustomAttribute<RequirePermissionAttribute>()!;

        attribute.Should().NotBeNull();
        attribute.Resource.Should().Be("printers");
        attribute.Action.Should().Be("admin");
    }

    [Fact]
    public async Task TestConnection_MapsResultUnknownServerAndInvalidInput()
    {
        PrusaConnectLocalConnectionTestRequest ok = new() { BaseUrl = "http://192.0.2.10:8080" };
        PrusaConnectLocalConnectionTestRequest unknown = new() { ServerId = Guid.NewGuid(), BaseUrl = "http://192.0.2.10:8080" };
        PrusaConnectLocalConnectionTestRequest invalid = new() { BaseUrl = "ftp://x" };
        PrusaConnectLocalConnectionTestResult result = new(true, null, 3);
        _ = _sync.Setup(s => s.TestConnectionAsync(ok, It.IsAny<CancellationToken>())).ReturnsAsync(result);
        _ = _sync.Setup(s => s.TestConnectionAsync(unknown, It.IsAny<CancellationToken>())).ReturnsAsync((PrusaConnectLocalConnectionTestResult?)null);
        _ = _sync.Setup(s => s.TestConnectionAsync(invalid, It.IsAny<CancellationToken>())).ThrowsAsync(new ArgumentException("Server URL must be an http(s) origin."));

        (await _controller.TestConnectionAsync(ok, default)).Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(result);
        (await _controller.TestConnectionAsync(unknown, default)).Result.Should().BeOfType<NotFoundObjectResult>();
        (await _controller.TestConnectionAsync(invalid, default)).Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task LedgerEdits_MapSyncLeaseContentionToConflict()
    {
        Mock<IPrusaConnectLocalServerService> servers = new();
        _ = servers.Setup(s => s.DeleteAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PrusaConnectLocalSyncBusyException());
        _ = servers.Setup(s => s.RetryDeviceAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PrusaConnectLocalSyncBusyException());
        _ = _resolution.Setup(s => s.ResolveAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<ResolvePrusaConnectLocalDeviceRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PrusaConnectLocalSyncBusyException());
        _ = _resolution.Setup(s => s.UndoAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PrusaConnectLocalSyncBusyException());
        PrusaConnectLocalServersController controller = new(servers.Object, _sync.Object, _resolution.Object)
        {
            ControllerContext = _controller.ControllerContext,
        };

        (await controller.DeleteAsync(Guid.NewGuid(), default)).Should().BeOfType<ConflictObjectResult>();
        (await controller.RetryDeviceAsync(Guid.NewGuid(), Guid.NewGuid(), default)).Result.Should().BeOfType<ConflictObjectResult>();
        (await controller.ResolveDeviceAsync(Guid.NewGuid(), Guid.NewGuid(), new ResolvePrusaConnectLocalDeviceRequest { AddAsNew = true }, default))
            .Result.Should().BeOfType<ConflictObjectResult>();
        (await controller.UndoResolveDeviceAsync(Guid.NewGuid(), Guid.NewGuid(), default)).Result.Should().BeOfType<ConflictObjectResult>();
    }
}
