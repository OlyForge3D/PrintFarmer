using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Opt-in read of recent temperature history from a native store or recorded backend observations.
/// </summary>
public interface ISupportsTemperatureHistory
{
    /// <summary>
    /// Reads stored nozzle, bed and chamber history. Returns <see cref="PrinterTemperatureHistoryDto.Empty"/>
    /// when the printer keeps none, and throws for transport failures so callers never mistake an outage for no history.
    /// </summary>
    Task<PrinterTemperatureHistoryDto> GetTemperatureHistoryAsync(
        string baseUrl,
        PrinterCredential? credential,
        CancellationToken ct = default);
}
