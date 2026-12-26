using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;

namespace Farm.Backend.Plugin.Moonraker;

public partial class MoonrakerClient : ISupportsTemperatureHistory
{
    /// <inheritdoc />
    Task<PrinterTemperatureHistoryDto> ISupportsTemperatureHistory.GetTemperatureHistoryAsync(
        Printer printer, CancellationToken ct) =>
        GetTemperatureHistoryAsync(printer.BackendUrl, printer.Credential, ct);

    /// <summary>Reads the printer's native temperature store.</summary>
    public async Task<PrinterTemperatureHistoryDto> GetTemperatureHistoryAsync(
        string baseUrl,
        PrinterCredential? credential,
        CancellationToken ct = default)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeouts.StatusPollTimeout);
        using HttpRequestMessage request = CreateSafetyDiscoveryRequest(
            new Uri(new Uri(baseUrl.TrimEnd('/') + "/"), "server/temperature_store"),
            credential);
        using HttpResponseMessage response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
        return MoonrakerTemperatureStoreParser.Parse(document.RootElement, _timeProvider.GetUtcNow().UtcDateTime);
    }
}
