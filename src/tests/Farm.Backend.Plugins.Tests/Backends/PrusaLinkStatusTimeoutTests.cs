using System.Diagnostics;
using Farm.Backend.Plugin.PrusaLink;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Diagnostics;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit.Abstractions;

namespace Farm.Backend.Plugins.Tests.Backends;

public sealed class PrusaLinkStatusTimeoutTests(ITestOutputHelper output)
{
    private const int PollSeconds = 2;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostedPoller_StalledRead_GoesOfflineWithinOneBudgetAndRecovers(bool stallJob)
    {
        await using WebApplication app = CreateServer();
        var secondPoll = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int polls = 0;

        async Task StallAsync(HttpContext context)
        {
            using var registration = context.RequestAborted.Register(() => disconnected.TrySetResult());
            stalled.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(8), context.RequestAborted);
        }

        app.MapGet("/api/v1/status", async context =>
        {
            if (Interlocked.Increment(ref polls) == 2)
            {
                secondPoll.SetResult(Stopwatch.GetTimestamp());
                if (!stallJob)
                {
                    await StallAsync(context);
                    return;
                }

                // A separate full timeout for /job would exceed the composite budget.
                await Task.Delay(TimeSpan.FromMilliseconds(1200), context.RequestAborted);
            }

            await context.Response.WriteAsJsonAsync(new { printer = new { state = "FINISHED" } });
        });
        app.MapGet("/api/v1/job", async context =>
        {
            if (stallJob && Volatile.Read(ref polls) == 2)
            {
                await StallAsync(context);
            }

            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        await app.StartAsync();
        var printer = CreatePrinter(app);
        await using ServiceProvider provider = CreateServices(printer);
        var poller = provider.GetServices<IHostedService>().OfType<PrusaLinkPollingService>().Single();
        var cache = provider.GetRequiredService<PrinterStatusCache>();
        try
        {
            await poller.StartAsync(CancellationToken.None);
            var initial = await WaitForOnlineAsync(cache, printer.Id);
            initial.Status.State.Should().Be("Complete");
            DateTime confirmedAt = DateTime.UtcNow;
            initial.StateEpochStartedAtUtc.Should().NotBeNull().And.BeOnOrBefore(confirmedAt);

            long start = await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await stalled.Task.WaitAsync(TimeSpan.FromSeconds(PollSeconds));
            while (cache.GetSnapshot(printer.Id)!.Status.IsOnline &&
                   Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(PollSeconds + 0.8))
            {
                await Task.Delay(20);
            }

            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            var offline = cache.GetSnapshot(printer.Id)!;
            output.WriteLine("Stalled /{0}: {1:F3}s since /status, budget {2}s, online={3}, state={4}",
                stallJob ? "job" : "status", elapsed.TotalSeconds, PollSeconds, offline.Status.IsOnline, offline.Status.State);
            offline.Status.IsOnline.Should().BeFalse();
            elapsed.TotalSeconds.Should().BeInRange(PollSeconds - 0.5, PollSeconds + 0.8);
            offline.LastSeenAtUtc.Should().Be(initial.LastSeenAtUtc);
            offline.LastOnlineObservationStartedAtUtc.Should().Be(initial.LastOnlineObservationStartedAtUtc);
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var recovered = await WaitForOnlineAsync(cache, printer.Id);
            recovered.Status.State.Should().Be("Complete");
            recovered.StateEpochStartedAtUtc.Should().BeAfter(confirmedAt);
            recovered.LastOnlineObservationStartedAtUtc.Should().BeAfter(offline.UpdatedAtUtc);
            recovered.LastOnlineObservationStartedAtUtc.Should().Be(recovered.Status.ObservationStartedAtUtc);
            output.WriteLine("Recovered {0} after {1:F3}s offline; confirmation={2:O}, new epoch={3:O}, observation={4:O}",
                recovered.Status.State, (recovered.UpdatedAtUtc - offline.UpdatedAtUtc).TotalSeconds,
                confirmedAt, recovered.StateEpochStartedAtUtc, recovered.LastOnlineObservationStartedAtUtc);
        }
        finally
        {
            await poller.StopAsync(CancellationToken.None);
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task HostedPoller_StalledStatus_PreservesWarmAssignedSpoolInCacheAndBroadcast()
    {
        await using WebApplication app = CreateServer();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapGet("/api/v1/status", async context =>
        {
            using var registration = context.RequestAborted.Register(() => disconnected.TrySetResult());
            await Task.Delay(TimeSpan.FromSeconds(8), context.RequestAborted);
        });
        await app.StartAsync();
        var printer = CreatePrinter(app);
        printer.Toolheads.Add(new Toolhead { CurrentSpoolId = 42 });
        var upstream = new Mock<ISpoolmanService>();
        upstream.Setup(s => s.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(42, "Sample", "PLA", 850, "336699", true, "Blue", "Synthetic"));
        var sent = new TaskCompletionSource<PrinterStatusUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = new Mock<IClientProxy>();
        proxy.Setup(p => p.SendCoreAsync("printerupdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((_, args, _) => sent.TrySetResult((PrinterStatusUpdate)args.Single()!))
            .Returns(Task.CompletedTask);
        var hub = new Mock<IHubContext<PrinterHub>>();
        hub.Setup(h => h.Clients.Group(It.IsAny<string>())).Returns(proxy.Object);
        await using ServiceProvider provider = CreateServices(printer, configure: services =>
        {
            services.AddMemoryCache();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton(upstream.Object);
            services.AddSingleton<ISpoolmanStatusCache, SpoolmanStatusCache>();
            services.AddSingleton(hub.Object);
        });
        var poller = provider.GetServices<IHostedService>().OfType<PrusaLinkPollingService>().Single();
        try
        {
            var spools = provider.GetRequiredService<ISpoolmanStatusCache>();
            (await spools.GetSpoolAsync(42, CancellationToken.None)).Should().NotBeNull();
            await poller.StartAsync(CancellationToken.None);
            var update = await sent.Task.WaitAsync(TimeSpan.FromSeconds(PollSeconds + 1));
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var cached = provider.GetRequiredService<PrinterStatusCache>().GetSnapshot(printer.Id)!;
            cached.Status.IsOnline.Should().BeFalse();
            update.IsOnline.Should().BeFalse();
            var expected = new PrinterSpoolInfoDto(true, 42, "Blue", "PLA", "#336699", "Blue", "Synthetic", 850);
            cached.Status.SpoolInfo.Should().Be(expected);
            update.SpoolInfo.Should().Be(expected);
            upstream.Verify(s => s.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            await poller.StopAsync(CancellationToken.None);
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData("/api/v1/status")]
    [InlineData("/api/v1/info")]
    [InlineData("/api/version")]
    [InlineData("spool")]
    public async Task HostedPoller_StalledStartupRead_PublishesWithinBudgetAndRetries(string stalledPath)
    {
        await using WebApplication app = CreateServer();
        var started = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var infoRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool infoRequestedDuringStall = false;
        int polls = 0;
        int stalls = 0;

        async Task StallAsync(CancellationToken ct)
        {
            using var registration = ct.Register(() =>
            {
                infoRequestedDuringStall = infoRequested.Task.IsCompleted;
                disconnected.TrySetResult();
            });
            await Task.Delay(TimeSpan.FromSeconds(8), ct);
        }

        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/api/v1/status" && Interlocked.Increment(ref polls) == 1)
            {
                started.SetResult(Stopwatch.GetTimestamp());
                // The spool lookup starts with the composite, so delaying status would only
                // shrink the metadata headroom and make the spool case timing-dependent (#4370).
                if (stalledPath is not "/api/v1/status" and not "spool")
                {
                    // Leave less than a full budget for optional startup metadata.
                    await Task.Delay(TimeSpan.FromMilliseconds(1200), context.RequestAborted);
                }
            }

            if (context.Request.Path == "/api/v1/info")
            {
                infoRequested.TrySetResult();
            }

            // Metadata reads may reach the server before /status, so key the stall on the
            // first request to the stalled path rather than on the /status count (#4371).
            if (context.Request.Path.Value == stalledPath && Interlocked.Exchange(ref stalls, 1) == 0)
            {
                await StallAsync(context.RequestAborted);
            }

            await next(context);
        });
        app.MapGet("/api/v1/status", () => new { printer = new { state = "FINISHED" } });
        app.MapGet("/api/v1/job", () => Results.NoContent());
        app.MapGet("/api/v1/info", () => new { mmu = true });
        app.MapGet("/api/version", () => new { version = "synthetic" });
        await app.StartAsync();
        var printer = CreatePrinter(app);
        var spools = new Mock<ISpoolmanStatusCache>();
        if (stalledPath == "spool")
        {
            printer.Toolheads.Add(new Toolhead { CurrentSpoolId = 42 });
            int lookups = 0;
            spools.Setup(s => s.GetSpoolAsync(42, It.IsAny<CancellationToken>()))
                .Returns(async (int _, CancellationToken ct) =>
                {
                    if (Interlocked.Increment(ref lookups) == 1)
                    {
                        await StallAsync(ct);
                    }

                    return null;
                });
        }

        await using ServiceProvider provider = CreateServices(printer, spools.Object);
        var poller = provider.GetServices<IHostedService>().OfType<PrusaLinkPollingService>().Single();
        var cache = provider.GetRequiredService<PrinterStatusCache>();
        try
        {
            await poller.StartAsync(CancellationToken.None);
            long start = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            while (cache.GetSnapshot(printer.Id) is null &&
                   Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(PollSeconds + 0.8))
            {
                await Task.Delay(20);
            }

            var first = cache.GetSnapshot(printer.Id);
            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            output.WriteLine("Startup {0}: {1:F3}s, published={2}, online={3}",
                stalledPath, elapsed.TotalSeconds, first is not null, first?.Status.IsOnline);
            first.Should().NotBeNull();
            first!.Status.IsOnline.Should().Be(stalledPath != "/api/v1/status");
            elapsed.TotalSeconds.Should().BeInRange(PollSeconds - 0.5, PollSeconds + 0.8);
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (stalledPath == "spool")
            {
                // Ordering, not wall-clock headroom: metadata must not wait for the stalled lookup.
                infoRequestedDuringStall.Should().BeTrue("a stalled spool lookup must not delay the startup metadata read");
            }
            else
            {
                printer.HasMmu.Should().BeNull();
            }

            var next = await WaitForOnlineAsync(cache, printer.Id, first.UpdatedAtUtc);
            next.Status.State.Should().Be("Complete");
            next.LastOnlineObservationStartedAtUtc.Should().BeAfter(first.UpdatedAtUtc);
            printer.HasMmu.Should().BeTrue("the next poll should retry startup metadata");
            if (stalledPath == "spool")
            {
                spools.Verify(s => s.GetSpoolAsync(42, It.IsAny<CancellationToken>()), Times.Exactly(2));
            }

            output.WriteLine("Startup {0}: fresh Complete with metadata after {1:F3}s",
                stalledPath, (next.UpdatedAtUtc - first.UpdatedAtUtc).TotalSeconds);
        }
        finally
        {
            await poller.StopAsync(CancellationToken.None);
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task HostedPoller_SlowStatusRead_StillSyncsStartupMetadataOnFirstPoll()
    {
        await using WebApplication app = CreateServer();
        var infoRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool infoRequestedBeforeStatusReturned = false;
        app.MapGet("/api/v1/status", async context =>
        {
            // Ordering, not wall-clock headroom: metadata must be requested while status is
            // still in flight, so slow status reads cannot starve it (#4371).
            try
            {
                await infoRequested.Task.WaitAsync(TimeSpan.FromSeconds(PollSeconds + 1), context.RequestAborted);
                infoRequestedBeforeStatusReturned = true;
            }
            catch (TimeoutException)
            {
                return;
            }

            // Use most of the budget, as a slow printer would.
            await Task.Delay(TimeSpan.FromMilliseconds(1200), context.RequestAborted);
            await context.Response.WriteAsJsonAsync(new { printer = new { state = "FINISHED" } });
        });
        app.MapGet("/api/v1/job", () => Results.NoContent());
        app.MapGet("/api/v1/info", () =>
        {
            infoRequested.TrySetResult();
            return new { mmu = true };
        });
        app.MapGet("/api/version", () => new { version = "synthetic" });
        await app.StartAsync();
        var printer = CreatePrinter(app);
        await using ServiceProvider provider = CreateServices(printer);
        var poller = provider.GetServices<IHostedService>().OfType<PrusaLinkPollingService>().Single();
        var cache = provider.GetRequiredService<PrinterStatusCache>();
        try
        {
            await poller.StartAsync(CancellationToken.None);
            var first = await WaitForOnlineAsync(cache, printer.Id);

            infoRequestedBeforeStatusReturned.Should().BeTrue("metadata must be read concurrently with status");
            first.Status.State.Should().Be("Complete");
            printer.HasMmu.Should().BeTrue("the first online poll must sync startup metadata");
        }
        finally
        {
            await poller.StopAsync(CancellationToken.None);
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task LiveStatus_CallerCancelsInFlight_DoesNotTripSharedBreaker()
    {
        await using WebApplication app = CreateServer();
        using var started = new SemaphoreSlim(0);
        int requests = 0;
        app.MapGet("/api/v1/status", async context =>
        {
            if (Interlocked.Increment(ref requests) <= 5)
            {
                started.Release();
                await Task.Delay(TimeSpan.FromSeconds(8), context.RequestAborted);
            }

            await context.Response.WriteAsJsonAsync(new { printer = new { state = "FINISHED" } });
        });
        app.MapGet("/api/v1/job", () => Results.NoContent());
        await app.StartAsync();
        try
        {
            var printer = CreatePrinter(app);
            await using ServiceProvider provider = CreateServices(printer);
            await using var scope = provider.CreateAsyncScope();
            var client = ActivatorUtilities.CreateInstance<PrusaLinkStatusClient>(scope.ServiceProvider);
            var breaker = provider.GetRequiredService<ICircuitBreakerService>().GetCircuitBreaker($"prusalink-{printer.Id}");
            for (int i = 0; i < 5; i++)
            {
                using var caller = new CancellationTokenSource();
                Task pending = i % 2 == 0
                    ? client.GetPrinterStatusAsync(printer, caller.Token)
                    : client.GetPrinterDtoAsync(printer, caller.Token);
                (await started.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
                await caller.CancelAsync();
                var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => pending.WaitAsync(TimeSpan.FromSeconds(PollSeconds)));
                cancellation.CancellationToken.Should().Be(caller.Token);
            }

            output.WriteLine("Five caller cancellations: breaker={0}, failures={1}", breaker.State, breaker.FailureCount);
            breaker.State.Should().Be(CircuitState.Closed);
            breaker.FailureCount.Should().Be(0);
            var healthy = await client.GetPrinterStatusAsync(printer, CancellationToken.None);
            healthy.IsOnline.Should().BeTrue();
            requests.Should().Be(6);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task Upload_LongerThanStatusBudget_ReceivesEntireFile()
    {
        await using WebApplication app = CreateServer();
        using var received = new MemoryStream();
        app.MapPut("/api/v1/files/usb/sample.gcode", async context =>
        {
            await Task.Delay(TimeSpan.FromSeconds(PollSeconds + 0.5), context.RequestAborted);
            await context.Request.Body.CopyToAsync(received, context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status201Created;
        });
        await app.StartAsync();
        try
        {
            var printer = CreatePrinter(app);
            await using ServiceProvider provider = CreateServices(printer);
            await using var scope = provider.CreateAsyncScope();
            var client = scope.ServiceProvider.GetRequiredService<IPrusaLinkApiClient>();
            byte[] payload = "; synthetic upload only\n"u8.ToArray();
            using var stream = new MemoryStream(payload);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            long start = Stopwatch.GetTimestamp();
            bool success = await client.UploadFileAsync(printer.ServerUrl, "/usb/", "sample.gcode", stream, ct: timeout.Token);
            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            success.Should().BeTrue();
            elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(PollSeconds));
            received.ToArray().Should().Equal(payload);
            output.WriteLine("Upload: {0} bytes intact after {1:F3}s, poll budget {2}s", received.Length, elapsed.TotalSeconds, PollSeconds);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task<PrinterStatusCacheSnapshot> WaitForOnlineAsync(
        PrinterStatusCache cache, Guid printerId, DateTime after = default)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            if (cache.GetSnapshot(printerId) is { Status.IsOnline: true } snapshot && snapshot.UpdatedAtUtc > after)
            {
                return snapshot;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    private static WebApplication CreateServer()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ListenOnEphemeralLoopbackPort();
        return builder.Build();
    }

    private static Printer CreatePrinter(WebApplication app) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Synthetic",
        Backend = (int)PrinterBackend.PrusaLink,
        BackendPort = new Uri(app.GetLoopbackBaseUrl()).Port,
        ServerUrl = app.GetLoopbackBaseUrl()
    };

    private static ServiceProvider CreateServices(
        Printer printer, ISpoolmanStatusCache? spools = null, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<BackendTimeoutSettings>(options => options.StatusPollTimeoutSeconds = PollSeconds);
        services.AddHttpClient("VettedEgress")
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseProxy = false });
        services.AddSignalR();
        services.AddSingleton<ICircuitBreakerService, CircuitBreakerService>();
        services.AddSingleton(spools ?? Mock.Of<ISpoolmanStatusCache>());
        services.AddScoped<ManagedSpoolProviderHelper>();
        services.AddSingleton(Mock.Of<IDiagnosticChannelService>());
        services.AddSingleton<PrinterStatusCache>();
        services.AddSingleton<IPrinterStatusCacheWriter>(provider => provider.GetRequiredService<PrinterStatusCache>());
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.Printers.GetByBackendWithToolheadsAsync(PrinterBackend.PrusaLink, It.IsAny<CancellationToken>()))
            .ReturnsAsync([printer]);
        unitOfWork.Setup(u => u.Printers.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        services.AddSingleton(unitOfWork.Object);
        new PrusaLinkBackendPlugin().RegisterAdditionalServices(services);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }
}
