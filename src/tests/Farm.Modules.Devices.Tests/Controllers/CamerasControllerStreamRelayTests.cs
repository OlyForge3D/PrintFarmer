using Farm.Infrastructure;
using Farm.Infrastructure.Discovery;
using Farm.Infrastructure.Network;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Startup;
using Farm.Modules.Devices.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Camera = Farm.Infrastructure.Domain.Camera;

namespace Farm.Modules.Devices.Tests.Controllers;

/// <summary>
/// An RTSP stream the go2rtc relay cannot carry is reported against the Stream URL field so the
/// camera editor can show it beside that input, instead of a generic save failure.
/// </summary>
public class CamerasControllerStreamRelayTests
{
    private const string Message = "RTSP streams require the go2rtc relay, which is not enabled.";

    private readonly Mock<ICameraService> _cameras = new();
    private readonly Mock<IStartupStatus> _startup = new();

    public CamerasControllerStreamRelayTests()
    {
        _startup.SetupGet(s => s.IsReady).Returns(true);
    }

    [Fact]
    public async Task CreateCamera_RelayRejectsStream_ReturnsStreamUrlValidationProblem()
    {
        _cameras.Setup(s => s.CreateAsync(It.IsAny<CreateCameraDto>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CameraRelayException(Message));

        ActionResult<CameraDto> result = await CreateController().CreateCameraAsync(
            new CreateCameraDto { Name = "Bench", StreamUrl = "rtsp://camera.example/live" },
            CancellationToken.None);

        AssertStreamUrlProblem(result);
    }

    [Fact]
    public async Task UpdateCamera_RelayRejectsStream_ReturnsStreamUrlValidationProblem()
    {
        var existing = new Camera { Id = Guid.NewGuid(), Name = "Bench" };
        _cameras.Setup(s => s.FindByIdAsync(existing.Id, It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        _cameras.Setup(s => s.UpdateAsync(existing.Id, It.IsAny<UpdateCameraDto>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>(), It.IsNotNull<CameraUpdateAccessCheck>()))
            .ThrowsAsync(new CameraRelayException(Message));

        ActionResult<CameraDto> result = await CreateController().UpdateCameraAsync(
            existing.Id,
            new UpdateCameraDto { StreamUrl = "rtsp://camera.example/live" },
            CancellationToken.None);

        AssertStreamUrlProblem(result);
    }

    [Fact]
    public async Task UpdateCamera_NoSourceLeft_ReturnsCodedProblemOnBothUrlFields()
    {
        var existing = new Camera { Id = Guid.NewGuid(), Name = "Bench" };
        var rejection = new CameraSourceRequiredException();
        _cameras.Setup(s => s.FindByIdAsync(existing.Id, It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        _cameras.Setup(s => s.UpdateAsync(existing.Id, It.IsAny<UpdateCameraDto>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>(), It.IsNotNull<CameraUpdateAccessCheck>()))
            .ThrowsAsync(rejection);

        ActionResult<CameraDto> result = await CreateController().UpdateCameraAsync(
            existing.Id,
            new UpdateCameraDto { StreamUrl = "" },
            CancellationToken.None);

        ObjectResult problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        ValidationProblemDetails details = problem.Value.Should().BeOfType<ValidationProblemDetails>().Subject;
        details.Extensions.Should().ContainKey("code").WhoseValue.Should().Be("camera_source_required");
        details.Errors.Keys.Should().BeEquivalentTo(["StreamUrl", "SnapshotUrl"]);
        details.Errors.Values.Should().AllSatisfy(messages => messages.Should().Equal(rejection.Message));
    }

    private static void AssertStreamUrlProblem(ActionResult<CameraDto> result)
    {
        ObjectResult problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        ValidationProblemDetails details = problem.Value.Should().BeOfType<ValidationProblemDetails>().Subject;
        details.Errors.Should().ContainKey("StreamUrl").WhoseValue.Should().Equal(Message);
        details.Errors.Should().HaveCount(1);
    }

    private CamerasController CreateController() => new(
        _cameras.Object,
        Mock.Of<IPrinterCameraEndpointDetectionService>(),
        _startup.Object,
        NullLogger<CamerasController>.Instance,
        Mock.Of<IHttpClientFactory>(),
        Mock.Of<IEgressGuard>());
}
