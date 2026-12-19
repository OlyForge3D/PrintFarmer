using Farm.Infrastructure.Discovery;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Security;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.PrusaConnectLocal;

/// <summary>Creates enrolled printers through the standard printer creation path.</summary>
public sealed class PrusaConnectLocalPrinterEnroller(IPrintersService printersService) : IPrusaConnectLocalPrinterEnroller
{
    /// <summary>Matches the <c>Printer.Name</c> column limit.</summary>
    internal const int MaxPrinterNameLength = 128;

    /// <summary>Matches the <c>Printer.ServerUrl</c> column limit.</summary>
    internal const int MaxPrinterUrlLength = 256;

    /// <inheritdoc />
    public async Task<Guid> EnrollAsync(PrusaConnectLocalEnrollmentRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        PrusaConnectLocalDeviceInfo device = request.Device;
        string name = !string.IsNullOrWhiteSpace(device.Name)
            ? device.Name.Trim()
            : $"Prusa {device.Serial ?? device.DeviceId.ToString("D")[..8]}";
        if (name.Length > MaxPrinterNameLength)
        {
            name = name[..MaxPrinterNameLength].TrimEnd();
        }

        string serverUrl = PrusaConnectLocalDeviceUrl.Build(request.Origin, device.DeviceId);
        if (serverUrl.Length > MaxPrinterUrlLength)
        {
            throw new InvalidOperationException("The device URL exceeds the printer URL limit.");
        }

        CreatePrinterFromDiscoveryDto dto = new()
        {
            Name = name,
            ServerUrl = serverUrl,
            Backend = PrinterBackend.PrusaConnectLocal,
            BackendPort = request.Origin.Port,
            Manufacturer = "Prusa",
            Model = device.Model,
            ApiKey = request.ApiKey,
            FirmwareVersion = device.Firmware,
            IsEnabled = true,
            DisableAutoDispatch = true,
            Notes = "Added automatically from a Prusa Connect Local server.",
        };

        PrinterDto created = await printersService.CreatePrinterFromDtoAsync(dto, ct).ConfigureAwait(false);
        return created.Id;
    }
}

/// <summary>Reads printer serial numbers through the registered backend clients.</summary>
public sealed class BackendPrinterSerialReader(
    IBackendClientFactory clientFactory,
    ISensitiveDataProtector protector,
    ILogger<BackendPrinterSerialReader> logger) : IPrinterSerialReader
{
    /// <inheritdoc />
    public async Task<string?> TryReadSerialAsync(Printer printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);
        try
        {
            if (clientFactory.GetClient(printer.Backend) is not ISupportsPrinterInformation client)
            {
                return null;
            }

            PrinterCredential credential = PrinterCredential.FromAll(
                Decrypt(printer.ApiKey),
                printer.Username,
                Decrypt(printer.Password));
            StandardPrinterInfo info = await client.GetPrinterInformationAsync(printer.BackendUrl, credential, ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(info.Serial) ? null : info.Serial.Trim();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read the serial number of printer {PrinterId}", printer.Id);
            return null;
        }
    }

    private string? Decrypt(string? value) =>
        string.IsNullOrEmpty(value) ? value : protector.Unprotect(value) ?? value;
}
