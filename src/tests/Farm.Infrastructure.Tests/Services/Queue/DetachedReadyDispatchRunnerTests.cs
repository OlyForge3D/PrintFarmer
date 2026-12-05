using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Logging;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.AutoDispatch;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Startup;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Farm.Infrastructure.Tests.Services.Queue;

public sealed class DetachedReadyDispatchRunnerTests
{
    private sealed class ScopeMarker
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    [Fact]
    public async Task StartAsync_ResolvesDispatcherFromFreshScopePerRun_WithApplicationStoppingToken()
    {
        using CancellationTokenSource stopping = new();
        Mock<IHostApplicationLifetime> lifetime = new();
        lifetime.SetupGet(value => value.ApplicationStopping).Returns(stopping.Token);
        ConcurrentQueue<(ScopeMarker Scope, CancellationToken Token)> calls = new();

        ServiceCollection services = new();
        services.AddScoped<ScopeMarker>();
        services.AddScoped<IJobDispatchService>(provider =>
        {
            ScopeMarker marker = provider.GetRequiredService<ScopeMarker>();
            Mock<IJobDispatchService> dispatcher = new();
            dispatcher
                .Setup(value => value.DispatchBedClearConfirmedJobAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<Guid>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<byte[]>(),
                    It.IsAny<FilamentOverrideAuthorization?>(),
                    It.IsAny<CancellationToken>()))
                .Returns((Guid _, Guid _, string _, string _, byte[] _, FilamentOverrideAuthorization? _, CancellationToken token) =>
                {
                    calls.Enqueue((marker, token));
                    return Task.FromResult(new QueuedPrintJobDto());
                });
            return dispatcher.Object;
        });
        await using ServiceProvider root = services.BuildServiceProvider();
        DetachedReadyDispatchRunner runner = new(
            root.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DetachedReadyDispatchRunner>.Instance,
            lifetime.Object);

        await runner.StartAsync(Guid.NewGuid(), Guid.NewGuid(), "user", "etag", [1], null);
        await runner.StartAsync(Guid.NewGuid(), Guid.NewGuid(), "user", "etag", [1], null);

