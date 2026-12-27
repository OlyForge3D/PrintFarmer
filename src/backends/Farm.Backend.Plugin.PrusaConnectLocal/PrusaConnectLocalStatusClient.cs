using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>
/// Printer status client for printers mapped to Prusa Connect Local devices.
/// </summary>
/// <remarks>
/// Reads the device live with the printer's stored credential (GET only). A disconnected or
/// unreachable device, or an unrecognised device state, never reports idle: the status is offline,
/// or online with no state, respectively. Cameras are not supported in phase 1.
/// </remarks>
public sealed class PrusaConnectLocalStatusClient : IPrinterStatusClient, IManagedSpoolProvider
{
    private readonly IPrusaConnectLocalClient? _client;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ICircuitBreakerService _circuitBreaker;
    private readonly ManagedSpoolProviderHelper _spoolProvider;
    private readonly ILogger<PrusaConnectLocalStatusClient> _logger;

    /// <summary>Creates a status client over a specific backend client.</summary>
    /// <param name="client">The Prusa Connect Local client.</param>
    /// <param name="circuitBreaker">The circuit breaker service.</param>
    /// <param name="spoolProvider">The managed spool provider.</param>
    /// <param name="logger">The logger.</param>
    public PrusaConnectLocalStatusClient(
        IPrusaConnectLocalClient client,
        ICircuitBreakerService circuitBreaker,
        ManagedSpoolProviderHelper spoolProvider,
        ILogger<PrusaConnectLocalStatusClient> logger)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(circuitBreaker);
        ArgumentNullException.ThrowIfNull(spoolProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _client = client;
        _circuitBreaker = circuitBreaker;
        _spoolProvider = spoolProvider;
        _logger = logger;
    }

    /// <summary>
    /// Runtime constructor used by <c>PrinterStatusClientFactory</c>. The factory disposes its
    /// activation scope before returning and the scoped client owns its HttpClient, so the backend
    /// client is resolved from a fresh scope per call.
    /// </summary>
    /// <param name="scopeFactory">The scope factory.</param>
    /// <param name="circuitBreaker">The circuit breaker service.</param>
    /// <param name="spoolProvider">The managed spool provider.</param>
    /// <param name="logger">The logger.</param>
    [ActivatorUtilitiesConstructor]
    public PrusaConnectLocalStatusClient(
        IServiceScopeFactory scopeFactory,
        ICircuitBreakerService circuitBreaker,
        ManagedSpoolProviderHelper spoolProvider,
        ILogger<PrusaConnectLocalStatusClient> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(circuitBreaker);
        ArgumentNullException.ThrowIfNull(spoolProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _scopeFactory = scopeFactory;
        _circuitBreaker = circuitBreaker;
        _spoolProvider = spoolProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public PrinterBackend SupportedBackend => PrinterBackend.PrusaConnectLocal;

    /// <inheritdoc />
    public async Task<PrinterStatusDto> GetPrinterStatusAsync(Printer printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);

        try
        {
            // Captured before the live read so ActiveJobElapsedSeconds can only make a job look older.
            DateTime observationStartedAtUtc = DateTime.UtcNow;
            PrinterCompositeStatus status = await ReadStatusAsync(printer, ct).ConfigureAwait(false);
            return new PrinterStatusDto(
                Id: printer.Id,
                IsOnline: status.IsOnline,
                State: NormalizedState(status),
                Progress: status.Progress,
                JobName: status.JobName,
                ThumbnailUrl: status.ThumbnailUrl,
                CameraStreamUrl: null,
                CameraSnapshotUrl: null,
                X: status.X,
                Y: status.Y,
                Z: status.Z,
                HotendTemp: status.HotendTemp,
                BedTemp: status.BedTemp,
                HotendTarget: status.HotendTarget,
                BedTarget: status.BedTarget,
                ExtruderTemperatures: status.ExtruderTemperatures,
                DetectedExtruderCount: status.DetectedExtruderCount,
                PrintTimeLeftSeconds: status.PrintTimeLeftSeconds,
                SpeedFactorPercent: status.SpeedFactorPercent,
                FlowFactorPercent: status.FlowFactorPercent)
            {
                RawActivityState = status.RawActivityState,
                FileName = status.JobFileName ?? PrinterStatusDto.ExtractFileName(status.JobName),
                Sensors = status.Sensors ?? [],
                ObservationStartedAtUtc = observationStartedAtUtc,
                ActiveJobElapsedSeconds = status.ActiveJobElapsedSeconds,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PrusaConnectLocal] Status read failed for printer {PrinterId}: {Reason}", printer.Id, ex.GetType().Name);
            return CreateOfflineStatus(printer.Id);
        }
    }

    /// <inheritdoc />
    public async Task<PrinterDto> GetPrinterDtoAsync(Printer printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);

        PrinterCompositeStatus status;
        try
        {
            status = await ReadStatusAsync(printer, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PrusaConnectLocal] Status read failed for printer {PrinterId}: {Reason}", printer.Id, ex.GetType().Name);
            status = PrusaConnectLocalStateMapper.Offline();
        }

        PrinterSpoolInfoDto? spoolInfo = await GetManagedSpoolInfoAsync(printer, ct).ConfigureAwait(false);
        return new PrinterDto(
            Id: printer.Id,
            Name: printer.Name,
            Notes: printer.Notes,
            IsOnline: status.IsOnline,
            State: NormalizedState(status),
            ManufacturerName: printer.Manufacturer?.Name,
            ModelName: printer.Model?.Name,
            Progress: status.Progress,
            JobName: status.JobName,
            FileName: status.JobFileName ?? PrinterStatusDto.ExtractFileName(status.JobName),
            ThumbnailUrl: status.ThumbnailUrl,
            CameraStreamUrl: null,
            CameraSnapshotUrl: null,
            Backend: PrinterBackend.PrusaConnectLocal,
            ApiKey: printer.ApiKey,
            Username: printer.Username,
            Password: printer.Password,
            OriginalServerUrl: printer.OriginalServerUrl,
            BackendPort: printer.BackendPort,
            FrontendPort: printer.FrontendPort,
            BackendUrl: printer.BackendUrl,
            FrontendUrl: printer.FrontendUrl,
            Location: printer.Location == null ? null : new LocationSummaryDto(printer.Location.Id, printer.Location.Name, printer.Location.Description),
            ObicoEnabled: printer.ObicoEnabled,
            PrintGuardEnabled: printer.PrintGuardEnabled)
        {
            SpoolInfo = spoolInfo,
        };
    }

