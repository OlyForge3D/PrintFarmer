using System.Security.Claims;
using Farm.Infrastructure;
using Farm.Infrastructure.Discovery;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Network;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Startup;
using Farm.Modules.Devices.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Camera = Farm.Infrastructure.Domain.Camera;

namespace Farm.Modules.Devices.Tests.Controllers;

/// <summary>
/// Request-shape and visibility rejections on camera updates are reported against the field that
/// caused them, so the editor never shows a generic reference error or a misleading not-found.
/// </summary>
public class CamerasControllerUpdateValidationTests
{
    private readonly Mock<ICameraService> _cameras = new();
    private readonly Mock<IStartupStatus> _startup = new();
    private readonly Mock<IQueueResourceAuthorizationService> _access = new();
    private readonly Camera _existing = new() { Id = Guid.NewGuid(), Name = "Bench" };

    public CamerasControllerUpdateValidationTests()
    {
        _startup.SetupGet(s => s.IsReady).Returns(true);
        _access.Setup(a => a.FilterAccessiblePrinterIdsAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<IReadOnlyCollection<Guid>>(),
                PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClaimsPrincipal _, IReadOnlyCollection<Guid> ids, PrinterGroupAccessLevel _, CancellationToken _) => ids.ToHashSet());
        _cameras.Setup(s => s.FindByIdAsync(_existing.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_existing);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("notSubmitted")]
    [InlineData("noPrinterIds")]
    public async Task UpdateCamera_InvalidRepresentative_ReturnsFieldProblemBeforeCallingService(string shape)
    {
        Guid printer = Guid.NewGuid();
        var request = new UpdateCameraDto
        {
            PrinterIds = shape == "noPrinterIds" ? null : [printer],
            RepresentativePrinterId = shape == "empty" ? Guid.Empty : Guid.NewGuid(),
        };
        // The service's own guard, which must no longer be the first line of defense.
        _cameras.Setup(s => s.UpdateAsync(_existing.Id, request, It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>(), It.IsAny<CameraUpdateAccessCheck>()))
            .ThrowsAsync(new ArgumentException("Representative printer must be included in PrinterIds."));

        ActionResult<CameraDto> result = await CreateController().UpdateCameraAsync(_existing.Id, request, CancellationToken.None);

        ObjectResult problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        ValidationProblemDetails details = problem.Value.Should().BeOfType<ValidationProblemDetails>().Subject;
        details.Errors.Keys.Should().Equal("RepresentativePrinterId");
        details.Extensions.Should().NotContainKey("code");
        _cameras.Verify(s => s.UpdateAsync(It.IsAny<Guid>(), It.IsAny<UpdateCameraDto>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>(), It.IsAny<CameraUpdateAccessCheck>()), Times.Never);
    }

    [Fact]
    public async Task UpdateCamera_ValidRepresentative_ReachesService()
    {
        Guid printer = Guid.NewGuid();
        var saved = new CameraDto { Id = _existing.Id, Name = "Bench" };
        _cameras.Setup(s => s.UpdateAsync(_existing.Id, It.IsAny<UpdateCameraDto>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>(), It.IsNotNull<CameraUpdateAccessCheck>()))
            .ReturnsAsync(saved);

        ActionResult<CameraDto> result = await CreateController().UpdateCameraAsync(
            _existing.Id,
            new UpdateCameraDto { PrinterIds = [printer], RepresentativePrinterId = printer },
            CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(saved);
    }

    [Fact]
    public async Task UpdateCamera_ResultLinkedOnlyToRestrictedPrinters_ReturnsCodedPrinterIdsProblem()
    {
        var rejection = new CameraPrinterAccessRequiredException();
        _cameras.Setup(s => s.UpdateAsync(_existing.Id, It.IsAny<UpdateCameraDto>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>(), It.IsNotNull<CameraUpdateAccessCheck>()))
            .ThrowsAsync(rejection);

        ActionResult<CameraDto> result = await CreateController().UpdateCameraAsync(
            _existing.Id,
            new UpdateCameraDto { PrinterIds = [] },
            CancellationToken.None);

        ObjectResult problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        ValidationProblemDetails details = problem.Value.Should().BeOfType<ValidationProblemDetails>().Subject;
        details.Extensions.Should().ContainKey("code").WhoseValue.Should().Be("camera_printer_access_required");
        details.Errors.Keys.Should().Equal("PrinterIds");
        details.Errors["PrinterIds"].Should().Equal(rejection.Message);
    }

    private CamerasController CreateController() => new(
        _cameras.Object,
        Mock.Of<IPrinterCameraEndpointDetectionService>(),
        _startup.Object,
        NullLogger<CamerasController>.Instance,
        Mock.Of<IHttpClientFactory>(),
        Mock.Of<IEgressGuard>(),
        queueResourceAuthorization: _access.Object);
}
