namespace Farm.Infrastructure.Services.Cameras;

/// <summary>Raised before saving when the requested order cannot preserve fixed printer link ranks.</summary>
public sealed class CameraPrinterOrderConflictException : InvalidOperationException
{
    public CameraPrinterOrderConflictException()
        : base("The requested printer order cannot be saved.")
    {
    }

    public CameraPrinterOrderConflictException(string message)
        : base(message)
    {
    }

    public CameraPrinterOrderConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
