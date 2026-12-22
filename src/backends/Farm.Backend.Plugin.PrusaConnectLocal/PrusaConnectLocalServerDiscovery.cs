using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.PrusaConnectLocal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>Adapts the read-only client's device enumeration to the server directory contract.</summary>
public sealed class PrusaConnectLocalDeviceDirectory(IPrusaConnectLocalClient client) : IPrusaConnectLocalDeviceDirectory
{
    /// <inheritdoc />
    public async Task<PrusaConnectLocalDeviceListing> ListDevicesAsync(Uri origin, string? apiKey, CancellationToken ct)
    {
        PrinterCredential? credential = string.IsNullOrEmpty(apiKey) ? null : PrinterCredential.FromApiKey(apiKey);
        PrusaConnectLocalDeviceList list = await client.ListDevicesAsync(origin, credential, ct).ConfigureAwait(false);
        List<PrusaConnectLocalDeviceInfo> devices = list.Devices
            .Select(d => new PrusaConnectLocalDeviceInfo(d.DeviceId, d.Name, d.Model, d.Serial, d.Firmware, d.Connected))
            .ToList();
        return new PrusaConnectLocalDeviceListing(devices, list.Completeness);
    }
}

/// <summary>
/// Periodically synchronizes every enabled Prusa Connect Local server so printers newly added to a
/// server are enrolled without operator action (issue #4242).
/// </summary>
public sealed class PrusaConnectLocalServerDiscoveryService(
    IServiceScopeFactory scopeFactory,
    ILogger<PrusaConnectLocalServerDiscoveryService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    /// <summary>Delay before the first sync after start-up.</summary>
    public static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(1);

    /// <summary>Interval between syncs.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>Runs one sync pass over all enabled servers.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the pass finishes.</returns>
    internal async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            IPrusaConnectLocalServerSyncService sync = scope.ServiceProvider.GetRequiredService<IPrusaConnectLocalServerSyncService>();
            IReadOnlyList<PrusaConnectLocalSyncResult> results = await sync.SyncAllEnabledAsync(ct).ConfigureAwait(false);
            foreach (PrusaConnectLocalSyncResult result in results.Where(r => r.Enrolled > 0 || r.Adopted > 0))
            {
                logger.LogInformation(
                    "Prusa Connect Local server {ServerId}: enrolled {Enrolled}, linked {Adopted}, needing attention {Conflicts}",
                    result.ServerId,
                    result.Enrolled,
                    result.Adopted,
                    result.Conflicts);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Prusa Connect Local server discovery pass failed");
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, _time, stoppingToken).ConfigureAwait(false);
            using PeriodicTimer timer = new(Interval, _time);
            do
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }
}
