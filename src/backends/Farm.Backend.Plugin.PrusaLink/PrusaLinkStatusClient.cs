using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Farm.Backend.Plugin.PrusaLink;

/// <summary>
/// Printer status client for PrusaLink backend (Prusa 3D printer firmware).
/// Implements IPrinterStatusClient for PrusaLink-specific status retrieval.
/// Implements IManagedSpoolProvider for PrintFarmer-managed spool tracking (no native Spoolman).
/// </summary>
public class PrusaLinkStatusClient : IPrinterStatusClient, IManagedSpoolProvider
{
    private readonly IPrusaLinkClient? _client;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ICircuitBreakerService _circuitBreaker;
    private readonly ManagedSpoolProviderHelper _spoolProvider;
    private readonly ILogger<PrusaLinkStatusClient> _logger;

    public PrinterBackend SupportedBackend => PrinterBackend.PrusaLink;

    public PrusaLinkStatusClient(
        IPrusaLinkClient client,
        ICircuitBreakerService circuitBreaker,
        ManagedSpoolProviderHelper spoolProvider,
        ILogger<PrusaLinkStatusClient> logger)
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
    /// activation scope before returning, and the scoped <see cref="IPrusaLinkApiClient"/> owns
    /// (and disposes) its HttpClient, so the PrusaLink client is resolved from a fresh scope per call.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public PrusaLinkStatusClient(
        IServiceScopeFactory scopeFactory,
        ICircuitBreakerService circuitBreaker,
        ManagedSpoolProviderHelper spoolProvider,
        ILogger<PrusaLinkStatusClient> logger)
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

    private async Task<T> WithClientAsync<T>(Func<IPrusaLinkClient, Task<T>> operation)
    {
        if (_scopeFactory is null)
        {
            return await operation(_client!);
        }

        await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        return await operation(scope.ServiceProvider.GetRequiredService<IPrusaLinkClient>());
    }

    private Task<PrusaCompositeStatus> ReadStatusAsync(IPrusaLinkClient client, Printer printer, CancellationToken ct)
    {
        CircuitBreaker breaker = _circuitBreaker.GetCircuitBreaker($"prusalink-{printer.Id}");
        return breaker.ExecuteAsync(
            async token =>
            {
                try
                {
                    return await client.GetCompositeStatusAsync(printer.BackendUrl, printer.Credential, token);
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                {
                    // The breaker counts HTTP TaskCanceledException as a failure. A caller abort is not one.
                    throw new OperationCanceledException("PrusaLink status read cancelled by caller.", ex, ct);
                }
            },
            ct);
    }

    public async Task<PrinterStatusDto> GetPrinterStatusAsync(Printer printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);

        try
        {
            PrusaCompositeStatus status = await WithClientAsync(client => ReadStatusAsync(client, printer, ct));

            PrinterStatusDto dto = new(
                Id: printer.Id,
                IsOnline: status.IsOnline,
                State: status.State,
                Progress: status.Progress,
                JobName: status.JobName,
                ThumbnailUrl: status.ThumbnailUrl,
                CameraStreamUrl: status.CameraStreamUrl,
                CameraSnapshotUrl: status.CameraSnapshotUrl,
                X: status.AxisX,
                Y: status.AxisY,
                Z: status.AxisZ,
                HotendTemp: status.HotendTemp,
                BedTemp: status.BedTemp,
                HotendTarget: status.HotendTarget,
                BedTarget: status.BedTarget,
                PrintTimeLeftSeconds: status.TimeRemainingSeconds,
                SpeedMultiplier: status.SpeedMultiplier,
                ThumbnailCacheIdentity: status.ThumbnailCacheIdentity)
            {
                ProviderConfirmedNoCurrentJob = status.IsOnline && status.NoCurrentJobConfirmed,
                ActiveJobRunId = status.JobRunId,
            };
            return status.Sensors is null ? dto : dto with { Sensors = status.Sensors };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("[PrusaLink] Status timeout for printer {PrinterId}", printer.Id);
            return CreateOfflineStatus(printer.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PrusaLink] Error getting status for printer {PrinterId}: {Message}", printer.Id, ex.Message);
            return CreateOfflineStatus(printer.Id);
        }
    }

    public async Task<PrinterDto> GetPrinterDtoAsync(Printer printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);

        try
        {
            PrinterDto dto = await WithClientAsync(async client =>
            {
                PrusaCompositeStatus status = await ReadStatusAsync(client, printer, ct);

                return status == null
                    ? throw new InvalidOperationException($"Failed to retrieve status for printer {printer.Id}")
                    : await client.CreatePrinterDtoAsync(printer, status, ct);
            });

            PrinterSpoolInfoDto? spoolInfo = await GetManagedSpoolInfoAsync(printer, ct);

            return spoolInfo is not null ? dto with { SpoolInfo = spoolInfo } : dto;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError("[PrusaLink] Error getting printer DTO for {PrinterId}: {Message}", printer.Id, ex.Message);
            throw;
        }
    }

    public Task<PrinterSpoolInfoDto?> GetManagedSpoolInfoAsync(Printer printer, CancellationToken ct)
        => _spoolProvider.GetManagedSpoolInfoAsync(printer, ct);

    public async Task<string?> GetCameraStreamUrlAsync(Printer printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);

        // PrusaLink camera URLs are not supported due to encoding issues
        _logger.LogWarning("[PrusaLink] Camera stream URLs are not supported for PrusaLink printer {PrinterId}", printer.Id);
        await Task.CompletedTask;
        return null;
    }

    public async Task<string?> GetCameraSnapshotUrlAsync(Printer printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);

        // PrusaLink camera URLs are not supported due to encoding issues
        _logger.LogWarning("[PrusaLink] Camera snapshot URLs are not supported for PrusaLink printer {PrinterId}", printer.Id);
        await Task.CompletedTask;
        return null;
    }

    public async Task<bool> IsCameraAvailableAsync(Printer printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);

        // PrusaLink does not provide camera URLs due to encoding issues
        await Task.CompletedTask;
        return false;
    }

    private static PrinterStatusDto CreateOfflineStatus(Guid printerId)
    {
        return new PrinterStatusDto(
            Id: printerId,
            IsOnline: false,
            State: null,
            Progress: null,
            JobName: null,
            ThumbnailUrl: null,
            CameraStreamUrl: null,
            CameraSnapshotUrl: null);
    }
}
