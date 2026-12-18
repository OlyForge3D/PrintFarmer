namespace Farm.Infrastructure.Services.Cameras;

/// <summary>
/// Raised when a camera edit would leave the camera linked only to printers the caller cannot view.
/// The edit is rejected before anything is changed, because the caller could no longer see the camera
/// it just saved. The message names no printer and is safe to show to the caller.
/// </summary>
public sealed class CameraPrinterAccessRequiredException : InvalidOperationException
{
    public CameraPrinterAccessRequiredException()
        : base("Keep at least one printer you can access linked to this camera.")
    {
    }

    public CameraPrinterAccessRequiredException(string message)
        : base(message)
    {
    }

    public CameraPrinterAccessRequiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
