using System.Collections.Immutable;
using Farm.Infrastructure.Dtos.Attention;
using Farm.Infrastructure.Services.Attention;
using Farm.Infrastructure.Services.Diagnostics;
using Farm.Infrastructure.Services.Queue;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>Stable causes naming why a printer's telemetry state epoch restarted.</summary>
public static class StateEpochResetCauses
{
    /// <summary>No earlier observation exists, for example after API start.</summary>
    public const string NoSnapshot = "no_snapshot";

    /// <summary>An earlier observation exists but carries no epoch.</summary>
    public const string NoPreviousEpoch = "no_previous_epoch";

    /// <summary>The printer's online status changed.</summary>
    public const string OfflineFlap = "offline_flap";

    /// <summary>The normalized state text changed.</summary>
    public const string StateTextChange = "state_text_change";

    /// <summary>The reported file name changed.</summary>
    public const string FileNameChange = "file_name_change";

    /// <summary>The observation is older than the previous one.</summary>
    public const string OutOfOrder = "out_of_order";

    /// <summary>The gap since the previous observation exceeded the freshness limit.</summary>
    public const string PollGap = "poll_gap";
}

/// <summary>
/// Shared interface for reading printer status cache.
/// Used by API layer to retrieve cached status without external API calls.
/// </summary>
public interface IPrinterStatusCacheReader
{
    /// <summary>
    /// Get the cached status for a specific printer, or null if not cached.
    /// </summary>
    PrinterStatusDto? GetStatus(Guid printerId);

    /// <summary>
    /// Gets the cached status together with the UTC time at which the cache last received it.
    /// Consumers that make safety-sensitive decisions must validate freshness before trusting
    /// live-only fields such as MMU active tool/gate telemetry.
    /// </summary>
    PrinterStatusCacheSnapshot? GetSnapshot(Guid printerId);

    /// <summary>
    /// Get all cached printer statuses.
    /// </summary>
    IReadOnlyDictionary<Guid, PrinterStatusDto> GetAllStatuses();
}

/// <summary>Reads freshness-aware status snapshots for safety-sensitive operations.</summary>
public interface IPrinterStatusSnapshotReader
{
    /// <summary>Gets the latest status observation and last-seen timestamp for a printer.</summary>
    PrinterStatusSnapshot? GetStatusSnapshot(Guid printerId);
}

/// <summary>Freshness metadata attached when a backend status update reaches the server.</summary>
public sealed record PrinterStatusSnapshot(
    PrinterStatusDto Status,
    DateTime? ObservedAtUtc,
    DateTime? LastSeenAtUtc,
    string Source,
    DateTime? StateEpochStartedAtUtc = null);

/// <summary>
/// Optional cache-reader capability for atomic fleet snapshots with provenance.
/// </summary>
public interface IPrinterStatusCacheProvenanceReader
{
    /// <summary>
    /// Gets all cached statuses with their original producer provenance.
    /// </summary>
    IReadOnlyDictionary<Guid, PrinterStatusCacheSnapshot> GetAllSnapshots();
}

/// <summary>
/// A printer status and the UTC time at which it entered the in-memory cache.
/// </summary>
public sealed record PrinterStatusCacheSnapshot(
    PrinterStatusDto Status,
    DateTime UpdatedAtUtc,
    long? OriginWatermark = null,
    DateTime? LastSeenAtUtc = null,
    string Source = "backend",
    DateTime? SensorsUpdatedAtUtc = null,
    DateTime? LastOnlineObservationStartedAtUtc = null,
    bool HasActivePrintAtDisconnect = false,
    DateTime? StateEpochStartedAtUtc = null,
    string? TerminalFailureState = null,
    DateTime? TerminalFailureObservedAtUtc = null,
    string? TerminalFailureJobName = null,
    bool ActivePrintObserved = false,
    string? ActivePrintJobName = null,
    string? ActivePrintRunId = null)
{
    internal ImmutableArray<IdleCreditFence> InterruptedPrints { get; init; } = [];

    // A named BUSY can establish new activity while the preceding stop is still
    // retained. Neither observation supersedes the other's time or file.
    internal IEnumerable<IdleCreditFence> PendingInterruptions()
    {
        if (Status.PollSource is not { } source)
        {
            yield break;
        }

        if (TerminalFailureObservedAtUtc is DateTime stopped)
        {
            yield return new(source.Printer.EndpointHash, stopped, TerminalFailureJobName);
        }

        DateTime? lastRead = Status.IsOnline ? source.StartedAtUtc : LastOnlineObservationStartedAtUtc;
        if (ActivePrintObserved && lastRead is DateTime active && active <= UpdatedAtUtc)
        {
            yield return new(source.Printer.EndpointHash, active, ActivePrintJobName);
        }
    }
}

