namespace Farm.Infrastructure;

/// <summary>
/// File information including G-code file name and thumbnail URL.
/// </summary>
public record PrinterFileDto(
    string FileName,
    string? ThumbnailUrl = null,
    long? Modified = null,
    long? SizeBytes = null);
