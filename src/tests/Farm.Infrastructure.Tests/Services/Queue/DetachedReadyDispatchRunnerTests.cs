using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.AutoDispatch;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.SignalR;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
                DetachedReadyDispatchRunner.AutoDispatchStateChangedEventName,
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
}
