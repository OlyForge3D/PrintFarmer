using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Opt-in read of the recent temperature history the printer's own firmware or host keeps, so
/// charts are continuous from the moment a page opens instead of starting empty.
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
