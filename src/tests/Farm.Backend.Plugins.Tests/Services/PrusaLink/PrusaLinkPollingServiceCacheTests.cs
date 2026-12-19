using System.Reflection;
using Farm.Backend.Plugin.PrusaLink;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Spoolman;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Backend.Plugins.Tests.Services.PrusaLink;

/// <summary>
/// Unit tests for the printer-row caching + invalidation behavior added to
/// <see cref="PrusaLinkPollingService"/> for issue #1763. Before this change, every 5s poll tick
/// re-opened a DI scope and re-queried (and re-decrypted) the printer row via
/// <c>GetPrinterAsync</c>. Now <c>PollPrinterAsync</c> only reads the row once - it is seeded by
/// the 30s reconciliation loop and cleared explicitly on printer edit - so steady-state polling
/// does zero per-tick DB reads for the printer row.
/// </summary>
public class PrusaLinkPollingServiceCacheTests : IDisposable
{
    private readonly Mock<IPrusaLinkClient> _prusaLinkClient = new(MockBehavior.Loose);
    private readonly Mock<IPrintJobCompletionService> _completion = new();
    private readonly Mock<IPrinterStatusCacheWriter> _cache = new();
    private readonly Mock<IClientProxy> _client = new();
    private readonly Mock<IPrintersRepository> _printersRepository = new(MockBehavior.Loose);
    private readonly Mock<IUnitOfWork> _unitOfWork = new(MockBehavior.Loose);
    private readonly PrusaLinkPollingService _service;
    private readonly MethodInfo _pollPrinterAsync;
    private readonly MethodInfo _onPrinterInvalidated;
    private readonly MethodInfo _tryPublishCachedPrinter;
    private readonly FieldInfo _printerStatesField;
    private readonly FieldInfo _invalidationGenerationsField;
    private readonly Type _pollingStateType;
    private Action? _endTick;

    public PrusaLinkPollingServiceCacheTests()
    {
        _unitOfWork.Setup(u => u.Printers).Returns(_printersRepository.Object);

        var spoolProvider = new ManagedSpoolProviderHelper(
            new Mock<ISpoolmanStatusCache>(MockBehavior.Loose).Object,
            NullLogger<ManagedSpoolProviderHelper>.Instance);

        Mock<IServiceProvider> serviceProvider = new(MockBehavior.Loose);
        serviceProvider.Setup(p => p.GetService(typeof(IPrusaLinkClient))).Returns(_prusaLinkClient.Object);
        serviceProvider.Setup(p => p.GetService(typeof(IPrintJobCompletionService))).Returns(_completion.Object);
        serviceProvider.Setup(p => p.GetService(typeof(IUnitOfWork))).Returns(_unitOfWork.Object);
        serviceProvider.Setup(p => p.GetService(typeof(ManagedSpoolProviderHelper))).Returns(spoolProvider);

        Mock<IServiceScope> scope = new(MockBehavior.Loose);
        scope.Setup(s => s.ServiceProvider).Returns(serviceProvider.Object);

        Mock<IServiceScopeFactory> scopeFactory = new(MockBehavior.Loose);
        scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);

        Mock<IHubClients> clients = new();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(_client.Object);
        Mock<IHubContext<PrinterHub>> hub = new();
        hub.Setup(h => h.Clients).Returns(clients.Object);

        _service = new PrusaLinkPollingService(
            hub: hub.Object,
            scopeFactory: scopeFactory.Object,
            logger: NullLogger<PrusaLinkPollingService>.Instance,
            statusCacheWriter: _cache.Object);

        Type serviceType = typeof(PrusaLinkPollingService);
        _pollPrinterAsync = serviceType.GetMethod("PollPrinterAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        _onPrinterInvalidated = serviceType.GetMethod("OnPrinterInvalidated", BindingFlags.NonPublic | BindingFlags.Instance)!;
        _tryPublishCachedPrinter = serviceType.GetMethod("TryPublishCachedPrinter", BindingFlags.NonPublic | BindingFlags.Instance)!;
        _printerStatesField = serviceType.GetField("_printerStates", BindingFlags.NonPublic | BindingFlags.Instance)!;
        _invalidationGenerationsField = serviceType.GetField("_invalidationGenerations", BindingFlags.NonPublic | BindingFlags.Instance)!;
        _pollingStateType = serviceType.GetNestedType("PrinterPollingState", BindingFlags.NonPublic)!;
    }

