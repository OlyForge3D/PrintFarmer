using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Spoolman;

/// <summary>Retries confirmed deletions whose local cleanup could not reach the database.</summary>
public sealed class DeletedSpoolCleanupRecovery(
    IDeletedSpoolReferenceCleaner cleaner,
    SpoolBindingMutationGate mutationGate,
    ILogger<DeletedSpoolCleanupRecovery> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Channel<PendingCleanup> _pending = Channel.CreateBounded<PendingCleanup>(256);

    internal void Enqueue(string baseUrl, int spoolId)
    {
        if (!_pending.Writer.TryWrite(new PendingCleanup(baseUrl, spoolId, RemainingAttempts: 6)))
        {
            logger.LogError("Local spool cleanup recovery queue is full; deleted spool {SpoolId} needs reconciliation", spoolId);
        }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (PendingCleanup pending in _pending.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _clock, stoppingToken).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var lease = await mutationGate.EnterAsync(pending.BaseUrl, pending.SpoolId, timeout.Token).ConfigureAwait(false);
                lease?.MarkDeleted();
                _ = await cleaner.ClearDeletedCentralSpoolAsync(pending.BaseUrl, pending.SpoolId, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !stoppingToken.IsCancellationRequested)
            {
                if (pending.RemainingAttempts > 1 &&
                    _pending.Writer.TryWrite(pending with { RemainingAttempts = pending.RemainingAttempts - 1 }))
                {
                    logger.LogWarning(ex, "Local cleanup for deleted spool {SpoolId} will be retried", pending.SpoolId);
                }
                else
                {
                    logger.LogError(ex, "Local cleanup recovery exhausted for deleted spool {SpoolId}", pending.SpoolId);
                }
            }
        }
    }

    private sealed record PendingCleanup(string BaseUrl, int SpoolId, int RemainingAttempts);
}