internal sealed record IdleCreditFence(string EndpointHash, DateTime ObservedAtUtc, string? JobName, bool Recovered = false);

/// <summary>
/// Shared freshness policy for decisions that require live printer telemetry.
/// </summary>
public static class PrinterStatusFreshness
{
    /// <summary>
    /// Maximum accepted age for a cached live status. Backend polling normally refreshes in
    /// seconds; two minutes tolerates transient reconnects without treating old state as live.
    /// </summary>
    public static TimeSpan MaximumAge { get; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Returns whether a snapshot is online, not future-dated, and within
    /// <see cref="MaximumAge"/> of <paramref name="utcNow"/>.
    /// </summary>
    public static bool IsFreshOnline(PrinterStatusCacheSnapshot? snapshot, DateTime utcNow)
    {
        return snapshot is not null
            && snapshot.Status.IsOnline
            && snapshot.UpdatedAtUtc <= utcNow
            && utcNow - snapshot.UpdatedAtUtc <= MaximumAge;
    }

    /// <summary>
    /// Returns whether the cached sensor list itself is live: the printer is online and the
    /// last sensor report (<see cref="PrinterStatusCacheSnapshot.SensorsUpdatedAtUtc"/>) is within
    /// <see cref="MaximumAge"/>. Status writes that do not report sensors never refresh it, so a
    /// preserved list cannot stay control-valid after the sensor feed stops.
    /// </summary>
    public static bool IsSensorFreshOnline(PrinterStatusCacheSnapshot? snapshot, DateTime utcNow)
    {
        return snapshot?.SensorsUpdatedAtUtc is DateTime sensorsUpdatedAtUtc
            && IsFreshOnline(snapshot with { UpdatedAtUtc = sensorsUpdatedAtUtc }, utcNow);
    }
}

/// <summary>
/// Thread-safe in-memory cache for printer status updates from SignalR.
/// Stores the latest status for each printer to enable fast list operations without external API calls.
/// This cache is shared between:
/// - Backend services (MoonrakerSubscriptionService, PrusaLinkPollingService) - write updates
/// - API layer (PrintersService) - read cached data for list endpoints
/// </summary>
public class PrinterStatusCache :
    IPrinterStatusCacheReader,
    IPrinterStatusCacheProvenanceReader,
    IPrinterStatusSnapshotReader,
    IPrinterStatusCacheWriter
{
    private readonly Dictionary<Guid, PrinterStatusCacheSnapshot> _cache = new();
    private readonly Lock _lockObj = new();
    private readonly ILogger<PrinterStatusCache> _logger;
    private readonly IDiagnosticChannelService _diagnostics;

    // Attention feed invalidation for offline/online transitions (issue #707, review R3).
    // Optional so existing constructors/tests that predate the attention feed keep working.
    private readonly IAttentionBroadcaster? _attentionBroadcaster;

    // Camera discovery on printer connect (issue #3328). Optional for the same reason.
    private readonly Farm.Infrastructure.Services.Cameras.IPrinterCameraSyncTrigger? _cameraSyncTrigger;

    // Bed-clear epoch reset diagnostics. Optional for the same reason.
    private readonly IPrinterStateEpochResetSink? _epochResetSink;

    public PrinterStatusCache(
        ILogger<PrinterStatusCache> logger,
        IDiagnosticChannelService diagnostics,
        IAttentionBroadcaster? attentionBroadcaster = null,
        Farm.Infrastructure.Services.Cameras.IPrinterCameraSyncTrigger? cameraSyncTrigger = null,
        IPrinterStateEpochResetSink? epochResetSink = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _attentionBroadcaster = attentionBroadcaster;
        _cameraSyncTrigger = cameraSyncTrigger;
        _epochResetSink = epochResetSink;
    }

    public PrinterStatusDto? GetStatus(Guid printerId)
    {
        lock (_lockObj)
        {
            return _cache.TryGetValue(printerId, out PrinterStatusCacheSnapshot? snapshot)
                ? snapshot.Status
                : null;
        }
    }

    public PrinterStatusCacheSnapshot? GetSnapshot(Guid printerId)
    {
        lock (_lockObj)
        {
            return _cache.TryGetValue(printerId, out PrinterStatusCacheSnapshot? snapshot)
                ? snapshot
                : null;
        }
    }

    public IReadOnlyDictionary<Guid, PrinterStatusDto> GetAllStatuses()
    {
        lock (_lockObj)
        {
            return _cache.ToDictionary(pair => pair.Key, pair => pair.Value.Status);
        }
    }

    public PrinterStatusSnapshot? GetStatusSnapshot(Guid printerId)
    {
        lock (_lockObj)
        {
            return _cache.TryGetValue(printerId, out PrinterStatusCacheSnapshot? snapshot)
                ? new PrinterStatusSnapshot(
                    snapshot.Status,
                    snapshot.UpdatedAtUtc,
                    snapshot.LastSeenAtUtc,
                    snapshot.Source,
                    snapshot.StateEpochStartedAtUtc)
                : null;
        }
    }

    public IReadOnlyDictionary<Guid, PrinterStatusCacheSnapshot> GetAllSnapshots()
    {
        lock (_lockObj)
        {
            return new Dictionary<Guid, PrinterStatusCacheSnapshot>(_cache);
        }
    }

    public void UpdateStatus(PrinterStatusDto status, long? originWatermark = null)
    {
        AttentionChangeKind? transition;
        lock (_lockObj)
        {
            _cache.TryGetValue(status.Id, out PrinterStatusCacheSnapshot? existingSnapshot);
            PrinterStatusDto? existing = existingSnapshot?.Status;
            DateTime observedAtUtc = DateTime.UtcNow;
            PrinterStatusDto normalized = PrinterSafetyTelemetryNormalizer.Normalize(
                status.WithNormalizedFileName(),
                existing,
                observedAtUtc);
            normalized = ApplySensorPolicy(normalized, existing);
            TerminalEvidence evidence = TerminalFailureEvidence(status, existingSnapshot, observedAtUtc);
            _cache[status.Id] = new PrinterStatusCacheSnapshot(
                normalized,
                observedAtUtc,
                originWatermark,
                normalized.IsOnline ? observedAtUtc : existingSnapshot?.LastSeenAtUtc,
                "backend",
                SensorsObservedAt(status, existingSnapshot, observedAtUtc),
                OnlineObservationStartedAt(status, existingSnapshot, observedAtUtc),
                HasActivePrintAtDisconnect(status, existingSnapshot),
                NextStateEpoch(status.Id, normalized, existingSnapshot, observedAtUtc),
                evidence.State,
                evidence.ObservedAtUtc,
                evidence.JobName,
                evidence.ActivePrintObserved,
                evidence.ActivePrintJobName,
                evidence.ActivePrintRunId)
            {
                InterruptedPrints = evidence.InterruptedPrints,
            };
            LogTransitionIfChanged(status.Id, existing, normalized);
            transition = DetectOfflineTransition(existing, normalized);
        }

        EmitOfflineTransition(status.Id, transition);
    }

    public void UpdateStatuses(IEnumerable<PrinterStatusDto> statuses, long? originWatermark = null)
    {
        if (statuses == null)
        {
            return;
        }

        List<(Guid PrinterId, AttentionChangeKind Kind)>? transitions = null;
        lock (_lockObj)
        {
            foreach (PrinterStatusDto status in statuses)
            {
                _cache.TryGetValue(status.Id, out PrinterStatusCacheSnapshot? existingSnapshot);
                PrinterStatusDto? existing = existingSnapshot?.Status;
                DateTime observedAtUtc = DateTime.UtcNow;
                PrinterStatusDto normalized = PrinterSafetyTelemetryNormalizer.Normalize(
                    status.WithNormalizedFileName(),
                    existing,
                    observedAtUtc);
                normalized = ApplySensorPolicy(normalized, existing);
                TerminalEvidence evidence = TerminalFailureEvidence(status, existingSnapshot, observedAtUtc);
                _cache[status.Id] = new PrinterStatusCacheSnapshot(
                    normalized,
                    observedAtUtc,
                    originWatermark,
                    normalized.IsOnline ? observedAtUtc : existingSnapshot?.LastSeenAtUtc,
                    "backend",
                    SensorsObservedAt(status, existingSnapshot, observedAtUtc),
                    OnlineObservationStartedAt(status, existingSnapshot, observedAtUtc),
                    HasActivePrintAtDisconnect(status, existingSnapshot),
                    NextStateEpoch(status.Id, normalized, existingSnapshot, observedAtUtc),
                    evidence.State,
                    evidence.ObservedAtUtc,
                    evidence.JobName,
                    evidence.ActivePrintObserved,
                    evidence.ActivePrintJobName,
                    evidence.ActivePrintRunId)
                {
                    InterruptedPrints = evidence.InterruptedPrints,
                };
                LogTransitionIfChanged(status.Id, existing, normalized);
                if (DetectOfflineTransition(existing, normalized) is AttentionChangeKind kind)
                {
                    (transitions ??= new()).Add((status.Id, kind));
                }
            }
        }

        if (transitions is not null)
        {
            foreach ((Guid printerId, AttentionChangeKind kind) in transitions)
            {
                EmitOfflineTransition(printerId, kind);
            }
        }
    }

    public PrinterStatusDto UpdateSpoolInfo(Guid printerId, PrinterSpoolInfoDto? spoolInfo)
    {
        lock (_lockObj)
        {
            _cache.TryGetValue(printerId, out PrinterStatusCacheSnapshot? existingSnapshot);
            PrinterStatusDto updated = (existingSnapshot?.Status ?? new PrinterStatusDto(Id: printerId, IsOnline: false, State: "Unknown"))
                with
            { SpoolInfo = spoolInfo };
            _cache[printerId] = existingSnapshot is null
                ? new PrinterStatusCacheSnapshot(
                    updated,
                    DateTime.UtcNow,
                    OriginWatermark: null,
                    LastSeenAtUtc: null,
                    Source: "unknown")
                : existingSnapshot with { Status = updated };

            return updated;
        }
    }

    public PrinterStatusDto? UpdateSensors(Guid printerId, IEnumerable<PrinterSensorDto> sensors, bool replaceAll)
    {
        ArgumentNullException.ThrowIfNull(sensors);
        lock (_lockObj)
        {
            if (!_cache.TryGetValue(printerId, out PrinterStatusCacheSnapshot? existingSnapshot))
            {
                return null;
            }

            PrinterStatusDto existing = existingSnapshot.Status;
            DateTime observedAtUtc = DateTime.UtcNow;
            IReadOnlyList<PrinterSensorDto> merged = replaceAll
                ? PrinterSensorNormalizer.Normalize(sensors)
                : PrinterSensorNormalizer.Merge(existing.Sensors, sensors);
            if (!existing.IsOnline)
            {
                merged = PrinterSensorNormalizer.MarkUnavailable(merged);
            }

            // A sensor report proves the backend link is live even when values are unchanged.
            PrinterStatusCacheSnapshot refreshed = existingSnapshot with { SensorsUpdatedAtUtc = observedAtUtc };
            if (PrinterSensorNormalizer.ContentEquals(existing.Sensors, merged))
            {
                _cache[printerId] = refreshed;
                return null;
            }

            PrinterStatusDto updated = existing with { Sensors = merged };
            _cache[printerId] = refreshed with { Status = updated };
            return updated;
        }
    }

    /// <summary>
    /// A backend status write that does not report sensors (<see cref="PrinterStatusDto.SensorsReported"/>
    /// is false) preserves the cached sensor set; a reported list, including an empty one,
    /// replaces it. Offline statuses keep the last values but mark every sensor unavailable.
    /// </summary>
    private static PrinterStatusDto ApplySensorPolicy(PrinterStatusDto normalized, PrinterStatusDto? existing)
    {
        IReadOnlyList<PrinterSensorDto> sensors = normalized.SensorsReported
            ? normalized.Sensors
            : existing?.Sensors ?? [];
        if (!normalized.IsOnline)
        {
            sensors = PrinterSensorNormalizer.MarkUnavailable(sensors);
        }

        return normalized with { Sensors = sensors };
    }

    private static DateTime? OnlineObservationStartedAt(
        PrinterStatusDto status,
        PrinterStatusCacheSnapshot? previous,
        DateTime utcNow)
    {
        DateTime? evidence = status.IsOnline
            && status.ObservationStartedAtUtc <= utcNow
            ? status.ObservationStartedAtUtc
            : null;
        return evidence > previous?.LastOnlineObservationStartedAtUtc
            || previous?.LastOnlineObservationStartedAtUtc is null
            ? evidence
            : previous.LastOnlineObservationStartedAtUtc;
    }

    /// <summary>
    /// Start of the current uninterrupted observation of one printer state. It resets when no
    /// prior observation exists, online status, state, or file changes, or when the gap since the
    /// previous observation exceeds <see cref="PrinterStatusFreshness.MaximumAge"/>, so evidence
    /// recorded before the reset (for example an operator bed-clear confirmation) cannot be
    /// applied to a state that may have changed unobserved. Also returns the first condition
    /// that reset it; the reset cause is diagnostics only and never changes the epoch value.
    /// </summary>
    internal static (DateTime EpochStartedAtUtc, string? ResetCause) StateEpochTransition(
        PrinterStatusDto normalized,
        PrinterStatusCacheSnapshot? previous,
        DateTime observedAtUtc)
    {
        if (previous is null)
        {
            return (observedAtUtc, StateEpochResetCauses.NoSnapshot);
        }

        if (previous.StateEpochStartedAtUtc is not DateTime previousEpoch)
        {
            return (observedAtUtc, StateEpochResetCauses.NoPreviousEpoch);
        }

        string? cause = previous.Status.IsOnline != normalized.IsOnline
            ? StateEpochResetCauses.OfflineFlap
            : !string.Equals(previous.Status.State?.Trim(), normalized.State?.Trim(), StringComparison.OrdinalIgnoreCase)
                ? StateEpochResetCauses.StateTextChange
                : !string.Equals(previous.Status.FileName, normalized.FileName, StringComparison.Ordinal)
                    ? StateEpochResetCauses.FileNameChange
                    : observedAtUtc < previous.UpdatedAtUtc
                        ? StateEpochResetCauses.OutOfOrder
                        : observedAtUtc - previous.UpdatedAtUtc > PrinterStatusFreshness.MaximumAge
                            ? StateEpochResetCauses.PollGap
                            : null;
        return cause is null ? (previousEpoch, null) : (observedAtUtc, cause);
    }

    private DateTime NextStateEpoch(
        Guid printerId,
        PrinterStatusDto normalized,
        PrinterStatusCacheSnapshot? previous,
        DateTime observedAtUtc)
    {
        (DateTime epochStartedAtUtc, string? cause) = StateEpochTransition(normalized, previous, observedAtUtc);
        if (cause is not null &&
            (PrinterBedClearConfirmation.IsCompleteState(normalized.State) ||
             PrinterBedClearConfirmation.IsCompleteState(previous?.Status.State)))
        {
            // Diagnostics for post-print bed-clear confirmations, which are fenced by this epoch.
            // The sink only enqueues (non-blocking), so publishing under the cache lock is safe.
            var reset = new PrinterStateEpochResetEvent(
                printerId,
                cause,
                observedAtUtc,
                previous?.Status.IsOnline,
                normalized.IsOnline,
                previous?.Status.State,
                normalized.State,
                previous?.Status.RawActivityState,
                normalized.RawActivityState,
                previous?.Status.FileName,
                normalized.FileName,
                previous is null ? null : (observedAtUtc - previous.UpdatedAtUtc).TotalSeconds,
                previous?.StateEpochStartedAtUtc);
            if (_epochResetSink is not null)
            {
                _epochResetSink.Publish(reset);
            }
            else
            {
                _logger.LogDebug(
                    "PrinterStateEpochReset {StateEpochResetCause} for printer {PrinterId}",
                    cause,
                    printerId);
            }
        }

        return epochStartedAtUtc;
    }

    private static bool HasActivePrintAtDisconnect(PrinterStatusDto status, PrinterStatusCacheSnapshot? previous) =>
        !status.IsOnline && (previous?.HasActivePrintAtDisconnect == true
            || PrinterStateClassifier.IsActivePrintingJob(previous?.Status.RawActivityState ?? previous?.Status.State)
            || PrinterStateClassifier.IsActivePrintingJob(status.RawActivityState ?? status.State));

    /// <summary>
    /// Records when an online printer reported a raw terminal failure state (for example
    /// PrusaLink <c>STOPPED</c>) directly after an active print, together with the stopped job
    /// name when known; a later stop of another tracked print replaces it. The evidence survives later idle/ready and offline
    /// observations so orphan recovery cannot credit a stopped print as completed after its
    /// failure write was lost, and is cleared when a new print becomes active. Only raw backend
    /// states count: normalized states can map recoverable conditions to <c>Error</c>. The
    /// active print and its name are tracked across offline gaps so a stop reported on
    /// reconnect is still attributed to the print that was running.
    /// </summary>
    private static TerminalEvidence TerminalFailureEvidence(
        PrinterStatusDto status,
        PrinterStatusCacheSnapshot? previous,
        DateTime observedAtUtc)
    {
        ImmutableArray<IdleCreditFence> interrupted = previous?.InterruptedPrints ?? [];
        var prior = previous?.Status.PollSource;
        var current = status.PollSource;

        // The poller's own metadata save can bridge revisions, not an edit or an A-B-A repoint.
        if (prior?.Printer.EndpointHash != current?.Printer.EndpointHash ||
            prior?.Printer.Revision != current?.StartRevision)
        {
            foreach (var fence in previous?.PendingInterruptions() ?? [])
            {
                if (!interrupted.Contains(fence))
                {
                    interrupted = interrupted.Add(fence);
                }
            }

            previous = null;
        }

        if (!interrupted.IsEmpty && current?.StartedAtUtc is DateTime started && started <= observedAtUtc &&
            status.IsOnline && (IsNewActivePrint(status) ||
                string.Equals(status.RawActivityState?.Trim(), "FINISHED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status.RawActivityState?.Trim(), "COMPLETE", StringComparison.OrdinalIgnoreCase)))
        {
            interrupted = RecoverEndpoint(interrupted, current.Printer.EndpointHash, started);
        }

        return TrackTerminalFailure(status, previous, observedAtUtc) with { InterruptedPrints = interrupted };
    }

    private static ImmutableArray<IdleCreditFence> RecoverEndpoint(
        ImmutableArray<IdleCreditFence> interrupted, string endpoint, DateTime started)
    {
        ImmutableArray<IdleCreditFence>.Builder? remaining = null;
        for (int i = interrupted.Length - 1; i >= 0; i--)
        {
            var fence = interrupted[i];
            if (fence.Recovered || fence.EndpointHash != endpoint || started < fence.ObservedAtUtc)
            {
                continue;
            }

            // B's later interruption must not take over A's unleased print when A
            // recovers. Keep A's original boundary only while a later veto needs it.
            remaining ??= interrupted.ToBuilder();
            if (i < remaining.Count - 1)
            {
                remaining[i] = fence with { Recovered = true };
                continue;
            }

            remaining.RemoveAt(i);
            while (remaining.Count > 0 && remaining[^1].Recovered)
            {
                remaining.RemoveAt(remaining.Count - 1);
            }
        }

        return remaining?.ToImmutable() ?? interrupted;
    }

    private static TerminalEvidence TrackTerminalFailure(
        PrinterStatusDto status,
        PrinterStatusCacheSnapshot? previous,
        DateTime observedAtUtc)
    {
        (bool activePrintObserved, string? activePrintJobName, string? activePrintRunId) = ActivePrintTracking(status, previous);

        if (status.IsOnline && IsNewActivePrint(status))
        {
            return new TerminalEvidence(null, null, null, activePrintObserved, activePrintJobName, activePrintRunId);
        }

        // A stop that follows tracked print activity belongs to that print, so it replaces any
        // evidence still held from an earlier stopped print.
        if (status.IsOnline
            && previous?.ActivePrintObserved == true
            && PrinterStateClassifier.IsPrintTerminatedState(status.RawActivityState))
        {
            // Prefer the print that was observed active: PrusaLink reads status and job
            // separately, so a stop observation can already carry the next print's name.
            string? jobName = string.IsNullOrWhiteSpace(previous.ActivePrintJobName)
                ? status.JobName
                : previous.ActivePrintJobName;

            // The previous lease may have been released and reacquired before publication.
            DateTime? started = status.PollSource is { } poll
                ? poll.StartedAtUtc
                : status.ObservationStartedAtUtc ?? observedAtUtc;
            if (started is null || started <= DateTime.MinValue || started > observedAtUtc)
            {
                return new TerminalEvidence(null, null, null, activePrintObserved, activePrintJobName, activePrintRunId);
            }

            return new TerminalEvidence(
                status.RawActivityState!.Trim(),
                started,
                jobName,
                activePrintObserved,
                activePrintJobName,
                activePrintRunId);
        }

        if (previous?.TerminalFailureState is string previousState
            && previous.TerminalFailureObservedAtUtc is DateTime previousObservedAtUtc)
        {
            return new TerminalEvidence(
                previousState,
                previousObservedAtUtc,
                previous.TerminalFailureJobName,
                activePrintObserved,
                activePrintJobName,
                activePrintRunId);
        }

        return new TerminalEvidence(null, null, null, activePrintObserved, activePrintJobName, activePrintRunId);
    }

    /// <summary>
    /// Whether the latest online observation was an active print (carried unchanged while the
    /// printer is offline), and the job name and backend run id of the most recently observed
    /// print. Both are retained after that print ends so a stale name or run id on a later
    /// non-printing BUSY is not mistaken for a new print.
    /// </summary>
    private static (bool Active, string? JobName, string? RunId) ActivePrintTracking(
        PrinterStatusDto status,
        PrinterStatusCacheSnapshot? previous)
    {
        if (!status.IsOnline)
        {
            return (previous?.ActivePrintObserved == true, previous?.ActivePrintJobName, previous?.ActivePrintRunId);
        }

        // A non-printing observation adopts the run id it reports only after an offline gap (for
        // example FINISHED for a run that printed entirely while unreachable) or when no run is
        // known yet. Online, PrusaLink reads status and job separately, so a stop observation can
        // already carry the next run's id and must not consume it.
        if (!IsActivePrint(status, previous))
        {
            bool adoptReportedRun = previous?.ActivePrintRunId is null || !previous.Status.IsOnline;
            string? runIdAfterPrint = adoptReportedRun ? RunIdOf(status) ?? previous?.ActivePrintRunId : previous!.ActivePrintRunId;
            return (false, previous?.ActivePrintJobName, runIdAfterPrint);
        }

        bool continuing = previous?.ActivePrintObserved == true;
        string? jobName = string.IsNullOrWhiteSpace(status.JobName)
            ? (continuing ? previous!.ActivePrintJobName : null)
            : status.JobName;
        string? runId = RunIdOf(status)
            ?? (continuing && !NamesDifferentJob(status.JobName, previous!.ActivePrintJobName) ? previous.ActivePrintRunId : null);
        return (true, jobName, runId);
    }

    private static string? RunIdOf(PrinterStatusDto status) =>
        string.IsNullOrWhiteSpace(status.ActiveJobRunId) ? null : status.ActiveJobRunId.Trim();

    private readonly record struct TerminalEvidence(
        string? State,
        DateTime? ObservedAtUtc,
        string? JobName,
        bool ActivePrintObserved,
        string? ActivePrintJobName,
        string? ActivePrintRunId)
    {
        public ImmutableArray<IdleCreditFence> InterruptedPrints { get; init; }
    }

    // Raw states such as PrusaLink BUSY/PREPARING normalize to Printing without being listed as
    // active raw states. They mark the print that preceded a stop only when attributable to a
    // print: continuing an observed print, or belonging to a run other than the print that
    // already ended. A backend run id (PrusaLink job id) decides that when both observations
    // carry one, so a same-file retry is a new print while a BUSY still reporting the finished
    // run is not. Without run ids the job name decides: a BUSY after a completion that is
    // jobless, or still carries the finished job's stale name, is a non-printing operation whose
    // later error must not fail the finished job.
    private static bool IsActivePrint(PrinterStatusDto status, PrinterStatusCacheSnapshot? previous)
    {
        if (PrinterStateClassifier.IsActivePrintingJob(status.RawActivityState))
        {
            return true;
        }

        if (!PrinterStateClassifier.IsActivePrintingJob(status.State))
        {
            return false;
        }

        if (previous?.ActivePrintObserved == true)
        {
            return true;
        }

        if (RunIdOf(status) is string runId && previous?.ActivePrintRunId is string lastRunId)
        {
            return !string.Equals(runId, lastRunId, StringComparison.Ordinal);
        }

        return NamesDifferentJob(status.JobName, previous?.ActivePrintJobName);
    }

    private static bool NamesDifferentJob(string? jobName, string? lastObservedJobName) =>
        !string.IsNullOrWhiteSpace(jobName)
        && !string.Equals(jobName.Trim(), lastObservedJobName?.Trim(), StringComparison.OrdinalIgnoreCase);

    // Only a raw active state proves a new print started: a non-printing BUSY (filament unload,
    // homing) after a stop also normalizes to Printing and must not erase the stop evidence.
    // A missing raw state (for example after ClearRawActivityState) leaves the evidence intact;
    // orphan recovery ignores evidence observed before a later job became active.
    private static bool IsNewActivePrint(PrinterStatusDto status) =>
        PrinterStateClassifier.IsActivePrintingJob(status.RawActivityState);

    private static DateTime? SensorsObservedAt(
        PrinterStatusDto status,
        PrinterStatusCacheSnapshot? existingSnapshot,
        DateTime observedAtUtc) =>
        status.SensorsReported ? observedAtUtc : existingSnapshot?.SensorsUpdatedAtUtc;

    /// <inheritdoc />
    public PrinterStatusDto? ClearRuntimeFactors(Guid printerId)
    {
        lock (_lockObj)
        {
            if (!_cache.TryGetValue(printerId, out PrinterStatusCacheSnapshot? snapshot) ||
                snapshot.Status is { SpeedFactorPercent: null, FlowFactorPercent: null })
            {
                return null;
            }

            PrinterStatusDto updated = snapshot.Status with { SpeedFactorPercent = null, FlowFactorPercent = null };
            _cache[printerId] = snapshot with { Status = updated };
            return updated;
        }
    }

    public void ClearRawActivityState(Guid printerId)
    {
        lock (_lockObj)
        {
            if (_cache.TryGetValue(printerId, out PrinterStatusCacheSnapshot? snapshot))
            {
                _cache[printerId] = snapshot with { Status = snapshot.Status with { RawActivityState = null } };
            }
        }
    }

    public void ClearStatus(Guid printerId)
    {
        lock (_lockObj)
        {
            _cache.Remove(printerId);
        }
    }

    public void ClearAllStatuses()
    {
        lock (_lockObj)
        {
            _cache.Clear();
        }
    }

    /// <summary>
    /// Determines whether a status update crosses the online/offline boundary that the
    /// unified attention feed cares about (issue #707, review R3). A previously-uncached
    /// printer is treated as offline (matching the OfflineAttentionSource's "no cache =
    /// offline" rule), so the first online frame resolves and the first offline frame is a
    /// no-op. Returns <c>Created</c> for online→offline (the offline item appears),
    /// <c>Resolved</c> for offline→online (the offline item clears), and <c>null</c> when
    /// the online state is unchanged.
    /// </summary>
    private static AttentionChangeKind? DetectOfflineTransition(PrinterStatusDto? previous, PrinterStatusDto current)
    {
        bool prevOnline = previous?.IsOnline ?? false;
        if (prevOnline == current.IsOnline)
        {
            return null;
        }

        return current.IsOnline ? AttentionChangeKind.Resolved : AttentionChangeKind.Created;
    }

    /// <summary>
    /// Fires a single attention invalidation for an offline/online transition. Item id matches
    /// <see cref="Farm.Infrastructure.Services.Attention.Sources.OfflineAttentionSource"/>
    /// (<c>offline:{printerId}</c>). This is an invalidation hint; the broadcaster is
    /// exception-safe and honours the #725 gate, so the call is fire-and-forget from this
    /// synchronous cache path.
    /// </summary>
    private void EmitOfflineTransition(Guid printerId, AttentionChangeKind? transition)
    {
        if (transition == AttentionChangeKind.Resolved)
        {
            _cameraSyncTrigger?.RequestSync(printerId);
        }

        if (_attentionBroadcaster is null || transition is not AttentionChangeKind kind)
        {
            return;
        }

        AttentionChangedPayload payload = new(
            AttentionIdPrefixes.Build(AttentionIdPrefixes.Offline, printerId),
            kind,
            DateTime.UtcNow);
        _ = _attentionBroadcaster.NotifyChangedAsync(payload);
    }

    private void LogTransitionIfChanged(Guid printerId, PrinterStatusDto? previous, PrinterStatusDto current)
    {
        string? prevState = previous?.State;
        bool prevOnline = previous?.IsOnline ?? false;
        bool stateChanged = !string.Equals(prevState, current.State, StringComparison.OrdinalIgnoreCase);
        bool onlineChanged = prevOnline != current.IsOnline;

        if (!stateChanged && !onlineChanged)
        {
            return;
        }

        if (_diagnostics.IsEnabled(DiagnosticChannels.PrinterStateTransitions))
        {
            _logger.LogWarning(
                "[PrinterStateTransition] Printer {PrinterId}: State '{PreviousState}' -> '{NewState}', Online {PreviousOnline} -> {NewOnline}",
                printerId,
                prevState ?? "(none)",
                current.State ?? "(none)",
                prevOnline,
                current.IsOnline);
        }
        else
        {
            _logger.LogDebug(
                "[PrinterStateTransition] Printer {PrinterId}: State '{PreviousState}' -> '{NewState}', Online {PreviousOnline} -> {NewOnline}",
                printerId,
                prevState ?? "(none)",
                current.State ?? "(none)",
                prevOnline,
                current.IsOnline);
        }
    }
}