        (ScopeMarker Scope, CancellationToken Token)[] observed = calls.ToArray();
        observed.Should().HaveCount(2);
        observed.Should().OnlyContain(call => call.Token == stopping.Token);
        observed[0].Scope.Should().NotBeSameAs(observed[1].Scope);
    }

    [Fact]
    public async Task StopAsync_WaitsForCancelledDispatchToFinishClaimCleanup()
    {
        using CancellationTokenSource stopping = new();
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cleanupGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cleanupRecorded = false;
        DetachedReadyDispatchRunner runner = CreateRunner(
            stopping,
            async token =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    cancelled.TrySetResult();
#pragma warning disable VSTHRD003 // test-owned completion source
                    await cleanupGate.Task;
#pragma warning restore VSTHRD003
                    Volatile.Write(ref cleanupRecorded, true);
                    throw;
                }

                return new QueuedPrintJobDto();
            },
            TimeSpan.FromSeconds(30));
        Task<QueuedPrintJobDto> dispatch =
            runner.StartAsync(Guid.NewGuid(), Guid.NewGuid(), "user", "etag", [1], null);

        await stopping.CancelAsync();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task stop = ((IHostedService)runner).StopAsync(CancellationToken.None);
        await Task.Delay(100);
        stop.IsCompleted.Should().BeFalse("shutdown must wait for the cancelled dispatch's claim cleanup");

        cleanupGate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(10));

        Volatile.Read(ref cleanupRecorded).Should().BeTrue();
        dispatch.IsCanceled.Should().BeTrue();
    }

    [Fact]
    public async Task StopAsync_ReturnsAtDrainTimeoutWhenDispatchDoesNotFinish()
    {
        using CancellationTokenSource stopping = new();
        TaskCompletionSource<QueuedPrintJobDto> never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DetachedReadyDispatchRunner runner = CreateRunner(
            stopping,
#pragma warning disable VSTHRD003 // test-owned completion source
            _ => never.Task,
#pragma warning restore VSTHRD003
            TimeSpan.FromMilliseconds(100));
        Task<QueuedPrintJobDto> dispatch =
            runner.StartAsync(Guid.NewGuid(), Guid.NewGuid(), "user", "etag", [1], null);

        await stopping.CancelAsync();
        await ((IHostedService)runner).StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        dispatch.IsCompleted.Should().BeFalse();
        never.SetResult(new QueuedPrintJobDto());
    }

    [Fact]
    public async Task StopAsync_DoesNotWaitForDispatchesThatAlreadyFinished()
    {
        using CancellationTokenSource stopping = new();
        DetachedReadyDispatchRunner runner = CreateRunner(
            stopping,
            _ => Task.FromResult(new QueuedPrintJobDto()),
            TimeSpan.FromSeconds(30));
        await runner.StartAsync(Guid.NewGuid(), Guid.NewGuid(), "user", "etag", [1], null);

        Task stop = ((IHostedService)runner).StopAsync(CancellationToken.None);

        stop.IsCompletedSuccessfully.Should().BeTrue();
        await stop;
    }

    private static DetachedReadyDispatchRunner CreateRunner(
        CancellationTokenSource stopping,
        Func<CancellationToken, Task<QueuedPrintJobDto>> dispatch,
        TimeSpan drainTimeout)
    {
        Mock<IHostApplicationLifetime> lifetime = new();
        lifetime.SetupGet(value => value.ApplicationStopping).Returns(stopping.Token);
        Mock<IJobDispatchService> dispatcher = new();
        dispatcher
            .Setup(value => value.DispatchBedClearConfirmedJobAsync(
                It.IsAny<Guid>(),
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<FilamentOverrideAuthorization?>(),
                It.IsAny<CancellationToken>()))
            .Returns((Guid _, Guid _, string _, string _, byte[] _, FilamentOverrideAuthorization? _, CancellationToken token) =>
                dispatch(token));
        ServiceCollection services = new();
        services.AddScoped(_ => dispatcher.Object);
        ServiceProvider root = services.BuildServiceProvider();
        return new DetachedReadyDispatchRunner(
            root.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DetachedReadyDispatchRunner>.Instance,
            lifetime.Object,
            shutdownDrainTimeout: drainTimeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObserveAfterHandoff_BroadcastsAutoDispatchStateWhenDispatchFinishes(bool fault)
    {
        Guid printerId = Guid.NewGuid();
        AutoDispatchStatusDto status = new();
        TaskCompletionSource<object?[]> sent =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IClientProxy> proxy = new();
        proxy
            .Setup(value => value.SendCoreAsync(
                AutoDispatchService.AutoDispatchStateChangedEventName,
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .Callback((string _, object?[] args, CancellationToken _) => sent.TrySetResult(args))
            .Returns(Task.CompletedTask);
        Mock<IHubClients> clients = new();
        clients.Setup(value => value.Group(AuthorizedHubGroups.Printer(printerId))).Returns(proxy.Object);
        Mock<IHubContext<PrinterHub>> hub = new();
        hub.SetupGet(value => value.Clients).Returns(clients.Object);
        Mock<IAutoDispatchService> autoDispatch = new();
        autoDispatch
            .Setup(value => value.GetStatusAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(status);

        ServiceCollection services = new();
        services.AddSingleton(hub.Object);
        services.AddScoped(_ => autoDispatch.Object);
        await using ServiceProvider root = services.BuildServiceProvider();
        DetachedReadyDispatchRunner runner = new(
            root.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DetachedReadyDispatchRunner>.Instance);
        TaskCompletionSource<QueuedPrintJobDto> dispatch =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        runner.ObserveAfterHandoff(dispatch.Task, Guid.NewGuid(), printerId);
        sent.Task.IsCompleted.Should().BeFalse();
        if (fault)
        {
            dispatch.SetException(new InvalidOperationException("upload failed"));
        }
        else
        {
            dispatch.SetResult(new QueuedPrintJobDto());
        }

        object?[] args = await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        args.Should().ContainSingle().Which.Should().BeSameAs(status);
    }

    [Fact]
    public async Task DetachedDispatchLogs_KeepOriginatingRequestCorrelationIdAfterRequestEnds()
    {
        Mock<IStartupStatus> startupStatus = new();
        startupStatus.SetupGet(status => status.IsDatabaseSchemaReady).Returns(true);
        startupStatus.SetupGet(status => status.IsFailed).Returns(false);
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"detached-dispatch-correlation-{Guid.NewGuid()}")
            .Options;
        using SemaphoreSlim release = new(0);
        ILogger? dispatcherLogger = null;

        ServiceCollection services = new();
        services.AddHttpContextAccessor();
        services.AddScoped(_ => new AppDbContext(dbOptions));
        services.AddScoped<IJobDispatchService>(_ =>
        {
            Mock<IJobDispatchService> dispatcher = new();
            dispatcher
                .Setup(value => value.DispatchBedClearConfirmedJobAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<Guid>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<byte[]>(),
                    It.IsAny<FilamentOverrideAuthorization?>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (Guid jobId, Guid _, string _, string _, byte[] _, FilamentOverrideAuthorization? _, CancellationToken _) =>
                {
                    await release.WaitAsync();
                    dispatcherLogger!.LogWarning("Dispatching job {JobId}", jobId);
                    return new QueuedPrintJobDto();
                });
            return dispatcher.Object;
        });
        await using ServiceProvider root = services.BuildServiceProvider();
        using SystemLogLoggerProvider provider = new(root, startupStatus.Object, LogLevel.Warning);
        using LoggerFactory loggerFactory = new([provider]);
        dispatcherLogger = loggerFactory.CreateLogger("Dispatcher");
        IHttpContextAccessor accessor = root.GetRequiredService<IHttpContextAccessor>();
        DetachedReadyDispatchRunner runner = new(
            root.GetRequiredService<IServiceScopeFactory>(),
            loggerFactory.CreateLogger<DetachedReadyDispatchRunner>(),
            httpContextAccessor: accessor);

        Guid firstJob = Guid.NewGuid();
        Guid secondJob = Guid.NewGuid();
        List<Task<QueuedPrintJobDto>> dispatches = [];
        foreach ((Guid jobId, string correlationId) in new[] { (firstJob, "request-a"), (secondJob, "request-b") })
        {
            DefaultHttpContext request = new();
            request.Request.Headers["X-Correlation-Id"] = correlationId;
            accessor.HttpContext = request;
            Task<QueuedPrintJobDto> dispatch = runner.StartAsync(jobId, Guid.NewGuid(), "user", "etag", [1], null);
            runner.ObserveAfterHandoff(dispatch, jobId, Guid.NewGuid());
            dispatches.Add(dispatch);

            // The request completes and its context is torn down before the dispatch logs.
            accessor.HttpContext = null;
        }

        release.Release(2);
        await Task.WhenAll(dispatches).WaitAsync(TimeSpan.FromSeconds(10));
        dispatcherLogger.LogWarning("Unrelated background log");

        string runnerSource = typeof(DetachedReadyDispatchRunner).FullName!;
        await using AppDbContext assertionContext = new(dbOptions);
        List<(string Message, string? CorrelationId)> persisted = [];
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (persisted.Count < 7 && DateTime.UtcNow < deadline)
        {
            persisted = (await assertionContext.SystemLogs
                    .Where(log => log.Source == "Dispatcher" || log.Source == runnerSource)
                    .Select(log => new { log.Message, log.CorrelationId })
                    .ToListAsync())
                .Select(log => (log.Message, log.CorrelationId))
                .ToList();
            if (persisted.Count < 7)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25));
            }
        }

        // Per job: the dispatcher's own log, the observer's outcome warning and its broadcast warning.
        persisted.Should().HaveCount(7);
        persisted.Should().ContainSingle(log => log.Message == "Unrelated background log")
            .Which.CorrelationId.Should().BeNull();
        persisted.Where(log => log.Message.Contains(firstJob.ToString()))
            .Should().HaveCount(2).And.OnlyContain(log => log.CorrelationId == "request-a");
        persisted.Where(log => log.Message.Contains(secondJob.ToString()))
            .Should().HaveCount(2).And.OnlyContain(log => log.CorrelationId == "request-b");
        persisted.Where(log => log.Message.StartsWith("Could not broadcast"))
            .Select(log => log.CorrelationId)
            .Should().BeEquivalentTo(["request-a", "request-b"]);
    }
}
