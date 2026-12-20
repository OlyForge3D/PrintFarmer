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
    private readonly PrusaConnectLocalServersController _controller;

    public PrusaConnectLocalServersControllerTests()
    {
        _controller = new PrusaConnectLocalServersController(Mock.Of<IPrusaConnectLocalServerService>(), _sync.Object);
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
        PrusaConnectLocalServersController controller = new(servers.Object, _sync.Object);

        (await controller.DeleteAsync(Guid.NewGuid(), default)).Should().BeOfType<ConflictObjectResult>();
        (await controller.RetryDeviceAsync(Guid.NewGuid(), Guid.NewGuid(), default)).Result.Should().BeOfType<ConflictObjectResult>();
    }
}
