using System.Collections.Concurrent;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Logging;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.AutoDispatch;
using Farm.Infrastructure.Services.SignalR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Queue.Dispatch;

/// <summary>
/// Runs an operator-confirmed ready dispatch outside the HTTP request lifetime so that a
/// slow printer upload is not cancelled when the client disconnects or times out.
/// </summary>
public interface IDetachedReadyDispatchRunner
{
    Task<QueuedPrintJobDto> StartAsync(
        Guid jobId,
        Guid printerId,
        string userId,
        string ifMatchJobRowVersion,
        byte[] expectedDispatchStateRowVersion,
        FilamentOverrideAuthorization? filamentOverride);

    /// <summary>
    /// Called once the request has returned before <paramref name="dispatch"/> finished.
    /// Logs the eventual outcome and broadcasts the printer's auto-dispatch state so
    /// clients do not wait for their next poll.
    /// </summary>
    void ObserveAfterHandoff(Task<QueuedPrintJobDto> dispatch, Guid jobId, Guid printerId);
}

/// <summary>
/// Default <see cref="IDetachedReadyDispatchRunner"/>; also a hosted service so shutdown can drain it.
/// </summary>
/// <remarks>
/// Shutdown keeps cancel-and-reconcile semantics (#3942): <c>ApplicationStopping</c> cancels
/// in-flight dispatches, and <see cref="IHostedService.StopAsync"/> waits, up to
/// <see cref="DefaultShutdownDrainTimeout"/>, for them to record their claim cleanup
/// (released before the backend call, <c>Unknown</c> with the printer lease retained after it)
/// before the process exits. The bound covers only this service's own wait, which starts after
/// later-registered hosted services stop; reconciliation remains the backstop if the container
/// is killed first.
/// </remarks>
public sealed class DetachedReadyDispatchRunner(
    IServiceScopeFactory scopeFactory,
    ILogger<DetachedReadyDispatchRunner> logger,
    IHostApplicationLifetime? lifetime = null,
    IHttpContextAccessor? httpContextAccessor = null,
    TimeSpan? shutdownDrainTimeout = null) : IDetachedReadyDispatchRunner, IHostedService
{
    public static readonly TimeSpan DefaultShutdownDrainTimeout = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<long, Task> _inFlight = new();
    private readonly TimeSpan _shutdownDrainTimeout = shutdownDrainTimeout ?? DefaultShutdownDrainTimeout;
    private long _nextDispatchId;

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        Task[] pending = _inFlight.Values.ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        Task all = Task.WhenAll(pending);
        try
        {
#pragma warning disable VSTHRD003 // tasks were started by this runner's StartAsync
            await all.WaitAsync(_shutdownDrainTimeout, cancellationToken).ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "{Count} detached ready dispatch(es) did not finish cleanup within {Timeout}; reconciliation will recover them",
                pending.Count(task => !task.IsCompleted),
                _shutdownDrainTimeout);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Host shutdown timeout elapsed while waiting for {Count} detached ready dispatch(es); reconciliation will recover them",
                pending.Count(task => !task.IsCompleted));
        }
        catch (Exception) when (all.IsCompleted)
        {
            // Cancelled or failed dispatches are expected during shutdown; their outcomes
            // are already persisted and observed by StartAsync/ObserveAfterHandoff.
        }
    }

    public Task<QueuedPrintJobDto> StartAsync(
        Guid jobId,
        Guid printerId,
        string userId,
        string ifMatchJobRowVersion,
        byte[] expectedDispatchStateRowVersion,
        FilamentOverrideAuthorization? filamentOverride)
    {
        CancellationToken stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        string? correlationId = CaptureCorrelationId();
        Task<QueuedPrintJobDto> dispatch = Task.Run(RunAsync, CancellationToken.None);
        long dispatchId = Interlocked.Increment(ref _nextDispatchId);
        _inFlight[dispatchId] = dispatch;
        _ = dispatch.ContinueWith(
            _ => _inFlight.TryRemove(dispatchId, out Task? _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        // Expected in-window failures are reported by the caller; this only keeps the
        // exception observed. Post-handoff failures are logged by ObserveAfterHandoff.
        _ = dispatch.ContinueWith(
            failed =>
            {
                using IDisposable? logScope = BeginLogScope(jobId, printerId, correlationId);
                logger.LogDebug(
                    failed.Exception,
                    "Detached ready dispatch faulted for job {JobId} on printer {PrinterId}",
                    jobId,
                    printerId);
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return dispatch;

        async Task<QueuedPrintJobDto> RunAsync()
        {
            using IDisposable? logScope = BeginLogScope(jobId, printerId, correlationId);
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            IJobDispatchService dispatcher =
                scope.ServiceProvider.GetRequiredService<IJobDispatchService>();
            return await dispatcher.DispatchBedClearConfirmedJobAsync(
                jobId,
                printerId,
                userId,
                ifMatchJobRowVersion,
                expectedDispatchStateRowVersion,
                filamentOverride,
                stopping);
        }
    }

    public void ObserveAfterHandoff(Task<QueuedPrintJobDto> dispatch, Guid jobId, Guid printerId)
    {
        string? correlationId = CaptureCorrelationId();
        _ = ObserveAsync();

        async Task ObserveAsync()
        {
            using IDisposable? logScope = BeginLogScope(jobId, printerId, correlationId);
            try
            {
#pragma warning disable VSTHRD003 // dispatch was started by this runner's StartAsync, not a foreign context
                QueuedPrintJobDto dispatched = await dispatch.ConfigureAwait(false);
#pragma warning restore VSTHRD003
                DispatchAttemptOutcome? outcome = dispatched.DispatchResult?.Outcome;
                if (outcome is not (DispatchAttemptOutcome.Accepted or DispatchAttemptOutcome.Unknown))
                {
                    logger.LogWarning(
                        "Handed-off ready dispatch for job {JobId} on printer {PrinterId} finished with outcome {Outcome}",
                        jobId,
                        printerId,
                        outcome?.ToString() ?? "Unavailable");
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Handed-off ready dispatch did not complete for job {JobId} on printer {PrinterId}",
                    jobId,
                    printerId);
            }

            try
            {
                await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                IAutoDispatchService autoDispatch =
                    scope.ServiceProvider.GetRequiredService<IAutoDispatchService>();
                IHubContext<PrinterHub> hub =
                    scope.ServiceProvider.GetRequiredService<IHubContext<PrinterHub>>();
                AutoDispatchStatusDto status =
                    await autoDispatch.GetStatusAsync(printerId, CancellationToken.None);
                await hub.Clients.Group(AuthorizedHubGroups.Printer(printerId))
                    .SendAsync(AutoDispatchService.AutoDispatchStateChangedEventName, status, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not broadcast auto-dispatch state after handed-off dispatch for printer {PrinterId}",
                    printerId);
            }
        }
    }

    // Captured while the originating request is still active; the detached work outlives it.
    private string? CaptureCorrelationId() =>
        CorrelationIdResolver.Resolve(httpContextAccessor?.HttpContext);

    private IDisposable? BeginLogScope(Guid jobId, Guid printerId, string? correlationId)
    {
        Dictionary<string, object?> scope = new()
        {
            ["JobId"] = jobId,
            ["PrinterId"] = printerId,
        };
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            scope[CorrelationIdResolver.ScopeKey] = correlationId;
        }

        return logger.BeginScope(scope);
    }
}