    /// <inheritdoc />
    public Task<PrinterSpoolInfoDto?> GetManagedSpoolInfoAsync(Printer printer, CancellationToken ct)
        => _spoolProvider.GetManagedSpoolInfoAsync(printer, ct);

    /// <inheritdoc />
    public Task<string?> GetCameraStreamUrlAsync(Printer printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);
        return Task.FromResult<string?>(null);
    }

    /// <inheritdoc />
    public Task<string?> GetCameraSnapshotUrlAsync(Printer printer, CancellationToken ct) =>
        GetCameraStreamUrlAsync(printer, ct);

    /// <inheritdoc />
    public Task<bool> IsCameraAvailableAsync(Printer printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);
        return Task.FromResult(false);
    }

    // Never normalize a missing state: the normalizer would turn it into idle.
    private static string? NormalizedState(PrinterCompositeStatus status) =>
        status.IsOnline && status.State is not null ? PrinterStateNormalizer.NormalizeState(status.State) : null;

    private static PrinterStatusDto CreateOfflineStatus(Guid printerId) =>
        new(
            Id: printerId,
            IsOnline: false,
            State: null,
            Progress: null,
            JobName: null,
            ThumbnailUrl: null,
            CameraStreamUrl: null,
            CameraSnapshotUrl: null);

    private async Task<PrinterCompositeStatus> ReadStatusAsync(Printer printer, CancellationToken ct)
    {
        if (_scopeFactory is null)
        {
            return await ReadStatusAsync(_client!, printer, ct).ConfigureAwait(false);
        }

        AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            return await ReadStatusAsync(
                scope.ServiceProvider.GetRequiredService<IPrusaConnectLocalClient>(), printer, ct).ConfigureAwait(false);
        }
    }

    private Task<PrinterCompositeStatus> ReadStatusAsync(IPrusaConnectLocalClient client, Printer printer, CancellationToken ct)
    {
        CircuitBreaker breaker = _circuitBreaker.GetCircuitBreaker($"prusaconnectlocal-{printer.Id}");
        return breaker.ExecuteAsync(
            async token =>
            {
                try
                {
                    return await client.GetCompositeStatusAsync(printer.BackendUrl, printer.Credential, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                {
                    // The breaker counts HTTP cancellations as failures; a caller abort is not one.
                    throw new OperationCanceledException("Prusa Connect Local status read cancelled by caller.", ex, ct);
                }
            },
            ct);
    }
}
