using System;
using System.Threading;
using System.Threading.Tasks;
using Farm.Infrastructure.Repositories.SystemLogs;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.SystemLogs;

public class SystemLogCleanupService(IServiceScopeFactory scopeFactory, ILogger<SystemLogCleanupService> logger) : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory = scopeFactory;
    private readonly ILogger<SystemLogCleanupService> _logger = logger;
    private readonly TimeSpan _cleanupInterval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RunOnceAsync(stoppingToken);

            try
            {
                await Task.Delay(_cleanupInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    internal async Task RunOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            stoppingToken.ThrowIfCancellationRequested();
            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
            ISystemLogRepository logRepository = scope.ServiceProvider.GetRequiredService<ISystemLogRepository>();
            ISettingsService settingsService = scope.ServiceProvider.GetRequiredService<ISettingsService>();

            int retentionDays = settingsService.Get<SystemLogSettings>().RetentionDays;
            DateTime cutoff = DateTime.UtcNow.AddDays(-retentionDays);
            long deletedCount = 0;
            while (true)
            {
                stoppingToken.ThrowIfCancellationRequested();
                int batchDeleted = await logRepository.DeleteLogsOlderThanBatchAsync(cutoff, stoppingToken);
                if (batchDeleted == 0)
                {
                    break;
                }

                deletedCount += batchDeleted;
            }

            if (deletedCount > 0)
            {
                _logger.LogInformation("SystemLogCleanupService: Deleted {DeletedCount} logs older than {RetentionDays} days", deletedCount, retentionDays);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Completed batches stay committed; shutdown is not a cleanup failure.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SystemLogCleanupService: Error during log cleanup");
        }
    }
}