    public void Dispose() => _service.Dispose();

    private static PrusaCompositeStatus IdleStatus() => new(
        IsOnline: true,
        State: "IDLE",
        Progress: null,
        JobName: null,
        ThumbnailUrl: null,
        CameraStreamUrl: null,
        CameraSnapshotUrl: null);

    /// <summary>
    /// Seeds <c>_printerStates</c> with a pre-populated <c>CachedPrinter</c>, mirroring what the
    /// 30s main loop does today - so tests can exercise <c>PollPrinterAsync</c>'s steady-state
    /// (cache-hit) path directly without needing to drive the real reconciliation loop.
    /// </summary>
    private void SeedCachedPrinter(Guid printerId, Printer printer)
    {
        var states = (System.Collections.IDictionary)_printerStatesField.GetValue(_service)!;
        object state = Activator.CreateInstance(_pollingStateType)!;
        _pollingStateType.GetProperty("PrinterId")!.SetValue(state, printerId);
        _pollingStateType.GetProperty("LastKnownIsOnline")!.SetValue(state, false);
        _pollingStateType.GetProperty("CachedPrinter")!.SetValue(state, printer);
        states[printerId] = state;
    }

    private Printer? GetCachedPrinter(Guid printerId)
    {
        var states = (System.Collections.IDictionary)_printerStatesField.GetValue(_service)!;
        object? state = states[printerId];
        return state is null ? null : (Printer?)_pollingStateType.GetProperty("CachedPrinter")!.GetValue(state);
    }

    /// <summary>
    /// Reads the durable, per-printer invalidation generation counter directly (bypassing
    /// <c>GetOrAdd</c>'s side effect of creating a missing entry), returning 0 for a printer id
    /// with no entry yet -- matching the fallback the production code itself uses when snapshotting
    /// a printer's generation for the very first time.
    /// </summary>
    private long GetInvalidationGeneration(Guid printerId)
    {
        var generations = (System.Collections.IDictionary)_invalidationGenerationsField.GetValue(_service)!;
        return generations.Contains(printerId) ? (long)generations[printerId]! : 0L;
    }

    private object GetOrCreateEmptyState(Guid printerId)
    {
        var states = (System.Collections.IDictionary)_printerStatesField.GetValue(_service)!;
        if (states[printerId] is { } existing)
        {
            return existing;
        }

        object state = Activator.CreateInstance(_pollingStateType)!;
        _pollingStateType.GetProperty("PrinterId")!.SetValue(state, printerId);
        _pollingStateType.GetProperty("LastKnownIsOnline")!.SetValue(state, false);
        states[printerId] = state;
        return state;
    }

