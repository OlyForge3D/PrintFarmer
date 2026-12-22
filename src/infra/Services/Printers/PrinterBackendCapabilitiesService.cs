using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Farm.Infrastructure.Contracts.Printers;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Printers;
using Microsoft.Extensions.Caching.Memory;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Implementation of IPrinterBackendCapabilitiesService.
/// Converts backend plugin capability flags into user-friendly DTOs for the UI.
/// </summary>
public class PrinterBackendCapabilitiesService(
    IPrintersRepository repo,
    IBackendCapabilityFactory capabilityFactory,
    IBackendClientFactory? backendClientFactory = null,
    IPrinterVerifiedSafetyCache? verifiedSafetyCache = null,
    IPrinterStatusCacheReader? statusCacheReader = null,
    IMemoryCache? movementCache = null) : IPrinterBackendCapabilitiesService
{
    private readonly IPrintersRepository _repo = repo ?? throw new ArgumentNullException(nameof(repo));
    private readonly IBackendCapabilityFactory _capabilityFactory = capabilityFactory ?? throw new ArgumentNullException(nameof(capabilityFactory));
    private readonly IBackendClientFactory? _backendClientFactory = backendClientFactory;
    private readonly IPrinterVerifiedSafetyCache? _verifiedSafetyCache = verifiedSafetyCache;
    private readonly IPrinterStatusCacheReader? _statusCacheReader = statusCacheReader;
    private readonly IMemoryCache? _movementCache = movementCache;

    public async Task<PrinterBackendCapabilitiesDto?> GetByPrinterIdAsync(Guid printerId, CancellationToken ct)
    {
        Printer? printer = await _repo.FindByIdAsync(printerId, ct);
        return printer == null ? null : await CreateCapabilitiesDtoAsync(printer, ct);
    }

    /// <inheritdoc />
    public async Task<PrinterBackendCapabilitiesDto?> GetControlCapabilitiesAsync(Guid printerId, CancellationToken ct)
    {
        Printer? printer = await _repo.FindByIdAsync(printerId, ct);
        return printer is null ? null : await CreateCapabilitiesDtoAsync(printer, ct, discoverSafety: false);
    }

    public async Task<IEnumerable<PrinterBackendCapabilitiesDto>> GetAllAsync(CancellationToken ct)
    {
        List<Printer> printers = await _repo.GetAllAsync(ct);
        return await Task.WhenAll(printers.Select(printer => CreateCapabilitiesDtoAsync(printer, ct)));
    }

    public async Task<IEnumerable<PrinterBackendCapabilitiesDto>> GetByIdsAsync(Guid[] printerIds, CancellationToken ct)
    {
        if (printerIds == null || printerIds.Length == 0)
        {
            return Enumerable.Empty<PrinterBackendCapabilitiesDto>();
        }

        List<Printer> selected = await _repo.GetByIdsAsync(printerIds, ct);
        return await Task.WhenAll(selected.Select(printer => CreateCapabilitiesDtoAsync(printer, ct)));
    }

    /// <inheritdoc />
    public void InvalidateVerifiedSafety(Guid printerId)
    {
        _verifiedSafetyCache?.Invalidate(printerId);
    }

    /// <summary>
    /// Converts a printer entity to backend capabilities DTO by checking
    /// which interfaces the backend client implements.
    /// </summary>
    private async Task<PrinterBackendCapabilitiesDto> CreateCapabilitiesDtoAsync(
        Printer printer,
        CancellationToken ct,
        bool discoverSafety = true)
    {
        var backend = (PrinterBackend)printer.Backend;
        BackendCapabilities capabilities = _capabilityFactory.GetSupportedCapabilities(backend);
        bool supportsHistory = _capabilityFactory.TryGetHistoryClientTyped(backend, out _);
        object? controlClient = null;
        try
        {
            controlClient = _backendClientFactory?.GetClient(backend);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // Unknown or unavailable plugins cannot declare physical controls.
        }

        if (controlClient is null)
        {
            if (_capabilityFactory.TryGetMovementClientTyped(backend, out ISupportsMovement? movementClient) &&
                movementClient is ISupportsPrinterControlCapabilities)
            {
                controlClient = movementClient;
            }
            else if (_capabilityFactory.TryGetTemperatureControlClientTyped(backend, out ISupportsTemperatureControl? temperatureClient) &&
                temperatureClient is ISupportsPrinterControlCapabilities)
            {
                controlClient = temperatureClient;
            }
        }

        PrinterControlCapabilities controls =
            (controlClient as ISupportsPrinterControlCapabilities)?.ControlCapabilities ?? new();
        bool discoversControls = controlClient is ISupportsControlCapabilityDiscovery;
        bool controlsDiscovered = false;
        if (controlClient is ISupportsControlCapabilityDiscovery controlDiscovery)
        {
            // Per-device declarations replace the plugin's static ones; inconclusive discovery offers no controls.
            PrinterControlCapabilities? discovered = await GetDiscoveredControlsAsync(printer, controlDiscovery, ct);
            controlsDiscovered = discovered is not null;
            controls = discovered ?? new();
        }

        PrinterMovementSupportStatus movementSupportStatus = controlClient is not ISupportsMovement
            ? PrinterMovementSupportStatus.Unsupported
            : discoversControls
                ? !controlsDiscovered
                    ? PrinterMovementSupportStatus.Unknown
                    : controls.SupportedAxes.Count > 0 || controls.SupportsHoming
                        ? PrinterMovementSupportStatus.Supported
                        : PrinterMovementSupportStatus.Unsupported
                : controlClient is ISupportsMovementDiscovery discovery
                    ? await GetMovementSupportStatusAsync(printer, discovery, ct)
                    : PrinterMovementSupportStatus.Supported;
        bool movement = movementSupportStatus == PrinterMovementSupportStatus.Supported;
        bool temperature = controlClient is ISupportsTemperatureControl &&
            (!discoversControls || controls.SupportsHotendTemperature || controls.SupportsBedTemperature);
        bool speedFactor = controlClient is ISupportsRuntimeFactorControl && (!discoversControls || controls.SupportsSpeedFactor);
        bool flowFactor = controlClient is ISupportsRuntimeFactorControl && (!discoversControls || controls.SupportsFlowFactor);
        bool homing = movement && controls.SupportsHoming;
        PrinterStatusCacheSnapshot? statusSnapshot =
            _statusCacheReader?.GetSnapshot(printer.Id);
        PrinterStatusDto? latestStatus = PrinterStatusFreshness.IsFreshOnline(
            statusSnapshot,
            DateTime.UtcNow)
                ? statusSnapshot!.Status
                : null;
        bool supportsFanReadback =
            latestStatus is { IsOnline: true, FanSpeedPercent: >= 0 and <= 100 };
        bool supportsZOffsetReadback =
            latestStatus is { IsOnline: true, LiveZOffsetMm: { } liveZOffsetMm } &&
            double.IsFinite(liveZOffsetMm);

        PrinterVerifiedSafetyDto verifiedSafety = discoverSafety
            ? await GetVerifiedSafetyAsync(printer, backend, ct)
            : PrinterVerifiedSafetyDto.Unknown(source: "interactive.native-controls");
        bool supportsMovement = controlClient is ISupportsMovementDiscovery || discoversControls
            ? movement
            : (capabilities & BackendCapabilities.Movement) == BackendCapabilities.Movement;
        bool supportsTemperatureControl =
            (capabilities & BackendCapabilities.TemperatureControl) == BackendCapabilities.TemperatureControl &&
            (!discoversControls || temperature);
        return new PrinterBackendCapabilitiesDto(
            PrinterId: printer.Id,
            PrinterName: printer.Name,
            Backend: backend,
            SupportsCamera: (capabilities & BackendCapabilities.Camera) == BackendCapabilities.Camera,
            SupportsFileDownload: (capabilities & BackendCapabilities.FileDownload) == BackendCapabilities.FileDownload,
            SupportsFileList: (capabilities & BackendCapabilities.FileList) == BackendCapabilities.FileList,
            SupportsFileUpload: (capabilities & BackendCapabilities.FileUpload) == BackendCapabilities.FileUpload,
            SupportsStartPrint: (capabilities & BackendCapabilities.StartPrint) == BackendCapabilities.StartPrint,
            SupportsControlOperations: (capabilities & BackendCapabilities.ControlOperations) == BackendCapabilities.ControlOperations,
            SupportsFileMetadata: (capabilities & BackendCapabilities.FileMetadata) == BackendCapabilities.FileMetadata,
            SupportsMovement: supportsMovement,
            SupportsTemperatureControl: supportsTemperatureControl,
            SupportsPrinterInformation: (capabilities & BackendCapabilities.PrinterInformation) == BackendCapabilities.PrinterInformation,
            SupportsHistory: supportsHistory,
            SupportsFilamentControl: (capabilities & BackendCapabilities.FilamentControl) == BackendCapabilities.FilamentControl,
            SupportsObjectExclusion: (capabilities & BackendCapabilities.ObjectExclusion) == BackendCapabilities.ObjectExclusion)
        {
            // Interactive controls use native transport support. Verified safety remains
            // separate evidence for automated workflows, not a manual-command prerequisite.
            MovementSupportStatus = movementSupportStatus,
            SupportsRelativeMovement = movement && (!discoversControls || controls.SupportedAxes.Count > 0),
            SupportsAbsoluteMovement = movement && controls.SupportsAbsoluteMovement,

            SupportsDisableMotors = controls.SupportsDisableMotors && controlClient is ISupportsMotorControl,
            SupportsEmergencyStop = controlClient is ISupportsEmergencyStop,
            SupportsExtrusion = controls.SupportsExtrusion && controlClient is ISupportsExtrusionControl,
            SupportsZOffset = true,
            SupportsZOffsetAdjustment = controlClient is ISupportsZOffsetAdjustment,
            SupportsFanControl = controlClient is ISupportsFanControl,
            SupportsFanSpeedReadback = supportsFanReadback,
            SupportsSpeedFactorControl = speedFactor,
            SupportsFlowFactorControl = flowFactor,
            RuntimeFactorStepPercent = (speedFactor || flowFactor) && controlClient is ISupportsRuntimeFactorControl runtimeFactors
                ? runtimeFactors.RuntimeFactorStepPercent
                : null,
            RuntimeFactorMinimumPercent = (speedFactor || flowFactor) && controlClient is ISupportsRuntimeFactorControl runtimeFactorRange
                ? runtimeFactorRange.RuntimeFactorMinimumPercent
                : null,
            SupportsSensorTelemetry = controlClient is ISupportsSensorTelemetry,
            SupportsSensorControl = controlClient is ISupportsSensorControl,
            SupportsTemperatureControlDuringPrint = temperature && controls.SupportsTemperatureControlDuringPrint,
            SupportsHeaterShutdown = controlClient is ISupportsHeaterShutdown,
            SupportsZOffsetReadback = supportsZOffsetReadback,

            // SAVE_CONFIG does not persist SET_GCODE_OFFSET; M851/M500 is not universal
            // on OctoPrint firmware. Transport support alone cannot prove persistence.
            SupportsZOffsetFirmwareSave =
                verifiedSafety.Operations.FirmwareZOffsetSave.Support ==
                VerifiedSafetySupport.Supported,
            SupportsHoming = homing,
            SupportsHomingXY = movement && controls.SupportsHomingXY,
            SupportsHomingZ = movement && controls.SupportsHomingZ,
            SupportsHotendTemperature = temperature && controls.SupportsHotendTemperature,
            SupportsBedTemperature = temperature && controls.SupportsBedTemperature,

            SupportsFilamentLoad = controlClient is ISupportsFilamentControl,
            SupportsFilamentUnload = controlClient is ISupportsFilamentControl,
            SupportsFilamentChange = controlClient is ISupportsFilamentControl,
            SupportedAxes = movement ? controls.SupportedAxes.ToArray() : [],
            VerifiedSafety = verifiedSafety,
        };
    }

    private async Task<PrinterControlCapabilities?> GetDiscoveredControlsAsync(
        Printer printer,
        ISupportsControlCapabilityDiscovery discovery,
        CancellationToken ct)
    {
        string credentialFingerprint = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(printer.Credential))));
        var key = (
            typeof(ISupportsControlCapabilityDiscovery),
            printer.Id,
            printer.BackendUrl,
            printer.Revision,
            printer.ConfigurationRevision,
            credentialFingerprint);
        if (_movementCache?.TryGetValue(key, out PrinterControlCapabilities? cached) == true && cached is not null)
        {
            return cached;
        }

        PrinterControlCapabilities? discovered;
        try
        {
            discovered = await discovery.DiscoverControlCapabilitiesAsync(printer.BackendUrl, printer.Credential, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or TimeoutException or OperationCanceledException or JsonException
                or InvalidOperationException or UriFormatException)
        {
            return null;
        }

        if (discovered is not null)
        {
            _movementCache?.Set(key, discovered, TimeSpan.FromMinutes(1));
        }

        return discovered;
    }

    private async Task<PrinterMovementSupportStatus> GetMovementSupportStatusAsync(
        Printer printer,
        ISupportsMovementDiscovery discovery,
        CancellationToken ct)
    {
        string credentialFingerprint = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(printer.Credential))));
        var key = (
            typeof(ISupportsMovementDiscovery),
            printer.Id,
            printer.BackendUrl,
            printer.Revision,
            printer.ConfigurationRevision,
            credentialFingerprint);
        if (_movementCache?.TryGetValue(key, out bool cached) == true)
        {
            return cached
                ? PrinterMovementSupportStatus.Supported
                : PrinterMovementSupportStatus.Unsupported;
        }

        bool? supported = await discovery.SupportsMovementAsync(printer.BackendUrl, printer.Credential, ct);
        if (supported.HasValue)
        {
            _movementCache?.Set(key, supported.Value, TimeSpan.FromMinutes(1));
        }

        return supported switch
        {
            true => PrinterMovementSupportStatus.Supported,
            false => PrinterMovementSupportStatus.Unsupported,
            null => PrinterMovementSupportStatus.Unknown,
        };
    }

    private async Task<PrinterVerifiedSafetyDto> GetVerifiedSafetyAsync(
        Printer printer,
        PrinterBackend backend,
        CancellationToken ct)
    {
        string sourceRevision = printer.ConfigurationRevision.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        string dispatchUrl = printer.BackendUrl;
        var key = new VerifiedSafetyCacheKey(
            printer.Id,
            backend,
            dispatchUrl,
            printer.Revision,
            printer.ConfigurationRevision);
        long cacheGeneration =
            _verifiedSafetyCache?.GetGeneration(printer.Id) ?? 0;

        if (_verifiedSafetyCache?.TryGet(
                printer.Id,
                key,
                out PrinterVerifiedSafetyDto? cached) == true &&
            cached is not null)
        {
            return cached;
        }

        IBackendClient? backendClient;
        try
        {
            backendClient = _backendClientFactory?.GetClient(backend);
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException)
        {
            return PrinterVerifiedSafetyDto.Unknown(
                source: "backend.discovery.client-unavailable",
                sourceRevision: sourceRevision);
        }

        if (backendClient is not ISupportsVerifiedSafetyDiscovery discovery)
        {
            return PrinterVerifiedSafetyDto.Unknown(
                source: "backend.discovery.not-implemented",
                sourceRevision: sourceRevision);
        }

        PrinterVerifiedSafetyDto result;
        try
        {
            result = await discovery.DiscoverVerifiedSafetyAsync(
                dispatchUrl,
                printer.Credential,
                sourceRevision,
                ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            result = CreateUnavailableSafety(sourceRevision);
        }
        catch (HttpRequestException)
        {
            result = CreateUnavailableSafety(sourceRevision);
        }
        catch (JsonException)
        {
            result = CreateUnavailableSafety(sourceRevision);
        }
        catch (TimeoutException)
        {
            result = CreateUnavailableSafety(sourceRevision);
        }
        catch (InvalidOperationException)
        {
            result = CreateUnavailableSafety(sourceRevision);
        }
        catch (UriFormatException)
        {
            result = CreateUnavailableSafety(sourceRevision);
        }

        TimeSpan cacheDuration = TimeSpan.FromSeconds(15);
        if (_verifiedSafetyCache?.Set(
                printer.Id,
                key,
                result,
                cacheDuration,
                cacheGeneration) == false)
        {
            return PrinterVerifiedSafetyDto.Unknown(
                source: "backend.discovery.invalidated-during-probe",
                observedAtUtc: DateTime.UtcNow,
                sourceRevision: sourceRevision);
        }

        return result;
    }

    private static PrinterVerifiedSafetyDto CreateUnavailableSafety(
        string sourceRevision) =>
        PrinterVerifiedSafetyDto.Unknown(
            source: "backend.discovery.failed",
            observedAtUtc: DateTime.UtcNow,
            sourceRevision: sourceRevision);

    private sealed record VerifiedSafetyCacheKey(
        Guid PrinterId,
        PrinterBackend Backend,
        string BackendUrl,
        long Revision,
        long ConfigurationRevision);
}
