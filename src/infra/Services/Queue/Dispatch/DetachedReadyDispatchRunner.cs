using Farm.Infrastructure.Dtos.PrintQueue;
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

        // Observe failures that occur after the caller has already handed off.
        _ = dispatch.ContinueWith(
            failed => logger.LogWarning(
                failed.Exception,
                "Detached ready dispatch did not complete for job {JobId} on printer {PrinterId}",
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
}