    private async Task RunOneTickAsync(Guid printerId, PrusaCompositeStatus status, Action? beforeReply = null)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
        // Ending the tick at the composite reply would cancel the optional info read.
        _endTick = cts.Cancel;
        _cache.Setup(c => c.UpdateStatus(It.IsAny<PrinterStatusDto>(), It.IsAny<long?>())).Callback(cts.Cancel);
        _prusaLinkClient
            .Setup(c => c.GetCompositeStatusAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (beforeReply is not null)
                {
                    beforeReply();
                    cts.Cancel();
                }

                return Task.FromResult(status);
            });

        try
        {
            await (Task)_pollPrinterAsync.Invoke(_service, [printerId, cts.Token])!;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Expected: the loop exits via cancellation once the single tick completes.
        }
        finally
        {
            _endTick = null;
        }
    }

    [Theory]
    [InlineData(true, 7, "7")]
    [InlineData(true, null, null)]
    [InlineData(false, 7, null)]
    public async Task PollPrinterAsync_PublishesOnlineJobRunIdToCache(bool online, int? jobId, string? expected)
    {
        Guid id = Guid.NewGuid();
        SeedCachedPrinter(id, new Printer { Id = id, Name = "A", ServerUrl = "http://a.invalid", Backend = (int)PrinterBackend.PrusaLink });

        await RunOneTickAsync(id, IdleStatus() with { IsOnline = online, State = "BUSY", JobName = "part.gcode", JobId = jobId });

        PrinterStatusDto published = _cache.Invocations
            .Where(i => i.Method.Name == nameof(IPrinterStatusCacheWriter.UpdateStatus))
            .Select(i => (PrinterStatusDto)i.Arguments[0])
            .Last();
        published.ActiveJobRunId.Should().Be(expected);
    }

    [Theory]
    [InlineData("PRINTING", "STOPPED", true)]
    [InlineData("PRINTING", "stopped", true)]
    [InlineData("PRINTING", "ERROR", false)]
    [InlineData("PAUSED", "STOPPED", true)]
    [InlineData("paused", "ERROR", false)]
    [InlineData("PAUSED", "IDLE", null)]
    [InlineData("PAUSED", "READY", null)]
    public async Task PollPrinterAsync_ActiveToTerminal_IdentifiesOnlyStoppedAsCancellation(
        string source, string terminal, bool? cancellation)
    {
        Guid printerId = Guid.NewGuid();
        SeedCachedPrinter(printerId, new Printer
        {
            Id = printerId,
            Name = "Test printer",
            ServerUrl = "http://prusa.invalid",
            Backend = (int)PrinterBackend.PrusaLink,
        });

        await RunOneTickAsync(printerId, IdleStatus() with { State = source, JobName = "parts/model.gcode" });
        await RunOneTickAsync(printerId, IdleStatus() with { State = terminal });

        if (cancellation.HasValue)
        {
            _completion.Verify(c => c.MarkCurrentJobAsFailedAsync(printerId, It.IsAny<string>(),
                It.Is<PrinterTerminalObservation>(o => o.BackendIdentity == "parts/model.gcode" &&
                    o.IsCancellation == cancellation && !o.IsHistoryJobId), It.IsAny<CancellationToken>()), Times.Once);
        }

        _completion.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("PRINTING", null, "READY")]
    [InlineData("PAUSED", null, "STOPPED")]
    [InlineData("PRINTING", "STOPPED", "READY")]
    [InlineData("PRINTING", "PRINTING", "IDLE")]
    public async Task PollPrinterAsync_OfflineReading_CannotSettleOrSupplyAnActiveBaseline(
        string initial, string? offline, string next)
    {
        Guid id = Guid.NewGuid();
        SeedCachedPrinter(id, new Printer { Id = id, Name = "A", ServerUrl = "http://a.invalid", Backend = (int)PrinterBackend.PrusaLink });
        await RunOneTickAsync(id, IdleStatus() with { State = initial, JobName = "original.gcode" });
        await RunOneTickAsync(id, IdleStatus() with { IsOnline = false, State = offline });
        await RunOneTickAsync(id, IdleStatus() with { State = next });
        _completion.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("same", 2)]
    [InlineData("revision", 1)]
    [InlineData("file", 1)]
    [InlineData("intervening", 1)]
    public async Task PollPrinterAsync_FailedStop_OnlyRetriesConsecutiveMatchingStops(string scenario, int expected)
    {
        Guid id = Guid.NewGuid();
        var printer = new Printer { Id = id, Name = "A", ServerUrl = "http://a.invalid", BackendPort = 80, Backend = (int)PrinterBackend.PrusaLink };
        SeedCachedPrinter(id, printer);
        _printersRepository.Setup(r => r.FindByIdWithToolheadsReadOnlyAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        _completion.SetupSequence(c => c.MarkCurrentJobAsFailedAsync(id, It.IsAny<string>(),
            It.IsAny<PrinterTerminalObservation>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Receipt rolled back"))
            .ReturnsAsync(true);

        var stop = IdleStatus() with { State = "STOPPED" };
        await RunOneTickAsync(id, IdleStatus() with { State = "PRINTING", JobName = "original.gcode" });
        await RunOneTickAsync(id, stop);
        if (scenario == "revision")
        {
            printer.Revision++;
            _onPrinterInvalidated.Invoke(_service, [id]);
        }
        else if (scenario == "intervening")
        {
            await RunOneTickAsync(id, IdleStatus());
        }

        await RunOneTickAsync(id, stop with { State = "stopped", JobName = scenario == "file" ? "other.gcode" : "original.gcode" });
        await RunOneTickAsync(id, stop);
        _completion.Verify(c => c.MarkCurrentJobAsFailedAsync(id, It.IsAny<string>(),
            It.Is<PrinterTerminalObservation>(o => o.IsCancellation && o.BackendIdentity == "original.gcode"),
            It.IsAny<CancellationToken>()), Times.Exactly(expected));
        _completion.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("info")]
    [InlineData("terminal")]
    public async Task PollPrinterAsync_InvalidationAfterStatus_DiscardsStalePublicationAndPreservesTransition(string boundary)
    {
        Guid id = Guid.NewGuid();
        var printer = new Printer { Id = id, Name = "A", ServerUrl = "http://a.invalid", BackendPort = 80, Backend = (int)PrinterBackend.PrusaLink };
        SeedCachedPrinter(id, printer);
        _printersRepository.Setup(r => r.FindByIdWithToolheadsReadOnlyAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        await RunOneTickAsync(id, IdleStatus() with { State = "PAUSED", JobName = "original.gcode" });
        _cache.Invocations.Clear();
        _client.Invocations.Clear();
        void Invalidate()
        {
            _onPrinterInvalidated.Invoke(_service, [id]);
            _endTick?.Invoke();
        }

        if (boundary == "info")
        {
            _prusaLinkClient.Setup(c => c.GetPrinterInformationAsync(printer.ServerUrl, It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
                .Callback(Invalidate);
        }
        else
        {
            _completion.Setup(c => c.MarkCurrentJobAsFailedAsync(id, It.IsAny<string>(), It.IsAny<PrinterTerminalObservation>(),
                It.IsAny<CancellationToken>())).Callback(Invalidate).ReturnsAsync(true);
        }

        await RunOneTickAsync(id, IdleStatus() with { State = "ERROR" });
        GetCachedPrinter(id).Should().BeNull();
        _cache.VerifyNoOtherCalls();
        _client.VerifyNoOtherCalls();
        if (boundary == "info")
        {
            _completion.VerifyNoOtherCalls();
            _prusaLinkClient.Setup(c => c.GetPrinterInformationAsync(printer.ServerUrl, It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((PrinterInformation?)null);
        }

        await RunOneTickAsync(id, IdleStatus() with { State = "ERROR" });
        await RunOneTickAsync(id, IdleStatus() with { State = "ERROR" });
        _completion.Verify(c => c.MarkCurrentJobAsFailedAsync(id, It.IsAny<string>(),
            It.Is<PrinterTerminalObservation>(o => o.BackendIdentity == "original.gcode"), It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.SendCoreAsync("printerupdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("PAUSED")]
    [InlineData("PRINTING")]
    public async Task PollPrinterAsync_RestoredRevision_RequiresNewSourceBaseline(string initial)
    {
        Guid id = Guid.NewGuid();
        var printer = new Printer { Id = id, Name = "A", ServerUrl = "http://a.invalid", BackendPort = 80, Backend = (int)PrinterBackend.PrusaLink };
        SeedCachedPrinter(id, printer);
        _printersRepository.Setup(r => r.FindByIdWithToolheadsReadOnlyAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        await RunOneTickAsync(id, IdleStatus() with { State = initial, JobName = "old.gcode" });
        printer.ServerUrl = "http://b.invalid";
        printer.Revision++;
        _onPrinterInvalidated.Invoke(_service, [id]);
        printer.ServerUrl = "http://a.invalid";
        printer.Revision++;
        _onPrinterInvalidated.Invoke(_service, [id]);
        await RunOneTickAsync(id, IdleStatus() with { State = "ERROR" });
        _completion.VerifyNoOtherCalls();
        await RunOneTickAsync(id, IdleStatus() with { State = "PAUSED", JobName = "new.gcode" });
        await RunOneTickAsync(id, IdleStatus() with { State = "ERROR" });
        _completion.Verify(c => c.MarkCurrentJobAsFailedAsync(id, It.IsAny<string>(),
            It.Is<PrinterTerminalObservation>(o => o.BackendIdentity == "new.gcode"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PollPrinterAsync_NonDefaultPort_UsesConfiguredBackendForStatusAndInfo()
    {
        Guid id = Guid.NewGuid();
        var printer = new Printer { Id = id, Name = "A", ServerUrl = "http://a.invalid", BackendPort = 8888, Backend = (int)PrinterBackend.PrusaLink };
        SeedCachedPrinter(id, printer);
        await RunOneTickAsync(id, IdleStatus());
        _prusaLinkClient.Verify(c => c.GetCompositeStatusAsync("http://a.invalid:8888", null, It.IsAny<CancellationToken>()), Times.Once);
        _prusaLinkClient.Verify(c => c.GetPrinterInformationAsync("http://a.invalid:8888", null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PollPrinterAsync_InvalidatedDuringSend_PublishesCorrectiveFrame()
    {
        Guid id = Guid.NewGuid();
        var printer = new Printer { Id = id, Name = "A", ServerUrl = "http://a.invalid", BackendPort = 80, Backend = (int)PrinterBackend.PrusaLink };
        SeedCachedPrinter(id, printer);
        _printersRepository.Setup(r => r.FindByIdWithToolheadsReadOnlyAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        var offline = IdleStatus() with { State = null, IsOnline = false };
        await RunOneTickAsync(id, offline);
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.SendCoreAsync("printerupdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>())).Returns(sending.Task);
        Task online = RunOneTickAsync(id, IdleStatus());
        try
        {
            _client.Verify(c => c.SendCoreAsync("printerupdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            _onPrinterInvalidated.Invoke(_service, [id]);
        }
        finally
        {
            sending.SetResult();
            await online;
        }

        await RunOneTickAsync(id, offline);
        await RunOneTickAsync(id, offline);
        _cache.Verify(c => c.UpdateStatus(It.Is<PrinterStatusDto>(s => s.Id == id && !s.IsOnline), It.IsAny<long?>()), Times.Exactly(3));
        _client.Invocations.Where(i => i.Arguments[0] as string == "printerupdated")
            .Select(i => Assert.IsType<PrinterStatusUpdate>(Assert.IsType<object[]>(i.Arguments[1]).Single()).IsOnline)
            .Should().Equal(false, true, false);
    }

    [Theory]
    [InlineData("between")]
    [InlineData("during-paused")]
    [InlineData("during-error")]
    [InlineData("refresh")]
    public async Task PollPrinterAsync_EndpointChanges_DoesNotPairPausedAndFailureAcrossPrinters(string scenario)
    {
        Guid id = Guid.NewGuid();
        var original = new Printer { Id = id, Name = "A", ServerUrl = "http://a.invalid", Backend = (int)PrinterBackend.PrusaLink };
        var replacement = new Printer { Id = id, Name = "B", ServerUrl = "http://b.invalid", Backend = (int)PrinterBackend.PrusaLink };
        SeedCachedPrinter(id, original);
        _printersRepository.Setup(r => r.FindByIdWithToolheadsReadOnlyAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(replacement);
        void Invalidate() => _onPrinterInvalidated.Invoke(_service, [id]);

        await RunOneTickAsync(id, IdleStatus() with { State = "PAUSED", JobName = "original.gcode" },
            scenario == "during-paused" ? Invalidate : null);
        if (scenario == "between")
        {
            Invalidate();
        }
        else if (scenario == "refresh")
        {
            _tryPublishCachedPrinter.Invoke(_service, [id, replacement, GetInvalidationGeneration(id), GetOrCreateEmptyState(id), null]);
        }

        await RunOneTickAsync(id, IdleStatus() with { State = "ERROR" }, scenario == "during-error" ? Invalidate : null);
        _completion.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PollPrinterAsync_CachedPrinterPresent_DoesNotQueryRepository()
    {
        Guid printerId = Guid.NewGuid();
        var printer = new Printer { Id = printerId, Name = "Cached Printer", ServerUrl = "http://prusa.local", Backend = (int)PrinterBackend.PrusaLink };
        SeedCachedPrinter(printerId, printer);

        await RunOneTickAsync(printerId, IdleStatus());

        _printersRepository.Verify(r => r.FindByIdWithToolheadsReadOnlyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never,
            "a seeded CachedPrinter must satisfy the poll tick without a fresh DB read");
    }

    [Fact]
    public async Task PollPrinterAsync_NoCachedPrinter_FallsBackToRepositoryAndPopulatesCache()
    {
        Guid printerId = Guid.NewGuid();
        var printer = new Printer { Id = printerId, Name = "Fallback Printer", ServerUrl = "http://prusa.local", Backend = (int)PrinterBackend.PrusaLink };
        _printersRepository
            .Setup(r => r.FindByIdWithToolheadsReadOnlyAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);

        await RunOneTickAsync(printerId, IdleStatus());

        _printersRepository.Verify(r => r.FindByIdWithToolheadsReadOnlyAsync(printerId, It.IsAny<CancellationToken>()), Times.Once);
        GetCachedPrinter(printerId).Should().BeSameAs(printer, "the cache-miss path must populate the cache for subsequent ticks");
    }

    [Fact]
    public void OnPrinterInvalidated_MatchingPrinterId_ClearsCachedPrinter()
    {
        Guid printerId = Guid.NewGuid();
        var printer = new Printer { Id = printerId, Backend = (int)PrinterBackend.PrusaLink };
        SeedCachedPrinter(printerId, printer);

        _onPrinterInvalidated.Invoke(_service, [printerId]);

        GetCachedPrinter(printerId).Should().BeNull("invalidation must force the very next poll to re-fetch fresh data");
    }

    [Fact]
    public void OnPrinterInvalidated_UnknownPrinterId_IsNoOp()
    {
        Action act = () => _onPrinterInvalidated.Invoke(_service, [Guid.NewGuid()]);

        act.Should().NotThrow("invalidation for a printer with no active polling state must be a safe no-op");
    }

    /// <summary>
    /// Regression test for the race flagged in PR #1786 review: <c>PollPrinterAsync</c>'s
    /// cache-miss fallback used to write back whatever <c>GetPrinterAsync</c> returned
    /// unconditionally, even if <see cref="IPrinterCacheInvalidator"/> invalidated the printer
    /// while that fetch was still in flight - resurrecting a stale row into the cache right after
    /// the edit that was supposed to clear it. The durable invalidation-generation fence must
    /// detect that race and decline to publish the stale result.
    /// </summary>
    [Fact]
    public async Task PollPrinterAsync_InvalidationRacesCacheMissFetch_DoesNotPublishStaleData()
    {
        Guid printerId = Guid.NewGuid();
        var stale = new Printer { Id = printerId, Name = "Stale", ServerUrl = "http://prusa.local", Backend = (int)PrinterBackend.PrusaLink };

        var fetchStarted = new TaskCompletionSource();
        var releaseFetch = new TaskCompletionSource();

        _printersRepository
            .Setup(r => r.FindByIdWithToolheadsReadOnlyAsync(printerId, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                fetchStarted.SetResult();
#pragma warning disable VSTHRD003 // releaseFetch is a TaskCompletionSource this test controls to deterministically pause the fetch; not a foreign/UI-thread task.
                await releaseFetch.Task;
#pragma warning restore VSTHRD003
                return stale;
            });

        using CancellationTokenSource cts = new();
        _prusaLinkClient
            .Setup(c => c.GetCompositeStatusAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromResult(IdleStatus());
            });

        Task pollTask = (Task)_pollPrinterAsync.Invoke(_service, [printerId, cts.Token])!;

        await fetchStarted.Task;
        // Invalidate the printer while the cache-miss fetch above is still in flight.
        _onPrinterInvalidated.Invoke(_service, [printerId]);
        releaseFetch.SetResult();

        try
        {
            await pollTask;
        }
        catch (OperationCanceledException)
        {
            // Expected: the loop exits via cancellation once the single tick completes.
        }

        GetCachedPrinter(printerId).Should().BeNull(
            "an invalidation racing the cache-miss fetch must prevent the stale row from being published");
    }

    [Fact]
    public async Task Invalidate_AfterCacheHit_ForcesExactlyOneRefetchThenResumesCacheHitBehavior()
    {
        Guid printerId = Guid.NewGuid();
        var original = new Printer { Id = printerId, Name = "Original", ServerUrl = "http://prusa.local", Backend = (int)PrinterBackend.PrusaLink };
        var updated = new Printer { Id = printerId, Name = "Updated", ServerUrl = "http://prusa-new.local", Backend = (int)PrinterBackend.PrusaLink };
        SeedCachedPrinter(printerId, original);

        // Simulate PrintersController.UpdateAsync calling Invalidate after a successful save.
        _onPrinterInvalidated.Invoke(_service, [printerId]);
        _printersRepository
            .Setup(r => r.FindByIdWithToolheadsReadOnlyAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(updated);

        await RunOneTickAsync(printerId, IdleStatus());

        _printersRepository.Verify(r => r.FindByIdWithToolheadsReadOnlyAsync(printerId, It.IsAny<CancellationToken>()), Times.Once,
            "exactly one fresh read is expected immediately after invalidation");
        GetCachedPrinter(printerId).Should().BeSameAs(updated);

        // A subsequent tick must hit the now-repopulated cache again with no further DB reads.
        await RunOneTickAsync(printerId, IdleStatus());

        _printersRepository.Verify(r => r.FindByIdWithToolheadsReadOnlyAsync(printerId, It.IsAny<CancellationToken>()), Times.Once,
            "the cache must be repopulated after the single post-invalidation refetch");
    }

    /// <summary>
    /// Regression test for Hicks's follow-up review finding: the test above only proves the
    /// generation fence rejects a fetch that captured its generation *before* an invalidation ran
    /// to completion (i.e. it never actually contends with <c>_cacheGates</c>'s lock, because the
    /// TCS pauses well before the critical section is entered). It does not prove the
    /// <c>_cacheGates</c> lock added afterward actually serializes <c>TryPublishCachedPrinter</c>'s
    /// check-and-write against a concurrent <c>OnPrinterInvalidated</c> call. This test races the
    /// two directly, many times, with no artificial pause, and asserts a deterministic invariant
    /// that only holds if the two are genuinely mutually exclusive on the same per-printer lock:
    /// since both operations start from the same generation captured up front, no matter which one
    /// wins the race for the lock, <c>CachedPrinter</c> must end up null every round --
    ///   * if the publish's critical section runs first, it writes the printer, but the
    ///     invalidation's critical section then runs next (serialized behind the same lock) and
    ///     clears it again -- final state: null.
    ///   * if the invalidation's critical section runs first, it bumps the generation past what the
    ///     publish captured, so the publish's generation check then fails and it declines to write
    ///     -- final state: null (unchanged by the clear).
    /// Without the lock serializing the two, the publish's check-then-write could observe a
    /// matching generation, get preempted before its write, let the invalidation's clear run, and
    /// then resume and publish the stale printer anyway -- leaving a non-null, stale
    /// <c>CachedPrinter</c> after both complete. Many rounds under real thread-pool contention make
    /// that narrow window likely to be hit at least once if the lock ever regresses.
    /// </summary>
    [Fact]
    public async Task OnPrinterInvalidated_ConcurrentWithTryPublishCachedPrinter_NeverResurrectsStaleData()
    {
        Guid printerId = Guid.NewGuid();
        object state = GetOrCreateEmptyState(printerId);

        const int rounds = 200;
        for (int i = 0; i < rounds; i++)
        {
            var printer = new Printer { Id = printerId, Name = $"Stale-{i}", ServerUrl = "http://prusa.local", Backend = (int)PrinterBackend.PrusaLink };
            long capturedGeneration = GetInvalidationGeneration(printerId);

            var tasks = new Task[2];
            tasks[0] = Task.Run(() => _tryPublishCachedPrinter.Invoke(_service, [printerId, printer, capturedGeneration, state, null]));
            tasks[1] = Task.Run(() => _onPrinterInvalidated.Invoke(_service, [printerId]));

            await Task.WhenAll(tasks);

            GetCachedPrinter(printerId).Should().BeNull(
                "TryPublishCachedPrinter and OnPrinterInvalidated must serialize on the same " +
                "per-printer lock: whichever runs first, the loser's outcome (a fresh " +
                "bump-and-clear running after the write, or a generation check that now observes " +
                "the bump) must leave the cache empty rather than resurrecting the stale printer " +
                "snapshot captured before either ran");
        }
    }

    /// <summary>
    /// Regression test for the second round of review on the concurrency stress test above
    /// (Hicks and Vasquez): 200 rounds of unconstrained <c>Task.Run</c> racing is still only
    /// probabilistic evidence -- it never *proves* the two calls are mutually exclusive, it only
    /// shows the invariant held in however many interleavings the thread pool happened to produce.
    /// This test instead forces the exact interleaving deterministically, using the
    /// <c>onGenerationCheckPassedForTestingOnly</c> seam added to <c>TryPublishCachedPrinter</c>:
    /// the publish call is paused *while still holding the per-printer <c>_cacheGates</c> lock*,
    /// immediately after its generation check has passed but before it writes
    /// <c>CachedPrinter</c>. A concurrent <c>OnPrinterInvalidated</c> call is then started and
    /// positively observed to NOT complete while the publish call holds the lock paused -- proving
    /// real mutual exclusion by direct observation, not by absence of a failure over many
    /// iterations. Only after that is confirmed is the publish call allowed to resume (completing
    /// its write), at which point the waiting invalidation call proceeds and clears the cache.
    /// </summary>
    [Fact]
    public async Task TryPublishCachedPrinter_PausedInsideLockAfterGenerationCheck_BlocksConcurrentOnPrinterInvalidatedUntilReleased()
    {
        Guid printerId = Guid.NewGuid();
        object state = GetOrCreateEmptyState(printerId);
        var printer = new Printer { Id = printerId, Name = "Stale", ServerUrl = "http://prusa.local", Backend = (int)PrinterBackend.PrusaLink };
        long capturedGeneration = GetInvalidationGeneration(printerId);

        using ManualResetEventSlim insideCriticalSection = new(initialState: false);
        using ManualResetEventSlim releasePublish = new(initialState: false);

        Task publishTask = Task.Run(() =>
        {
            void OnGenerationCheckPassed()
            {
                insideCriticalSection.Set();
                // Blocking wait is intentional and safe here: this callback runs synchronously
                // inside TryPublishCachedPrinter's `lock (gate)` block, on a dedicated thread-pool
                // thread reserved for exactly this purpose by Task.Run -- it must hold the lock
                // open until the test explicitly releases it.
                releasePublish.Wait();
            }

            _tryPublishCachedPrinter.Invoke(_service, [printerId, printer, capturedGeneration, state, (Action)OnGenerationCheckPassed]);
        });

        insideCriticalSection.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue(
            "the publish call must reach its paused callback inside the lock within the timeout");

        Task invalidateTask = Task.Run(() => _onPrinterInvalidated.Invoke(_service, [printerId]));

        // The invalidation call needs the same _cacheGates lock the paused publish call is still
        // holding, so it must not be able to complete yet. A generous bounded wait (rather than a
        // fixed sleep) keeps this fast when it genuinely blocks, while still giving a
        // false-negative-prone regression (e.g. the lock silently removed) ample time to complete
        // and be caught.
        Task completedFirst = await Task.WhenAny(invalidateTask, Task.Delay(TimeSpan.FromMilliseconds(500)));
        completedFirst.Should().NotBeSameAs(invalidateTask,
            "OnPrinterInvalidated must genuinely block on the same per-printer lock while " +
            "TryPublishCachedPrinter's critical section is paused mid-way through -- if it were " +
            "able to complete here, the two calls are not actually serialized on the same lock");

        releasePublish.Set();

        await Task.WhenAll(publishTask, invalidateTask);

        GetCachedPrinter(printerId).Should().BeNull(
            "once released, the paused publish completes its now-stale write, and the invalidation " +
            "that was blocked behind it then runs and clears the cache -- the same end state as the " +
            "probabilistic test above, but this time reached via a provably forced, not merely " +
            "likely, interleaving");
    }
}
