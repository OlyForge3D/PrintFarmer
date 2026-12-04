using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.AutoDispatch;
using Farm.Infrastructure.Services.SignalR;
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

public sealed class DetachedReadyDispatchRunner(
    IServiceScopeFactory scopeFactory,
    ILogger<DetachedReadyDispatchRunner> logger,
    IHostApplicationLifetime? lifetime = null) : IDetachedReadyDispatchRunner
{
    public Task<QueuedPrintJobDto> StartAsync(
        Guid jobId,
        Guid printerId,
        string userId,
        string ifMatchJobRowVersion,
        byte[] expectedDispatchStateRowVersion,
        FilamentOverrideAuthorization? filamentOverride)
    {
        CancellationToken stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        Task<QueuedPrintJobDto> dispatch = Task.Run(RunAsync, CancellationToken.None);

        // Expected in-window failures are reported by the caller; this only keeps the
        // exception observed. Post-handoff failures are logged by ObserveAfterHandoff.
        _ = dispatch.ContinueWith(
            failed => logger.LogDebug(
                failed.Exception,
                "Detached ready dispatch faulted for job {JobId} on printer {PrinterId}",
                jobId,
                printerId),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return dispatch;

        async Task<QueuedPrintJobDto> RunAsync()
        {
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
        _ = ObserveAsync();

        async Task ObserveAsync()
        {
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
                    .SendAsync(AutoDispatchStateChangedEventName, status, CancellationToken.None);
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

    public const string AutoDispatchStateChangedEventName = "autodispatchstatechanged";
}
