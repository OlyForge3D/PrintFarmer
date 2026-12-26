using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Mutations;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Spoolman;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>Timing knobs for <see cref="PrusaConnectLocalTelemetryService"/>.</summary>
internal sealed record PrusaConnectLocalTelemetryTimings
{
    public TimeSpan ReconcileInterval { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan TickInterval { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan DeviceRefreshInterval { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Job refresh cadence when the printer is not running a job.</summary>
    public TimeSpan IdleJobRefreshInterval { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan ActiveJobRefreshInterval { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan PollingFallbackInterval { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan MinReconnectDelay { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan StreamIdleTimeout { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan StreamDrainTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan PollingRequestTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Read-only telemetry for printers mapped to Prusa Connect Local devices.
/// </summary>
/// <remarks>
/// <para>
/// Only enabled printers are monitored. Each device (server origin plus device UUID) is owned by
/// exactly one printer, the one with the lowest id; other printers mapping the same device are
/// reported offline. Owners are grouped by server origin and credential; each group owns one event
/// stream (<c>GET /api/v1/events</c>). Telemetry samples are per-path deltas applied to a per-device
/// state map seeded and periodically refreshed with <c>GET /api/v1/devices/{id}</c>. When the
/// stream fails or stays silent past the idle timeout it is cancelled and the group falls back to
/// polling, reconnecting with backoff that honours the server <c>retry:</c> hint and
/// <c>Last-Event-ID</c>.
/// </para>
/// <para>
/// A device that the server reports as disconnected, or that cannot be read for
/// <see cref="OfflineFailureThreshold"/> consecutive refreshes, is published offline with all
/// telemetry cleared so cached state is never presented as idle or healthy. Printers that are
/// disabled, removed, remapped, invalid or whose worker failed are also published offline, since
/// the status cache has no eviction API.
/// </para>
/// <para>
/// This service never drives job completion, external-job creation or any other workflow:
/// Prusa Connect Local is an observational source in phase 1.
/// </para>
/// </remarks>
public sealed class PrusaConnectLocalTelemetryService(
    IHubContext<PrinterHub> hub,
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    ILogger<PrusaConnectLocalTelemetryService> logger,
    IPrinterStatusCacheWriter statusCacheWriter,
    IFilamentCoverageBroadcaster? coverageBroadcaster = null,
    IMutationWatermarkReader? watermarkReader = null,
    IPrinterCacheInvalidator? printerCacheInvalidator = null,
    PrusaConnectLocalTemperatureHistory? temperatureHistory = null) : IHostedService, IDisposable
{
    internal const int OfflineFailureThreshold = 3;

    private static readonly PrusaConnectLocalTelemetryTimings DefaultTimings = new();

    private readonly ILogger<PrusaConnectLocalTelemetryService> _logger = logger;
    private readonly PrusaConnectLocalTemperatureHistory? _temperatureHistory = temperatureHistory;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _reloadSignal = new(0, 1);
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private readonly Dictionary<GroupKey, OriginWorker> _workers = [];
    private readonly ConcurrentDictionary<Guid, Assignment> _assignments = new();
    private readonly HashSet<Guid> _reportedOffline = [];
    private readonly HashSet<Guid> _warnedPrinters = [];
    private Task? _mainLoop;

    /// <summary>Timing configuration; tests shorten these.</summary>
    internal PrusaConnectLocalTelemetryTimings Timings { get; init; } = DefaultTimings;

    /// <summary>Test hook observing each scheduled stream reconnect delay.</summary>
    internal Action<TimeSpan>? StreamReconnectScheduled { get; init; }

    /// <summary>Homing evidence shared with the client; tests substitute an isolated instance.</summary>
    internal PrusaConnectLocalHomingEvidence HomingEvidence { get; init; } = PrusaConnectLocalHomingEvidence.Shared;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("PrusaConnectLocalTelemetryService starting");
        printerCacheInvalidator?.Subscribe(OnPrinterInvalidated);
#pragma warning disable VSTHRD003 // Background loop is owned by this service.
        _ = _mainLoop = Task.Run(() => RunAsync(_cts.Token), _cts.Token);
#pragma warning restore VSTHRD003
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("PrusaConnectLocalTelemetryService stopping");
        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        try
        {
            if (_mainLoop is not null)
            {
#pragma warning disable VSTHRD003 // Awaiting the owned background loop during shutdown.
                await _mainLoop.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        printerCacheInvalidator?.Unsubscribe(OnPrinterInvalidated);
        foreach (OriginWorker worker in _workers.Values)
        {
            worker.Dispose();
        }

        _workers.Clear();
        _cts.Dispose();
        _reloadSignal.Dispose();
        _publishLock.Dispose();
    }

    private void OnPrinterInvalidated(Guid printerId) => RequestReconcile();

    private void RequestReconcile()
    {
        try
        {
            if (_reloadSignal.CurrentCount == 0)
            {
                _reloadSignal.Release();
            }
        }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
        {
            // A reload is already pending, or the service is shutting down.
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await ReconcileWorkersAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error reconciling Prusa Connect Local printers");
                }

                await _reloadSignal.WaitAsync(Timings.ReconcileInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("PrusaConnectLocalTelemetryService main loop cancelled");
        }
        finally
        {
            foreach (OriginWorker worker in _workers.Values)
            {
                await worker.StopAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task ReconcileWorkersAsync(CancellationToken ct)
    {
        List<Printer> printers;
        using (IServiceScope scope = scopeFactory.CreateScope())
        {
            IUnitOfWork unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            printers = await unitOfWork.Printers
                .GetByBackendWithToolheadsAsync(PrinterBackend.PrusaConnectLocal, ct)
                .ConfigureAwait(false);
        }

        // Printers whose cached status must be reset even if it was reset before.
        HashSet<Guid> forceOffline = [];

        // Printers that receive no telemetry; reset once until they are assigned again.
        HashSet<Guid> unassigned = [];

        foreach ((GroupKey deadKey, OriginWorker dead) in _workers.Where(w => w.Value.IsCompleted).ToList())
        {
            _logger.LogWarning("Prusa Connect Local telemetry worker for {Origin} stopped unexpectedly; restarting", deadKey);
            _workers.Remove(deadKey);
            await dead.StopAsync().ConfigureAwait(false);
            dead.Dispose();
            forceOffline.UnionWith(_assignments.Where(a => a.Value.Key == deadKey).Select(a => a.Key));
        }

        Dictionary<GroupKey, Dictionary<Guid, DeviceRegistration>> desired = [];
        Dictionary<Guid, Assignment> desiredAssignments = [];
        Dictionary<(Uri Origin, Guid DeviceId), Printer> owners = [];
        foreach (Printer printer in printers.OrderBy(p => p.Id))
        {
            if (!printer.IsEnabled)
            {
                unassigned.Add(printer.Id);
                continue;
            }

            if (!PrusaConnectLocalDeviceUrl.TryParse(printer.BackendUrl, out Uri? origin, out Guid deviceId))
            {
                if (_warnedPrinters.Add(printer.Id))
                {
                    _logger.LogWarning(
                        "Prusa Connect Local printer {PrinterId} has an invalid device URL; reporting it offline",
                        printer.Id);
                }

                unassigned.Add(printer.Id);
                continue;
            }

            if (owners.TryGetValue((origin, deviceId), out Printer? owner))
            {
                if (_warnedPrinters.Add(printer.Id))
                {
                    _logger.LogWarning(
                        "Prusa Connect Local device mapped by printer {PrinterId} is already owned by printer {OwnerId}; reporting it offline",
                        printer.Id,
                        owner.Id);
                }

                unassigned.Add(printer.Id);
                continue;
            }

            _warnedPrinters.Remove(printer.Id);
            owners[(origin, deviceId)] = printer;
            GroupKey key = new(origin, PrusaConnectLocalClient.Bearer(printer.Credential));
            if (!desired.TryGetValue(key, out Dictionary<Guid, DeviceRegistration>? devices))
            {
                devices = [];
                desired[key] = devices;
            }

            Assignment assignment = !forceOffline.Contains(printer.Id) &&
                _assignments.TryGetValue(printer.Id, out Assignment? previous) &&
                previous.Key == key && previous.DeviceId == deviceId
                ? previous
                : new(key, deviceId);
            devices[deviceId] = new(printer, assignment);
            desiredAssignments[printer.Id] = assignment;
        }

        foreach ((Guid printerId, Assignment previous) in _assignments)
        {
            // Removed, disabled, invalid, no longer the device owner, or remapped.
            if (!desiredAssignments.TryGetValue(printerId, out Assignment? current) || !ReferenceEquals(current, previous))
            {
                forceOffline.Add(printerId);
            }
        }

        await _publishLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (Guid printerId in forceOffline)
            {
                if (_assignments.TryGetValue(printerId, out Assignment? previous))
                {
                    HomingEvidence.Invalidate(previous.Key.Origin, previous.DeviceId);
                    _temperatureHistory?.Remove(printerId);
                }
            }

            foreach (Guid printerId in _assignments.Keys.Where(id => !desiredAssignments.ContainsKey(id)).ToList())
            {
                _assignments.TryRemove(printerId, out _);
            }

            foreach ((Guid printerId, Assignment assignment) in desiredAssignments)
            {
                if (!_assignments.TryGetValue(printerId, out Assignment? previous) || !ReferenceEquals(previous, assignment))
                {
                    _temperatureHistory?.Assign(printerId, assignment.Key.Origin, assignment.DeviceId, assignment.Key.Bearer, assignment);
                }

                _assignments[printerId] = assignment;
                _reportedOffline.Remove(printerId);
            }

            foreach (Guid printerId in unassigned.Where(id => !forceOffline.Contains(id)))
            {
                if (_reportedOffline.Add(printerId))
                {
                    await PublishOfflineAsync(printerId, ct).ConfigureAwait(false);
                }
            }

            foreach (Guid printerId in forceOffline)
            {
                if (!desiredAssignments.ContainsKey(printerId))
                {
                    _reportedOffline.Add(printerId);
                }

                await PublishOfflineAsync(printerId, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _publishLock.Release();
        }

        foreach (GroupKey stale in _workers.Keys.Where(k => !desired.ContainsKey(k)).ToList())
        {
            OriginWorker worker = _workers[stale];
            _workers.Remove(stale);
            await worker.StopAsync().ConfigureAwait(false);
            worker.Dispose();
        }

        foreach ((GroupKey key, Dictionary<Guid, DeviceRegistration> devices) in desired)
        {
            if (_workers.TryGetValue(key, out OriginWorker? existing))
            {
                existing.UpdateDevices(devices);
                continue;
            }

            OriginWorker worker = new(this, key, devices, ct);
            _workers[key] = worker;
            worker.Start();
        }
    }

    private HttpClient CreateHttpClient(TimeSpan timeout)
    {
        HttpClient client = httpClientFactory.CreateClient("VettedEgress");
        client.Timeout = timeout;
        return client;
    }

    /// <summary>Extracts a telemetry delta from a CloudEvent payload.</summary>
    /// <param name="data">The SSE data field.</param>
    /// <param name="deviceId">The device the sample belongs to.</param>
    /// <param name="path">The state path.</param>
    /// <param name="value">The new value.</param>
    /// <param name="observedAtUtc">The source time, when the CloudEvent supplies a valid timestamp.</param>
    /// <returns><c>true</c> when the event is a well-formed telemetry sample.</returns>
    internal static bool TryParseTelemetry(string data, out Guid deviceId, out string path, out JsonElement value, out DateTime? observedAtUtc)
    {
        deviceId = Guid.Empty;
        path = string.Empty;
        value = default;
        observedAtUtc = null;
        PclCloudEvent? cloudEvent;
        try
        {
            cloudEvent = JsonSerializer.Deserialize<PclCloudEvent>(data, PclJson.Options);
        }
        catch (JsonException)
        {
            return false;
        }

        const string subjectPrefix = "device:";
        if (cloudEvent is null ||
            !string.Equals(cloudEvent.Type, PrusaConnectLocalApi.TelemetryEventType, StringComparison.Ordinal) ||
            cloudEvent.Subject is not { } subject ||
            !subject.StartsWith(subjectPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(subject[subjectPrefix.Length..], "D", out deviceId) ||
            cloudEvent.Data is not { ValueKind: JsonValueKind.Object } payload)
        {
            return false;
        }

        PclTelemetrySample? sample;
        try
        {
            sample = payload.Deserialize<PclTelemetrySample>(PclJson.Options);
        }
        catch (JsonException)
        {
            return false;
        }

        if (sample?.Path is not { Length: > 1 } samplePath ||
            samplePath[0] != '/' ||
            sample.Value is not { } sampleValue)
        {
            return false;
        }

        path = samplePath;
        value = sampleValue;
        if (cloudEvent.Time is { ValueKind: JsonValueKind.String } time && time.TryGetDateTimeOffset(out DateTimeOffset observed))
        {
            observedAtUtc = observed.UtcDateTime;
        }

        return true;
    }

    /// <summary>Computes the stream reconnect delay with the default bounds.</summary>
    /// <param name="consecutiveFailures">Consecutive stream failures (at least 1).</param>
    /// <param name="serverRetry">The server <c>retry:</c> hint, if any.</param>
    /// <returns>The delay before reconnecting.</returns>
    internal static TimeSpan ReconnectDelay(int consecutiveFailures, TimeSpan? serverRetry) =>
        ReconnectDelay(consecutiveFailures, serverRetry, DefaultTimings.MinReconnectDelay, DefaultTimings.MaxReconnectDelay);

    /// <summary>Computes the stream reconnect delay.</summary>
    /// <param name="consecutiveFailures">Consecutive stream failures (at least 1).</param>
    /// <param name="serverRetry">The server <c>retry:</c> hint, if any.</param>
    /// <param name="min">The initial backoff.</param>
    /// <param name="max">The backoff ceiling.</param>
    /// <returns>The delay before reconnecting.</returns>
    internal static TimeSpan ReconnectDelay(int consecutiveFailures, TimeSpan? serverRetry, TimeSpan min, TimeSpan max)
    {
        int exponent = Math.Clamp(consecutiveFailures - 1, 0, 6);
        TimeSpan backoff = TimeSpan.FromTicks(Math.Min(min.Ticks * (1L << exponent), max.Ticks));
        return serverRetry is TimeSpan retry && retry > backoff
            ? (retry > max ? max : retry)
            : backoff;
    }

    private static PrinterStatusDto BuildCacheStatus(
        Guid printerId,
        PrinterCompositeStatus status,
        string? normalizedState,
        PrinterSpoolInfoDto? spoolInfo) =>
        new(
            Id: printerId,
            IsOnline: status.IsOnline,
            State: normalizedState,
            Progress: status.Progress,
            JobName: status.JobName,
            ThumbnailUrl: status.ThumbnailUrl,
            CameraStreamUrl: null,
            CameraSnapshotUrl: null,
            X: status.X,
            Y: status.Y,
            Z: status.Z,
            HotendTemp: status.HotendTemp,
            BedTemp: status.BedTemp,
            HotendTarget: status.HotendTarget,
            BedTarget: status.BedTarget,
            SpoolInfo: spoolInfo,
            ExtruderTemperatures: status.ExtruderTemperatures,
            DetectedExtruderCount: status.DetectedExtruderCount,
            PrintTimeLeftSeconds: status.PrintTimeLeftSeconds,
            SpeedFactorPercent: status.SpeedFactorPercent,
            FlowFactorPercent: status.FlowFactorPercent)
        {
            RawActivityState = status.RawActivityState,
            FileName = status.JobFileName ?? PrinterStatusDto.ExtractFileName(status.JobName),

            // Measured at map time, after the device read stamped as the observation start, so it
            // can only make the job look older. Queue reconciliation needs it to credit a start.
            ActiveJobElapsedSeconds = status.ActiveJobElapsedSeconds,
        };

    /// <summary>Writes the cache and broadcasts; the caller must hold <see cref="_publishLock"/>.</summary>
    /// <param name="printerId">The printer.</param>
    /// <param name="status">The status to publish.</param>
    /// <param name="spoolInfo">Managed spool information, when online.</param>
    /// <param name="lastBroadcast">The previous client broadcast, used to suppress duplicates.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="stateObservedStartedUtc">
    /// When the device read behind an online status was issued; offline statuses use the publish time.
    /// </param>
    /// <param name="readHomedAxes">Reads current evidence for interactive jog controls only.</param>
    /// <param name="sensors">
    /// The complete sensor snapshot while online; null leaves cached sensors in place to be marked unavailable.
    /// </param>
    /// <returns>The update last sent to clients.</returns>
    private async Task<PrinterStatusUpdate?> PublishLockedAsync(
        Guid printerId,
        PrinterCompositeStatus status,
        PrinterSpoolInfoDto? spoolInfo,
        PrinterStatusUpdate? lastBroadcast,
        CancellationToken ct,
        DateTime? stateObservedStartedUtc = null,
        Func<string?>? readHomedAxes = null,
        IReadOnlyList<PrinterSensorDto>? sensors = null)
    {
        DateTime observationStartedAtUtc = stateObservedStartedUtc ?? DateTime.UtcNow;
        long? originWatermark = await OriginWatermark
            .CaptureAsync(watermarkReader, _logger, "PrusaConnectLocal status", ct)
            .ConfigureAwait(false);

        // Never normalize a missing state: the normalizer would turn it into idle.
        string? normalizedState = status.IsOnline && status.State is not null
            ? PrinterStateNormalizer.NormalizeState(status.State)
            : null;
        PrinterStatusDto cacheUpdate = BuildCacheStatus(printerId, status, normalizedState, spoolInfo)
            .WithReplayHomedAxes(readHomedAxes ?? (static () => null)) with
        {
            ObservationStartedAtUtc = observationStartedAtUtc,
        };
        if (sensors is not null)
        {
            cacheUpdate = cacheUpdate with { Sensors = sensors };
        }

        statusCacheWriter.UpdateStatus(cacheUpdate, originWatermark);

        PrinterStatusUpdate signalRUpdate = new(
            Id: printerId,
            IsOnline: status.IsOnline,
            State: normalizedState,
            Progress: status.Progress,
            JobName: status.JobName,
            ThumbnailUrl: status.ThumbnailUrl,
            CameraStreamUrl: null,
            X: status.X,
            Y: status.Y,
            Z: status.Z,
            HotendTemp: status.HotendTemp,
            BedTemp: status.BedTemp,
            HotendTarget: status.HotendTarget,
            BedTarget: status.BedTarget,
            HomedAxes: (status.IsOnline ? readHomedAxes?.Invoke() : null) ?? string.Empty,
            SpoolInfo: spoolInfo,
            FileName: status.JobFileName ?? PrinterStatusDto.ExtractFileName(status.JobName),
            SpeedFactorPercent: status.SpeedFactorPercent,
            FlowFactorPercent: status.FlowFactorPercent)
        {
            // Offline: the cache marks its sensors unavailable itself; clients need the same view.
            Sensors = sensors ?? PrinterSensorNormalizer.MarkUnavailable(lastBroadcast?.Sensors ?? []),
        };

        if (!PrinterStatusBroadcastGate.ShouldBroadcast(lastBroadcast, signalRUpdate))
        {
            return lastBroadcast;
        }

        await hub.Clients.Group(Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printerId))
            .SendAsync("printerupdated", signalRUpdate, ct)
            .ConfigureAwait(false);
        return signalRUpdate;
    }

    /// <summary>Publishes an offline status; the caller must hold <see cref="_publishLock"/>.</summary>
    private async Task PublishOfflineAsync(Guid printerId, CancellationToken ct)
    {
        try
        {
            await PublishLockedAsync(printerId, PrusaConnectLocalStateMapper.Offline(), null, null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to publish offline Prusa Connect Local status for printer {PrinterId}", printerId);
        }
    }

    private async Task PublishAsync(
        Printer printer,
        PrinterCompositeStatus status,
        DeviceState state,
        CancellationToken ct)
    {
        Guid printerId = printer.Id;
        PrinterSpoolInfoDto? spoolInfo = null;
        if (status.IsOnline)
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            ManagedSpoolProviderHelper spoolProvider = scope.ServiceProvider.GetRequiredService<ManagedSpoolProviderHelper>();
            spoolInfo = await spoolProvider.GetManagedSpoolInfoAsync(printer, ct).ConfigureAwait(false);
        }

        await _publishLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A worker may still hold a mapping that reconcile has since removed or reassigned.
            if (!_assignments.TryGetValue(printerId, out Assignment? current) || !ReferenceEquals(current, state.Assignment))
            {
                return;
            }

            IReadOnlyList<PrinterSensorDto>? sensors = status.IsOnline
                ? PrusaConnectLocalSensors.Build(state.State, state.Capabilities, state.Verbs, state.ChamberTargetRange,
                    state.StateObservedStartedUtc, state.TemperaturePatchObservations)
                : null;
            Func<string?>? readHomedAxes = status.IsOnline && state.HomingGeneration is { } generation
                ? () => HomingEvidence.GetHomedAxes(current.Key.Origin, current.DeviceId, generation)
                : null;
            state.LastBroadcastUpdate = await PublishLockedAsync(
                    printerId,
                    status,
                    spoolInfo,
                    state.LastBroadcastUpdate,
                    ct,
                    status.IsOnline ? state.StateObservedStartedUtc : null,
                    readHomedAxes,
                    sensors)
                .ConfigureAwait(false);
            state.ReplayHomingGeneration = state.HomingGeneration;
        }
        finally
        {
            _publishLock.Release();
        }

#pragma warning disable S1244 // Explicit tolerance is appropriate for progress telemetry.
        bool progressChanged = state.LastKnownProgress is null || status.Progress is null
            ? state.LastKnownProgress != status.Progress
            : Math.Abs(state.LastKnownProgress.Value - status.Progress.Value) > 0.01;
#pragma warning restore S1244
        state.LastKnownProgress = status.Progress;
        state.LastKnownOnline = status.IsOnline;
        state.PublishedOnce = true;

        await coverageBroadcaster
            .BroadcastJobProgressIfChangedAsync(printerId, progressChanged, ct)
            .ConfigureAwait(false);
    }

    private readonly record struct GroupKey(Uri Origin, string? Bearer)
    {
        // Never expose the bearer token through logging or diagnostics.
        public override string ToString() => Origin.ToString();
    }

    private sealed record Assignment(GroupKey Key, Guid DeviceId);

    private sealed record DeviceRegistration(Printer Printer, Assignment Assignment);

    private readonly record struct TelemetryDelta(Assignment Assignment, string Path, JsonElement Value, DateTime? ObservedAtUtc);

    private sealed class DeviceState(Guid printerId, Assignment assignment)
    {
        public Guid PrinterId { get; } = printerId;

        public Assignment Assignment { get; } = assignment;

        public Dictionary<string, JsonElement>? State { get; set; }

        public bool Connected { get; set; }

        public PclJob? CurrentJob { get; set; }

        public bool Dirty { get; set; }

        public int ConsecutiveFailures { get; set; }

        public bool LastKnownOnline { get; set; }

        public bool PublishedOnce { get; set; }

        public double? LastKnownProgress { get; set; }

        public DateTime NextDeviceRefreshUtc { get; set; }

        public DateTime NextJobRefreshUtc { get; set; }

        public PrinterStatusUpdate? LastBroadcastUpdate { get; set; }

        /// <summary>
        /// When the device GET behind <see cref="State"/> was issued. Event-stream deltas never
        /// advance it: the server can drop telemetry patches while still reporting connected.
        /// </summary>
        public DateTime? StateObservedStartedUtc { get; set; }

        /// <summary>A snapshot can observe the device any time between request and response.</summary>
        public DateTime StateSnapshotCompletedUtc { get; set; }

        public Dictionary<string, DateTime> TemperaturePatchObservations { get; } = new(StringComparer.Ordinal);

        /// <summary>The capability epoch last read; a change means the printer reconnected.</summary>
        public ulong? CapabilityEpoch { get; set; }

        /// <summary>Current generation and the one used by the last cached replay projection.</summary>
        public object? HomingGeneration { get; set; }

        public object? ReplayHomingGeneration { get; set; }

        /// <summary>The device's resolved capability set from the last device read.</summary>
        public List<string>? Capabilities { get; set; }

        /// <summary>Verbs the caller may send, from the last device read; null when the server omits them.</summary>
        public List<string>? Verbs { get; set; }

        /// <summary>The chamber target range from the descriptor of <see cref="CapabilityEpoch"/>; null withholds the writable target.</summary>
        public PrusaConnectLocalChamberTargetRange? ChamberTargetRange { get; set; }
    }

    /// <summary>One event stream plus polling loop for a server origin and credential.</summary>
    private sealed class OriginWorker : IDisposable
    {
        private readonly PrusaConnectLocalTelemetryService _owner;
        private readonly PrusaConnectLocalTelemetryTimings _timings;
        private readonly GroupKey _key;
        private readonly CancellationTokenSource _cts;
        private readonly HttpClient _pollingClient;
        private readonly HttpClient _streamClient;
        private readonly PrusaConnectLocalApi _pollingApi;
        private readonly PrusaConnectLocalApi _streamApi;
        private readonly Dictionary<Guid, DeviceState> _states = [];
        private readonly Channel<TelemetryDelta> _deltas = Channel.CreateBounded<TelemetryDelta>(
            new BoundedChannelOptions(10_000)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            });

        private volatile IReadOnlyDictionary<Guid, DeviceRegistration> _devices;
        private Task? _loop;
        private string? _lastEventId;
        private long _serverRetryTicks = -1;
        private long _lastStreamActivityTicks;
        private int _streamDeliveredEvent;

        public OriginWorker(
            PrusaConnectLocalTelemetryService owner,
            GroupKey key,
            IReadOnlyDictionary<Guid, DeviceRegistration> devices,
            CancellationToken stoppingToken)
        {
            _owner = owner;
            _timings = owner.Timings;
            _key = key;
            _devices = devices;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _pollingClient = owner.CreateHttpClient(_timings.PollingRequestTimeout);
            _streamClient = owner.CreateHttpClient(Timeout.InfiniteTimeSpan);
            _pollingApi = new PrusaConnectLocalApi(_pollingClient, _timings.PollingRequestTimeout);
            _streamApi = new PrusaConnectLocalApi(_streamClient);
        }

        /// <summary>Whether the worker loop has ended (it only ends on stop or an unrecoverable fault).</summary>
        public bool IsCompleted => _loop?.IsCompleted == true;

        private ILogger Logger => _owner._logger;

        private TimeSpan? ServerRetry
        {
            get
            {
                long ticks = Interlocked.Read(ref _serverRetryTicks);
                return ticks < 0 ? null : TimeSpan.FromTicks(ticks);
            }

            set => Interlocked.Exchange(ref _serverRetryTicks, value?.Ticks ?? -1);
        }

        public void Start()
        {
#pragma warning disable VSTHRD003 // Background loop is owned by this worker.
            _loop = Task.Run(() => RunAsync(_cts.Token), _cts.Token);
#pragma warning restore VSTHRD003
        }

        public void UpdateDevices(IReadOnlyDictionary<Guid, DeviceRegistration> devices) => _devices = devices;

        public async Task StopAsync()
        {
            try
            {
                await _cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (_loop is null)
            {
                return;
            }

            try
            {
#pragma warning disable VSTHRD003 // Awaiting the owned background loop.
                await _loop.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Prusa Connect Local telemetry worker for {Origin} faulted", _key);
            }
        }

        public void Dispose()
        {
            _cts.Dispose();
            _pollingClient.Dispose();
            _streamClient.Dispose();
        }

        private async Task RunAsync(CancellationToken ct)
        {
            Logger.LogInformation("Prusa Connect Local telemetry started for {Origin}", _key);
            Task? stream = null;
            CancellationTokenSource? streamCts = null;
            int streamFailures = 0;
            bool hasAttemptedStream = false;
            DateTime nextStreamAttemptUtc = DateTime.MinValue;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        DateTime now = DateTime.UtcNow;
                        if (stream is null && now >= nextStreamAttemptUtc)
                        {
                            streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            Interlocked.Exchange(ref _lastStreamActivityTicks, now.Ticks);
                            Volatile.Write(ref _streamDeliveredEvent, 0);
                            stream = ReadStreamAsync(hasAttemptedStream, streamCts.Token);
                            hasAttemptedStream = true;
                        }

                        TimeSpan sinceActivity = now - new DateTime(Interlocked.Read(ref _lastStreamActivityTicks), DateTimeKind.Utc);
                        if (stream is not null && !stream.IsCompleted && sinceActivity >= _timings.StreamIdleTimeout)
                        {
                            Logger.LogDebug("Prusa Connect Local event stream for {Origin} is silent; reconnecting", _key);
                            await streamCts!.CancelAsync().ConfigureAwait(false);
                            await Task.WhenAny(stream, Task.Delay(_timings.StreamDrainTimeout, ct)).ConfigureAwait(false);
                        }

                        if (stream is not null && (stream.IsCompleted || streamCts!.IsCancellationRequested))
                        {
                            // Only a stream that delivered an event resets backoff; 401/404/5xx/immediate close keep growing it.
                            streamFailures = Volatile.Read(ref _streamDeliveredEvent) != 0 ? 1 : streamFailures + 1;
                            TimeSpan delay = ReconnectDelay(
                                streamFailures, ServerRetry, _timings.MinReconnectDelay, _timings.MaxReconnectDelay);
                            string reason = stream.Exception?.GetBaseException() switch
                            {
                                null => "closed",
                                PrusaConnectLocalApiException api => api.Kind.ToString(),
                                Exception other => other.GetType().Name,
                            };
                            Logger.LogDebug(
                                "Prusa Connect Local event stream for {Origin} ended ({Reason}); reconnecting in {Delay}",
                                _key,
                                reason,
                                delay);
                            CancellationTokenSource retiredCts = streamCts!;
                            if (stream.IsCompleted)
                            {
                                retiredCts.Dispose();
                            }
                            else
                            {
                                // The reader was cancelled but has not unwound yet; observe it and release its token later.
                                _ = stream.ContinueWith(
                                    static (task, state) =>
                                    {
                                        _ = task.Exception;
                                        ((IDisposable)state!).Dispose();
                                    },
                                    retiredCts,
                                    CancellationToken.None,
                                    TaskContinuationOptions.ExecuteSynchronously,
                                    TaskScheduler.Default);
                            }

                            stream = null;
                            streamCts = null;
                            nextStreamAttemptUtc = now + delay;
                            _owner.StreamReconnectScheduled?.Invoke(delay);
                        }

                        bool streaming = stream is not null && sinceActivity < _timings.StreamIdleTimeout;
                        if (streaming && Volatile.Read(ref _streamDeliveredEvent) != 0)
                        {
                            streamFailures = 0;
                        }

                        while (_deltas.Reader.TryRead(out TelemetryDelta delta))
                        {
                            ApplyDelta(delta);
                        }

                        await RefreshDueDevicesAsync(streaming, ct).ConfigureAwait(false);
                        await PublishDirtyAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // One bad tick must not stop telemetry for the whole origin.
                        Logger.LogError(ex, "Unexpected error in Prusa Connect Local telemetry for {Origin}", _key);
                    }

                    await Task.Delay(_timings.TickInterval, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                if (stream is not null)
                {
                    await streamCts!.CancelAsync().ConfigureAwait(false);
                    try
                    {
#pragma warning disable VSTHRD003 // Awaiting the owned stream reader after cancellation.
                        await stream.ConfigureAwait(false);
#pragma warning restore VSTHRD003
                    }
                    catch (Exception ex)
                    {
                        Logger.LogDebug("Prusa Connect Local event stream teardown for {Origin}: {Reason}", _key, ex.GetType().Name);
                    }

                    streamCts.Dispose();
                }

                if (!ct.IsCancellationRequested)
                {
                    // The loop ended without being stopped; let reconcile replace this worker.
                    _owner.RequestReconcile();
                }

                Logger.LogInformation("Prusa Connect Local telemetry stopped for {Origin}", _key);
            }
        }

        private async Task ReadStreamAsync(bool reconnecting, CancellationToken ct)
        {
            await Task.Yield();
            using HttpResponseMessage response = await _streamApi.SendGetAsync(
                PrusaConnectLocalApi.EventsUri(_key.Origin),
                _key.Bearer,
                "text/event-stream",
                HttpCompletionOption.ResponseHeadersRead,
                ct,
                Volatile.Read(ref _lastEventId)).ConfigureAwait(false);
            await PrusaConnectLocalApi.EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                throw new PrusaConnectLocalApiException(
                    PrusaConnectLocalFailureKind.Protocol, response.StatusCode, "Event stream is not supported.");
            }

            Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                PrusaConnectLocalSseParser parser = new();
                await foreach (PrusaConnectLocalSseEvent sseEvent in parser.ReadEventsAsync(body, ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    DateTime receivedAt = DateTime.UtcNow;
                    Interlocked.Exchange(ref _lastStreamActivityTicks, receivedAt.Ticks);
                    Volatile.Write(ref _streamDeliveredEvent, 1);
                    Volatile.Write(ref _lastEventId, parser.LastEventId);
                    ServerRetry = parser.Retry;
                    if (!string.Equals(sseEvent.EventType, PrusaConnectLocalApi.TelemetryEventType, StringComparison.Ordinal) ||
                        !TryParseTelemetry(sseEvent.Data, out Guid deviceId, out string path, out JsonElement value, out DateTime? observedAt) ||
                        !_devices.TryGetValue(deviceId, out DeviceRegistration? registration))
                    {
                        continue;
                    }

                    // Reconnects can deliver backlog without an observation time. Never date it as fresh.
                    DateTime? measurementTime = observedAt.HasValue
                        ? (observedAt <= receivedAt ? observedAt : null)
                        : (reconnecting ? null : receivedAt);
                    _deltas.Writer.TryWrite(new TelemetryDelta(registration.Assignment, path, value, measurementTime));
                }

                ServerRetry = parser.Retry;
            }
        }

        private void ApplyDelta(TelemetryDelta delta)
        {
            Guid deviceId = delta.Assignment.DeviceId;
            if (!_states.TryGetValue(deviceId, out DeviceState? state) ||
                !ReferenceEquals(state.Assignment, delta.Assignment) ||
                state.State is null ||
                !state.Connected)
            {
                // Deltas only apply on top of a seeded, connected device snapshot.
                return;
            }

            if (delta.Path.StartsWith("/network/", StringComparison.Ordinal))
            {
                return;
            }

            bool temperature = PrusaConnectLocalSensors.IsTemperaturePath(delta.Path, out bool measured);
            if (temperature && (delta.ObservedAtUtc is not { } observedAt ||
                observedAt <= state.StateSnapshotCompletedUtc ||
                (state.TemperaturePatchObservations.TryGetValue(delta.Path, out DateTime previous) && observedAt <= previous)))
            {
                return;
            }

            string? previousState = PrusaConnectLocalStateMapper.MapState(
                PrusaConnectLocalStateMapper.GetString(state.State, PrusaConnectLocalStateMapper.StatePath));
            state.State[delta.Path] = delta.Value;
            state.Dirty = true;
            if (temperature && delta.ObservedAtUtc is { } measurementTime)
            {
                state.TemperaturePatchObservations[delta.Path] = measurementTime;
                if (measured)
                {
                    RecordTemperatures(state, delta.Path);
                }
            }

            if (delta.Path == PrusaConnectLocalStateMapper.StatePath)
            {
                ObserveHoming(deviceId, state);
                string? newState = PrusaConnectLocalStateMapper.MapState(
                    PrusaConnectLocalStateMapper.GetString(state.State, PrusaConnectLocalStateMapper.StatePath));
                if (!string.Equals(previousState, newState, StringComparison.Ordinal))
                {
                    // Job details change with activity state; fetch them on the next tick.
                    state.NextJobRefreshUtc = DateTime.MinValue;
                }
            }
        }

        private void RecordTemperatures(DeviceState state, string? measuredPath = null)
        {
            if (_owner._temperatureHistory is { } history && state.Connected && state.State is not null)
            {
                history.Record(state.PrinterId, state.Assignment, PrusaConnectLocalSensors.Build(
                    state.State, null, null, null, state.StateObservedStartedUtc, state.TemperaturePatchObservations,
                    measuredPath), DateTime.UtcNow);
            }
        }

        /// <summary>
        /// Keeps the chamber target range for the device's current capability epoch, reading the
        /// descriptor once per epoch. A failed or mismatched read withholds the writable target and
        /// is retried on the next device refresh.
        /// </summary>
        private async Task<PrusaConnectLocalChamberTargetRange?> ReadChamberTargetRangeAsync(Guid deviceId, DeviceState state, CancellationToken ct)
        {
            if (!state.Connected ||
                state.CapabilityEpoch is not { } epoch ||
                !PrusaConnectLocalSensors.CanSetChamberTarget(state.Capabilities, state.Verbs))
            {
                return null;
            }

            if (state.ChamberTargetRange is { } cached && cached.CapabilityEpoch == epoch)
            {
                return cached;
            }

            try
            {
                PclDeviceCapabilities descriptor = await _pollingApi.GetJsonAsync<PclDeviceCapabilities>(
                    PrusaConnectLocalApi.CapabilitiesUri(_key.Origin, deviceId), _key.Bearer, ct).ConfigureAwait(false);
                return string.Equals(descriptor.DeviceId, deviceId.ToString("D"), StringComparison.OrdinalIgnoreCase)
                    ? PrusaConnectLocalSensors.ReadChamberTargetRange(descriptor, epoch)
                    : null;
            }
            catch (PrusaConnectLocalApiException)
            {
                return null;
            }
        }

        private async Task RefreshDueDevicesAsync(bool streaming, CancellationToken ct)
        {
            IReadOnlyDictionary<Guid, DeviceRegistration> devices = _devices;
            foreach (Guid removed in _states.Keys.Where(id => !devices.ContainsKey(id)).ToList())
            {
                _states.Remove(removed);
            }

            DateTime now = DateTime.UtcNow;
            foreach ((Guid deviceId, DeviceRegistration registration) in devices)
            {
                Printer printer = registration.Printer;
                if (!_states.TryGetValue(deviceId, out DeviceState? state) || !ReferenceEquals(state.Assignment, registration.Assignment))
                {
                    // New device, or a different printer now owns it: start from a clean snapshot.
                    state = new DeviceState(printer.Id, registration.Assignment);
                    _states[deviceId] = state;
                    _owner.HomingEvidence.Invalidate(_key.Origin, deviceId);
                }

                bool deviceDue = now >= state.NextDeviceRefreshUtc;
                bool jobDue = now >= state.NextJobRefreshUtc;
                if (!deviceDue && !jobDue)
                {
                    continue;
                }

                try
                {
                    if (deviceDue || state.State is null)
                    {
                        DateTime fetchStartedUtc = DateTime.UtcNow;
                        PclDevice device = await _pollingApi.GetJsonAsync<PclDevice>(
                            PrusaConnectLocalApi.DeviceUri(_key.Origin, deviceId), _key.Bearer, ct).ConfigureAwait(false);
                        state.StateSnapshotCompletedUtc = DateTime.UtcNow;
                        state.StateObservedStartedUtc = fetchStartedUtc;
                        state.TemperaturePatchObservations.Clear();
                        state.Connected = device.Connected == true;
                        if (!state.Connected ||
                            device.CapabilityEpoch is null ||
                            device.CapabilityEpoch != state.CapabilityEpoch)
                        {
                            // A disconnect or reconnect may have reset the printer's axes; without an
                            // epoch a reconnect cannot be ruled out. The first read after ownership also
                            // lands here, which is harmless because a new owner starts without evidence.
                            _owner.HomingEvidence.Invalidate(_key.Origin, deviceId);
                        }

                        state.CapabilityEpoch = device.CapabilityEpoch;
                        state.Capabilities = device.Capabilities;
                        state.Verbs = device.Verbs;
                        state.ChamberTargetRange = await ReadChamberTargetRangeAsync(deviceId, state, ct).ConfigureAwait(false);
                        state.State = device.State is null
                            ? null
                            : new Dictionary<string, JsonElement>(
                                device.State.Where(kv => !kv.Key.StartsWith("/network/", StringComparison.Ordinal)),
                                StringComparer.Ordinal);
                        RecordTemperatures(state);
                        state.NextDeviceRefreshUtc = now + (streaming ? _timings.DeviceRefreshInterval : _timings.PollingFallbackInterval);
                    }

                    if (state.Connected)
                    {
                        PclDeviceJobs jobs = await _pollingApi.GetJsonAsync<PclDeviceJobs>(
                            PrusaConnectLocalApi.JobsUri(_key.Origin, deviceId), _key.Bearer, ct).ConfigureAwait(false);
                        state.CurrentJob = jobs.Current;
                    }
                    else
                    {
                        state.CurrentJob = null;
                    }

                    bool active = PrusaConnectLocalStateMapper.IsActiveJobState(PrusaConnectLocalStateMapper.MapState(
                        state.State is null ? null : PrusaConnectLocalStateMapper.GetString(state.State, PrusaConnectLocalStateMapper.StatePath)));
                    state.NextJobRefreshUtc = now + (active ? _timings.ActiveJobRefreshInterval : _timings.IdleJobRefreshInterval);
                    if (!streaming && state.NextJobRefreshUtc > state.NextDeviceRefreshUtc)
                    {
                        state.NextJobRefreshUtc = state.NextDeviceRefreshUtc;
                    }

                    state.ConsecutiveFailures = 0;
                    state.Dirty = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    state.ConsecutiveFailures++;
                    state.NextDeviceRefreshUtc = now + _timings.PollingFallbackInterval;
                    state.NextJobRefreshUtc = state.NextDeviceRefreshUtc;
                    if (ex is HttpRequestException or JsonException or IOException)
                    {
                        Logger.LogDebug(
                            "Prusa Connect Local refresh failed for printer {PrinterId} ({Reason}, attempt {Attempt})",
                            printer.Id,
                            ex is PrusaConnectLocalApiException api ? api.Kind.ToString() : ex.GetType().Name,
                            state.ConsecutiveFailures);
                    }
                    else
                    {
                        Logger.LogWarning(
                            ex,
                            "Unexpected Prusa Connect Local refresh failure for printer {PrinterId} (attempt {Attempt})",
                            printer.Id,
                            state.ConsecutiveFailures);
                    }

                    if (state.ConsecutiveFailures >= OfflineFailureThreshold)
                    {
                        // Unreachable (even if never seen online): drop the snapshot so stale
                        // telemetry is never republished and the printer is reported offline.
                        state.State = null;
                        state.Connected = false;
                        state.CurrentJob = null;
                        state.Dirty = true;
                        _owner.HomingEvidence.Invalidate(_key.Origin, deviceId);
                    }
                }
            }
        }

        /// <summary>Drops stale homing evidence and marks the device dirty when what to publish changed.</summary>
        private void ObserveHoming(Guid deviceId, DeviceState state)
        {
            PrusaConnectLocalHomingEvidence evidence = _owner.HomingEvidence;

            // Without a capability epoch a reconnect cannot be detected, so no evidence is kept.
            string? mappedState = state.Connected && state.CapabilityEpoch is not null && state.State is not null
                ? PrusaConnectLocalStateMapper.MapState(
                    PrusaConnectLocalStateMapper.GetString(state.State, PrusaConnectLocalStateMapper.StatePath))
                : null;
            evidence.ObserveState(_key.Origin, deviceId, mappedState);
            state.HomingGeneration = mappedState switch
            {
                "idle" or "ready" or "finished" or "stopped" => evidence.CaptureGeneration(_key.Origin, deviceId),
                "busy" => evidence.GetGeneration(_key.Origin, deviceId),
                _ => null,
            };
            string? homed = state.HomingGeneration is { } generation
                ? evidence.GetHomedAxes(_key.Origin, deviceId, generation)
                : null;

            // Before the first broadcast there is nothing to correct; the normal publish path decides when to send.
            if (state.LastBroadcastUpdate is { } last &&
                (!ReferenceEquals(state.HomingGeneration, state.ReplayHomingGeneration) ||
                 !string.Equals(homed ?? string.Empty, last.HomedAxes, StringComparison.Ordinal)))
            {
                state.Dirty = true;
            }
        }

        private async Task PublishDirtyAsync(CancellationToken ct)
        {
            IReadOnlyDictionary<Guid, DeviceRegistration> devices = _devices;
            foreach ((Guid deviceId, DeviceState state) in _states)
            {
                if (!devices.TryGetValue(deviceId, out DeviceRegistration? registration) ||
                    !ReferenceEquals(registration.Assignment, state.Assignment))
                {
                    continue;
                }

                ObserveHoming(deviceId, state);
                if (!state.Dirty)
                {
                    continue;
                }

                Printer printer = registration.Printer;
                state.Dirty = false;
                try
                {
                    PrinterCompositeStatus status;
                    try
                    {
                        status = PrusaConnectLocalStateMapper.MapComposite(
                            state.Connected,
                            state.State,
                            state.CurrentJob,
                            PrusaConnectLocalClient.CurrentJobThumbnailUrl(_key.Origin, deviceId, state.CurrentJob));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Logger.LogWarning(ex, "Could not map Prusa Connect Local status for printer {PrinterId}; reporting offline", printer.Id);
                        state.State = null;
                        state.Connected = false;
                        state.CurrentJob = null;
                        _owner.HomingEvidence.Invalidate(_key.Origin, deviceId);
                        status = PrusaConnectLocalStateMapper.Offline();
                    }

                    if (!status.IsOnline && !state.LastKnownOnline && state.PublishedOnce)
                    {
                        continue;
                    }

                    await _owner.PublishAsync(printer, status, state, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Failed to publish Prusa Connect Local status for printer {PrinterId}", printer.Id);
                }
            }
        }
    }
}
