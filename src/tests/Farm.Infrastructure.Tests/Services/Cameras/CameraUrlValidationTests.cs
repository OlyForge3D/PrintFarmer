using System.ComponentModel.DataAnnotations;

namespace Farm.Infrastructure.Tests.Services.Cameras;

public class CameraUrlValidationTests
{
    [Theory]
    [InlineData("rtsp://camera.example:554/live", true)]
    [InlineData("http://camera.example/stream", true)]
    [InlineData("https://camera.example/stream", true)]
    [InlineData("file:///camera", false)]
    [InlineData("not a url", false)]
    public void StreamUrl_ValidatesSupportedSchemes(string url, bool expected)
    {
        ValidateProperty(new CreateCameraDto { StreamUrl = url }, nameof(CreateCameraDto.StreamUrl), url).Should().Be(expected);
        ValidateProperty(new UpdateCameraDto { StreamUrl = url }, nameof(UpdateCameraDto.StreamUrl), url).Should().Be(expected);
    }

    [Theory]
    [InlineData("rtsp://camera.example/live", false)]
    [InlineData("http://camera.example/snapshot", true)]
    [InlineData("https://camera.example/snapshot", true)]
    [InlineData("file:///snapshot", false)]
    public void SnapshotUrl_RejectsNonHttpSchemes(string url, bool expected)
    {
        ValidateProperty(new CreateCameraDto { SnapshotUrl = url }, nameof(CreateCameraDto.SnapshotUrl), url).Should().Be(expected);
        ValidateProperty(new UpdateCameraDto { SnapshotUrl = url }, nameof(UpdateCameraDto.SnapshotUrl), url).Should().Be(expected);
    }

    private static bool ValidateProperty(object dto, string property, string value) =>
        Validator.TryValidateProperty(value, new ValidationContext(dto) { MemberName = property }, []);
}
