using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.PrusaConnectLocal;

/// <summary>A device reported by a Prusa Connect Local server.</summary>
/// <param name="DeviceId">The device UUID.</param>
/// <param name="Name">The device name.</param>
/// <param name="Model">The printer model.</param>
/// <param name="Serial">The printer serial number.</param>
/// <param name="Firmware">The firmware version.</param>
/// <param name="Connected">Whether the server reports the device as connected.</param>
public sealed record PrusaConnectLocalDeviceInfo(
    Guid DeviceId,
    string? Name,
    string? Model,
    string? Serial,
    string? Firmware,
    bool Connected);

/// <summary>Whether a device listing is known to cover every device on the server (issue #4264).</summary>
public enum PrusaConnectLocalListingCompleteness
{
    /// <summary>The server reported a stable total and every page up to it was read.</summary>
    Complete = 0,

    /// <summary>A page omitted the total, so coverage is unknown.</summary>
    TotalNotReported = 1,

    /// <summary>The client's page cap was reached before the reported total.</summary>
    PageLimitReached = 2,

    /// <summary>The server returned an empty page before the reported total.</summary>
    EndedBeforeTotal = 3,

    /// <summary>The total changed, was invalid, or a device repeated while paging.</summary>
    Inconsistent = 4,
}

/// <summary>A device listing with its known coverage.</summary>
/// <param name="Devices">The devices read.</param>
/// <param name="Completeness">Whether the listing is known to be complete, or why not.</param>
public sealed record PrusaConnectLocalDeviceListing(
    IReadOnlyList<PrusaConnectLocalDeviceInfo> Devices,
    PrusaConnectLocalListingCompleteness Completeness)
{
    /// <summary>Gets a value indicating whether devices absent from the listing are proven absent from the server.</summary>
    public bool IsComplete => Completeness == PrusaConnectLocalListingCompleteness.Complete;
}

/// <summary>
/// Read-only enumeration of the devices on a Prusa Connect Local server. Implemented by the
/// Prusa Connect Local backend plugin.
/// </summary>
public interface IPrusaConnectLocalDeviceDirectory
{
    /// <summary>Lists the printer devices on a server.</summary>
    /// <param name="origin">The server origin.</param>
    /// <param name="apiKey">The plain-text bearer key, or null for an open server.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The devices and whether the listing is known to be complete; throws when the server cannot be read.</returns>
    Task<PrusaConnectLocalDeviceListing> ListDevicesAsync(Uri origin, string? apiKey, CancellationToken ct);
}

/// <summary>Reads a printer's serial number from its backend for identity checks.</summary>
public interface IPrinterSerialReader
{
    /// <summary>Reads the serial number of an existing printer.</summary>
    /// <param name="printer">The printer, with credentials as stored.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The serial number, or null when it cannot be determined.</returns>
    Task<string?> TryReadSerialAsync(Printer printer, CancellationToken ct);
}

/// <summary>A request to create a printer for a Prusa Connect Local device.</summary>
/// <param name="Origin">The server origin.</param>
/// <param name="Device">The device.</param>
/// <param name="ApiKey">The plain-text server key, or null.</param>
public sealed record PrusaConnectLocalEnrollmentRequest(Uri Origin, PrusaConnectLocalDeviceInfo Device, string? ApiKey);

/// <summary>Creates PrintFarmer printers for Prusa Connect Local devices.</summary>
public interface IPrusaConnectLocalPrinterEnroller
{
    /// <summary>Creates the printer and returns its identifier.</summary>
    /// <param name="request">The enrolment request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The new printer identifier.</returns>
    Task<Guid> EnrollAsync(PrusaConnectLocalEnrollmentRequest request, CancellationToken ct);
}
