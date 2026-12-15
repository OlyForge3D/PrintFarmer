namespace Farm.Infrastructure.Services.Cameras;

/// <summary>
/// Raised when a camera's RTSP stream cannot be carried by the go2rtc relay. The message is safe
/// to show to the caller and never contains the stream URL.
/// </summary>
public sealed class CameraRelayException : InvalidOperationException
{
    public CameraRelayException()
    {
    }

    public CameraRelayException(string message)
        : base(message)
    {
    }

    public CameraRelayException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
