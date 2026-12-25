using System.Collections.Concurrent;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Mutations;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Settings;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Farm.Backend.Plugin.PrusaLink;

/// <summary>
/// Background service for polling PrusaLink printers and broadcasting status updates via SignalR.
/// Unlike Moonraker which supports real-time WebSocket subscriptions, PrusaLink requires HTTP polling.
/// </summary>
public sealed class PrusaLinkPollingService(
    IHubContext<PrinterHub> hub,
    IServiceScopeFactory scopeFactory,
    ILogger<PrusaLinkPollingService> logger,
    IPrinterStatusCacheWriter statusCacheWriter,
    IFilamentCoverageBroadcaster? coverageBroadcaster = null,
    IMutationWatermarkReader? watermarkReader = null,
    IPrinterCacheInvalidator? printerCacheInvalidator = null,
    IOptions<BackendTimeoutSettings>? timeouts = null) : IHostedService, IDisposable
{
    private readonly TimeSpan _statusPollTimeout = (timeouts?.Value ?? new BackendTimeoutSettings()).StatusPollTimeout;
    private readonly ILogger<PrusaLinkPollingService> _logger = logger;
    private readonly IServiceScopeFactory _scopeFactory = scopeFactory;
    private readonly IHubContext<PrinterHub> _hub = hub;
    private readonly IPrinterStatusCacheWriter _statusCacheWriter = statusCacheWriter;
    private readonly IFilamentCoverageBroadcaster? _coverageBroadcaster = coverageBroadcaster;
    private readonly IPrinterCacheInvalidator? _printerCacheInvalidator = printerCacheInvalidator;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Guid, PrinterPollingState> _printerStates = new();
    private readonly ConcurrentDictionary<Guid, Task> _pollingLoops = new();

    /// <summary>
    /// Durable per-printer invalidation counter, kept independent of <see cref="PrinterPollingState"/>
    /// so it survives that state's teardown/recreation (e.g. the printer briefly leaving and
    /// re-entering this backend). Entries are never removed. <see cref="OnPrinterInvalidated"/>
    /// unconditionally bumps a printer's entry; both <see cref="RunAsync"/> and
    /// <see cref="PollPrinterAsync"/> snapshot a printer's generation before an in-flight database
    /// read and only publish that read's result to <see cref="PrinterPollingState.CachedPrinter"/>
    /// if the generation is still unchanged afterward — otherwise an invalidation raced the read
    /// and the (possibly stale) result is used for this tick only, never cached.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, long> _invalidationGenerations = new();

    /// <summary>
    /// Per-printer gate serializing <see cref="OnPrinterInvalidated"/>'s generation-bump-and-clear
    /// against every write-back site's generation-check-and-publish (<see cref="RunAsync"/> and
    /// <see cref="PollPrinterAsync"/>). Without this, "check generation, then write
    /// <see cref="PrinterPollingState.CachedPrinter"/>" is two independent, unsynchronized
    /// operations: a thread can pass the check, then be preempted before its write while
    /// <see cref="OnPrinterInvalidated"/> runs and clears the cache, then resume and overwrite the
    /// just-cleared cache with its (now provably stale) fetch result — silently undoing the
    /// invalidation. Taking this lock around both the bump/clear and each check/write makes the
    /// two sequences mutually exclusive, closing that race. Entries are never removed (matching
    /// <see cref="_invalidationGenerations"/>'s non-removal policy), for the same reason: removing
    /// a lock object while another thread might be holding or waiting on it would let a
    /// subsequently created replacement lock run concurrently with the old one, reintroducing the
    /// exact race this gate exists to prevent.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, object> _cacheGates = new();

    // Polling interval for PrusaLink printers
    private static readonly TimeSpan PollingInterval = TimeSpan.FromSeconds(5);

    private Task? _mainLoop;

    private sealed record StoppedRetry(
        (string Url, int Port, long Revision) Source, string ActiveState, string? JobName, DateTime StartedAtUtc);

    /// <summary>
    /// Persistent state for each PrusaLink printer to track changes and avoid redundant updates.
    /// </summary>
    private sealed class PrinterPollingState
    {
        public Guid PrinterId { get; set; }

        public string? LastKnownState { get; set; }

        /// <summary>
        /// Previous state before the last update, used for detecting print completion transitions.
        /// </summary>
        public string? PreviousState { get; set; }

        public double? LastKnownProgress { get; set; }

        public string? LastKnownJobName { get; set; }

        public (string Url, int Port, long Revision)? LastPollSource { get; set; }

        public StoppedRetry? PendingStop { get; set; }

        public Guid? UncommittedStopAttemptId { get; set; }

        public DateTime? OfflineStopObservedAtUtc { get; set; }

        public bool LastKnownIsOnline { get; set; }

        public DateTime LastPollTime { get; set; }

        public int ConsecutiveFailures { get; set; }

        /// <summary>
        /// Whether printer info (NozzleDiameter, HasMmu) has been synced to the entity on this polling session.
        /// </summary>
        public bool HasSyncedPrinterInfo { get; set; }

        /// <summary>
        /// The last "printerupdated" payload actually broadcast for this printer, used to suppress
        /// byte-identical re-broadcasts. Null until the first broadcast (including after a backend
        /// restart, since this state is in-memory only), so the first message is never suppressed.
        /// </summary>
        public PrinterStatusUpdate? LastBroadcastUpdate { get; set; }

        public bool BroadcastUnconfirmed { get; set; }

        /// <summary>
        /// Cached, fully-decrypted printer row, refreshed by the 30-second reconciliation tick
        /// (or on-demand after an <see cref="IPrinterCacheInvalidator"/> invalidation). Reading
        /// this instead of re-querying the database every poll tick is the fix for issue #1763.
        /// Null immediately after invalidation, forcing exactly one fresh read on the next tick.
        /// </summary>
        public Printer? CachedPrinter { get; set; }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("PrusaLinkPollingService starting");
        if (_printerCacheInvalidator is not null)
        {
            _printerCacheInvalidator.Subscribe(OnPrinterInvalidated);
        }

#pragma warning disable VSTHRD003 // Avoid awaiting or returning a Task representing work that was not started within this context
        _ = _mainLoop = Task.Run(() => RunAsync(_cts.Token), _cts.Token);
#pragma warning restore VSTHRD003
        return Task.CompletedTask;
    }

    /// <summary>
    /// Drops the cached printer row for the given printer so the next poll tick re-reads it
    /// from the database. Called when <see cref="IPrinterCacheInvalidator"/> reports an edit.
    /// </summary>
    private void OnPrinterInvalidated(Guid printerId)
    {
        // Take the same per-printer gate every write-back site uses, so this can never
        // interleave with an in-flight fetch's check-then-write: either the bump/clear runs
        // fully before the write-back's check (which then correctly observes a mismatch), or
        // fully after (the just-published stale row is immediately cleared again).
        object gate = _cacheGates.GetOrAdd(printerId, static _ => new object());
        lock (gate)
        {
            // Bump unconditionally (even if no PrinterPollingState exists yet) so an invalidation
            // that races a first-ever fetch for this printer is still durably recorded.
            _invalidationGenerations.AddOrUpdate(printerId, 1, static (_, current) => current + 1);

            if (_printerStates.TryGetValue(printerId, out PrinterPollingState? state))
            {
                state.CachedPrinter = null;
            }
        }
    }

    /// <summary>
    /// Publishes <paramref name="printer"/> into <paramref name="state"/>.CachedPrinter only if no
    /// invalidation has raced the fetch that produced it -- i.e. only if the current invalidation
    /// generation for this printer still matches <paramref name="capturedGeneration"/>, the value
    /// observed *before* the fetch began. Runs under the same per-printer <see cref="_cacheGates"/>
    /// lock <see cref="OnPrinterInvalidated"/> uses, so the generation check and the publish are
    /// atomic with respect to a concurrent invalidation: either this call's check-and-publish runs
    /// fully before an invalidation's bump-and-clear (which then correctly observes the freshly
    /// published row and clears it again), or fully after it (this call then observes the bumped
    /// generation and declines to publish) -- there is no window in which a stale check can pass
    /// and then have its write silently undo a subsequent invalidation. Shared by both write-back
    /// sites (the 30s reconciliation loop and the per-tick cache-miss fallback) so a single test can
    /// exercise this critical section for both callers at once.
    /// </summary>
    /// <param name="printerId">The printer whose cache entry is being published.</param>
    /// <param name="printer">The freshly fetched printer snapshot to publish.</param>
    /// <param name="capturedGeneration">The invalidation generation observed before the fetch began.</param>
    /// <param name="state">The per-printer polling state whose <c>CachedPrinter</c> is written.</param>
    /// <param name="onGenerationCheckPassedForTestingOnly">
    /// Test-only seam, always null in production. When supplied, it is invoked synchronously
    /// while <paramref name="state"/>'s <c>gate</c> is still held, immediately after the
    /// generation check passes but before the write -- letting a test deterministically pause
    /// inside the critical section and prove a concurrent <see cref="OnPrinterInvalidated"/>
    /// call genuinely blocks on the same lock rather than merely being unlikely to interleave.
    /// </param>
    private void TryPublishCachedPrinter(Guid printerId, Printer printer, long capturedGeneration, PrinterPollingState state, Action? onGenerationCheckPassedForTestingOnly = null)
    {
        object gate = _cacheGates.GetOrAdd(printerId, static _ => new object());
        lock (gate)
        {
            if (_invalidationGenerations.GetOrAdd(printerId, 0L) == capturedGeneration)
            {
                onGenerationCheckPassedForTestingOnly?.Invoke();
                state.CachedPrinter = printer;
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("PrusaLinkPollingService stopping");
        try
        {
            await _cts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed – safe to ignore during shutdown
        }

        try
        {
            if (_mainLoop is not null)
            {
#pragma warning disable VSTHRD003 // Task not started in async context is expected here
                await _mainLoop;
#pragma warning restore VSTHRD003
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when service is stopped
        }
    }

    public void Dispose()
    {
        if (_printerCacheInvalidator is not null)
        {
            _printerCacheInvalidator.Unsubscribe(OnPrinterInvalidated);
        }

        _cts?.Dispose();
        _pollingLoops.Clear();
    }

    /// <summary>
    /// Main loop that continuously monitors and polls all PrusaLink printers.
    /// </summary>
    private async Task RunAsync(CancellationToken ct)
    {
        _logger.LogInformation("PrusaLinkPollingService main loop started");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // Get all PrusaLink printers from database (fully decrypted). Reusing this
                    // bulk, already-decrypted result to seed/refresh each printer's cached row
                    // avoids the per-tick re-query fixed by issue #1763.
                    Dictionary<Guid, long> generationSnapshot = _invalidationGenerations.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                    List<Printer> printers = await GetPrusaLinkPrintersAsync(ct);
                    List<Guid> printerIds = printers.Select(p => p.Id).ToList();
                    _logger.LogDebug("PrusaLinkPollingService: Found {PrinterIdsCount} PrusaLink printers", printerIds.Count);

                    // Refresh (or seed) the cached printer row for every known printer before
                    // starting any new polling loops, so PollPrinterAsync never observes a
                    // missing cache for a printer this reconciliation pass already saw.
                    foreach (Printer printer in printers)
                    {
#pragma warning disable S6612 // Capturing printer in lambda is intentional and safe
                        PrinterPollingState refreshState = _printerStates.GetOrAdd(printer.Id, _ => new PrinterPollingState { PrinterId = printer.Id, LastKnownIsOnline = false });
#pragma warning restore S6612

                        // Only publish if no invalidation raced the fetch above; otherwise this
                        // row may already be stale and the next tick's cache-miss re-read (or the
                        // next reconciliation pass) will pick up the fresh value instead.
                        long capturedGeneration = generationSnapshot.GetValueOrDefault(printer.Id, 0L);
                        TryPublishCachedPrinter(printer.Id, printer, capturedGeneration, refreshState);
                    }

                    // Ensure polling loops exist for all PrusaLink printers
                    foreach (Guid id in printerIds.Where(id => !_pollingLoops.ContainsKey(id)))
                    {
#pragma warning disable S6612 // Use the loop variable instead of capturing
                        var pollingLoop = Task.Run(() => PollPrinterAsync(id, ct), ct);
#pragma warning restore S6612
                        _pollingLoops.TryAdd(id, pollingLoop);
                        _logger.LogDebug("Started polling loop for PrusaLink printer {Id}", id);
                    }

                    // Remove polling loops for printers that are no longer PrusaLink
                    var inactiveIds = _pollingLoops.Keys.Except(printerIds).ToList();
                    foreach (Guid printerId in inactiveIds)
                    {
                        _pollingLoops.TryRemove(printerId, out _);
                        _printerStates.TryRemove(printerId, out _);
                        _logger.LogDebug("Stopped polling for printer {PrinterId}", printerId);
                    }

                    // Check every 30 seconds for printer list changes
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in PrusaLinkPollingService main loop");
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("PrusaLinkPollingService main loop cancelled");
        }
    }

    /// <summary>
    /// Polls a single PrusaLink printer at regular intervals.
    /// </summary>
    private async Task PollPrinterAsync(Guid printerId, CancellationToken ct)
    {
#pragma warning disable S6612 // Capturing printerId in lambda is intentional and safe
        PrinterPollingState state = _printerStates.GetOrAdd(printerId, _ => new PrinterPollingState { PrinterId = printerId, LastKnownIsOnline = false });
#pragma warning restore S6612

        while (!ct.IsCancellationRequested && _printerStates.TryGetValue(printerId, out var owner) && owner == state)
        {
            try
            {
                // Get printer details - use the cached row refreshed by the 30s reconciliation
                // loop (or by an explicit invalidation) instead of re-querying the database
                // every tick (issue #1763). Fall back to a fresh read only on a cache miss,
                // which happens once right after invalidation or if this loop somehow started
                // before the cache was ever populated.
                long capturedGeneration = _invalidationGenerations.GetOrAdd(printerId, 0L);
                Printer? printer = state.CachedPrinter;
                if (printer is null)
                {
                    printer = await GetPrinterAsync(printerId, ct);

                    // Only cache the result if no invalidation raced this fetch; otherwise leave
                    // the cache empty so the very next tick re-reads instead of resurrecting a
                    // row that may already be stale.
                    if (printer is not null)
                    {
                        TryPublishCachedPrinter(printerId, printer, capturedGeneration, state);
                    }
                }

                if (printer?.Backend != (int)PrinterBackend.PrusaLink)
                {
                    // Printer is no longer PrusaLink, remove from polling
                    _pollingLoops.TryRemove(printerId, out _);
                    _printerStates.TryRemove(printerId, out _);
                    return;
                }

                object gate = _cacheGates.GetOrAdd(printerId, static _ => new object());
                var source = (printer.ServerUrl, printer.BackendPort, printer.Revision);
                long pollStartRevision = source.Revision;
                DateTime? retryStartedAtUtc = null;
                bool OwnsCache() =>
                    _invalidationGenerations[printerId] == capturedGeneration &&
                    _printerStates.TryGetValue(printerId, out var active) && active == state;

                bool IsCurrentPoll()
                {
                    lock (gate)
                    {
                        return OwnsCache() &&
                            state.CachedPrinter is { Backend: (int)PrinterBackend.PrusaLink } current &&
                            (current.ServerUrl, current.BackendPort, current.Revision) == source;
                    }
                }

                // Admit cache writes and outgoing updates under the invalidation gate.
                // Never wait for the hub, database or provider while holding it.
                async Task PublishAsync(PrinterStatusDto cached, long? watermark, PrinterStatusUpdate update, Action accept)
                {
                    Task send;
                    lock (gate)
                    {
                        if (!IsCurrentPoll())
                        {
                            return;
                        }

                        accept();
                        state.LastPollTime = DateTime.UtcNow;
                        _statusCacheWriter.UpdateStatus(cached.WithPollSource(printer, pollStartRevision, retryStartedAtUtc), watermark);
                        if (!IsCurrentPoll() || (!state.BroadcastUnconfirmed &&
                            !PrinterStatusBroadcastGate.ShouldBroadcast(state.LastBroadcastUpdate, update)))
                        {
                            return;
                        }

                        // The client may receive this frame even if invalidation wins the
                        // race with its acknowledgement. Don't deduplicate the correction.
                        state.BroadcastUnconfirmed = true;
                        send = _hub.Clients.Group(Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printerId))
                            .SendAsync("printerupdated", update, ct);
                    }

                    await send;
                    lock (gate)
                    {
                        if (IsCurrentPoll())
                        {
                            state.LastBroadcastUpdate = update;
                            state.BroadcastUnconfirmed = false;
                        }
                    }
                }

                // Poll the printer
                try
                {
                    // Get the PrusaLink client from a scoped context
                    // (scoped services cannot be injected directly into singletons)
                    using IServiceScope scope = _scopeFactory.CreateScope();
                    IPrusaLinkClient prusaLinkClient = scope.ServiceProvider.GetRequiredService<IPrusaLinkClient>();
                    ManagedSpoolProviderHelper spoolProvider = scope.ServiceProvider.GetRequiredService<ManagedSpoolProviderHelper>();

                    // Use the Credential property populated by the repository layer
                    DateTime observationStartedAtUtc = DateTime.UtcNow;
                    long? originWatermark = await OriginWatermark
                        .CaptureAsync(watermarkReader, _logger, "PrusaLink status", ct)
                        .ConfigureAwait(false);

                    // Start the optional read deadline with the composite, not after it. Its expiry
                    // must not turn a successful status into an outage or cancel a database write.
                    using var optionalReads = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    optionalReads.CancelAfter(_statusPollTimeout);

                    // Fetch startup metadata alongside the composite so slow status and job reads
                    // cannot consume its share of the budget (#4371). Apply it only once the
                    // composite confirms the printer is online. Until the first sync, an offline
                    // printer also gets these reads each poll; they stay within the same budget.
                    bool infoAlreadySynced = state.LastPollSource == source && state.HasSyncedPrinterInfo;
                    using var infoReads = CancellationTokenSource.CreateLinkedTokenSource(optionalReads.Token);

                    async Task<(PrusaCompositeStatus Status, Printer? Synced)> ReadStatusAndSyncInfoAsync()
                    {
                        Task<(PrinterInformation? Info, bool Cancelled)> infoTask = infoAlreadySynced
                            ? Task.FromResult<(PrinterInformation?, bool)>((null, false))
                            : ReadPrinterInfoAsync(prusaLinkClient, printer, infoReads.Token);
                        PrusaCompositeStatus current;
                        try
                        {
                            current = await prusaLinkClient.GetCompositeStatusAsync(
                                printer.BackendUrl, printer.Credential, ct);
                        }
                        catch
                        {
                            await infoReads.CancelAsync();
                            await infoTask;
                            throw;
                        }

                        if (infoAlreadySynced)
                        {
                            return (current, printer);
                        }

                        if (!current.IsOnline || !IsCurrentPoll())
                        {
                            await infoReads.CancelAsync();
                            await infoTask;
                            return (current, null);
                        }

                        (PrinterInformation? info, bool cancelled) = await infoTask;
                        if (cancelled && !ct.IsCancellationRequested)
                        {
                            // Only the budget can cancel a read we kept for an online poll.
                            _logger.LogWarning("PrusaLink printer info exceeded the poll budget for {PrinterId}; retrying on the next poll", printer.Id);
                        }

                        return (current, info is null ? null : await SyncPrinterInfoAsync(printer, info, ct));
                    }

                    // Read the assigned spool while the budget is live: an already-cancelled
                    // cache lookup would discard even an unexpired entry on a stalled poll.
                    var statusTask = ReadStatusAndSyncInfoAsync();
                    var spoolTask = spoolProvider.GetManagedSpoolInfoAsync(printer, optionalReads.Token);
                    await Task.WhenAll(statusTask, spoolTask);
                    (PrusaCompositeStatus status, Printer? synced) = await statusTask;
                    PrinterSpoolInfoDto? spoolInfo = await spoolTask;

                    if (synced is not null && synced.Revision != source.Revision)
                    {
                        lock (gate)
                        {
                            // Only our own successful metadata write can bridge two revisions.
                            // A bulk refresh may already have published that exact new row.
                            if (!OwnsCache() || synced.Revision != source.Revision + 1 ||
                                state.CachedPrinter is not { Backend: (int)PrinterBackend.PrusaLink } cached ||
                                cached.ServerUrl != source.ServerUrl || cached.BackendPort != source.BackendPort ||
                                (cached.Revision != source.Revision && cached.Revision != synced.Revision))
                            {
                                continue;
                            }

                            var previous = source;
                            source.Revision = synced.Revision;
                            cached.NozzleDiameter = synced.NozzleDiameter;
                            cached.HasMmu = synced.HasMmu;
                            cached.Revision = synced.Revision;
                            printer = cached;

                            // Reject bulk reads started before the commit, not this poll.
                            _invalidationGenerations[printerId] = ++capturedGeneration;
                            if (state.LastPollSource == previous)
                            {
                                state.LastPollSource = source;
                            }

                            if (state.PendingStop is { } pending && pending.Source == previous)
                            {
                                state.PendingStop = pending with { Source = source };
                            }
                        }
                    }

                    if (!IsCurrentPoll())
                    {
                        continue;
                    }

                    _logger.LogDebug("PrusaLink {PrinterId}: Got status - Online={StatusIsOnline}, State={StatusState}, Progress={StatusProgress}, JobName={StatusJobName}", printerId, status.IsOnline, status.State, status.Progress, status.JobName);

                    // Check if any values changed
                    // Use tolerance for float progress comparison
#pragma warning disable S1244 // Using explicit tolerance (0.01) for float comparison is appropriate here
                    bool progressChanged = state.LastKnownProgress == null || status.Progress == null
                        ? state.LastKnownProgress != status.Progress
                        : Math.Abs(state.LastKnownProgress.Value - status.Progress.Value) > 0.01;
#pragma warning restore S1244
                    _ = state.LastKnownIsOnline != status.IsOnline
                        || state.LastKnownState != status.State
                        || progressChanged
                        || state.LastKnownJobName != status.JobName;

                    bool stopped = string.Equals(status.State, "stopped", StringComparison.OrdinalIgnoreCase);
                    string? previousState = state.LastKnownIsOnline && state.LastPollSource == source ? state.LastKnownState : null;
                    string? previousJobName = state.LastKnownJobName;
                    if (state.PendingStop is { } retry && IsCurrentPoll())
                    {
                        if (stopped && status.IsOnline && retry.Source == source &&
                            (string.IsNullOrWhiteSpace(status.JobName) ||
                             string.Equals(status.JobName, retry.JobName, StringComparison.OrdinalIgnoreCase)))
                        {
                            previousState = retry.ActiveState;
                            previousJobName = retry.JobName;
                            retryStartedAtUtc = retry.StartedAtUtc;
                        }
                        else
                        {
                            state.PendingStop = null;
                        }
                    }

                    DateTime terminalStartedAtUtc = retryStartedAtUtc ?? observationStartedAtUtc;
                    if (status.IsOnline && status.State is not null && previousState is not null &&
                        status.State != previousState && IsCurrentPoll())
                    {
                        var observation = PrinterTerminalObservation.FromPoll(printer, previousJobName, IsCurrentPoll) with
                        {
                            IsCancellation = stopped,
                            PollStartedAtUtc = terminalStartedAtUtc,
                        };
                        bool? marked = await CheckAndSyncJobCompletionAsync(printerId, previousState, status.State, observation, ct);
                        lock (gate)
                        {
                            bool committed = marked == true || observation.PollCommitted;

                            // Unlike retry eligibility, negative evidence survives intervening idle
                            // polls and invalidation, but can never authorize a terminal write.
                            if (committed)
                            {
                                state.UncommittedStopAttemptId = null;
                            }
                            else if (observation.StagedCancellationAttemptId is Guid attemptId)
                            {
                                state.UncommittedStopAttemptId = attemptId;
                            }

                            if (committed || stopped)
                            {
                                // Retire the active baseline even if invalidation skips publication.
                                // A failed STOPPED write is never evidence for READY/IDLE completion.
                                state.LastPollSource = null;
                                state.PendingStop = !committed && (marked is null || observation.PollSourceChanged)
                                    ? new StoppedRetry(source, previousState, previousJobName, terminalStartedAtUtc)
                                    : null;
                            }

                            if (observation.PollSourceChanged && IsCurrentPoll())
                            {
                                OnPrinterInvalidated(printerId);
                            }
                        }
                    }

                    if (!IsCurrentPoll())
                    {
                        continue;
                    }

                    // Update cache before broadcasting to clients
                    var cacheUpdate = new PrinterStatusDto(
                        Id: printerId,
                        IsOnline: status.IsOnline,
                        State: PrinterStateNormalizer.NormalizeState(status.State),
                        Progress: status.Progress,
                        JobName: status.JobName,
                        ThumbnailUrl: status.ThumbnailUrl,
                        CameraStreamUrl: status.CameraStreamUrl,
                        CameraSnapshotUrl: null,
                        X: status.AxisX,
                        Y: status.AxisY,
                        Z: status.AxisZ,
                        HotendTemp: status.HotendTemp,
                        HotendObservedAtUtc: PrinterSensorNormalizer.MeasurementTime(status.Sensors, PrusaLinkSensorMapper.NozzleId, status.HotendTemp),
                        BedObservedAtUtc: PrinterSensorNormalizer.MeasurementTime(status.Sensors, PrusaLinkSensorMapper.BedId, status.BedTemp),
                        BedTemp: status.BedTemp,
                        HotendTarget: status.HotendTarget,
                        BedTarget: status.BedTarget,
                        SpoolInfo: spoolInfo,
                        PrintTimeLeftSeconds: status.TimeRemainingSeconds,
                        SpeedMultiplier: status.SpeedMultiplier,
                        ThumbnailCacheIdentity: status.ThumbnailCacheIdentity);
                    if (status.Sensors is not null)
                    {
                        cacheUpdate = cacheUpdate with { Sensors = status.Sensors };
                    }

                    var signalRUpdate = new PrinterStatusUpdate(
                        Id: printerId,
                        IsOnline: status.IsOnline,
                        State: PrinterStateNormalizer.NormalizeState(status.State),
                        Progress: status.Progress,
                        JobName: status.JobName,
                        ThumbnailUrl: status.ThumbnailUrl,
                        CameraStreamUrl: status.CameraStreamUrl,
                        X: status.AxisX,
                        Y: status.AxisY,
                        Z: status.AxisZ,
                        HotendTemp: status.HotendTemp,
                        HotendObservedAtUtc: cacheUpdate.HotendObservedAtUtc,
                        BedObservedAtUtc: cacheUpdate.BedObservedAtUtc,
                        BedTemp: status.BedTemp,
                        HotendTarget: status.HotendTarget,
                        BedTarget: status.BedTarget,
                        HomedAxes: null,
                        SpoolInfo: spoolInfo,
                        FileName: PrinterStatusDto.ExtractFileName(status.JobName),
                        ThumbnailCacheIdentity: status.ThumbnailCacheIdentity);
                    if (status.Sensors is not null)
                    {
                        signalRUpdate = signalRUpdate with { Sensors = status.Sensors };
                    }
                    else if (!status.IsOnline)
                    {
                        // The cache marks its sensors unavailable itself; clients need the same view.
                        signalRUpdate = signalRUpdate with
                        {
                            Sensors = PrinterSensorNormalizer.MarkUnavailable(state.LastBroadcastUpdate?.Sensors ?? []),
                        };
                    }

                    // An unhealthy STOPPED poll cannot write a receipt. Retain only negative
                    // evidence for work already claimed, never a completion baseline.
                    DateTime? offlineStop = state.OfflineStopObservedAtUtc;
                    if (stopped && !status.IsOnline)
                    {
                        offlineStop = observationStartedAtUtc;
                    }
                    else if (status.IsOnline && !stopped &&
                        (PrintJobCompletionService.IsPrintingState(status.State) || cacheUpdate.State == "Complete"))
                    {
                        offlineStop = null;
                    }

                    await PublishAsync(
                        cacheUpdate with
                        {
                            RawActivityState = status.State,
                            ActiveJobRunId = status.JobRunId,
                            ObservationStartedAtUtc = observationStartedAtUtc,
                            UncommittedStopAttemptId = stopped || cacheUpdate.State == "Idle" ? state.UncommittedStopAttemptId : null,
                            OfflineStopObservedAtUtc = stopped || cacheUpdate.State == "Idle" ? offlineStop : null,
                        },
                        originWatermark, signalRUpdate, () =>
                        {
                            state.OfflineStopObservedAtUtc = offlineStop;
                            state.PreviousState = previousState;
                            state.LastPollSource = source;
                            state.LastKnownIsOnline = status.IsOnline;
                            state.LastKnownState = status.State;
                            state.LastKnownProgress = status.Progress;
                            state.LastKnownJobName = status.JobName;
                            state.HasSyncedPrinterInfo = synced is not null;
                            state.ConsecutiveFailures = 0;
                        });
                    Task coverage;
                    lock (gate)
                    {
                        coverage = IsCurrentPoll()
                            ? _coverageBroadcaster.BroadcastJobProgressIfChangedAsync(printerId, progressChanged, ct)
                            : Task.CompletedTask;
                    }

                    await coverage.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lock (gate)
                    {
                        if (!IsCurrentPoll())
                        {
                            continue;
                        }

                        state.ConsecutiveFailures++;
                        state.LastPollTime = DateTime.UtcNow;
                    }

                    _logger.LogDebug(ex, "Failed to poll PrusaLink printer {PrinterId} (attempt {StateConsecutiveFailures})", printerId, state.ConsecutiveFailures);

                    // After 3 consecutive failures, mark as offline
                    if (state.ConsecutiveFailures >= 3 && state.LastKnownIsOnline)
                    {
                        _logger.LogWarning("PrusaLink printer {PrinterId} marked offline after {StateConsecutiveFailures} failures", printerId, state.ConsecutiveFailures);
                        var offlineCacheUpdate = new PrinterStatusDto(
                            Id: printerId,
                            IsOnline: false,
                            State: null,
                            Progress: null,
                            JobName: null,
                            ThumbnailUrl: null,
                            CameraStreamUrl: null,
                            CameraSnapshotUrl: null,
                            X: null,
                            Y: null,
                            Z: null,
                            HotendTemp: null,
                            BedTemp: null,
                            HotendTarget: null,
                            BedTarget: null,
                            SpoolInfo: null,
                            PrintTimeLeftSeconds: null,
                            SpeedMultiplier: null);
                        var offlineSignalRUpdate = new PrinterStatusUpdate(
                            Id: printerId,
                            IsOnline: false,
                            State: null,
                            Progress: null,
                            JobName: null,
                            ThumbnailUrl: null,
                            CameraStreamUrl: null,
                            X: null,
                            Y: null,
                            Z: null,
                            HotendTemp: null,
                            BedTemp: null,
                            HotendTarget: null,
                            BedTarget: null,
                            HomedAxes: null,
                            SpoolInfo: null,
                            FileName: null)
                        {
                            Sensors = PrinterSensorNormalizer.MarkUnavailable(state.LastBroadcastUpdate?.Sensors ?? []),
                        };

                        await PublishAsync(offlineCacheUpdate, null, offlineSignalRUpdate, () => state.LastKnownIsOnline = false);
                    }
                }

                await Task.Delay(PollingInterval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error polling PrusaLink printer {PrinterId}", printerId);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    /// <summary>
    /// Gets all PrusaLink printers (fully decrypted) from the database.
    /// </summary>
    private async Task<List<Printer>> GetPrusaLinkPrintersAsync(CancellationToken ct)
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        IUnitOfWork unitOfWork = scope.ServiceProvider.GetRequiredService<Farm.Infrastructure.Repositories.UnitOfWork.IUnitOfWork>();
        return await unitOfWork.Printers.GetByBackendWithToolheadsAsync(PrinterBackend.PrusaLink, ct);
    }

    /// <summary>
    /// Gets a printer by ID from the database.
    /// </summary>
    private async Task<Printer?> GetPrinterAsync(Guid printerId, CancellationToken ct)
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        IUnitOfWork unitOfWork = scope.ServiceProvider.GetRequiredService<Farm.Infrastructure.Repositories.UnitOfWork.IUnitOfWork>();
        return await unitOfWork.Printers.FindByIdWithToolheadsReadOnlyAsync(printerId, ct);
    }

    /// <summary>
    /// Checks for print completion/failure state transitions and synchronizes job status in database.
    /// Called when printer state changes from "printing" to idle/finished (completion) or error (failure).
    /// </summary>
    /// <returns>Null on a failed sync, distinct from an ineligible transition.</returns>
    private async Task<bool?> CheckAndSyncJobCompletionAsync(
        Guid printerId,
        string previousState,
        string newState,
        PrinterTerminalObservation observation,
        CancellationToken ct)
    {
        try
        {
            // A paused job can be stopped or fail, but paused-to-idle is not completion.
            if (!PrintJobCompletionService.IsPrintingState(previousState) &&
                !(string.Equals(previousState, "paused", StringComparison.OrdinalIgnoreCase) &&
                  PrintJobCompletionService.IsFailureState(newState)))
            {
                return false;
            }

            _logger.LogInformation("[PrusaLinkPollingService] Detected state transition for printer {PrinterId}: {PreviousState} -> {NewState}", printerId, previousState, newState);

            // Create a new scope to get the scoped service
            using IServiceScope scope = _scopeFactory.CreateScope();
            IPrintJobCompletionService completionService = scope.ServiceProvider.GetRequiredService<IPrintJobCompletionService>();

            if (PrintJobCompletionService.IsCompletionState(newState))
            {
                // Print completed successfully
                bool marked = await completionService.MarkCurrentJobAsCompletedAsync(
                    printerId,
                    newState,
                    observation,
                    ct);
                if (marked)
                {
                    _logger.LogInformation("[PrusaLinkPollingService] Print job marked as completed for printer {PrinterId}", printerId);
                }

                return marked;
            }
            else if (PrintJobCompletionService.IsFailureState(newState))
            {
                // Print failed
                bool marked = await completionService.MarkCurrentJobAsFailedAsync(
                    printerId,
                    $"Printer state changed to {newState}",
                    observation,
                    ct);
                if (marked)
                {
                    _logger.LogWarning("[PrusaLinkPollingService] Print job marked as failed for printer {PrinterId} (state: {NewState})", printerId, newState);
                }

                return marked;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PrusaLinkPollingService] Failed to sync job completion for printer {PrinterId}", printerId);
            return null;
        }

        return false;
    }

    /// <summary>
    /// Reads PrusaLink printer info; only fatal exceptions propagate. Info is null on failure or cancellation;
    /// Cancelled reports whether the read token ended it.
    /// </summary>
    private async Task<(PrinterInformation? Info, bool Cancelled)> ReadPrinterInfoAsync(
        IPrusaLinkClient prusaLinkClient, Printer printer, CancellationToken readToken)
    {
        try
        {
            PrinterInformation? info = await prusaLinkClient.GetPrinterInformationAsync(printer.BackendUrl, printer.Credential, readToken);
            return readToken.IsCancellationRequested ? (null, true) : (info, false);
        }
        catch (Exception) when (readToken.IsCancellationRequested)
        {
            return (null, true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "[PrusaLinkPollingService] Failed to read printer info for {PrinterId}", printer.Id);
            return (null, false);
        }
    }

    /// <summary>
    /// Syncs NozzleDiameter and HasMmu from PrusaLink printer info to the Printer entity.
    /// </summary>
    private async Task<Printer?> SyncPrinterInfoAsync(Printer printer, PrinterInformation info, CancellationToken ct)
    {
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();

            if (printer.NozzleDiameter is null || Math.Abs(printer.NozzleDiameter.Value - info.NozzleDiameter) > 0.0001 ||
                printer.HasMmu != info.HasMmu)
            {
                IUnitOfWork unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

                // Re-load the entity in this scope's context so EF tracks changes
                Printer? tracked = await unitOfWork.Printers.FindByIdAsync(printer.Id, ct);
                if (tracked is null || tracked.Revision != printer.Revision || tracked.ConfigurationRevision != printer.ConfigurationRevision ||
                    tracked.Backend != printer.Backend ||
                    tracked.ServerUrl != printer.ServerUrl || tracked.BackendPort != printer.BackendPort)
                {
                    return null;
                }

                tracked.NozzleDiameter = info.NozzleDiameter;
                tracked.HasMmu = info.HasMmu;
                await unitOfWork.SaveChangesAsync(ct);
                _logger.LogInformation(
                    "[PrusaLinkPollingService] Synced printer info for {PrinterId}: NozzleDiameter={NozzleDiameter}, HasMmu={HasMmu}",
                    printer.Id, info.NozzleDiameter, info.HasMmu);
                return tracked;
            }

            return printer;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[PrusaLinkPollingService] Failed to sync printer info for {PrinterId}", printer.Id);
            return null;
        }
    }
}
