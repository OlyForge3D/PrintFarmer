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

/// <summary>
/// Read-only telemetry for printers mapped to Prusa Connect Local devices.
/// </summary>
/// <remarks>
/// <para>
/// Printers are grouped by server origin and credential; each group owns one event stream
/// (<c>GET /api/v1/events</c>). Telemetry samples are per-path deltas applied to a per-device
/// state map seeded and periodically refreshed with <c>GET /api/v1/devices/{id}</c>. When the
/// stream fails the group falls back to polling, reconnecting with backoff that honours the
/// server <c>retry:</c> hint and <c>Last-Event-ID</c>.
/// </para>
/// <para>
/// A device that the server reports as disconnected, or that cannot be read for
/// <see cref="OfflineFailureThreshold"/> consecutive refreshes, is published offline with
/// all telemetry cleared so cached state is never presented as idle or healthy.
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
    IPrinterCacheInvalidator? printerCacheInvalidator = null) : IHostedService, IDisposable
{
    internal const int OfflineFailureThreshold = 3;

    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DeviceRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ActiveJobRefreshInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollingFallbackInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PollingRequestTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger<PrusaConnectLocalTelemetryService> _logger = logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _reloadSignal = new(0, 1);
    private readonly Dictionary<GroupKey, OriginWorker> _workers = [];
    private Task? _mainLoop;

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
    }

    private void OnPrinterInvalidated(Guid printerId)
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

                await _reloadSignal.WaitAsync(ReconcileInterval, ct).ConfigureAwait(false);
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

        Dictionary<GroupKey, Dictionary<Guid, Printer>> desired = [];
        foreach (Printer printer in printers)
        {
            if (!PrusaConnectLocalDeviceUrl.TryParse(printer.BackendUrl, out Uri? origin, out Guid deviceId))
            {
                _logger.LogWarning(
                    "Prusa Connect Local printer {PrinterId} has an invalid device URL; skipping telemetry",
                    printer.Id);
                continue;
            }

            GroupKey key = new(origin, PrusaConnectLocalClient.Bearer(printer.Credential));
            if (!desired.TryGetValue(key, out Dictionary<Guid, Printer>? devices))
            {
                devices = [];
                desired[key] = devices;
            }

            if (!devices.TryAdd(deviceId, printer))
            {
                _logger.LogWarning(
                    "Prusa Connect Local device is mapped by more than one printer; only {PrinterId} receives telemetry",
                    devices[deviceId].Id);
            }
        }

        foreach (GroupKey stale in _workers.Keys.Where(k => !desired.ContainsKey(k)).ToList())
        {
            OriginWorker worker = _workers[stale];
            _workers.Remove(stale);
            await worker.StopAsync().ConfigureAwait(false);
            worker.Dispose();
        }

        foreach ((GroupKey key, Dictionary<Guid, Printer> devices) in desired)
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
    /// <returns><c>true</c> when the event is a well-formed telemetry sample.</returns>
    internal static bool TryParseTelemetry(string data, out Guid deviceId, out string path, out JsonElement value)
    {
        deviceId = Guid.Empty;
        path = string.Empty;
        value = default;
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
        return true;
    }

    /// <summary>Computes the stream reconnect delay.</summary>
    /// <param name="consecutiveFailures">Consecutive stream failures (at least 1).</param>
    /// <param name="serverRetry">The server <c>retry:</c> hint, if any.</param>
    /// <returns>The delay before reconnecting.</returns>
    internal static TimeSpan ReconnectDelay(int consecutiveFailures, TimeSpan? serverRetry)
    {
        int exponent = Math.Clamp(consecutiveFailures - 1, 0, 6);
        TimeSpan backoff = TimeSpan.FromTicks(Math.Min(
            MinReconnectDelay.Ticks * (1L << exponent),
            MaxReconnectDelay.Ticks));
        return serverRetry is TimeSpan retry && retry > backoff
            ? (retry > MaxReconnectDelay ? MaxReconnectDelay : retry)
            : backoff;
    }

    private readonly record struct GroupKey(Uri Origin, string? Bearer)
    {
        // Never expose the bearer token through logging or diagnostics.
        public override string ToString() => Origin.ToString();
    }

    private readonly record struct TelemetryDelta(Guid DeviceId, string Path, JsonElement Value);

    private sealed class DeviceState
    {
        public Dictionary<string, JsonElement>? State { get; set; }

        public bool Connected { get; set; }

        public PclJob? CurrentJob { get; set; }

        public bool Dirty { get; set; }

        public int ConsecutiveFailures { get; set; }

        public bool LastKnownOnline { get; set; }

        public double? LastKnownProgress { get; set; }

        public DateTime NextDeviceRefreshUtc { get; set; }

        public DateTime NextJobRefreshUtc { get; set; }

        public PrinterStatusUpdate? LastBroadcastUpdate { get; set; }
    }

    /// <summary>One event stream plus polling loop for a server origin and credential.</summary>
    private sealed class OriginWorker : IDisposable
    {
        private readonly PrusaConnectLocalTelemetryService _owner;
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
                SingleWriter = true,
            });

        private volatile IReadOnlyDictionary<Guid, Printer> _devices;
        private Task? _loop;
        private string? _lastEventId;
        private TimeSpan? _serverRetry;
        private long _lastStreamActivityTicks;

        public OriginWorker(
            PrusaConnectLocalTelemetryService owner,
            GroupKey key,
            IReadOnlyDictionary<Guid, Printer> devices,
            CancellationToken stoppingToken)
        {
            _owner = owner;
            _key = key;
            _devices = devices;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _pollingClient = owner.CreateHttpClient(PollingRequestTimeout);
            _streamClient = owner.CreateHttpClient(Timeout.InfiniteTimeSpan);
            _pollingApi = new PrusaConnectLocalApi(_pollingClient);
            _streamApi = new PrusaConnectLocalApi(_streamClient);
        }

        private ILogger Logger => _owner._logger;

        public void Start()
        {
#pragma warning disable VSTHRD003 // Background loop is owned by this worker.
            _loop = Task.Run(() => RunAsync(_cts.Token), _cts.Token);
#pragma warning restore VSTHRD003
        }

        public void UpdateDevices(IReadOnlyDictionary<Guid, Printer> devices) => _devices = devices;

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
        }

        public void Dispose()
        {
            _cts.Dispose();
            _pollingClient.Dispose();
            _streamClient.Dispose();
        }

        private async Task RunAsync(CancellationToken ct)
        {
            Logger.LogInformation("Prusa Connect Local telemetry started for {Origin}", _key.Origin);
            Task? stream = null;
            int streamFailures = 0;
            DateTime nextStreamAttemptUtc = DateTime.MinValue;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    DateTime now = DateTime.UtcNow;
                    if (stream is null && now >= nextStreamAttemptUtc)
                    {
                        Interlocked.Exchange(ref _lastStreamActivityTicks, now.Ticks);
                        stream = ReadStreamAsync(ct);
                    }

                    if (stream is not null && stream.IsCompleted)
                    {
                        streamFailures++;
                        TimeSpan delay = ReconnectDelay(streamFailures, _serverRetry);
                        if (stream.Exception?.GetBaseException() is { } failure)
                        {
                            Logger.LogDebug(
                                "Prusa Connect Local event stream for {Origin} ended ({Reason}); reconnecting in {Delay}",
                                _key.Origin,
                                failure is PrusaConnectLocalApiException api ? api.Kind.ToString() : failure.GetType().Name,
                                delay);
                        }

                        stream = null;
                        nextStreamAttemptUtc = now + delay;
                    }

                    bool streaming = stream is not null &&
                        now - new DateTime(Interlocked.Read(ref _lastStreamActivityTicks), DateTimeKind.Utc) < StreamIdleTimeout;
                    if (streaming)
                    {
                        streamFailures = 0;
                    }

                    while (_deltas.Reader.TryRead(out TelemetryDelta delta))
                    {
                        ApplyDelta(delta);
                    }

                    await RefreshDueDevicesAsync(streaming, ct).ConfigureAwait(false);
                    await PublishDirtyAsync(ct).ConfigureAwait(false);
                    await Task.Delay(TickInterval, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                if (stream is not null)
                {
                    try
                    {
#pragma warning disable VSTHRD003 // Awaiting the owned stream reader after cancellation.
                        await stream.ConfigureAwait(false);
#pragma warning restore VSTHRD003
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or PrusaConnectLocalSseException)
                    {
                        // Stream teardown on shutdown.
                    }
                }

                Logger.LogInformation("Prusa Connect Local telemetry stopped for {Origin}", _key.Origin);
            }
        }

        private async Task ReadStreamAsync(CancellationToken ct)
        {
            await Task.Yield();
            using HttpResponseMessage response = await _streamApi.SendGetAsync(
                PrusaConnectLocalApi.EventsUri(_key.Origin),
                _key.Bearer,
                "text/event-stream",
                HttpCompletionOption.ResponseHeadersRead,
                ct,
                _lastEventId).ConfigureAwait(false);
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
                    Interlocked.Exchange(ref _lastStreamActivityTicks, DateTime.UtcNow.Ticks);
                    _lastEventId = parser.LastEventId;
                    _serverRetry = parser.Retry;
                    if (!string.Equals(sseEvent.EventType, PrusaConnectLocalApi.TelemetryEventType, StringComparison.Ordinal) ||
                        !TryParseTelemetry(sseEvent.Data, out Guid deviceId, out string path, out JsonElement value) ||
                        !_devices.ContainsKey(deviceId))
                    {
                        continue;
                    }

                    _deltas.Writer.TryWrite(new TelemetryDelta(deviceId, path, value));
                }

                _serverRetry = parser.Retry;
            }
        }

        private void ApplyDelta(TelemetryDelta delta)
        {
            if (!_states.TryGetValue(delta.DeviceId, out DeviceState? state) ||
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

            string? previousState = PrusaConnectLocalStateMapper.MapState(
                PrusaConnectLocalStateMapper.GetString(state.State, PrusaConnectLocalStateMapper.StatePath));
            state.State[delta.Path] = delta.Value;
            state.Dirty = true;

            if (delta.Path == PrusaConnectLocalStateMapper.StatePath)
            {
                string? newState = PrusaConnectLocalStateMapper.MapState(
                    PrusaConnectLocalStateMapper.GetString(state.State, PrusaConnectLocalStateMapper.StatePath));
                if (!string.Equals(previousState, newState, StringComparison.Ordinal))
                {
                    // Job details change with activity state; fetch them on the next tick.
                    state.NextJobRefreshUtc = DateTime.MinValue;
                }
            }
        }

        private async Task RefreshDueDevicesAsync(bool streaming, CancellationToken ct)
        {
            IReadOnlyDictionary<Guid, Printer> devices = _devices;
            foreach (Guid removed in _states.Keys.Where(id => !devices.ContainsKey(id)).ToList())
            {
                _states.Remove(removed);
            }

            DateTime now = DateTime.UtcNow;
            foreach (Guid deviceId in devices.Keys)
            {
                if (!_states.TryGetValue(deviceId, out DeviceState? state))
                {
                    state = new DeviceState();
                    _states[deviceId] = state;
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
                        PclDevice device = await _pollingApi.GetJsonAsync<PclDevice>(
                            PrusaConnectLocalApi.DeviceUri(_key.Origin, deviceId), _key.Bearer, ct).ConfigureAwait(false);
                        state.Connected = device.Connected == true;
                        state.State = device.State is null
                            ? null
                            : new Dictionary<string, JsonElement>(
                                device.State.Where(kv => !kv.Key.StartsWith("/network/", StringComparison.Ordinal)),
                                StringComparer.Ordinal);
                        state.NextDeviceRefreshUtc = now + (streaming ? DeviceRefreshInterval : PollingFallbackInterval);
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
                    state.NextJobRefreshUtc = now + (active ? ActiveJobRefreshInterval : DeviceRefreshInterval);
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
                catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
                {
                    state.ConsecutiveFailures++;
                    state.NextDeviceRefreshUtc = now + PollingFallbackInterval;
                    state.NextJobRefreshUtc = state.NextDeviceRefreshUtc;
                    Logger.LogDebug(
                        "Prusa Connect Local refresh failed for printer {PrinterId} ({Reason}, attempt {Attempt})",
                        devices[deviceId].Id,
                        ex is PrusaConnectLocalApiException api ? api.Kind.ToString() : ex.GetType().Name,
                        state.ConsecutiveFailures);

                    if (state.ConsecutiveFailures >= OfflineFailureThreshold && state.LastKnownOnline)
                    {
                        // Unreachable: drop the snapshot so stale telemetry is never republished.
                        state.State = null;
                        state.Connected = false;
                        state.CurrentJob = null;
                        state.Dirty = true;
                    }
                }
            }
        }

        private async Task PublishDirtyAsync(CancellationToken ct)
        {
            IReadOnlyDictionary<Guid, Printer> devices = _devices;
            foreach ((Guid deviceId, DeviceState state) in _states)
            {
                if (!state.Dirty || !devices.TryGetValue(deviceId, out Printer? printer))
                {
                    continue;
                }

                state.Dirty = false;
                PrinterCompositeStatus status = PrusaConnectLocalStateMapper.MapComposite(
                    state.Connected,
                    state.State,
                    state.CurrentJob,
                    PrusaConnectLocalClient.CurrentJobThumbnailUrl(_key.Origin, deviceId, state.CurrentJob));
                if (!status.IsOnline && !state.LastKnownOnline && state.LastBroadcastUpdate is not null)
                {
                    continue;
                }

                try
                {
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

    private async Task PublishAsync(Printer printer, PrinterCompositeStatus status, DeviceState state, CancellationToken ct)
    {
        Guid printerId = printer.Id;
        DateTime observationStartedAtUtc = DateTime.UtcNow;
        long? originWatermark = await OriginWatermark
            .CaptureAsync(watermarkReader, _logger, "PrusaConnectLocal status", ct)
            .ConfigureAwait(false);

        PrinterSpoolInfoDto? spoolInfo = null;
        if (status.IsOnline)
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            ManagedSpoolProviderHelper spoolProvider = scope.ServiceProvider.GetRequiredService<ManagedSpoolProviderHelper>();
            spoolInfo = await spoolProvider.GetManagedSpoolInfoAsync(printer, ct).ConfigureAwait(false);
        }

        string? normalizedState = status.IsOnline ? PrinterStateNormalizer.NormalizeState(status.State) : null;
        PrinterStatusDto cacheUpdate = new PrinterStatusDto(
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
        };
        statusCacheWriter.UpdateStatus(cacheUpdate with { ObservationStartedAtUtc = observationStartedAtUtc }, originWatermark);

        PrinterStatusUpdate signalRUpdate = new PrinterStatusUpdate(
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
            HomedAxes: null,
            SpoolInfo: spoolInfo,
            FileName: PrinterStatusDto.ExtractFileName(status.JobName),
            SpeedFactorPercent: status.SpeedFactorPercent,
            FlowFactorPercent: status.FlowFactorPercent)
        {
            // The cache marks its sensors unavailable itself; clients need the same view.
            Sensors = PrinterSensorNormalizer.MarkUnavailable(state.LastBroadcastUpdate?.Sensors ?? []),
        };

        if (PrinterStatusBroadcastGate.ShouldBroadcast(state.LastBroadcastUpdate, signalRUpdate))
        {
            await hub.Clients.Group(Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printerId))
                .SendAsync("printerupdated", signalRUpdate, ct)
                .ConfigureAwait(false);
            state.LastBroadcastUpdate = signalRUpdate;
        }

#pragma warning disable S1244 // Explicit tolerance is appropriate for progress telemetry.
        bool progressChanged = state.LastKnownProgress is null || status.Progress is null
            ? state.LastKnownProgress != status.Progress
            : Math.Abs(state.LastKnownProgress.Value - status.Progress.Value) > 0.01;
#pragma warning restore S1244
        state.LastKnownProgress = status.Progress;
        state.LastKnownOnline = status.IsOnline;

        await coverageBroadcaster
            .BroadcastJobProgressIfChangedAsync(printerId, progressChanged, ct)
            .ConfigureAwait(false);
    }
}
