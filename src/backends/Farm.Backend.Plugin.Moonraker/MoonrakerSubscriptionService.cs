using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Maintenance;
using Farm.Infrastructure.Services.Mutations;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Spoolman;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Farm.Backend.Plugin.Moonraker;

public sealed class MoonrakerSubscriptionService(
    IHubContext<PrinterHub> hub,
    IServiceScopeFactory scopeFactory,
    ILogger<MoonrakerSubscriptionService> logger,
    IHttpClientFactory httpClientFactory,
    IPrinterStatusCacheWriter statusCacheWriter,
    IFilamentCoverageBroadcaster? coverageBroadcaster = null,
    IToolheadActivityAccumulator? activityAccumulator = null,
    IMutationWatermarkReader? watermarkReader = null) : IHostedService, IDisposable, IPrinterConnectionHealthProvider, IPrinterStatusRefreshService
{
    private readonly ILogger<MoonrakerSubscriptionService> _logger = logger;
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly IPrinterStatusCacheWriter _statusCacheWriter = statusCacheWriter;
    private readonly IFilamentCoverageBroadcaster? _coverageBroadcaster = coverageBroadcaster;

    // Optional (issue #711, round-14): accumulates per-tool active seconds so the statistics sync
    // can attribute the external-history delta to the toolheads that actually printed. Null when the
    // accumulator is not registered (e.g. some test hosts), in which case sampling is a no-op.
    private readonly IToolheadActivityAccumulator? _activityAccumulator = activityAccumulator;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Guid, Task> _loops = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _loopCancellationSources = new();
    private readonly ConcurrentDictionary<Guid, ConnectionMetrics> _connectionMetrics = new();

    internal Func<Printer, CancellationToken, Task>? SubscriptionLoopOverride { get; set; }

    // Persistent state tracking for each printer
    private readonly ConcurrentDictionary<Guid, PrinterState> _printerStates = new();
    private readonly ConcurrentDictionary<Guid, Func<string, CancellationToken, Task>> _jsonRpcSenders = new();
    private const int SubscriptionRequestId = 101;
    private const int ObjectRediscoveryRequestId = 103;
    private readonly ConcurrentDictionary<Guid, int> _parseErrorCounts = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastHttpPollTimes = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastStatusUpdateTimes = new();

    // Track polling strategy per printer based on Klippy state
    private readonly ConcurrentDictionary<Guid, PollingMode> _pollingModes = new();

    // Track Klippy ready state per printer (for IsOnline determination)
    private readonly ConcurrentDictionary<Guid, bool> _klippyReadyState = new();

    // Connection health tracking for diagnostics API
    private readonly ConcurrentDictionary<Guid, PrinterConnectionHealth> _connectionHealth = new();

    // Grace timers for delaying offline broadcasts (cancel if printer recovers quickly)
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _offlineGraceTimers = new();

    // Spool info cache: keeps Spoolman HTTP round-trips out of the WebSocket hot path.
    // Invalidated on print state transitions and post-dispatch refreshes.
    private readonly ConcurrentDictionary<Guid, (PrinterSpoolInfoDto? Info, DateTime FetchedUtc)> _spoolInfoCache = new();
    private readonly ConcurrentDictionary<Guid, int[]> _knownPhysicalToolheadIndices = new();
    private static readonly TimeSpan SpoolInfoCacheTtl = TimeSpan.FromSeconds(30);

    private enum PollingMode
    {
        WebSocketRealTime,  // Use WebSocket for real-time updates (normal operation)
        HttpPollingOnly,    // Use HTTP polling only (Klippy disconnected/shutdown)
        WebSocketWithFallback // Use WebSocket but ready to fallback (transition states)
    }

    private Task? _mainLoop;

    // Connection configuration constants
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);
    private const int MaxReconnectAttempts = 10;
    private const int MaxParseErrorsBeforeFallback = 5;
    private static readonly TimeSpan HttpPollInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StaleConnectionThreshold = TimeSpan.FromSeconds(60); // Trigger fallback if no status updates for 60 seconds
    private static readonly TimeSpan OfflineGracePeriod = TimeSpan.FromSeconds(5); // Wait before declaring offline on klippy disconnect
    private const int ConsecutiveFailuresBeforeOffline = 2; // Require N failures before broadcasting offline
    private const int MaxAttributedToolIndexExclusive = 32;

    // Client identification for Moonraker
    private const string ClientName = "PrintFarmer";
    private const string ClientVersion = "1.0.0";

    /// <summary>
    /// Starts the Moonraker subscription service background tasks.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token (unused in this implementation).</param>
    /// <returns>A completed task.</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("MoonrakerSubscriptionService starting");
        _mainLoop = Task.Run(() => RunAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops the Moonraker subscription service and cancels all background tasks.
    /// Handles cleanup of running subscription loops and resource disposal.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token (unused in this implementation).</param>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Signal cancellation to background loops (ignore if already disposed)
        try
        {
            await _cts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed/cancelled – safe to ignore during shutdown
        }

        List<Task> tasks = new(_loops.Values);
        if (_mainLoop is not null)
        {
            tasks.Add(_mainLoop);
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown
        }
        catch (AggregateException aex) when (aex.InnerExceptions.All(e => e is OperationCanceledException))
        {
            // Also fine during shutdown
        }
        catch (Exception ex)
        {
            // Don't fail stop on background task errors
            _logger.LogDebug(ex, "Ignoring background task error during StopAsync");
        }

        foreach ((Guid printerId, CancellationTokenSource source) in _loopCancellationSources.ToArray())
        {
            if (_loopCancellationSources.TryRemove(printerId, out _))
            {
                source.Dispose();
            }
        }

        _loops.Clear();
    }

    /// <summary>
    /// Disposes the service and releases the cancellation token source.
    /// </summary>
    public void Dispose()
    {
        try
        {
            // Only cancel if not already cancelled to avoid VSTHRD103
            if (!_cts.IsCancellationRequested)
            {
                _cts.Cancel();
            }
        }
        catch
        { /* ignore during dispose */
        }

        foreach ((Guid printerId, CancellationTokenSource source) in _loopCancellationSources.ToArray())
        {
            if (_loopCancellationSources.TryRemove(printerId, out _))
            {
                source.Dispose();
            }
        }

        _cts.Dispose();
    }

    /// <inheritdoc/>
    public async Task RefreshPrinterStatusAsync(Guid printerId, int delayMs = 750, CancellationToken ct = default)
    {
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct);
            }

            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            IUnitOfWork unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            Printer? printer = await unitOfWork.Printers.FindByIdAsync(printerId, ct);

            if (printer is null || printer.Backend != (int)PrinterBackend.Moonraker)
            {
                return;
            }

            IMoonrakerClient moonrakerClient = scope.ServiceProvider.GetRequiredService<IMoonrakerClient>();
            DateTime observationStartedAtUtc = DateTime.UtcNow;
            long? originWatermark = await OriginWatermark
                .CaptureAsync(watermarkReader, _logger, "Moonraker immediate refresh", ct)
                .ConfigureAwait(false);
            PrinterState observedState = _printerStates.GetOrAdd(printerId, _ => new PrinterState());
            long factorObservation = observedState.BeginRuntimeFactorObservation();
            PrinterCompositeStatus compositeStatus = await moonrakerClient.GetCompositeStatusAsync(
                printer.BackendUrl,
                printer.Credential,
                ct);

            if (compositeStatus is not { IsOnline: true })
            {
                return;
            }

            // A dispatch likely changed the active spool — bypass the cache and store the fresh value
            InvalidateSpoolInfoCache(printerId);
            PrinterSpoolInfoDto? spoolInfo = await GetSpoolInfoCachedAsync(printerId, printer.BackendUrl, ct);

            PrinterStatusUpdate statusUpdate = new(
                printerId,
                compositeStatus.IsOnline,
                PrinterStateNormalizer.NormalizeState(compositeStatus.State),
                compositeStatus.Progress,
                compositeStatus.JobName,
                compositeStatus.ThumbnailUrl,
                compositeStatus.CameraStreamUrl,
                compositeStatus.X,
                compositeStatus.Y,
                compositeStatus.Z,
                compositeStatus.HotendTemp,
                compositeStatus.BedTemp,
                compositeStatus.HotendTarget,
                compositeStatus.BedTarget,
                null,
                spoolInfo,
                FileName: PrinterStatusDto.ExtractFileName(compositeStatus.JobName),
                ThumbnailCacheIdentity: compositeStatus.ThumbnailCacheIdentity,
                ActiveExtruderId: compositeStatus.ActiveExtruderId);
            statusUpdate = WithHttpSensors(printerId, compositeStatus, statusUpdate, observedState, factorObservation);
            GetOrCreateHealth(printerId, printer.Name).ObserveOnlineStatus();
            _statusCacheWriter.UpdateStatus(
                statusUpdate.ToStatusDto(compositeStatus.CameraSnapshotUrl, compositeStatus.PrintTimeLeftSeconds)
                    with
                { RawActivityState = compositeStatus.RawActivityState, ObservationStartedAtUtc = observationStartedAtUtc, ActiveJobElapsedSeconds = compositeStatus.ActiveJobElapsedSeconds },
                originWatermark);

            await hub!.Clients.Group(
                    Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printerId))
                .SendAsync("printerupdated", statusUpdate, ct);
            _lastHttpPollTimes[printerId] = DateTime.UtcNow;

            _logger.LogInformation(
                "Post-dispatch immediate refresh for printer {PrinterId}: State={State}",
                printerId, compositeStatus.State);
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Post-dispatch status refresh failed for printer {PrinterId}", printerId);
        }
    }

    /// <summary>
    /// Main background loop that continuously enumerates printers and checks for stale connections.
    /// </summary>
    /// <param name="ct">Cancellation token to stop the loop.</param>
    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await EnumerateAndStartSubscriptionsAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error enumerating printers for subscription");
            }

            try
            {
                await CheckForStaleConnectionsAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking for stale connections");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Enumerates all enabled Moonraker-backed printers from the database and starts subscription loops for each.
    /// Restarts subscription loops for printers that have exhausted reconnection attempts.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    internal async Task EnumerateAndStartSubscriptionsAsync(CancellationToken ct)
    {
        // Using an async scope while awaiting EF Core ToListAsync is intentional here.
        // The scope lifetime matches the query and is disposed immediately after.
#pragma warning disable IDISP013 // Await in using
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IUnitOfWork unitOfWork = scope.ServiceProvider.GetRequiredService<Farm.Infrastructure.Repositories.UnitOfWork.IUnitOfWork>();
        IPrintersRepository printersRepo = unitOfWork.Printers;

        // Only subscribe to ENABLED Moonraker-backed printers
        // Note: Only Moonraker supports real-time WebSocket subscriptions
        // PrusaLink and SDCP are polled via HTTP on-demand, not continuously
        List<Printer> allPrinters = await printersRepo.GetByBackendWithToolheadsAsync(PrinterBackend.Moonraker, ct);
        List<Printer> enabledPrinters = allPrinters.Where(p => p.IsEnabled).ToList();
        foreach (Printer printer in enabledPrinters)
        {
            UpdateKnownPhysicalToolheadIndices(printer);
        }

        HashSet<Guid> activePrinterIds = enabledPrinters.Select(printer => printer.Id).ToHashSet();
        HashSet<Guid> trackedPrinterIds = _loops.Keys
            .Concat(_loopCancellationSources.Keys)
            .ToHashSet();

        foreach (Guid removedPrinterId in trackedPrinterIds.Except(activePrinterIds))
        {
            await StopSubscriptionLoopAsync(removedPrinterId, discardRuntimeState: true);
        }

        foreach (Printer? p in enabledPrinters)
        {
            // Check if there's an existing subscription loop for this printer
            if (_loops.TryGetValue(p.Id, out Task? existingTask) && existingTask.IsCompleted)
            {
                // If the existing task has completed (either successfully or via exhausted retries),
                // remove it so we can start a fresh subscription loop with reset retry count
                await StopSubscriptionLoopAsync(p.Id, discardRuntimeState: false);
                _connectionMetrics.TryRemove(p.Id, out _); // Reset metrics (reconnect attempts) too
                _logger.LogInformation(
                    "Restarting subscription loop for printer {PName} ({PId}) - previous loop completed", p.Name, p.Id);
            }

            if (!_loops.ContainsKey(p.Id))
            {
                await StartSubscriptionLoopAsync(p, ct);
            }
        }
#pragma warning restore IDISP013
    }

    private async Task StartSubscriptionLoopAsync(Printer printer, CancellationToken serviceToken)
    {
        CancellationTokenSource printerCts =
            CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
        if (!_loopCancellationSources.TryAdd(printer.Id, printerCts))
        {
            // TryAdd failed, so ownership was not transferred and no task captured this
            // source; it is safe to dispose it here via a using statement.
#pragma warning disable IDISP016 // Don't use disposed instance
            using (printerCts)
            {
                return;
            }
#pragma warning restore IDISP016 // Don't use disposed instance
        }

        Func<Printer, CancellationToken, Task> loop =
            SubscriptionLoopOverride ?? SubscribePrinterLoopAsync;
        CancellationToken printerToken = printerCts.Token;
        Task loopTask = Task.Run(
            () => loop(printer, printerToken),
            CancellationToken.None);

        if (_loops.TryAdd(printer.Id, loopTask))
        {
            return;
        }

        await printerCts.CancelAsync();
        using (printerCts)
        {
            try
            {
                await loopTask;
            }
            catch (OperationCanceledException) when (printerCts.IsCancellationRequested)
            {
                // Expected: the loop was cancelled by the CancelAsync() call above.
                _logger.LogDebug("Subscription loop for printer {PrinterId} cancelled while replacing it", printer.Id);
            }
            finally
            {
                _loopCancellationSources.TryRemove(printer.Id, out _);
            }
        }
    }

    private async Task StopSubscriptionLoopAsync(Guid printerId, bool discardRuntimeState)
    {
        _loopCancellationSources.TryGetValue(
            printerId,
            out CancellationTokenSource? printerCts);
        if (printerCts is not null && !printerCts.IsCancellationRequested)
        {
            await printerCts.CancelAsync();
        }

        if (_loops.TryGetValue(printerId, out Task? loopTask))
        {
            try
            {
                await loopTask;
            }
            catch (OperationCanceledException) when (printerCts?.IsCancellationRequested == true)
            {
            }
            catch (Exception ex)
            {
                _logger.LogDebug(
                    ex,
                    "Ignoring subscription loop error while stopping printer {PrinterId}",
                    printerId);
            }
        }

        _loops.TryRemove(printerId, out _);
        if (_loopCancellationSources.TryRemove(
            printerId,
            out CancellationTokenSource? removedCts))
        {
            removedCts.Dispose();
        }

        if (discardRuntimeState)
        {
            ClearPrinterRuntimeState(printerId);
        }
    }

    private void ClearPrinterRuntimeState(Guid printerId)
    {
        CancelOfflineGraceTimer(printerId);
        _connectionMetrics.TryRemove(printerId, out _);
        _printerStates.TryRemove(printerId, out _);
        _parseErrorCounts.TryRemove(printerId, out _);
        _lastHttpPollTimes.TryRemove(printerId, out _);
        _lastStatusUpdateTimes.TryRemove(printerId, out _);
        _pollingModes.TryRemove(printerId, out _);
        _klippyReadyState.TryRemove(printerId, out _);
        _connectionHealth.TryRemove(printerId, out _);
        _spoolInfoCache.TryRemove(printerId, out _);
        _knownPhysicalToolheadIndices.TryRemove(printerId, out _);
        _activityAccumulator?.Reset(printerId);
    }

    /// <summary>
    /// Checks for stale WebSocket connections that haven't received updates within the threshold.
    /// Triggers HTTP polling fallback for stale connections.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    private async Task CheckForStaleConnectionsAsync(CancellationToken ct)
    {
        DateTime now = DateTime.UtcNow;
        DateTime staleThreshold = now - StaleConnectionThreshold;

        foreach ((Guid printerId, DateTime lastUpdate) in _lastStatusUpdateTimes.ToList())
        {
            if (lastUpdate < staleThreshold)
            {
                _logger.LogWarning("Detected stale connection for printer {PrinterId}, last update was {LastUpdate:O}. Triggering HTTP polling fallback.", printerId, lastUpdate);

                // Find the printer to trigger fallback
                await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                IUnitOfWork unitOfWork = scope.ServiceProvider.GetRequiredService<Farm.Infrastructure.Repositories.UnitOfWork.IUnitOfWork>();
                Printer? printer = await unitOfWork.Printers.FindByIdAsync(printerId, ct);

                if (printer != null)
                {
                    await TriggerHttpPollingFallbackAsync(printer, ct);
                }
            }
        }
    }

    /// <summary>
    /// Converts an HTTP base URL to a WebSocket URI for Moonraker connection.
    /// Handles URL normalization, port assignment (default 7125), and scheme conversion (http/https to ws/wss).
    /// </summary>
    /// <param name="httpBase">The HTTP base URL of the Moonraker server.</param>
    /// <returns>The WebSocket URI to connect to.</returns>
    /// <exception cref="ArgumentException">Thrown when httpBase is null or whitespace.</exception>
    private static Uri BuildWsUri(string httpBase)
    {
        if (string.IsNullOrWhiteSpace(httpBase))
        {
            throw new ArgumentException("Missing base URL", nameof(httpBase));
        }

        string trimmed = httpBase.TrimEnd('/');
        if (!trimmed.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }

        UriBuilder ub = new(trimmed);
        if (ub.Port == -1)
        {
            ub.Port = 7125;
        }

        ub.Scheme = ub.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        ub.Path = "/websocket";
        return ub.Uri;
    }

    /// <summary>
    /// Main WebSocket subscription loop for a single printer.
    /// Handles connection establishment, identification, object subscription, heartbeat, and message processing.
    /// Implements exponential backoff and automatic reconnection on failure.
    /// </summary>
    /// <param name="printer">The printer to subscribe to.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task SubscribePrinterLoopAsync(Printer printer, CancellationToken ct)
    {
        Guid id = printer.Id;
        ConnectionMetrics metrics = _connectionMetrics.GetOrAdd(id, _ => new ConnectionMetrics());

        _logger.LogInformation("Starting subscription loop for printer {PrinterName} ({PrinterId})", printer.Name, id);

        while (!ct.IsCancellationRequested && metrics.ReconnectAttempts < MaxReconnectAttempts)
        {
            ClientWebSocket? ws = null;
            CancellationTokenSource? heartbeatCts = null;
            Task? heartbeatTask = null;
            SemaphoreSlim? sendLock = null;
            Func<string, CancellationToken, Task>? jsonRpcSender = null;

            try
            {
                // Re-check backend on each iteration in case it changed
                if (!await ValidatePrinterBackendAsync(id, ct))
                {
                    _logger.LogInformation("Printer {Id} no longer uses Moonraker backend, stopping subscription", id);
                    return;
                }

                // Apply exponential backoff if this is a retry
                if (metrics.ReconnectAttempts > 0)
                {
                    TimeSpan backoffDelay = metrics.GetNextBackoffDelay();
                    _logger.LogInformation("Backing off for {BackoffDelayTotalSeconds}s before reconnecting to printer {PrinterName} (attempt {Value2}/{MaxReconnectAttempts})", backoffDelay.TotalSeconds, printer.Name, metrics.ReconnectAttempts + 1, MaxReconnectAttempts);

                    try
                    {
                        await Task.Delay(backoffDelay, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                }

                // Establish WebSocket connection
                Uri uri = BuildWsUri(printer.BackendUrl);
                ws = new ClientWebSocket();

                _logger.LogDebug("Connecting to Moonraker WebSocket at {Uri} for printer {PrinterName}", uri, printer.Name);
                await ws.ConnectAsync(uri, ct);

                _logger.LogInformation("WebSocket connected to printer {PrinterName} ({PrinterId})", printer.Name, id);

                // Step 1: Identify this connection to Moonraker
                await SendConnectionIdentificationAsync(ws, ct);

                // Step 2: Subscribe to printer objects
                await SendObjectSubscriptionAsync(ws, printer, ct);

                // Step 2b: Query initial toolhead data (especially homed_axes) since Moonraker only sends incremental updates
                try
                {
                    _logger.LogDebug("Querying initial toolhead data for printer {PrinterName} to get homed_axes", printer.Name);
                    await QueryAndCacheToolheadDataAsync(printer.Id, printer.BackendUrl, ct);
                }
                catch (Exception ex)
                {
                    // Don't fail startup over this - we'll query on-demand later
                    _logger.LogWarning(ex, "Failed to query initial toolhead data for printer {PrinterName}", printer.Name);
                }

                // ClientWebSocket allows only one outstanding send, so the heartbeat and in-loop
                // requests (klippy_ready re-enumeration) share one serialized sender.
                ClientWebSocket connectedWs = ws;
                SemaphoreSlim connectedSendLock = sendLock = new SemaphoreSlim(1, 1);
                jsonRpcSender = async (json, token) =>
                {
                    await connectedSendLock.WaitAsync(token);
                    try
                    {
                        await connectedWs.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage: true, token);
                    }
                    finally
                    {
                        _ = connectedSendLock.Release();
                    }
                };
                RegisterJsonRpcSender(id, jsonRpcSender);

                // Step 3: Start heartbeat mechanism
                heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeatTask = StartHeartbeatAsync(ws, jsonRpcSender, printer, heartbeatCts.Token);

                // Connection successful - reset metrics
                metrics.Reset();
                CancelOfflineGraceTimer(id);
                RecordHealthTransition(id, printer.Name, PrinterConnectionState.Connected, "WebSocket connected");

                // Initialize status update tracking
                _lastStatusUpdateTimes[id] = DateTime.UtcNow;

                _logger.LogInformation("Successfully established monitored connection to printer {PrinterName}", printer.Name);

                // Step 4: Message processing loop
                await ProcessWebSocketMessagesAsync(ws, printer, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _logger.LogDebug("Subscription loop for printer {PrinterName} cancelled during shutdown", printer.Name);
                break;
            }
            catch (Exception ex)
            {
                metrics.IncrementAttempts();

                if (MoonrakerErrors.IsFatalError(ex))
                {
                    _logger.LogError(ex, "Fatal error in subscription loop for printer {PrinterName}, stopping reconnection attempts", printer.Name);
                    break;
                }
                else if (MoonrakerErrors.IsTransientError(ex))
                {
                    _logger.LogWarning(ex, "Transient error for printer {PrinterName}, will retry (attempt {MetricsReconnectAttempts}/{MaxReconnectAttempts})", printer.Name, metrics.ReconnectAttempts, MaxReconnectAttempts);
                }
                else
                {
                    _logger.LogError(ex, "Unexpected error for printer {PrinterName} (attempt {MetricsReconnectAttempts}/{MaxReconnectAttempts})", printer.Name, metrics.ReconnectAttempts, MaxReconnectAttempts);
                }

                // Only broadcast offline after consecutive failures threshold
                metrics.RecordDisconnect();
                RecordHealthTransition(id, printer.Name, PrinterConnectionState.Reconnecting, $"WS error: {ex.GetType().Name}");
                if (metrics.ConsecutiveFailures >= ConsecutiveFailuresBeforeOffline)
                {
                    await SendOfflineStatusAsync(id, printer.Name, $"Failed {metrics.ConsecutiveFailures} consecutive times", ct);
                }
            }
            finally
            {
                // Cleanup resources
                if (heartbeatCts != null && !heartbeatCts.IsCancellationRequested)
                {
                    await heartbeatCts.CancelAsync();
                }

                try
                {
                    await (heartbeatTask ?? Task.CompletedTask);
                }
                catch
                {
                }

                heartbeatCts?.Dispose();

                if (jsonRpcSender is not null)
                {
                    UnregisterJsonRpcSender(id, jsonRpcSender);
                }

                try
                {
                    ws?.Dispose();
                }
                catch
                {
                }

                sendLock?.Dispose();

                // The transport is gone: report every known sensor unavailable until the next
                // discovery/subscription snapshot restores it (issue #3407).
                if (!ct.IsCancellationRequested)
                {
                    await MarkSensorsUnavailableAsync(id, ct);
                }
            }
        }

        if (metrics.ReconnectAttempts >= MaxReconnectAttempts)
        {
            _logger.LogError("Exhausted all reconnection attempts ({MaxReconnectAttempts}) for printer {PrinterName}, giving up", MaxReconnectAttempts, printer.Name);
            await SendOfflineStatusAsync(id, printer.Name, $"Exhausted {MaxReconnectAttempts} reconnection attempts", ct);
        }

        _logger.LogInformation("Subscription loop ended for printer {PrinterName} ({PrinterId})", printer.Name, id);
    }

    // Helper methods for improved connection management

    /// <summary>
    /// Validates that a printer still exists in the database and uses the Moonraker backend.
    /// </summary>
    /// <param name="printerId">The ID of the printer to validate.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if the printer exists and uses Moonraker backend; otherwise false.</returns>
    private async Task<bool> ValidatePrinterBackendAsync(Guid printerId, CancellationToken ct)
    {
        try
        {
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            IUnitOfWork unitOfWork = scope.ServiceProvider.GetRequiredService<Farm.Infrastructure.Repositories.UnitOfWork.IUnitOfWork>();
            Printer? current = await unitOfWork.Printers.FindByIdAsync(printerId, ct);

            if (current is null)
            {
                _logger.LogInformation("Printer {PrinterId} was removed from database", printerId);
                return false;
            }

            if (current.Backend != (int)Farm.Infrastructure.Domain.PrinterBackend.Moonraker)
            {
                _logger.LogInformation("Printer {PrinterId} backend changed from Moonraker (Backend={CurrentBackend})", printerId, current.Backend);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to validate printer backend for {PrinterId}: {Message}", printerId, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Sends connection identification to Moonraker to identify this client.
    /// </summary>
    /// <param name="ws">The WebSocket connection.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task SendConnectionIdentificationAsync(ClientWebSocket ws, CancellationToken ct)
    {
        try
        {
            JsonRpcRequest identifyRequest = new()
            {
                Method = "server.connection.identify",
                Params = new
                {
                    client_name = ClientName,
                    version = ClientVersion,
                    type = "web_client"
                },
                Id = 100
            };

            string identifyJson = JsonSerializer.Serialize(identifyRequest);
            byte[] identifyBytes = Encoding.UTF8.GetBytes(identifyJson);
            await ws.SendAsync(identifyBytes, WebSocketMessageType.Text, endOfMessage: true, ct);

            _logger.LogDebug("Sent connection identification to Moonraker: {ClientName} v{ClientVersion}", ClientName, ClientVersion);
        }
        catch (Exception ex)
        {
            // Don't throw - identification is optional
            _logger.LogWarning(ex, "Failed to send connection identification");
        }
    }

    /// <summary>
    /// Sends subscription request to Moonraker for all available printer objects (like Mainsail does).
    /// Queries the actual list of available objects and subscribes to all of them (minus blocklist),
    /// ensuring full state coverage for any Moonraker configuration without hardcoding object names.
    /// </summary>
    /// <param name="ws">The WebSocket connection.</param>
    /// <param name="printer">The printer whose persistent subscription state is being refreshed.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task SendObjectSubscriptionAsync(ClientWebSocket ws, Printer printer, CancellationToken ct)
    {
        // Step 1: Query the list of all available objects from Moonraker
        JsonRpcRequest listRequest = new()
        {
            Method = "printer.objects.list",
            Params = new { },
            Id = 102
        };

        string listJson = JsonSerializer.Serialize(listRequest);
        byte[] listBytes = Encoding.UTF8.GetBytes(listJson);
        await ws.SendAsync(listBytes, WebSocketMessageType.Text, endOfMessage: true, ct);

        _logger.LogDebug("Sent printer.objects.list request to Moonraker to discover available objects");

        // Step 2: Read the response to get the list of available objects
        byte[] buffer = new byte[64 * 1024];
        string? objectsListJson = null;

        // Simple receive loop to get the objects.list response (ID 102)
        TimeSpan receiveTimeout = TimeSpan.FromSeconds(5);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(receiveTimeout);

        try
        {
            StringBuilder sb = new();
            while (ws.State == WebSocketState.Open && !cts.Token.IsCancellationRequested)
            {
                WebSocketReceiveResult result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    if (result.EndOfMessage)
                    {
                        string message = sb.ToString();
                        sb.Clear();

                        // Check if this is the objects.list response (ID 102)
                        using JsonDocument doc = JsonDocument.Parse(message);
                        if (doc.RootElement.TryGetProperty("id", out JsonElement idElem) && idElem.GetInt32() == 102)
                        {
                            objectsListJson = message;
                            _logger.LogDebug("Received objects.list response from Moonraker");
                            break;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Timeout waiting for objects.list response");
            throw;
        }

        // Step 3: Parse the objects list and build subscription params
        List<string>? discoveredObjects = null;

        if (!string.IsNullOrEmpty(objectsListJson))
        {
            using JsonDocument doc = JsonDocument.Parse(objectsListJson);
            if (doc.RootElement.TryGetProperty("result", out JsonElement resultElem) &&
                TryReadObjectNames(resultElem, out discoveredObjects))
            {
                _logger.LogDebug("Discovered {ObjectCount} Klipper objects", discoveredObjects.Count);
            }
        }

        if (discoveredObjects is null)
        {
            throw new InvalidOperationException("Moonraker object discovery did not return an object list.");
        }

        PrinterState state = _printerStates.GetOrAdd(printer.Id, _ => new PrinterState());
        state.ResetMmuState();
        state.ResetLiveReadbacks();
        await SubscribeToObjectsAsync(
            printer,
            discoveredObjects,
            async (json, token) =>
                await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage: true, token),
            ct);
    }

    /// <summary>Loads static heater configuration before the live snapshot can advertise controls.</summary>
    internal async Task SubscribeToObjectsAsync(
        Printer printer,
        List<string> objectNames,
        Func<string, CancellationToken, Task> send,
        CancellationToken ct)
    {
        await MarkSensorsUnavailableAsync(printer.Id, ct);
        PrinterState state = _printerStates.GetOrAdd(printer.Id, _ => new PrinterState());
        state.ClearRuntimeFactors();
        state.ResetPrintObjects();
        state.Sensors.Discover(objectNames);
        await LoadSensorConfigurationAsync(printer, state, ct);
        ct.ThrowIfCancellationRequested();

        Dictionary<string, string[]?> subscriptionObjects = BuildSubscriptionObjects(objectNames);
        await send(BuildSubscriptionRequestJson(subscriptionObjects), ct);
        _logger.LogInformation(
            "Sent subscription request for {ObjectCount} objects to Moonraker: {ObjectList}",
            subscriptionObjects.Count.ToString(),
            string.Join(", ", subscriptionObjects.Keys));
    }

    private async Task LoadSensorConfigurationAsync(Printer printer, PrinterState state, CancellationToken ct)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            // Static settings can be absent from subscription acknowledgements; ordinary deltas
            // must use the same validated limits as HTTP snapshots, not guessed model defaults.
            Uri queryUri = new(new Uri(printer.BackendUrl.TrimEnd('/') + "/"), "printer/objects/query?configfile=settings");
            using HttpClient client = _httpClientFactory.CreateClient();
            using HttpRequestMessage request = MoonrakerClient.CreateSafetyDiscoveryRequest(queryUri, printer.Credential);
            using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Heater configuration for printer {PrinterId} returned {StatusCode}; heaters remain read-only",
                    printer.Id,
                    (int)response.StatusCode);
                return;
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("result", out JsonElement result) || result.ValueKind != JsonValueKind.Object ||
                !result.TryGetProperty("status", out JsonElement status) || status.ValueKind != JsonValueKind.Object ||
                !status.TryGetProperty("configfile", out JsonElement configfile) || configfile.ValueKind != JsonValueKind.Object ||
                !configfile.TryGetProperty("settings", out JsonElement settings) || settings.ValueKind != JsonValueKind.Object)
            {
                _logger.LogWarning(
                    "Heater configuration for printer {PrinterId} contained no settings object; heaters remain read-only",
                    printer.Id);
                return;
            }

            timeout.Token.ThrowIfCancellationRequested();
            _ = state.Sensors.Apply(status, DateTime.UtcNow);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Heater configuration query timed out for printer {PrinterId}; heaters remain read-only", printer.Id);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Heater configuration query failed for printer {PrinterId}; heaters remain read-only", printer.Id);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Heater configuration was not valid JSON for printer {PrinterId}; heaters remain read-only", printer.Id);
        }
    }

    /// <summary>Reads the object names from a <c>printer.objects.list</c> result.</summary>
    internal static bool TryReadObjectNames(JsonElement result, out List<string> objectNames)
    {
        objectNames = [];
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("objects", out JsonElement objectsElem) ||
            objectsElem.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        objectNames.AddRange(objectsElem.EnumerateArray()
            .Where(objElem => objElem.ValueKind == JsonValueKind.String)
            .Select(objElem => objElem.GetString() ?? string.Empty)
            .Where(name => name.Length > 0));
        return true;
    }

    private Dictionary<string, string[]?> BuildSubscriptionObjects(List<string> objectNames)
    {
        string[] blocklist = new[] { "menu" }; // Objects to skip (same as Mainsail)
        Dictionary<string, string[]?> subscriptionObjects = new();
        List<string> skippedObjects = [];

        foreach (string objectName in objectNames)
        {
            string objectType = objectName.Split(' ')[0]; // Get base type (e.g., "extruder" from "extruder 0")

            // Skip blocklisted object types
            if (!blocklist.Contains(objectType))
            {
                subscriptionObjects[objectName] = null; // null = subscribe to all properties
            }
            else
            {
                skippedObjects.Add(objectName);
            }
        }

        _logger.LogInformation(
            "Discovered {ObjectCount} objects from Moonraker, subscribing to {SubscriptionCount}",
            objectNames.Count.ToString(),
            subscriptionObjects.Count.ToString());

        _logger.LogDebug("Subscribing to objects: {SubscribedObjects}", string.Join(", ", subscriptionObjects.Keys));

        if (skippedObjects.Count > 0)
        {
            _logger.LogDebug("Skipped blocklisted objects: {SkippedObjects}", string.Join(", ", skippedObjects));
        }

        return subscriptionObjects;
    }

    private static string BuildSubscriptionRequestJson(Dictionary<string, string[]?> subscriptionObjects)
    {
        JsonRpcRequest subscriptionRequest = new()
        {
            Method = "printer.objects.subscribe",
            Params = new ObjectSubscriptionRequest { Objects = subscriptionObjects },
            Id = SubscriptionRequestId
        };

        return JsonSerializer.Serialize(subscriptionRequest);
    }

    internal void RegisterJsonRpcSender(Guid printerId, Func<string, CancellationToken, Task> sender) =>
        _jsonRpcSenders[printerId] = sender;

    private void UnregisterJsonRpcSender(Guid printerId, Func<string, CancellationToken, Task> sender) =>
        _ = _jsonRpcSenders.TryRemove(new KeyValuePair<Guid, Func<string, CancellationToken, Task>>(printerId, sender));

    /// <summary>
    /// Re-enumerates Klipper objects after <c>notify_klippy_ready</c> (a firmware restart can add or
    /// remove sensors). The <see cref="ObjectRediscoveryRequestId"/> response re-subscribes.
    /// </summary>
    private async Task RequestObjectRediscoveryAsync(Guid printerId, CancellationToken ct)
    {
        if (!_jsonRpcSenders.TryGetValue(printerId, out Func<string, CancellationToken, Task>? sender))
        {
            return;
        }

        try
        {
            await sender(
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $$"""{"jsonrpc":"2.0","method":"printer.objects.list","params":{},"id":{{ObjectRediscoveryRequestId}}}"""),
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to request Klipper object re-enumeration for printer {PrinterId}", printerId);
        }
    }

    private async Task HandleObjectRediscoveryResponseAsync(JsonElement result, Printer printer, CancellationToken ct)
    {
        if (!TryReadObjectNames(result, out List<string> objectNames))
        {
            _logger.LogWarning(
                "Klipper object re-enumeration for printer {PrinterName} returned no object list; keeping the previous subscription",
                printer.Name);
            return;
        }

        if (!_jsonRpcSenders.TryGetValue(printer.Id, out Func<string, CancellationToken, Task>? sender))
        {
            _logger.LogDebug("Connection for printer {PrinterName} closed before re-subscribing", printer.Name);
            return;
        }

        await SubscribeToObjectsAsync(printer, objectNames, sender, ct);
        _logger.LogInformation(
            "Re-subscribed to {ObjectCount} Klipper objects for printer {PrinterName} after Klippy ready",
            objectNames.Count.ToString(),
            printer.Name);
    }

    /// <summary>
    /// Uses fresh authenticated REST sensors or explicitly unavailable last-known readings.
    /// Cache and broadcasts receive the same complete snapshot.
    /// </summary>
    private PrinterStatusUpdate WithHttpSensors(
        Guid printerId, PrinterCompositeStatus composite, PrinterStatusUpdate update,
        PrinterState observedState, long factorObservation)
    {
        PrinterState state = _printerStates.GetOrAdd(printerId, _ => new PrinterState());
        (double? speed, double? flow) = ReferenceEquals(state, observedState)
            ? state.UpdateRuntimeFactors(
                factorObservation, true, composite.IsOnline ? composite.SpeedFactorPercent : null,
                true, composite.IsOnline ? composite.FlowFactorPercent : null)
            : state.ReadRuntimeFactors();
        update = update with
        {
            SpeedFactorPercent = speed,
            FlowFactorPercent = flow,
        };
        if (composite.Sensors is not null)
        {
            state.LastHttpSensors = composite.Sensors;
            return update with
            {
                Sensors = composite.Sensors,
                HotendObservedAtUtc = PrinterSensorNormalizer.MeasurementTime(composite.Sensors, composite.ActiveExtruderId, composite.HotendTemp),
                BedObservedAtUtc = PrinterSensorNormalizer.MeasurementTime(composite.Sensors, MoonrakerSensorMapper.HeaterBed, composite.BedTemp),
            };
        }

        IReadOnlyList<PrinterSensorDto> previous = state.Sensors.HasSensors ? state.Sensors.Snapshot() : state.LastHttpSensors;
        return update with { Sensors = PrinterSensorNormalizer.MarkUnavailable(previous) };
    }

    /// <summary>
    /// Marks the printer's tracked sensors unavailable and returns the complete snapshot, or null
    /// when the printer has no tracked state.
    /// </summary>
    private IReadOnlyList<PrinterSensorDto>? TakeUnavailableSensorSnapshot(Guid printerId)
    {
        _statusCacheWriter.ClearRawActivityState(printerId);
        if (!_printerStates.TryGetValue(printerId, out PrinterState? state))
        {
            return null;
        }

        _ = state.Sensors.MarkAllUnavailable();
        state.ClearRuntimeFactors();
        state.RawActivityState = null;
        return state.Sensors.Snapshot();
    }

    /// <summary>
    /// Marks every tracked Klipper sensor unavailable and pushes the sensor-only change to the cache
    /// and subscribed clients (Klippy or transport disconnect, issue #3407).
    /// </summary>
    internal async Task MarkSensorsUnavailableAsync(Guid printerId, CancellationToken ct)
    {
        try
        {
            _statusCacheWriter.ClearRawActivityState(printerId);
            _printerStates.TryGetValue(printerId, out PrinterState? state);
            if (state is not null)
            {
                state.ClearRuntimeFactors();
                state.RawActivityState = null;
            }

            PrinterStatusDto? invalidated = _statusCacheWriter.ClearRuntimeFactors(printerId);
            if (invalidated is not null && hub is not null)
            {
                await hub.Clients.Group(Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printerId))
                    .SendAsync("printerupdated", invalidated, ct);
            }

            if (state is null || !state.Sensors.MarkAllUnavailable())
            {
                return;
            }

            PrinterStatusDto? updated = _statusCacheWriter.UpdateSensors(printerId, state.Sensors.Snapshot(), replaceAll: true);
            if (updated is not null && hub is not null)
            {
                await hub.Clients.Group(Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printerId))
                    .SendAsync("printerupdated", updated, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug("Sensor unavailability broadcast cancelled for printer {PrinterId}", printerId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to broadcast sensor unavailability for printer {PrinterId}", printerId);
        }
    }

    /// <summary>
    /// Starts a heartbeat mechanism that sends ping frames to the WebSocket at regular intervals.
    /// Keeps the connection alive and detects broken connections.
    /// </summary>
    /// <param name="ws">The WebSocket connection.</param>
    /// <param name="send">Serialized JSON-RPC sender shared with in-loop requests.</param>
    /// <param name="printer">The printer being monitored (for logging).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task representing the heartbeat loop.</returns>
    private Task StartHeartbeatAsync(ClientWebSocket ws, Func<string, CancellationToken, Task> send, Printer printer, CancellationToken ct)
    {
        return Task.Run(
            async () =>
        {
            _logger.LogDebug("Starting heartbeat for printer {PrinterName}", printer.Name);

            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    await Task.Delay(HeartbeatInterval, ct);

                    if (ws.State != WebSocketState.Open)
                    {
                        break;
                    }

                    // ClientWebSocket does not expose control-frame pings. Use a valid,
                    // side-effect-free Moonraker JSON-RPC request instead of arbitrary text:
                    // real Moonraker rejects non-JSON text with -32700, which previously
                    // accumulated parse errors and forced healthy connections into polling.
                    try
                    {
                        await send("""{"jsonrpc":"2.0","method":"server.info","id":-1}""", ct);
                        _logger.LogDebug("Sent heartbeat ping to printer {PrinterName}", printer.Name);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Heartbeat ping failed for printer {PrinterName}", printer.Name);
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _logger.LogDebug("Heartbeat cancelled for printer {PrinterName}", printer.Name);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Heartbeat error for printer {PrinterName}", printer.Name);
            }
        }, ct);
    }

    /// <summary>
    /// Main message processing loop for a WebSocket connection.
    /// Receives JSON-RPC messages and dispatches them to appropriate handlers.
    /// </summary>
    /// <param name="ws">The WebSocket connection.</param>
    /// <param name="printer">The printer being monitored.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task ProcessWebSocketMessagesAsync(ClientWebSocket ws, Printer printer, CancellationToken ct)
    {
        byte[] buffer = new byte[64 * 1024];
        StringBuilder sb = new();

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            DateTime observationStartedAtUtc = DateTime.UtcNow;
            _ = sb.Clear();
            WebSocketReceiveResult result;
            long? originWatermark;

            try
            {
                originWatermark = await OriginWatermark
                    .CaptureAsync(watermarkReader, _logger, "Moonraker WebSocket message", ct)
                    .ConfigureAwait(false);
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        _logger.LogInformation("WebSocket close received from printer {PrinterName}", printer.Name);
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
                        return;
                    }

                    _ = sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                }
                while (!result.EndOfMessage);
            }
            catch (WebSocketException wsEx)
            {
                _logger.LogWarning(wsEx, "WebSocket receive error for printer {PrinterName}: {Error}", printer.Name, wsEx.Message);
                throw;
            }

            if (sb.Length == 0)
            {
                continue;
            }

            try
            {
                _printerStates.GetOrAdd(printer.Id, _ => new PrinterState()).ObservationStartedAtUtc = observationStartedAtUtc;
                await ProcessJsonRpcMessageAsync(sb.ToString(), printer, originWatermark, ct);
            }
            catch (JsonException jsonEx)
            {
                _logger.LogWarning(
                    jsonEx,
                    "Failed to parse JSON message from printer {PrinterName}: {Message}",
                    printer.Name,
                    sb.ToString()[..Math.Min(200, sb.Length)]);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing message from printer {PrinterName}", printer.Name);
            }
        }
    }

    /// <summary>
    /// Parses a JSON-RPC message and determines whether it's a response or notification.
    /// Dispatches to appropriate handler methods.
    /// </summary>
    /// <param name="message">The JSON-RPC message string.</param>
    /// <param name="printer">The printer being monitored.</param>
    /// <param name="originWatermark">Watermark captured before receiving the message.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task ProcessJsonRpcMessageAsync(
        string message,
        Printer printer,
        long? originWatermark,
        CancellationToken ct)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(message);
            JsonElement root = doc.RootElement;

            // Check if this is a JSON-RPC response (has "id" field)
            if (root.TryGetProperty("id", out _))
            {
                // Response handling extracted to reduce nesting
                await HandleJsonRpcResponseAsync(root, message, printer, originWatermark, ct);
            }

            // Check if this is a JSON-RPC notification (has "method" field but no "id")
            else if (root.TryGetProperty("method", out JsonElement methodProp))
            {
                // Notification handling extracted to reduce nesting
                await HandleJsonRpcNotificationAsync(methodProp, root, printer, originWatermark, ct);
            }
            else
            {
                _logger.LogWarning("Received unknown JSON-RPC message from printer {PrinterName}: {Message}", printer.Name, message);
            }
        }
        catch (JsonException ex)
        {
            _logger.LogError("Failed to parse JSON message from printer {PrinterName}: {Message}. Message: {Message1}", printer.Name, ex.Message, message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing message from printer {PrinterName}. Message: {Message}", printer.Name, message);
        }
    }

    /// <summary>
    /// Handles JSON-RPC response messages from Moonraker.
    /// Processes subscription acknowledgements and handles JSON-RPC errors.
    /// Triggers HTTP polling fallback on repeated parse errors.
    /// </summary>
    /// <param name="root">The parsed JSON root element.</param>
    /// <param name="message">The original JSON-RPC message string.</param>
    /// <param name="printer">The printer being monitored.</param>
    /// <param name="originWatermark">Watermark captured before receiving the response.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task HandleJsonRpcResponseAsync(
        JsonElement root,
        string message,
        Printer printer,
        long? originWatermark,
        CancellationToken ct)
    {
        try
        {
            JsonRpcResponse? jsonRpcResponse = JsonSerializer.Deserialize<JsonRpcResponse>(message);
            if (jsonRpcResponse?.Error != null)
            {
                _logger.LogWarning("JSON-RPC error from printer {PrinterName}: {Message} (Code: {Code})", printer.Name, jsonRpcResponse.Error.Message, jsonRpcResponse.Error.Code);

                // Track JSON-RPC parse errors (code -32700) and trigger fallback if threshold exceeded
                if (jsonRpcResponse.Error.Code == -32700)
                {
                    _ = _parseErrorCounts.AddOrUpdate(printer.Id, 1, (key, value) => value + 1);
                    int errorCount = _parseErrorCounts[printer.Id];

                    if (errorCount >= MaxParseErrorsBeforeFallback)
                    {
                        _logger.LogWarning("JSON-RPC parse error threshold ({MaxParseErrorsBeforeFallback}) exceeded for printer {PrinterName}. Triggering HTTP polling fallback.", MaxParseErrorsBeforeFallback, printer.Name);
                        await TriggerHttpPollingFallbackAsync(printer, ct);
                    }
                }

                return;
            }

            if (root.TryGetProperty("id", out JsonElement rediscoveryId) &&
                rediscoveryId.TryGetInt32(out int responseId) && responseId == ObjectRediscoveryRequestId &&
                root.TryGetProperty("result", out JsonElement rediscoveryResult))
            {
                await HandleObjectRediscoveryResponseAsync(rediscoveryResult, printer, ct);
            }

            // Handle subscription acknowledgement which carries current state
            if (root.TryGetProperty("result", out JsonElement res) && res.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("id", out JsonElement idProp) && idProp.GetInt32() == SubscriptionRequestId &&
                res.TryGetProperty("status", out JsonElement statusObj))
            {
                _logger.LogDebug("Processing initial status from subscription acknowledgement for printer {PrinterName}", printer.Name);
                await ProcessStatusUpdateAsync(
                    statusObj,
                    printer.Id,
                    printer.BackendUrl,
                    printer.Credential,
                    null,
                    null,
                    originWatermark,
                    ct,
                    res.TryGetProperty("eventtime", out JsonElement time) ? ReadEventTime(time) : null,
                    subscriptionSnapshot: true);
            }

            // Reset parse error count on successful (non-error) JSON-RPC response
            _ = _parseErrorCounts.TryRemove(printer.Id, out _);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning("Failed to parse JSON-RPC response from printer {PrinterName}: {Message}", printer.Name, ex.Message);

            // Track parse errors and trigger fallback if threshold exceeded
            _ = _parseErrorCounts.AddOrUpdate(printer.Id, 1, (key, value) => value + 1);
            int errorCount = _parseErrorCounts[printer.Id];

            if (errorCount >= MaxParseErrorsBeforeFallback)
            {
                _logger.LogWarning("Parse error threshold ({MaxParseErrorsBeforeFallback}) exceeded for printer {PrinterName}. Triggering HTTP polling fallback.", MaxParseErrorsBeforeFallback, printer.Name);
                await TriggerHttpPollingFallbackAsync(printer, ct);
            }
        }
    }

    /// <summary>
    /// Handles JSON-RPC notification messages from Moonraker.
    /// Processes status updates, Klippy state changes (ready, disconnected, shutdown).
    /// </summary>
    /// <param name="methodProp">The JSON element containing the method name.</param>
    /// <param name="root">The parsed JSON root element.</param>
    /// <param name="printer">The printer being monitored.</param>
    /// <param name="originWatermark">Watermark captured before receiving the notification.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task HandleJsonRpcNotificationAsync(
        JsonElement methodProp,
        JsonElement root,
        Printer printer,
        long? originWatermark,
        CancellationToken ct)
    {
        string? method = methodProp.GetString();
        _logger.LogDebug("Received notification {Method} from printer {PrinterName}", method, printer.Name);

        switch (method)
        {
            case "notify_status_update":
                if (root.TryGetProperty("params", out JsonElement p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0)
                {
                    _logger.LogDebug(
                        "Processing notify_status_update for printer {PrinterName}. Status data: {StatusData}",
                        printer.Name,
                        p[0].GetRawText());

                    await ProcessStatusUpdateAsync(
                        p[0],
                        printer.Id,
                        printer.BackendUrl,
                        printer.Credential,
                        null,
                        null,
                        originWatermark,
                        ct,
                        p.GetArrayLength() > 1 ? ReadEventTime(p[1]) : null);
                }

                break;

            case "notify_klippy_disconnected":
                _logger.LogWarning("Klippy disconnected for printer {PrinterName}, starting offline grace period", printer.Name);
                _klippyReadyState[printer.Id] = false;
                await MarkSensorsUnavailableAsync(printer.Id, ct);
                SetPollingMode(printer.Id, PollingMode.HttpPollingOnly, "Klippy disconnected");
                RecordHealthTransition(printer.Id, printer.Name, PrinterConnectionState.Reconnecting, "Klippy disconnected");
                StartOfflineGraceTimer(printer.Id, printer.Name, ct);
                break;

            case "notify_klippy_ready":
                _logger.LogInformation("Klippy ready for printer {PrinterName}, switching to WebSocket real-time mode", printer.Name);
                _klippyReadyState[printer.Id] = true;
                await MarkSensorsUnavailableAsync(printer.Id, ct);
                SetPollingMode(printer.Id, PollingMode.WebSocketRealTime, "Klippy ready");
                CancelOfflineGraceTimer(printer.Id);
                RecordHealthTransition(printer.Id, printer.Name, PrinterConnectionState.Connected, "Klippy ready");
                await RequestObjectRediscoveryAsync(printer.Id, ct);
                await RefreshPrinterStatusAsync(printer.Id, delayMs: 0, ct);
                break;

            case "notify_klippy_shutdown":
                _logger.LogWarning("Klippy shutdown for printer {PrinterName}, switching to HTTP polling mode", printer.Name);
                _klippyReadyState[printer.Id] = false;
                SetPollingMode(printer.Id, PollingMode.HttpPollingOnly, "Klippy shutdown");
                await SendShutdownStatusAsync(printer.Id, ct);
                break;

            default:
                _logger.LogDebug("Unhandled notification method {Method} from printer {PrinterName}", method, printer.Name);
                break;
        }
    }

    private static double? ReadEventTime(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out double time) && double.IsFinite(time) && time >= 0
            ? time : null;

    /// <summary>
    /// Processes a status update from Moonraker containing incremental printer state changes.
    /// Dispatches to specific handlers for toolhead, extruder, bed, and state updates.
    /// Sends a single consolidated "printerupdated" status update via SignalR.
    /// </summary>
    /// <param name="statusObj">The status JSON element from Moonraker.</param>
    /// <param name="printerId">The ID of the printer being updated.</param>
    /// <param name="serverUrl">The Moonraker server URL (for fetching additional data).</param>
    /// <param name="credential">The printer credential used for authenticated metadata requests.</param>
    /// <param name="cameraStreamUrl">The camera stream URL from printer configuration.</param>
    /// <param name="thumbnailUrl">The thumbnail URL from printer configuration.</param>
    /// <param name="originWatermark">Watermark captured before receiving the status.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="eventTime">Monotonic Klipper subscription time, if reported.</param>
    /// <param name="subscriptionSnapshot">Whether this is the initial subscription acknowledgement.</param>
    internal async Task ProcessStatusUpdateAsync(
        JsonElement statusObj,
        Guid printerId,
        string serverUrl,
        PrinterCredential? credential,
        string? cameraStreamUrl,
        string? thumbnailUrl,
        long? originWatermark,
        CancellationToken ct,
        double? eventTime = null,
        bool subscriptionSnapshot = false)
    {
        DateTime temperatureObservedAtUtc = DateTime.UtcNow;

        // Get or create persistent state for this printer
        PrinterState state = _printerStates.GetOrAdd(printerId, _ => new PrinterState());
        state.IncludeOrigin(originWatermark);

        // Store camera and thumbnail URLs if provided
        if (!string.IsNullOrEmpty(cameraStreamUrl))
        {
            state.CameraStreamUrl = cameraStreamUrl;
        }

        if (!string.IsNullOrEmpty(thumbnailUrl))
        {
            state.ThumbnailUrl = thumbnailUrl;
        }

        _logger.LogDebug("Processing status update for printer {PrinterId}. Raw status: {StatusObjGetRawText}", printerId, statusObj.GetRawText());

        // Moonraker may omit webhooks from subscription payloads. A printer-object status can
        // establish initial readiness, but cannot override a previously reported shutdown.
        bool? previousReady = _klippyReadyState.TryGetValue(printerId, out bool knownReady) ? knownReady : null;
        bool? resolvedReady = MoonrakerOnlineStatusClassifier.ResolveKlippyReady(statusObj, previousReady);
        if (resolvedReady.HasValue)
        {
            bool wasReady = previousReady ?? false;
            _klippyReadyState[printerId] = resolvedReady.Value;
            if (wasReady != resolvedReady.Value)
            {
                _logger.LogInformation("Updated klippyReadyState for printer {PrinterId}: {IsReady}", printerId, resolvedReady.Value);
            }
        }

        // Process each object type separately by dispatching to handler methods
        // This aligns with Moonraker's incremental update model where each notification
        // contains only the objects that have changed
        if (statusObj.TryGetProperty("toolhead", out JsonElement th))
        {
            HandleToolheadUpdate(state, th);
        }

        if (statusObj.TryGetProperty("gcode_move", out JsonElement gcodeMove))
        {
            HandleGcodeMoveUpdate(state, gcodeMove);
        }

        if (statusObj.TryGetProperty("fan", out JsonElement fan))
        {
            HandleFanUpdate(state, fan);
        }

        if (resolvedReady == false)
        {
            state.ClearRuntimeFactors();
        }

        HandlePositionUpdate(state, statusObj);

        // MMU (Happy Hare) status updates
        if (statusObj.TryGetProperty("mmu", out JsonElement mmu))
        {
            HandleMmuUpdate(printerId, state, mmu);
        }

        // Qidibox filament box detection and updates
        // Qidibox uses "box_stepper slotN" objects + "save_variables" for slot data
        await HandleQidiboxUpdatesAsync(printerId, state, statusObj, serverUrl, ct);

        // AFC (BoxTurtle/NightOwl/QuattroBox) filament changer detection and updates
        // AFC uses "AFC" Moonraker object + "AFC_stepper <lane>" per-lane objects
        HandleAfcUpdates(printerId, state, statusObj);

        // ZMOD IFS (Flashforge AD5X) live gate telemetry via zmod_ifs / zmod_color objects
        HandleZmodIfsUpdates(printerId, state, statusObj);

        // Snapmaker U1 lane updates
        // U1 exposes four physical toolheads through print_task_config, not MMU virtual gates.
        await HandleSnapmakerU1PrintTaskConfigUpdateAsync(printerId, state, statusObj, ct);

        // State/progress updates can come from multiple sources (display_status, print_stats, webhooks)
        double? previousJobStart = state.ThumbnailJobStartTime;
        if (statusObj.TryGetProperty("display_status", out _) ||
            statusObj.TryGetProperty("print_stats", out _) ||
            statusObj.TryGetProperty("webhooks", out _))
        {
            await HandleStateUpdateAsync(printerId, state, statusObj, serverUrl, credential, ct);
        }

        bool runChanged = !Nullable.Equals(state.ThumbnailJobStartTime, previousJobStart);
        if (statusObj.TryGetProperty("exclude_object", out JsonElement excludeObject) || runChanged)
        {
            long revision;
            lock (state.PrintObjectsLock)
            {
                if (runChanged)
                {
                    state.ResetPrintObjects();
                }

                revision = ++state.PrintObjectsRevision;
                HandleExcludeObjectUpdate(state, excludeObject);
            }

            await EmitPrintObjectsIfChangedAsync(printerId, state, revision, state.JobName, state.ThumbnailJobStartTime, ct);
        }

        if (resolvedReady == false ||
            (_klippyReadyState.TryGetValue(printerId, out bool currentReady) && !currentReady))
        {
            _ = state.Sensors.Apply(statusObj, temperatureObservedAtUtc);
            _ = state.Sensors.MarkAllUnavailable();
        }
        else
        {
            _ = state.Sensors.Apply(statusObj, temperatureObservedAtUtc, eventTime, subscriptionSnapshot);
        }

        SyncPrimaryHeaterReadings(state);

        // Get spool information for consolidated update (cached; refreshed at most once per TTL)
        PrinterSpoolInfoDto? spoolInfo = await GetSpoolInfoCachedAsync(printerId, serverUrl, ct);

        // Send consolidated status update with persistent state for offline status and overall sync
        await EmitConsolidatedStatusAsync(printerId, state, spoolInfo, ct);

        // Sample active-tool telemetry for interval-aware per-tool wear attribution (issue #711,
        // round-14). The accumulator credits the elapsed time since the previous sample to the tool
        // that was active while printing; the statistics sync later drains and attributes it.
        // A CONFIRMED non-printing state (round-19 V19-1/H19-1) is sampled as known-idle so the
        // coverage denominator excludes it, instead of diluting attribution as unknown coverage.
        DateTime nowUtc = DateTime.UtcNow;
        if (IsConfirmedNotPrinting(state))
        {
            _ = TrySampleKnownIdleTelemetry(printerId);
        }
        else
        {
            _ = TrySampleActiveToolTelemetry(
                printerId,
                ResolveActivePhysicalToolIndex(state),
                IsPrinting(state));
        }

        // Track successful status update time
        _lastStatusUpdateTimes[printerId] = nowUtc;
    }

    /// <summary>
    /// Merges an incremental Klipper <c>exclude_object</c> update: only the fields present changed,
    /// and a JSON null <c>current_object</c> means the head is between objects.
    /// </summary>
    internal static void HandleExcludeObjectUpdate(PrinterState state, JsonElement excludeObject)
    {
        if (excludeObject.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (excludeObject.TryGetProperty("current_object", out JsonElement current))
        {
            state.ExcludeObjectCurrent = current.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(current.GetString())
                ? current.GetString()
                : null;
        }

        if (excludeObject.TryGetProperty("excluded_objects", out JsonElement excluded) && excluded.ValueKind == JsonValueKind.Array)
        {
            state.ExcludeObjectExcluded = excluded.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                .Select(item => item.GetString()!)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
    }

    /// <summary>
    /// Sends <c>printobjectsupdated</c> when the current or skipped objects changed since the last send,
    /// so open skip-object dialogs follow the print head without polling.
    /// </summary>
    private async Task EmitPrintObjectsIfChangedAsync(Guid printerId, PrinterState state, long revision, string? jobName, double? jobStartTime, CancellationToken ct)
    {
        string? signature = null;
        try
        {
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            IPrintersService? printers = scope.ServiceProvider.GetService<IPrintersService>();

            // Read dispatch before deduplication: a retry can change only the run ID, not the printer fields.
            Guid? runId = printers is null ? null : await printers.GetActivePrintRunIdAsync(printerId, ct);
            PrintJobObjectsUpdate update;
            lock (state.PrintObjectsLock)
            {
                if (state.PrintObjectsRevision != revision)
                {
                    return;
                }

                update = new PrintJobObjectsUpdate(printerId, jobName, state.ExcludeObjectCurrent, state.ExcludeObjectExcluded, jobStartTime, runId);
                signature = string.Join('\u001f', jobName, runId?.ToString(), jobStartTime?.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                    update.CurrentObject, string.Join('\u001e', update.ExcludedObjects));
                if (!state.TryMarkPrintObjectsSent(signature))
                {
                    return;
                }
            }

            await hub.Clients.Group(Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printerId)).SendAsync("printobjectsupdated", update, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (signature is not null)
            {
                state.ForgetFailedPrintObjectsSend(signature);
            }

            _logger.LogWarning(ex, "Failed to send print object update for printer {PrinterId}", printerId);
        }
    }

    internal bool TrySampleActiveToolTelemetry(
        Guid printerId,
        int? activeToolIndex,
        bool isPrinting)
    {
        if (_activityAccumulator is null
            || !_loopCancellationSources.TryGetValue(
                printerId,
                out CancellationTokenSource? printerCts)
            || printerCts.IsCancellationRequested)
        {
            return false;
        }

        bool accepted = true;
        int? sampledToolIndex = activeToolIndex;
        if (activeToolIndex is int index && !IsKnownPhysicalToolIndex(printerId, index))
        {
            sampledToolIndex = null;
            accepted = false;
        }

        _activityAccumulator.Sample(printerId, sampledToolIndex, isPrinting);
        return accepted;
    }

    /// <summary>
    /// Records a CONFIRMED not-printing observation for interval-aware per-tool wear attribution
    /// (issue #711, round-19 V19-1/H19-1), so the coverage denominator can exclude known idle time
    /// instead of treating it as unknown/unattributed coverage.
    /// </summary>
    internal bool TrySampleKnownIdleTelemetry(Guid printerId)
    {
        if (_activityAccumulator is null
            || !_loopCancellationSources.TryGetValue(
                printerId,
                out CancellationTokenSource? printerCts)
            || printerCts.IsCancellationRequested)
        {
            return false;
        }

        _activityAccumulator.SampleKnownIdle(printerId);
        return true;
    }

    private void UpdateKnownPhysicalToolheadIndices(Printer printer)
    {
        int[] indices =
        [
            .. printer.Toolheads
                .Where(toolhead => toolhead.ToolheadType == ToolheadType.Physical
                    && toolhead.Index is >= 0 and < MaxAttributedToolIndexExclusive)
                .Select(toolhead => toolhead.Index)
                .Distinct()
                .OrderBy(static index => index)
        ];
        _knownPhysicalToolheadIndices[printer.Id] = indices;
    }

    private bool IsKnownPhysicalToolIndex(Guid printerId, int toolIndex) =>
        toolIndex is >= 0 and < MaxAttributedToolIndexExclusive
        && _knownPhysicalToolheadIndices.TryGetValue(printerId, out int[]? knownIndices)
        && knownIndices.Contains(toolIndex);

    /// <summary>
    /// Resolves the backend/G-code index of the physically active toolhead for per-tool wear
    /// attribution, or <c>null</c> when it cannot be determined (issue #711, round-14).
    /// Snapmaker U1 (four physical lanes) and Happy Hare surface the active tool through
    /// <see cref="PrinterState.MmuActiveTool"/>; a native Klipper toolchanger without an MMU object
    /// is tracked via the active extruder index.
    /// </summary>
    private static int? ResolveActivePhysicalToolIndex(PrinterState state)
    {
        if (state is { MmuEnabled: true, MmuActiveTool: >= 0 })
        {
            return state.MmuActiveTool;
        }

        if (state.ActiveExtruderIndex is int extruderIndex && extruderIndex >= 0)
        {
            return extruderIndex;
        }

        return null;
    }

    /// <summary>
    /// Whether the printer is actively printing. Only printing segments accrue per-tool wear so that
    /// idle/paused time is never attributed (issue #711, round-14).
    /// </summary>
    private static bool IsPrinting(PrinterState state) =>
        string.Equals(state.State, "printing", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The complete set of Klipper <c>print_stats.state</c> values other than "printing". Any of
    /// these on a fresh snapshot means the printer is CONFIRMED not printing (issue #711, round-19
    /// V19-1/H19-1) — as opposed to a stale/disconnected snapshot or an unmapped tool index, where
    /// the active-tool state is merely unknown rather than confirmed idle.
    /// </summary>
    private static readonly HashSet<string> ConfirmedNotPrintingStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "standby",
        "paused",
        "complete",
        "cancelled",
        "error",
    };

    /// <summary>
    /// Whether a fresh snapshot CONFIRMS the printer is not printing (issue #711, round-19
    /// V19-1/H19-1), so the elapsed segment can be sampled as known-idle instead of unknown
    /// coverage. Returns <c>false</c> for a missing/unrecognized state string — an absent state is
    /// missing telemetry, not a confirmed observation.
    /// </summary>
    private static bool IsConfirmedNotPrinting(PrinterState state) =>
        state.State is string value && ConfirmedNotPrintingStates.Contains(value);

    /// <summary>
    /// Parses a Klipper extruder object name into a zero-based tool index: "extruder" → 0,
    /// "extruder1" → 1, "extruder2" → 2, … Returns <c>null</c> for unrecognized names.
    /// </summary>
    private static int? ParseExtruderIndex(string? extruder)
    {
        if (string.IsNullOrEmpty(extruder))
        {
            return null;
        }

        const string prefix = "extruder";
        if (!extruder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (extruder.Length == prefix.Length)
        {
            return 0;
        }

        return int.TryParse(extruder.AsSpan(prefix.Length), out int index) && index >= 0
            ? index
            : null;
    }

    /// <summary>
    /// Handles toolhead position and homed axes updates.
    /// Extracts X, Y, Z coordinates and homed_axes state and updates persistent state;
    /// the values reach clients via the consolidated "printerupdated" broadcast.
    /// </summary>
    /// <param name="state">The persistent printer state to update.</param>
    /// <param name="th">The toolhead JSON element from the status update.</param>
    /// <summary>Updates the live position and homed axes reported by the toolhead.</summary>
    private static void HandleToolheadUpdate(PrinterState state, JsonElement th)
    {
        string? homedAxes = null;

        // Extract homed_axes
        if (th.TryGetProperty("homed_axes", out JsonElement ha) && ha.ValueKind == JsonValueKind.String)
        {
            // Klipper reports homed_axes as a string (e.g., "xyz") or an empty string when not homed.
            // Treat empty string as a *known* state so the UI can show "not homed" rather than "unknown".
            homedAxes = ha.GetString() ?? string.Empty;
        }

        // Track the active Klipper extruder for native multi-extruder toolchangers (issue #711,
        // round-14). Klipper names extruders "extruder", "extruder1", "extruder2", …; this index lets
        // per-tool wear attribution follow tool changes on toolchangers that expose no MMU object.
        if (th.TryGetProperty("extruder", out JsonElement activeExtruder) && activeExtruder.ValueKind == JsonValueKind.String)
        {
            int? parsedExtruderIndex = ParseExtruderIndex(activeExtruder.GetString());
            if (parsedExtruderIndex.HasValue)
            {
                state.ActiveExtruderIndex = parsedExtruderIndex;
            }
        }

        // Persist homed axes state whenever the field is present, even when it's empty.
        // This allows downstream consumers to distinguish "known but not homed" ("") from "unknown" (null).
        if (homedAxes is not null)
        {
            state.HomedAxes = homedAxes;
            state.HomedAxesObservedAtUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Projects primary temperatures from the same tracked objects as the sensor list.
    /// Tool changes retain each field's real observation time; null readings never become zero.
    /// </summary>
    private static void SyncPrimaryHeaterReadings(PrinterState state)
    {
        state.ActiveExtruderId = state.Sensors.ActiveExtruderId;
        (state.HotendTemp, state.HotendTempObservedAtUtc) = state.Sensors.ReadScalar(state.ActiveExtruderId, "temperature");
        (state.HotendTarget, state.HotendTargetObservedAtUtc) = state.Sensors.ReadScalar(state.ActiveExtruderId, "target");
        state.BedTemp = state.Sensors.ReadScalar(MoonrakerSensorMapper.HeaterBed, "temperature").Value;
        state.BedTarget = state.Sensors.ReadScalar(MoonrakerSensorMapper.HeaterBed, "target").Value;
    }

    /// <summary>Updates the independent safety origin offset reported by G-code movement.</summary>
    private static void HandleGcodeMoveUpdate(
        PrinterState state,
        JsonElement gcodeMove)
    {
        if (gcodeMove.ValueKind != JsonValueKind.Object)
        {
            state.ClearRuntimeFactors();
            return;
        }

        // Omission in a Moonraker delta is not a reset. Explicit invalid values are.
        state.UpdateRuntimeFactors(
            state.BeginRuntimeFactorObservation(),
            gcodeMove.TryGetProperty("speed_factor", out _), MoonrakerRuntimeFactorMapper.ReadPercent(gcodeMove, "speed_factor"),
            gcodeMove.TryGetProperty("extrude_factor", out _), MoonrakerRuntimeFactorMapper.ReadPercent(gcodeMove, "extrude_factor"));

        if (!gcodeMove.TryGetProperty("homing_origin", out JsonElement homingOrigin))
        {
            return;
        }

        if (homingOrigin.ValueKind != JsonValueKind.Array ||
            homingOrigin.GetArrayLength() < 3 ||
            !homingOrigin[0].TryGetDouble(out double x) ||
            !homingOrigin[1].TryGetDouble(out double y) ||
            !homingOrigin[2].TryGetDouble(out double z) ||
            !double.IsFinite(x) ||
            !double.IsFinite(y) ||
            !double.IsFinite(z))
        {
            state.LiveZOffsetMm = null;
            return;
        }

        state.CoordinateOriginOffsetMm = new SafetyVector3Dto(x, y, z);
        state.CoordinateOriginOffsetObservedAtUtc = DateTime.UtcNow;
        state.LiveZOffsetMm = z;
    }

    private static void HandleFanUpdate(PrinterState state, JsonElement fan)
    {
        if (!fan.TryGetProperty("speed", out JsonElement speed))
        {
            return;
        }

        state.FanSpeedPercent =
            speed.ValueKind == JsonValueKind.Number &&
            speed.TryGetDouble(out double normalizedSpeed) &&
            double.IsFinite(normalizedSpeed) &&
            normalizedSpeed is >= 0 and <= 1
                ? normalizedSpeed * 100
                : null;
    }

    /// <summary>
    /// Applies the position reported by a status payload in the G-code coordinate frame.
    /// </summary>
    internal static void HandlePositionUpdate(PrinterState state, JsonElement statusObj)
    {
        if (TryGetFinitePosition(
                statusObj,
                "gcode_move",
                "gcode_position",
                out double gcodeX,
                out double gcodeY,
                out double gcodeZ))
        {
            state.GcodePositionMm = new SafetyVector3Dto(gcodeX, gcodeY, gcodeZ);
        }

        if (state.GcodePositionMm is { } gcodePosition)
        {
            state.X = gcodePosition.X;
            state.Y = gcodePosition.Y;
            state.Z = gcodePosition.Z;
            return;
        }

        if (TryGetFinitePosition(
                statusObj,
                "toolhead",
                "position",
                out double toolheadX,
                out double toolheadY,
                out double toolheadZ))
        {
            state.X = toolheadX;
            state.Y = toolheadY;
            state.Z = toolheadZ;
        }
    }

    private static bool TryGetFinitePosition(
        JsonElement statusObj,
        string objectName,
        string propertyName,
        out double x,
        out double y,
        out double z)
    {
        x = 0;
        y = 0;
        z = 0;
        return statusObj.TryGetProperty(objectName, out JsonElement obj) &&
            obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propertyName, out JsonElement position) &&
            position.ValueKind == JsonValueKind.Array &&
            position.GetArrayLength() >= 3 &&
            position[0].TryGetDouble(out x) &&
            position[1].TryGetDouble(out y) &&
            position[2].TryGetDouble(out z) &&
            double.IsFinite(x) &&
            double.IsFinite(y) &&
            double.IsFinite(z);
    }

    /// <summary>
    /// Handles MMU (Happy Hare) status updates from Moonraker.
    /// Parses gate status, materials, colors, active tool/gate, and action state.
    /// This is a synchronous handler since it only updates in-memory state.
    /// </summary>
    /// <param name="printerId">The ID of the printer.</param>
    /// <param name="state">The persistent printer state to update.</param>
    /// <param name="mmu">The mmu JSON element from the status update.</param>
    private void HandleMmuUpdate(Guid printerId, PrinterState state, JsonElement mmu)
    {
        // Once we receive any mmu object, mark as detected
        state.MmuDetected = true;
        state.MmuType = MmuProtocol.HappyHare;
        state.MmuDirty = true;

        if (mmu.TryGetProperty("enabled", out JsonElement enabled) && enabled.ValueKind == JsonValueKind.True)
        {
            state.MmuEnabled = true;
        }
        else if (mmu.TryGetProperty("enabled", out JsonElement disabled) && disabled.ValueKind == JsonValueKind.False)
        {
            state.MmuEnabled = false;
        }

        if (mmu.TryGetProperty("is_homed", out JsonElement homed))
        {
            state.MmuIsHomed = homed.ValueKind == JsonValueKind.True;
        }

        if (mmu.TryGetProperty("tool", out JsonElement tool) && tool.ValueKind == JsonValueKind.Number)
        {
            // Happy Hare exposes the live active tool here. It feeds the interval-aware per-tool
            // wear accumulator sampled in ProcessStatusUpdateAsync (issue #711, round-14): on a
            // multi-physical-toolhead Moonraker printer (e.g. Snapmaker U1) this index maps 1:1 to a
            // physical toolhead, so the external-history delta is attributed to the head that printed.
            // Single-hotend Happy Hare printers keep SupportsPerToolAttribution=false (one hotend
            // means there is nothing to differentiate), so their samples are drained but never applied.
            state.MmuActiveTool = tool.GetInt32();
        }

        if (mmu.TryGetProperty("gate", out JsonElement gate) && gate.ValueKind == JsonValueKind.Number)
        {
            state.MmuActiveGate = gate.GetInt32();
        }

        if (mmu.TryGetProperty("filament", out JsonElement filament) && filament.ValueKind == JsonValueKind.String)
        {
            state.MmuFilamentState = filament.GetString();
        }

        if (mmu.TryGetProperty("action", out JsonElement action) && action.ValueKind == JsonValueKind.String)
        {
            state.MmuAction = action.GetString();
        }

        if (mmu.TryGetProperty("num_gates", out JsonElement numGates) && numGates.ValueKind == JsonValueKind.Number)
        {
            state.MmuNumGates = numGates.GetInt32();
        }

        if (mmu.TryGetProperty("has_bypass", out JsonElement hasBypass))
        {
            state.MmuHasBypass = hasBypass.ValueKind == JsonValueKind.True;
        }

        if (mmu.TryGetProperty("endless_spool", out JsonElement endlessSpool) && endlessSpool.ValueKind == JsonValueKind.Number)
        {
            state.MmuEndlessSpool = endlessSpool.GetInt32() > 0;
        }

        if (mmu.TryGetProperty("clog_detection", out JsonElement clogDetection) && clogDetection.ValueKind == JsonValueKind.Number)
        {
            state.MmuClogDetection = clogDetection.GetInt32() > 0;
        }

        // Per-gate arrays
        if (mmu.TryGetProperty("gate_status", out JsonElement gateStatus) && gateStatus.ValueKind == JsonValueKind.Array)
        {
            state.MmuGateStatus = ParseIntArray(gateStatus);
        }

        if (mmu.TryGetProperty("gate_material", out JsonElement gateMaterial) && gateMaterial.ValueKind == JsonValueKind.Array)
        {
            state.MmuGateMaterial = ParseStringArray(gateMaterial);
        }

        if (mmu.TryGetProperty("gate_color", out JsonElement gateColor) && gateColor.ValueKind == JsonValueKind.Array)
        {
            state.MmuGateColor = ParseStringArray(gateColor);
        }

        if (mmu.TryGetProperty("gate_filament_name", out JsonElement gateFilamentName) && gateFilamentName.ValueKind == JsonValueKind.Array)
        {
            state.MmuGateFilamentName = ParseStringArray(gateFilamentName);
        }

        if (mmu.TryGetProperty("gate_spool_id", out JsonElement gateSpoolId) && gateSpoolId.ValueKind == JsonValueKind.Array)
        {
            state.MmuGateSpoolId = ParseIntArray(gateSpoolId);
        }

        _logger.LogDebug(
            "MMU update for printer {PrinterId}: Tool={Tool}, Gate={Gate}, Action={Action}, NumGates={NumGates}",
            printerId,
            state.MmuActiveTool,
            state.MmuActiveGate,
            state.MmuAction,
            state.MmuNumGates);
    }

    private static int[] ParseIntArray(JsonElement arr)
    {
        int[] result = new int[arr.GetArrayLength()];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = arr[i].ValueKind == JsonValueKind.Number ? arr[i].GetInt32() : 0;
        }

        return result;
    }

    private static string[] ParseStringArray(JsonElement arr)
    {
        string[] result = new string[arr.GetArrayLength()];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = arr[i].ValueKind == JsonValueKind.String ? arr[i].GetString() ?? string.Empty : string.Empty;
        }

        return result;
    }

    // ── Snapmaker U1 print_task_config handling ──

    /// <summary>
    /// Detects and handles Snapmaker U1 physical lane updates from Moonraker print_task_config.
    /// </summary>
    private async Task HandleSnapmakerU1PrintTaskConfigUpdateAsync(
        Guid printerId,
        PrinterState state,
        JsonElement statusObj,
        CancellationToken ct)
    {
        if (!SnapmakerU1PrintTaskConfigParser.TryParseDelta(
            statusObj,
            allowToolheadOnly: state.SnapmakerU1Detected,
            out SnapmakerU1PrintTaskConfigDelta delta))
        {
            return;
        }

        if (state.MmuDetected && state.MmuType is not MmuProtocol.Unknown and not MmuProtocol.SnapmakerU1)
        {
            return;
        }

        if (!state.SnapmakerU1Detected && delta.HasLaneFields)
        {
            state.SnapmakerU1Detected = true;
            _logger.LogInformation(
                "Snapmaker U1 print_task_config lane status detected for printer {PrinterId}",
                printerId);
        }

        if (!state.SnapmakerU1Detected)
        {
            return;
        }

        bool lanesChanged = state.MergeSnapmakerU1Delta(delta);
        UpdateSnapmakerU1LiveStatus(state);

        if (lanesChanged && delta.HasLaneFields)
        {
            await PersistSnapmakerU1ToolheadStateAsync(printerId, state.SnapmakerU1Lanes, ct);
        }
    }

    private static void UpdateSnapmakerU1LiveStatus(PrinterState state)
    {
        state.MmuDetected = true;
        state.MmuEnabled = true;
        state.MmuIsHomed = true;
        state.MmuType = MmuProtocol.SnapmakerU1;
        state.MmuNumGates = SnapmakerU1PrintTaskConfigParser.LaneCount;
        state.MmuHasBypass = false;
        state.MmuEndlessSpool = false;
        state.MmuClogDetection = false;
        state.MmuAction = "Idle";
        state.MmuActiveTool = state.SnapmakerU1ActiveTool;
        state.MmuActiveGate = state.SnapmakerU1ActiveTool is >= 0 and < SnapmakerU1PrintTaskConfigParser.LaneCount
            ? state.SnapmakerU1ActiveTool
            : -1;

        EnsureSlotArrays(state, SnapmakerU1PrintTaskConfigParser.LaneCount);
        for (int i = 0; i < state.SnapmakerU1Lanes.Length; i++)
        {
            SnapmakerU1LaneStatus lane = state.SnapmakerU1Lanes[i];
            state.MmuGateStatus![i] = lane.Loaded ? 1 : 0;
            state.MmuGateMaterial![i] = lane.Material ?? string.Empty;
            state.MmuGateColor![i] = lane.Color ?? string.Empty;
            state.MmuGateFilamentName![i] = lane.FilamentName ?? string.Empty;
            state.MmuGateSpoolId![i] = -1;
        }

        SnapmakerU1LaneStatus? activeLane = state.SnapmakerU1ActiveTool is >= 0 and < SnapmakerU1PrintTaskConfigParser.LaneCount
            ? state.SnapmakerU1Lanes[state.SnapmakerU1ActiveTool]
            : null;
        state.MmuFilamentState = activeLane is not null
            ? activeLane.Loaded ? "Loaded" : "Unloaded"
            : state.SnapmakerU1Lanes.Any(l => l.Loaded) ? "Loaded" : "Unloaded";
        state.MmuDirty = true;
    }

    private async Task PersistSnapmakerU1ToolheadStateAsync(
        Guid printerId,
        IReadOnlyList<SnapmakerU1LaneStatus> lanes,
        CancellationToken ct)
    {
        try
        {
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            IUnitOfWork unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            Printer? printer = await unitOfWork.Printers.FindByIdWithToolheadsAsync(printerId, ct);
            if (printer?.Toolheads is null || printer.Toolheads.Count == 0)
            {
                return;
            }

            bool hasChanges = false;
            foreach (SnapmakerU1LaneStatus lane in lanes)
            {
                Toolhead? toolhead = printer.Toolheads.FirstOrDefault(t =>
                    t.ToolheadType == ToolheadType.Physical &&
                    t.Index == lane.Index);
                if (toolhead is null)
                {
                    continue;
                }

                string? material = lane.Loaded ? lane.Material : null;
                string? color = lane.Loaded ? lane.Color : null;
                if (toolhead.CurrentMaterial == material && toolhead.CurrentFilamentColor == color)
                {
                    continue;
                }

                toolhead.CurrentMaterial = material;
                toolhead.CurrentFilamentColor = color;
                toolhead.UpdatedAt = DateTime.UtcNow;
                hasChanges = true;
            }

            if (hasChanges)
            {
                await unitOfWork.SaveChangesAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist Snapmaker U1 lane state for printer {PrinterId}", printerId);
        }
    }

    // ── Qidibox filament box handling ──

    /// <summary>
    /// Detects and handles Qidibox filament box updates from Moonraker.
    /// Qidibox uses "box_stepper slotN" objects for filament presence and
    /// "save_variables" for filament type/color assignments.
    /// The filament/color name dictionaries are fetched once from officiall_filas_list.cfg.
    /// </summary>
    private async Task HandleQidiboxUpdatesAsync(
        Guid printerId,
        PrinterState state,
        JsonElement statusObj,
        string serverUrl,
        CancellationToken ct)
    {
        // Skip detection scan if Qidibox is already detected
        bool hasBoxStepper = false;
        bool hasBoxCount = false;
        bool hasSaveVariables = false;
        JsonElement variables = default;

        if (!state.QidiboxDetected)
        {
            // Detect Qidibox by presence of "box_stepper slot0" in the status
            hasBoxStepper = statusObj.EnumerateObject()
                .Any(prop => prop.Name.StartsWith("box_stepper slot", StringComparison.Ordinal));
        }

        // Check save_variables (needed for both detection and ongoing updates)
        hasSaveVariables = statusObj.TryGetProperty("save_variables", out JsonElement saveVarsElem);
        if (hasSaveVariables &&
            saveVarsElem.TryGetProperty("variables", out variables) &&
            variables.TryGetProperty("box_count", out _))
        {
            hasBoxCount = true;
        }

        if (!hasBoxStepper && !hasBoxCount && !state.QidiboxDetected)
        {
            return;
        }

        // Mark Qidibox as detected (and set MMU type)
        if (!state.QidiboxDetected && (hasBoxStepper || hasBoxCount))
        {
            state.QidiboxDetected = true;
            state.MmuDetected = true;
            state.MmuEnabled = true;
            state.MmuType = MmuProtocol.Qidibox;
            state.MmuDirty = true;
            _logger.LogInformation(
                "Qidibox filament box detected for printer {PrinterId}",
                printerId);
        }

        // Fetch the filament/color dictionary once
        if (state.QidiboxDetected && !state.QidiboxDictFetched)
        {
            await FetchQidiboxDictionaryAsync(state, serverUrl, ct);
        }

        if (hasBoxCount && variables.ValueKind == JsonValueKind.Object)
        {
            ApplyQidiboxSaveVariables(state, variables);
        }

        // Parse individual box_stepper slotN runout_button values
        foreach (JsonProperty prop in statusObj.EnumerateObject())
        {
            if (!prop.Name.StartsWith("box_stepper slot", StringComparison.Ordinal))
            {
                continue;
            }

            // Extract slot index from "box_stepper slotN"
            if (!int.TryParse(prop.Name.AsSpan("box_stepper slot".Length), out int slotIdx))
            {
                continue;
            }

            int numSlots = state.MmuNumGates > 0 ? state.MmuNumGates : 4;
            if (slotIdx < 0 || slotIdx >= numSlots)
            {
                continue;
            }

            EnsureSlotArrays(state, numSlots);

            // runout_button: 0 = filament present, 1 = no filament, null = slot inactive
            if (prop.Value.TryGetProperty("runout_button", out JsonElement runoutElem))
            {
                if (runoutElem.ValueKind == JsonValueKind.Number)
                {
                    int runout = runoutElem.GetInt32();
                    state.MmuGateStatus![slotIdx] = runout == 0 ? 1 : 0; // 1=Available, 0=Empty
                }
                else if (runoutElem.ValueKind == JsonValueKind.Null)
                {
                    state.MmuGateStatus![slotIdx] = -1; // Disabled (slot doesn't physically exist)
                }
            }
        }

        if (state.QidiboxDetected)
        {
            // Set filament state based on active tool — only mark dirty when values change
            string newFilamentState = state.MmuActiveTool >= 0 || state.MmuActiveGate == MmuGateBypass ? "Loaded" : "Unloaded";
            if (state.MmuFilamentState != newFilamentState || state.MmuAction != "Idle")
            {
                state.MmuFilamentState = newFilamentState;
                state.MmuAction = "Idle";
                state.MmuDirty = true;
            }

            _logger.LogDebug(
                "Qidibox update for printer {PrinterId}: BoxCount={BoxCount}, ActiveTool={Tool}, Slots={Slots}",
                printerId,
                state.QidiboxBoxCount,
                state.MmuActiveTool,
                state.MmuNumGates);
        }
    }

    /// <summary>Happy Hare's TOOL_GATE_BYPASS sentinel, reused for the Qidi external spool holder ("Rack").</summary>
    internal const int MmuGateBypass = -2;

    /// <summary>Qidi firmware addresses the external spool holder ("Rack") as <c>slot16</c>; it is never an MMU gate.</summary>
    internal const int QidiboxRackSlot = 16;

    /// <summary>
    /// Applies Qidibox <c>save_variables</c> to MMU state. Box slots map to gates 0..numGates-1; the Rack
    /// (<c>slot16</c>) is reported only as an active bypass (<see cref="MmuGateBypass"/>) and never as a gate.
    /// </summary>
    internal static void ApplyQidiboxSaveVariables(PrinterState state, JsonElement variables)
    {
        int prevTool = state.MmuActiveTool;
        int prevGate = state.MmuActiveGate;
        bool prevBypass = state.MmuHasBypass;
        int prevNumGates = state.MmuNumGates;
        string?[]? prevMaterial = (string?[]?)state.MmuGateMaterial?.Clone();
        string?[]? prevColor = (string?[]?)state.MmuGateColor?.Clone();
        string? prevBypassMaterial = state.MmuBypassMaterial;
        string? prevBypassColor = state.MmuBypassColor;
        string? prevBypassFilamentName = state.MmuBypassFilamentName;

        if (variables.TryGetProperty("box_count", out JsonElement boxCountElem) &&
            boxCountElem.ValueKind == JsonValueKind.Number)
        {
            int boxCount = boxCountElem.GetInt32();
            if (boxCount > 0)
            {
                state.QidiboxBoxCount = boxCount;
                state.MmuNumGates = boxCount * 4;
            }
        }

        int numSlots = state.MmuNumGates > 0 ? state.MmuNumGates : 4;

        if (variables.TryGetProperty($"filament_slot{QidiboxRackSlot}", out _))
        {
            state.MmuHasBypass = true;
        }

        // last_load_slot: "slotN" (box gate), "slot16" (Rack), "slot-1" (nothing loaded)
        if (variables.TryGetProperty("last_load_slot", out JsonElement lastSlotElem) &&
            lastSlotElem.ValueKind == JsonValueKind.String)
        {
            string? lastSlot = lastSlotElem.GetString();
            if (lastSlot is not null && lastSlot.StartsWith("slot", StringComparison.Ordinal) && int.TryParse(lastSlot.AsSpan(4), out int slotIndex))
            {
                if (slotIndex == QidiboxRackSlot)
                {
                    state.MmuHasBypass = true;
                    state.MmuActiveTool = MmuGateBypass;
                    state.MmuActiveGate = MmuGateBypass;
                }
                else if (slotIndex >= 0 && slotIndex < numSlots)
                {
                    state.MmuActiveTool = slotIndex;
                    state.MmuActiveGate = slotIndex;
                }
                else
                {
                    state.MmuActiveTool = -1;
                    state.MmuActiveGate = -1;
                }
            }
        }

        EnsureSlotArrays(state, numSlots);

        // The Rack is not a gate but carries its own live type/color, resolved like gate slots.
        if (variables.TryGetProperty($"filament_slot{QidiboxRackSlot}", out JsonElement rackTypeElem) &&
            rackTypeElem.ValueKind == JsonValueKind.Number)
        {
            int rackType = rackTypeElem.GetInt32();
            string rackName = state.QidiboxFilamentDict.TryGetValue(rackType, out string? rackFilName)
                ? rackFilName
                : $"Type {rackType}";
            state.MmuBypassMaterial = rackName;
            state.MmuBypassFilamentName = rackName;
        }

        if (variables.TryGetProperty($"color_slot{QidiboxRackSlot}", out JsonElement rackColorElem) &&
            rackColorElem.ValueKind == JsonValueKind.Number)
        {
            state.MmuBypassColor = state.QidiboxColorDict.TryGetValue(rackColorElem.GetInt32(), out string? rackColorHex)
                ? rackColorHex
                : "#808080";
        }

        for (int i = 0; i < numSlots; i++)
        {
            if (variables.TryGetProperty($"filament_slot{i}", out JsonElement filTypeElem) &&
                filTypeElem.ValueKind == JsonValueKind.Number)
            {
                int filType = filTypeElem.GetInt32();
                if (state.QidiboxFilamentDict.TryGetValue(filType, out string? filName))
                {
                    state.MmuGateMaterial![i] = filName;
                    state.MmuGateFilamentName![i] = filName;
                }
                else
                {
                    state.MmuGateMaterial![i] = $"Type {filType}";
                    state.MmuGateFilamentName![i] = $"Type {filType}";
                }
            }

            if (variables.TryGetProperty($"color_slot{i}", out JsonElement colorElem) &&
                colorElem.ValueKind == JsonValueKind.Number)
            {
                int colorIdx = colorElem.GetInt32();
                state.MmuGateColor![i] = state.QidiboxColorDict.TryGetValue(colorIdx, out string? colorHex)
                    ? colorHex
                    : "#808080";
            }
        }

        // The cached MmuStatusDto must be rebuilt when slot telemetry changes even if
        // the Loaded/Unloaded filament state does not (e.g. slot1 -> Rack).
        if (prevTool != state.MmuActiveTool ||
            prevGate != state.MmuActiveGate ||
            prevBypass != state.MmuHasBypass ||
            prevNumGates != state.MmuNumGates ||
            !SequenceEqualOrBothNull(prevMaterial, state.MmuGateMaterial) ||
            !SequenceEqualOrBothNull(prevColor, state.MmuGateColor) ||
            prevBypassMaterial != state.MmuBypassMaterial ||
            prevBypassColor != state.MmuBypassColor ||
            prevBypassFilamentName != state.MmuBypassFilamentName)
        {
            state.MmuDirty = true;
        }
    }

    private static bool SequenceEqualOrBothNull(string?[]? a, string?[]? b) =>
        a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    /// <summary>
    /// Ensures the slot arrays on PrinterState are initialized to the given size.
    /// Preserves existing data when resizing via Array.Copy.
    /// </summary>
    private static void EnsureSlotArrays(PrinterState state, int numSlots) => state.EnsureMmuGateArrays(numSlots);

    /// <summary>
    /// Applies ZMOD IFS (Flashforge AD5X) live gate telemetry from <c>zmod_ifs</c> / <c>zmod_color</c>.
    /// </summary>
    private void HandleZmodIfsUpdates(Guid printerId, PrinterState state, JsonElement statusObj)
    {
        bool wasDetected = state.ZmodIfsDetected;
        if (!ZmodIfsStatusParser.Apply(state, statusObj))
        {
            return;
        }

        if (!wasDetected)
        {
            _logger.LogInformation(
                "ZMOD IFS detected on printer {PrinterId}: {GateCount} gates",
                printerId,
                state.MmuNumGates);
        }

        if (state.TryGetStableZmodGateCount(ZmodIfsStatusParser.ReportedGateCount(statusObj), out int liveGateCount))
        {
            _ = Task.Run(() => GrowPersistedMmuGatesAsync(printerId, liveGateCount));
        }

        _logger.LogDebug(
            "ZMOD IFS update for printer {PrinterId}: active gate {ActiveGate}, filament {FilamentState}",
            printerId,
            state.MmuActiveGate,
            state.MmuFilamentState);
    }

    /// <summary>
    /// Grows persisted MMU gate rows to the stable live-reported ZMOD port count (issue #3390).
    /// Runs at most once per connection; the ensure call is additive and idempotent.
    /// </summary>
    internal async Task GrowPersistedMmuGatesAsync(Guid printerId, int liveGateCount)
    {
        try
        {
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            IPrintersService printers = scope.ServiceProvider.GetRequiredService<IPrintersService>();
            CommandResult result = await printers
                .EnsureMmuToolheadsAsync(printerId, liveGateCount, CancellationToken.None)
                .ConfigureAwait(false);
            _logger.LogInformation(
                "ZMOD IFS gate growth for printer {PrinterId} to {GateCount} gate(s): {Success} {Message}",
                printerId,
                liveGateCount,
                result.Success,
                result.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ZMOD IFS gate growth failed for printer {PrinterId}", printerId);
        }
    }

    // ── AFC (BoxTurtle / NightOwl / QuattroBox) handling ──

    /// <summary>
    /// Detects and handles AFC Klipper add-on updates from Moonraker.
    /// AFC (Armored Turtle Filament Changer) uses the "AFC" Moonraker object with lanes
    /// and per-lane "AFC_stepper &lt;name&gt;" objects for individual lane status.
    /// Supports BoxTurtle, NightOwl, and QuattroBox unit types.
    /// </summary>
    private void HandleAfcUpdates(
        Guid printerId,
        PrinterState state,
        JsonElement statusObj)
    {
        // Detect AFC by presence of "AFC" key in status
        bool hasAfcObject = statusObj.TryGetProperty("AFC", out JsonElement afcElem);

        // Also detect via AFC_stepper objects (per-lane status)
        // Skip scanning if we already know this printer has no AFC
        bool hasAfcSteppers = false;
        if (!state.AfcDetected)
        {
            hasAfcSteppers = statusObj.EnumerateObject()
                .Any(prop => prop.Name.StartsWith("AFC_stepper ", StringComparison.Ordinal));
        }

        if (!hasAfcObject && !hasAfcSteppers && !state.AfcDetected)
        {
            return;
        }

        // Mark AFC as detected (and set MMU type)
        if (!state.AfcDetected && (hasAfcObject || hasAfcSteppers))
        {
            state.AfcDetected = true;
            state.MmuDetected = true;
            state.MmuEnabled = true;
            state.MmuType = MmuProtocol.Afc;
            state.MmuDirty = true;
            _logger.LogInformation(
                "AFC filament changer detected for printer {PrinterId}",
                printerId);
        }

        // Parse top-level AFC object if present
        if (hasAfcObject && afcElem.ValueKind == JsonValueKind.Object)
        {
            // current_state: Idle, Loading, Unloading, Error, Ejecting, Moving, Restoring, Initialized
            if (afcElem.TryGetProperty("current_state", out JsonElement currentStateElem) &&
                currentStateElem.ValueKind == JsonValueKind.String)
            {
                state.AfcCurrentState = currentStateElem.GetString();
                state.MmuAction = state.AfcCurrentState;
            }

            // current_load: name of currently loaded lane, or null/empty
            if (afcElem.TryGetProperty("current_load", out JsonElement currentLoadElem))
            {
                if (currentLoadElem.ValueKind == JsonValueKind.String)
                {
                    string? loadedLane = currentLoadElem.GetString();
                    state.AfcCurrentLoad = string.IsNullOrEmpty(loadedLane) ? null : loadedLane;
                }
                else if (currentLoadElem.ValueKind == JsonValueKind.Null)
                {
                    state.AfcCurrentLoad = null;
                }
            }

            // error_state: boolean
            if (afcElem.TryGetProperty("error_state", out JsonElement errorStateElem))
            {
                state.AfcErrorState = errorStateElem.ValueKind == JsonValueKind.True;
            }

            // bypass_state: boolean
            if (afcElem.TryGetProperty("bypass_state", out JsonElement bypassStateElem))
            {
                state.AfcBypassState = bypassStateElem.ValueKind == JsonValueKind.True;
                state.MmuHasBypass = true; // AFC supports bypass
            }

            // lanes: array of lane name strings — establishes lane ordering
            if (afcElem.TryGetProperty("lanes", out JsonElement lanesElem) &&
                lanesElem.ValueKind == JsonValueKind.Array)
            {
                List<string> laneNames = [];
                foreach (JsonElement lane in lanesElem.EnumerateArray().Where(lane => lane.ValueKind == JsonValueKind.String))
                {
                    string? name = lane.GetString();
                    if (!string.IsNullOrEmpty(name))
                    {
                        laneNames.Add(name);
                    }
                }

                if (laneNames.Count > 0)
                {
                    state.AfcLaneNames = laneNames;
                    state.MmuNumGates = laneNames.Count;
                    EnsureSlotArrays(state, laneNames.Count);
                }
            }
        }

        // Parse individual AFC_stepper lane objects for per-lane status
        foreach (JsonProperty prop in statusObj.EnumerateObject())
        {
            if (!prop.Name.StartsWith("AFC_stepper ", StringComparison.Ordinal))
            {
                continue;
            }

            // Extract lane name from "AFC_stepper <name>"
            string laneName = prop.Name["AFC_stepper ".Length..];
            if (string.IsNullOrEmpty(laneName))
            {
                continue;
            }

            // Find the lane index — add to list if not yet known
            int laneIndex = state.AfcLaneNames.IndexOf(laneName);
            if (laneIndex < 0)
            {
                // Lane not in the lanes list yet — append it
                state.AfcLaneNames.Add(laneName);
                laneIndex = state.AfcLaneNames.Count - 1;
                state.MmuNumGates = state.AfcLaneNames.Count;
            }

            int numLanes = state.AfcLaneNames.Count;
            EnsureSlotArrays(state, numLanes);

            JsonElement laneObj = prop.Value;
            if (laneObj.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            // material: filament type (e.g., "PLA", "PETG")
            if (laneObj.TryGetProperty("material", out JsonElement materialElem) &&
                materialElem.ValueKind == JsonValueKind.String)
            {
                string? material = materialElem.GetString();
                state.MmuGateMaterial![laneIndex] = material ?? string.Empty;
                state.MmuGateFilamentName![laneIndex] = material ?? string.Empty;
            }

            // color: filament color hex string
            if (laneObj.TryGetProperty("color", out JsonElement colorElem) &&
                colorElem.ValueKind == JsonValueKind.String)
            {
                string? color = colorElem.GetString();
                state.MmuGateColor![laneIndex] = color ?? string.Empty;
            }

            // spool_id: Spoolman spool ID
            if (laneObj.TryGetProperty("spool_id", out JsonElement spoolIdElem))
            {
                if (spoolIdElem.ValueKind == JsonValueKind.Number)
                {
                    state.MmuGateSpoolId![laneIndex] = spoolIdElem.GetInt32();
                }
                else if (spoolIdElem.ValueKind == JsonValueKind.String &&
                         int.TryParse(spoolIdElem.GetString(), out int spoolId))
                {
                    state.MmuGateSpoolId![laneIndex] = spoolId;
                }
            }

            // Determine gate status from load state flags:
            // load_state — filament loaded to extruder
            // prep_state — filament prepped/present at hub
            // loaded_to_hub — filament loaded to hub
            bool filamentPresent =
                (laneObj.TryGetProperty("load_state", out JsonElement loadStateElem) &&
                 loadStateElem.ValueKind == JsonValueKind.True) ||
                (laneObj.TryGetProperty("prep_state", out JsonElement prepStateElem) &&
                 prepStateElem.ValueKind == JsonValueKind.True) ||
                (laneObj.TryGetProperty("loaded_to_hub", out JsonElement hubLoadElem) &&
                 hubLoadElem.ValueKind == JsonValueKind.True);

            // Gate status: 1=Available, 0=Empty
            state.MmuGateStatus![laneIndex] = filamentPresent ? 1 : 0;
        }

        // Update active tool/gate based on currently loaded lane
        if (state.AfcDetected)
        {
            if (!string.IsNullOrEmpty(state.AfcCurrentLoad))
            {
                int loadedIndex = state.AfcLaneNames.IndexOf(state.AfcCurrentLoad);
                if (loadedIndex >= 0)
                {
                    state.MmuActiveTool = loadedIndex;
                    state.MmuActiveGate = loadedIndex;
                }

                state.MmuFilamentState = "Loaded";
            }
            else
            {
                state.MmuActiveTool = -1;
                state.MmuActiveGate = 0;
                state.MmuFilamentState = "Unloaded";
            }

            // Map AFC states to action label
            state.MmuAction = state.AfcCurrentState ?? "Idle";

            // Is-homed: AFC doesn't have a homing concept; if Initialized or Idle, treat as homed
            state.MmuIsHomed = state.AfcCurrentState is "Idle" or "Initialized" or "Loading" or "Unloading";
            state.MmuDirty = true;

            _logger.LogDebug(
                "AFC update for printer {PrinterId}: State={State}, CurrentLoad={Load}, Lanes={Lanes}, Error={Error}",
                printerId,
                state.AfcCurrentState,
                state.AfcCurrentLoad,
                state.MmuNumGates,
                state.AfcErrorState);
        }
    }

    /// <summary>
    /// Fetches and parses the Qidibox filament/color dictionary from the printer's
    /// officiall_filas_list.cfg configuration file via Moonraker HTTP API.
    /// </summary>
    private async Task FetchQidiboxDictionaryAsync(PrinterState state, string serverUrl, CancellationToken ct)
    {
        // Backoff: skip if we've failed recently and retry window hasn't elapsed
        if (state.QidiboxDictFetchAttempts > 0 && DateTime.UtcNow < state.QidiboxDictRetryAfter)
        {
            return;
        }

        const int maxAttempts = 5;
        if (state.QidiboxDictFetchAttempts >= maxAttempts)
        {
            // Give up permanently after max retries
            state.QidiboxDictFetched = true;
            return;
        }

        try
        {
            string normalized = serverUrl.TrimEnd('/');
            string dictUrl = $"{normalized}/server/files/config/officiall_filas_list.cfg";

            using HttpClient httpClient = _httpClientFactory.CreateClient();
            httpClient.Timeout = TimeSpan.FromSeconds(10);
            string content = await httpClient.GetStringAsync(dictUrl, ct);

            // Parse [colordict] section: index = #hexcolor
            ParseIniSection(content, "colordict", state.QidiboxColorDict);

            // Parse [filaN] sections: sections like [fila1], [fila41] with "filament = PETG"
            ParseFilamentSections(content, state.QidiboxFilamentDict);

            state.QidiboxDictFetched = true;
            state.QidiboxDictFetchAttempts = 0;
            _logger.LogInformation(
                "Fetched Qidibox dictionary: {ColorCount} colors, {FilamentCount} filaments",
                state.QidiboxColorDict.Count,
                state.QidiboxFilamentDict.Count);
        }
        catch (Exception ex)
        {
            state.QidiboxDictFetchAttempts++;
            int delaySec = (int)Math.Pow(2, state.QidiboxDictFetchAttempts) * 5; // 10s, 20s, 40s, 80s, 160s
            state.QidiboxDictRetryAfter = DateTime.UtcNow.AddSeconds(delaySec);

            _logger.LogWarning(
                ex,
                "Failed to fetch Qidibox filament dictionary (attempt {Attempt}/{Max}). Retrying in {Delay}s.",
                state.QidiboxDictFetchAttempts,
                maxAttempts,
                delaySec);
        }
    }

    /// <summary>
    /// Parses an INI-style [section] into a dictionary of int → string values.
    /// Used for [colordict] in officiall_filas_list.cfg.
    /// </summary>
    private static void ParseIniSection(string content, string sectionName, Dictionary<int, string> result)
    {
        result.Clear();
        string sectionHeader = $"[{sectionName}]";
        bool inSection = false;

        foreach (string line in content.Split('\n').Select(rawLine => rawLine.Trim()))
        {
            if (line.StartsWith('['))
            {
                inSection = string.Equals(line, sectionHeader, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (string.IsNullOrEmpty(line) || line[0] is '#' or ';')
            {
                continue;
            }

            if (inSection)
            {
                int eqPos = line.IndexOf('=');
                if (eqPos > 0)
                {
                    string key = line[..eqPos].Trim();
                    string value = line[(eqPos + 1)..].Trim();
                    if (int.TryParse(key, out int index) && !string.IsNullOrEmpty(value))
                    {
                        result[index] = value;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Parses [filaN] sections from officiall_filas_list.cfg to build a filament type dictionary.
    /// Each [filaN] section contains "filament = MaterialName".
    /// </summary>
    private static void ParseFilamentSections(string content, Dictionary<int, string> result)
    {
        result.Clear();
        int currentFilaIndex = -1;

        foreach (string line in content.Split('\n').Select(rawLine => rawLine.Trim()))
        {
            if (line.StartsWith('['))
            {
                currentFilaIndex = -1;
                if (line.StartsWith("[fila", StringComparison.OrdinalIgnoreCase) && line.EndsWith(']'))
                {
                    string numStr = line[5..^1]; // Extract number between "[fila" and "]"
                    if (int.TryParse(numStr, out int idx))
                    {
                        currentFilaIndex = idx;
                    }
                }

                continue;
            }

            if (string.IsNullOrEmpty(line) || line[0] is '#' or ';')
            {
                continue;
            }

            if (currentFilaIndex >= 0)
            {
                int eqPos = line.IndexOf('=');
                if (eqPos > 0)
                {
                    string key = line[..eqPos].Trim();
                    string value = line[(eqPos + 1)..].Trim();
                    if (string.Equals(key, "filament", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(value))
                    {
                        result[currentFilaIndex] = value;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Handles print state, progress, and job name updates from multiple sources.
    /// Prioritizes print_stats over webhooks state, updates persistent state, and emits a state update event.
    /// </summary>
    /// <param name="printerId">The ID of the printer.</param>
    /// <param name="state">The persistent printer state to update.</param>
    /// <param name="statusObj">The complete status JSON element containing display_status, print_stats, and webhooks.</param>
    /// <param name="serverUrl">The Moonraker server URL used for file metadata requests.</param>
    /// <param name="credential">The printer credential used for authenticated metadata requests.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task HandleStateUpdateAsync(
        Guid printerId,
        PrinterState state,
        JsonElement statusObj,
        string serverUrl,
        PrinterCredential? credential,
        CancellationToken ct)
    {
        string? stateValue = null;
        double? progress = null;
        string? jobName = null;
        double? startTime = null;

        // Display status (progress)
        if (statusObj.TryGetProperty("display_status", out JsonElement ds) &&
            ds.TryGetProperty("progress", out JsonElement prog))
        {
            try
            {
                double pv = prog.GetDouble();
                progress = pv > 1 ? pv : pv * 100.0;
            }
            catch
            {
            }
        }

        // Print stats (state, filename, print_duration)
        string? printStatsState = null;
        if (statusObj.TryGetProperty("print_stats", out JsonElement ps))
        {
            if (ps.TryGetProperty("state", out JsonElement st) && st.ValueKind == JsonValueKind.String)
            {
                printStatsState = st.GetString();
            }

            if (ps.TryGetProperty("state", out _))
            {
                state.RawActivityState = _klippyReadyState.TryGetValue(printerId, out bool ready) && ready &&
                    !string.IsNullOrWhiteSpace(printStatsState) ? printStatsState : null;
            }

            if (ps.TryGetProperty("filename", out JsonElement fn) && fn.ValueKind == JsonValueKind.String)
            {
                jobName = fn.GetString();
            }

            if (ps.TryGetProperty("print_duration", out JsonElement pd) && pd.ValueKind == JsonValueKind.Number)
            {
                try
                {
                    state.PrintDuration = pd.GetDouble();
                }
                catch
                {
                }
            }

            if (ps.TryGetProperty("start_time", out JsonElement startNode) &&
                startNode.ValueKind == JsonValueKind.Number &&
                startNode.TryGetDouble(out double startTimeValue) &&
                double.IsFinite(startTimeValue))
            {
                startTime = startTimeValue;
            }

            ResetLayerReadbacksForNewJob(state, printStatsState, jobName, startTime);
            TrackActiveJobTotalDuration(state, printStatsState, jobName, startTime, MoonrakerJobTelemetry.ReadTotalDurationSeconds(ps));

            if (ps.TryGetProperty("info", out JsonElement info))
            {
                if (info.ValueKind == JsonValueKind.Object)
                {
                    int? currentLayer = state.CurrentLayer;
                    int? totalLayers = state.TotalLayers;
                    if (info.TryGetProperty("current_layer", out JsonElement currentLayerNode))
                    {
                        currentLayer = TryReadLayerCounter(currentLayerNode);
                    }

                    if (info.TryGetProperty("total_layer", out JsonElement totalLayersNode))
                    {
                        totalLayers = TryReadLayerCounter(totalLayersNode);
                    }

                    if (currentLayer.HasValue &&
                        totalLayers is > 0 &&
                        currentLayer.Value <= totalLayers.Value)
                    {
                        state.CurrentLayer = currentLayer;
                        state.TotalLayers = totalLayers;
                    }
                    else
                    {
                        state.CurrentLayer = null;
                        state.TotalLayers = null;
                    }
                }
                else
                {
                    state.CurrentLayer = null;
                    state.TotalLayers = null;
                }
            }
        }

        // Webhooks state (Klipper system state)
        string? webhooksState = null;
        if (statusObj.TryGetProperty("webhooks", out JsonElement wh) &&
            wh.TryGetProperty("state", out JsonElement ws) && ws.ValueKind == JsonValueKind.String)
        {
            webhooksState = ws.GetString();
        }

        // A non-ready Klippy system state supersedes the active print state. For example,
        // M112 reports print_stats=error alongside webhooks=shutdown; the printer is in
        // firmware shutdown and must expose the restart path rather than a generic job error.
        if (!string.IsNullOrEmpty(webhooksState) &&
            !string.Equals(webhooksState, "ready", StringComparison.OrdinalIgnoreCase))
        {
            state.RawActivityState = null;
            stateValue = webhooksState;
        }
        else if (!string.IsNullOrEmpty(printStatsState))
        {
            stateValue = printStatsState;
        }
        else if (!string.IsNullOrEmpty(webhooksState))
        {
            stateValue = webhooksState;
        }

        // Progress and duration deltas omit the unchanged print state.
        string? effectiveState = stateValue ?? state.State;
        bool isActiveJob = string.Equals(effectiveState, "printing", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(effectiveState, "paused", StringComparison.OrdinalIgnoreCase);
        string? activeJobName = jobName ?? state.JobName;
        if (!isActiveJob)
        {
            state.ThumbnailCacheIdentity = null;
            state.ThumbnailJobStartTime = null;
            state.ThumbnailFileSize = null;
            state.ThumbnailFileModified = null;
            state.ThumbnailFileMetadataFetchedAtUtc = DateTime.MinValue;
            state.ThumbnailUrl = null;
        }
        else
        {
            bool jobChanged = jobName is not null &&
                !string.Equals(jobName, state.JobName, StringComparison.Ordinal);
            bool startChanged = startTime.HasValue &&
                state.ThumbnailJobStartTime.HasValue &&
                Math.Abs(startTime.Value - state.ThumbnailJobStartTime.Value) > 0.5;
            if (jobChanged || startChanged)
            {
                if (jobChanged && !string.IsNullOrWhiteSpace(state.JobName))
                {
                    state.ThumbnailJobStartTime = null;
                }

                state.ThumbnailFileSize = null;
                state.ThumbnailFileModified = null;
                state.ThumbnailFileMetadataFetchedAtUtc = DateTime.MinValue;
                state.ThumbnailUrl = null;
            }

            if (startTime.HasValue)
            {
                state.ThumbnailJobStartTime = startTime;
            }

            if (!string.IsNullOrWhiteSpace(activeJobName) &&
                DateTime.UtcNow - state.ThumbnailFileMetadataFetchedAtUtc >= TimeSpan.FromSeconds(30))
            {
                // Metadata supplies the file identity and thumbnail path; throttle this extra request per printer.
                await RefreshThumbnailFileMetadataAsync(state, serverUrl, activeJobName, credential, ct);
            }

            state.ThumbnailCacheIdentity = MoonrakerThumbnailCacheIdentity.Create(
                state.ThumbnailJobStartTime,
                state.ThumbnailFileSize,
                state.ThumbnailFileModified);
        }

        // Detect state transitions for job completion synchronization
        string? previousState = state.State;
        string? previousJobName = state.JobName;
        bool stateChanged = stateValue != null && stateValue != previousState;
#pragma warning disable S1244 // Explicit tolerance is appropriate for progress telemetry.
        bool progressChanged = state.Progress is null || progress is null
            ? state.Progress != progress
            : Math.Abs(state.Progress.Value - progress.Value) > 0.01;
#pragma warning restore S1244

        if (stateValue != null)
        {
            state.State = stateValue;
        }

        if (progress.HasValue)
        {
            state.Progress = progress;
        }

        if (jobName != null)
        {
            state.JobName = jobName;
        }

        // Print state transitions are when the active spool most likely changed
        if (stateChanged)
        {
            InvalidateSpoolInfoCache(printerId);
        }

        // Check for print completion/failure transitions and sync job status
        if (stateChanged && previousState != null)
        {
            await CheckAndSyncJobCompletionAsync(
                printerId,
                previousState,
                stateValue!,
                previousJobName,
                ct);
        }

        await _coverageBroadcaster
            .BroadcastJobProgressIfChangedAsync(printerId, progressChanged, ct)
            .ConfigureAwait(false);
    }

    private async Task RefreshThumbnailFileMetadataAsync(
        PrinterState state,
        string serverUrl,
        string jobName,
        PrinterCredential? credential,
        CancellationToken ct)
    {
        state.ThumbnailFileMetadataFetchedAtUtc = DateTime.UtcNow;

        // This optional refresh runs inline with the printer's WebSocket receive loop.
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            Uri baseUri = new(serverUrl);
            Uri metadataUri = new(
                baseUri,
                $"server/files/metadata?filename={Uri.EscapeDataString(jobName)}");
            using HttpClient client = _httpClientFactory.CreateClient();
            using HttpRequestMessage request = new(HttpMethod.Get, metadataUri);
            if (!string.IsNullOrWhiteSpace(credential?.ApiKey))
            {
                request.Headers.Add("X-Api-Key", credential.ApiKey);
            }

            using HttpResponseMessage response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (!document.RootElement.TryGetProperty("result", out JsonElement result) ||
                result.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            (state.ThumbnailUrl, state.ThumbnailFileSize, state.ThumbnailFileModified) =
                MoonrakerThumbnailCacheIdentity.ReadFileMetadata(serverUrl, result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            _logger.LogDebug("Current-job thumbnail metadata refresh timed out.");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not refresh current-job thumbnail identity for {JobName}", jobName);
        }
    }

    /// <summary>
    /// Emits a consolidated printer status update containing all accumulated state.
    /// Includes position, temperatures, state, progress, homed axes, and spool information.
    /// Broadcasts via SignalR "printerupdated" event with IsOnline based on actual Klippy ready state.
    /// </summary>
    /// <param name="printerId">The ID of the printer.</param>
    /// <param name="state">The persistent printer state containing all accumulated values.</param>
    /// <param name="spoolInfo">Optional spool information from Spoolman service.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task EmitConsolidatedStatusAsync(Guid printerId, PrinterState state, PrinterSpoolInfoDto? spoolInfo, CancellationToken ct)
    {
        try
        {
            // Reaching this path means Moonraker delivered a live object update. Klippy may
            // be shut down or disconnected while the Moonraker host remains reachable.
            const bool isOnline = true;
            _connectionHealth.GetValueOrDefault(printerId)?.ObserveOnlineStatus();

            // Complete sensor snapshot (issue #3407): sensor-only notifications reach clients too.
            IReadOnlyList<PrinterSensorDto> sensors = state.Sensors.Snapshot();
            DateTime? hotendObservedAtUtc = PrinterSensorNormalizer.MeasurementTime(sensors, state.ActiveExtruderId, state.HotendTemp);
            DateTime? bedObservedAtUtc = PrinterSensorNormalizer.MeasurementTime(sensors, MoonrakerSensorMapper.HeaterBed, state.BedTemp);
            (double? speedFactor, double? flowFactor) = state.ReadRuntimeFactors();

            // Build MMU status if detected
            MmuStatusDto? mmuStatus = state.BuildMmuStatus();
            PrinterSafetyTelemetryDto safetyTelemetry = new(
                new SafetyScalarTelemetryFactDto(
                    state.HotendTemp,
                    state.HotendTempObservedAtUtc,
                    PrinterSafetyTelemetryDto.DefaultStaleAfterSeconds,
                    $"moonraker:{state.ActiveExtruderId ?? "unknown"}.temperature"),
                new SafetyScalarTelemetryFactDto(
                    state.HotendTarget,
                    state.HotendTargetObservedAtUtc,
                    PrinterSafetyTelemetryDto.DefaultStaleAfterSeconds,
                    $"moonraker:{state.ActiveExtruderId ?? "unknown"}.target"),
                new SafetyAxesTelemetryFactDto(
                    state.HomedAxes?
                        .Where(char.IsAsciiLetter)
                        .Select(axis => char.ToLowerInvariant(axis).ToString())
                        .Distinct(StringComparer.Ordinal)
                        .ToArray(),
                    state.HomedAxesObservedAtUtc,
                    PrinterSafetyTelemetryDto.DefaultStaleAfterSeconds,
                    "moonraker:toolhead.homed_axes"),
                new SafetyVectorTelemetryFactDto(
                    state.CoordinateOriginOffsetMm,
                    state.CoordinateOriginOffsetObservedAtUtc,
                    PrinterSafetyTelemetryDto.DefaultStaleAfterSeconds,
                    "moonraker:gcode_move.homing_origin"));

            // Send consolidated update for offline status and overall state sync
            PrinterStatusUpdate update = new PrinterStatusUpdate(
                printerId,
                isOnline,
                PrinterStateNormalizer.NormalizeState(state.State),
                state.Progress,
                state.JobName,
                ThumbnailUrl: state.ThumbnailUrl,
                CameraStreamUrl: state.CameraStreamUrl,
                X: state.X,
                Y: state.Y,
                Z: state.Z,
                HotendTemp: state.HotendTemp,
                HotendObservedAtUtc: hotendObservedAtUtc,
                BedObservedAtUtc: bedObservedAtUtc,
                BedTemp: state.BedTemp,
                HotendTarget: state.HotendTarget,
                BedTarget: state.BedTarget,
                HomedAxes: state.HomedAxes,
                SpoolInfo: spoolInfo,
                MmuStatus: mmuStatus,
                FileName: PrinterStatusDto.ExtractFileName(state.JobName),
                SafetyTelemetry: safetyTelemetry,
                ThumbnailCacheIdentity: state.ThumbnailCacheIdentity,
                CurrentLayer: state.CurrentLayer,
                TotalLayers: state.TotalLayers,
                FanSpeedPercent: state.FanSpeedPercent,
                LiveZOffsetMm: state.LiveZOffsetMm,
                ActiveExtruderId: state.ActiveExtruderId,
                SpeedFactorPercent: isOnline ? speedFactor : null,
                FlowFactorPercent: isOnline ? flowFactor : null)
            {
                Sensors = sensors,
            };

            _logger.LogDebug("Emitting consolidated status for printer {PrinterId}: IsOnline={IsOnline}, X={StateX}, Y={StateY}, Z={StateZ}, HotendTemp={StateHotendTemp}, HotendTarget={StateHotendTarget}, BedTemp={StateBedTemp}, BedTarget={StateBedTarget}, HomedAxes={StateHomedAxes}", printerId, isOnline, state.X, state.Y, state.Z, state.HotendTemp, state.HotendTarget, state.BedTemp, state.BedTarget, state.HomedAxes);

            // Update cache before broadcasting to clients
            // Calculate estimated time remaining from progress and elapsed print duration
            double? printTimeLeftSeconds = null;
            if (state.Progress is > 0 and < 100 && state.PrintDuration is > 0)
            {
                double progressFraction = state.Progress.Value / 100.0;
                printTimeLeftSeconds = state.PrintDuration.Value * (1.0 - progressFraction) / progressFraction;
            }

            PrinterStatusDto cacheUpdate = new PrinterStatusDto(
                Id: printerId,
                IsOnline: isOnline,
                State: PrinterStateNormalizer.NormalizeState(state.State),
                Progress: state.Progress,
                JobName: state.JobName,
                ThumbnailUrl: state.ThumbnailUrl,
                CameraStreamUrl: state.CameraStreamUrl,
                CameraSnapshotUrl: null,
                X: state.X,
                Y: state.Y,
                Z: state.Z,
                HotendTemp: state.HotendTemp,
                HotendObservedAtUtc: hotendObservedAtUtc,
                BedObservedAtUtc: bedObservedAtUtc,
                BedTemp: state.BedTemp,
                HotendTarget: state.HotendTarget,
                BedTarget: state.BedTarget,
                SpoolInfo: spoolInfo,
                MmuStatus: mmuStatus,
                PrintTimeLeftSeconds: printTimeLeftSeconds,
                HomedAxes: state.HomedAxes,
                SafetyTelemetry: safetyTelemetry,
                ThumbnailCacheIdentity: state.ThumbnailCacheIdentity,
                CurrentLayer: state.CurrentLayer,
                TotalLayers: state.TotalLayers,
                FanSpeedPercent: state.FanSpeedPercent,
                LiveZOffsetMm: state.LiveZOffsetMm,
                ActiveExtruderId: state.ActiveExtruderId,
                SpeedFactorPercent: isOnline ? speedFactor : null,
                FlowFactorPercent: isOnline ? flowFactor : null)
            {
                Sensors = sensors,
            };
            _statusCacheWriter.UpdateStatus(
                cacheUpdate with
                {
                    RawActivityState = _klippyReadyState.TryGetValue(printerId, out bool ready) && ready ? state.RawActivityState : null,
                    ObservationStartedAtUtc = state.ObservationStartedAtUtc,
                    ActiveJobElapsedSeconds = GetActiveJobElapsedSeconds(state),
                }, state.OriginWatermark);

            _logger.LogDebug("[MoonrakerSubscriptionService] Broadcasting printerupdated for {PrinterId} via SignalR", printerId);
            await hub!.Clients.Group(
                    Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printerId))
                .SendAsync("printerupdated", update, ct);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Consolidated status for printer {PrinterId} was cancelled", printerId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to emit consolidated status for printer {PrinterId}", printerId);
        }
    }

    private static int? TryReadLayerCounter(JsonElement value)
    {
        return value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int layer) &&
            layer >= 0
                ? layer
                : null;
    }

    internal static void ResetLayerReadbacksForNewJob(
        PrinterState state,
        string? incomingState,
        string? incomingJobName,
        double? incomingStartTime)
    {
        bool wasActiveJob =
            string.Equals(state.State, "printing", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(state.State, "paused", StringComparison.OrdinalIgnoreCase);
        bool isActiveJob =
            string.Equals(incomingState, "printing", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(incomingState, "paused", StringComparison.OrdinalIgnoreCase);
        bool jobNameChanged =
            !string.IsNullOrWhiteSpace(incomingJobName) &&
            !string.IsNullOrWhiteSpace(state.JobName) &&
            !string.Equals(incomingJobName, state.JobName, StringComparison.Ordinal);
        bool jobStartChanged =
            incomingStartTime.HasValue &&
            state.ThumbnailJobStartTime.HasValue &&
            Math.Abs(incomingStartTime.Value - state.ThumbnailJobStartTime.Value) > 0.5;

        if (jobNameChanged || jobStartChanged || (isActiveJob && !wasActiveJob))
        {
            state.ResetPrintObjects();
            state.CurrentLayer = null;
            state.TotalLayers = null;
        }
    }

    /// <summary>
    /// Keeps the last verified <c>print_stats.total_duration</c> paired with the observation that
    /// carried it, clearing it when the job ends or changes so it can never date a different job.
    /// </summary>
    internal static void TrackActiveJobTotalDuration(
        PrinterState state,
        string? incomingState,
        string? incomingJobName,
        double? incomingStartTime,
        double? incomingTotalDurationSeconds)
    {
        bool stateEndsJob =
            incomingState is not null &&
            !string.Equals(incomingState, "printing", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(incomingState, "paused", StringComparison.OrdinalIgnoreCase);
        bool jobNameChanged =
            !string.IsNullOrWhiteSpace(incomingJobName) &&
            !string.Equals(incomingJobName, state.JobName, StringComparison.Ordinal);
        bool jobStartChanged =
            incomingStartTime.HasValue &&
            state.ThumbnailJobStartTime.HasValue &&
            Math.Abs(incomingStartTime.Value - state.ThumbnailJobStartTime.Value) > 0.5;

        if (stateEndsJob || jobNameChanged || jobStartChanged)
        {
            state.ActiveJobTotalDurationSeconds = null;
            state.ActiveJobTotalDurationObservedAtUtc = null;
        }

        if (!stateEndsJob && incomingTotalDurationSeconds.HasValue && state.ObservationStartedAtUtc.HasValue)
        {
            state.ActiveJobTotalDurationSeconds = incomingTotalDurationSeconds;
            state.ActiveJobTotalDurationObservedAtUtc = state.ObservationStartedAtUtc;
        }
    }

    /// <summary>
    /// Projects the stored total duration onto the current observation. total_duration advances at
    /// wall-clock rate, so the implied job start (observed-at minus duration) is unchanged.
    /// </summary>
    internal static double? GetActiveJobElapsedSeconds(PrinterState state)
    {
        bool isActiveJob =
            string.Equals(state.State, "printing", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(state.State, "paused", StringComparison.OrdinalIgnoreCase);
        if (!isActiveJob ||
            state.ActiveJobTotalDurationSeconds is not { } duration ||
            state.ActiveJobTotalDurationObservedAtUtc is not { } observedAt ||
            state.ObservationStartedAtUtc is not { } now ||
            now < observedAt)
        {
            return null;
        }

        return duration + (now - observedAt).TotalSeconds;
    }

    /// <summary>
    /// Sends an offline status update for a printer.
    /// Broadcasts via SignalR "printerupdated" event with IsOnline=false.
    /// </summary>
    /// <param name="printerId">The ID of the printer.</param>
    /// <param name="printerName">The name used for connection diagnostics.</param>
    /// <param name="reason">Why the backend confirmed the printer offline.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task SendOfflineStatusAsync(Guid printerId, string printerName, string reason, CancellationToken ct)
    {
        DateTime? lastDisconnectedUtc = GetOrCreateHealth(printerId, printerName).RecordOfflineTransition(reason);
        try
        {
            if (hub == null)
            {
                _logger.LogError("Hub context is null, cannot send offline status for printer {PrinterId}", printerId);
                return;
            }

            PrinterStatusUpdate offlineUpdate = new(
                printerId,
                false, // IsOnline
                PrinterStateNormalizer.NormalizeState("Offline"),
                null, null, null, null,
                null, null, null,
                null, null, null, null,
                HomedAxes: null,
                SpoolInfo: null,
                LastDisconnectedUtc: lastDisconnectedUtc);

            // Update cache before broadcasting to clients
            _statusCacheWriter.UpdateStatus(offlineUpdate.ToStatusDto(), originWatermark: null);

            IReadOnlyList<PrinterSensorDto>? offlineSensors = TakeUnavailableSensorSnapshot(printerId);
            if (offlineSensors is not null)
            {
                offlineUpdate = offlineUpdate with { Sensors = offlineSensors };
            }

            _logger.LogInformation("[MoonrakerSubscriptionService] Broadcasting printerupdated (offline) for {PrinterId} via SignalR", printerId);
            await hub.Clients.Group(
                    Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printerId))
                .SendAsync("printerupdated", offlineUpdate, ct);
            _logger.LogDebug("Sent offline status for printer {PrinterId}", printerId);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Offline status update for printer {PrinterId} was cancelled", printerId);
        }
        catch (Exception sendEx)
        {
            _logger.LogError(sendEx, "Failed to send offline status for printer {PrinterId}: {SendExMessage}", printerId, sendEx.Message);
        }
    }

    /// <summary>
    /// Sends a shutdown status update for a printer when Klippy shuts down.
    /// Broadcasts via SignalR "printerupdated" event with State="Shutdown" while keeping
    /// the Moonraker host online so recovery controls remain available.
    /// </summary>
    /// <param name="printerId">The ID of the printer.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task SendShutdownStatusAsync(Guid printerId, CancellationToken ct)
    {
        try
        {
            if (hub == null)
            {
                _logger.LogError("Hub context is null, cannot send shutdown status for printer {PrinterId}", printerId);
                return;
            }

            PrinterStatusUpdate shutdownUpdate = new(
                printerId,
                true, // Moonraker is reachable even though Klippy is shut down.
                PrinterStateNormalizer.NormalizeState("Shutdown"),
                null, null, null, null,
                null, null, null,
                null, null, null, null,
                HomedAxes: null,
                SpoolInfo: null);

            PrinterStatusDto shutdownCacheUpdate = new(
                Id: printerId,
                IsOnline: true,
                State: PrinterStateNormalizer.NormalizeState("Shutdown"),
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
                SpoolInfo: null);

            // Klippy is down: keep the last values but report every sensor unavailable.
            IReadOnlyList<PrinterSensorDto>? shutdownSensors = TakeUnavailableSensorSnapshot(printerId);
            if (shutdownSensors is not null)
            {
                shutdownUpdate = shutdownUpdate with { Sensors = shutdownSensors };
                shutdownCacheUpdate = shutdownCacheUpdate with { Sensors = shutdownSensors };
            }

            _connectionHealth.GetValueOrDefault(printerId)?.ObserveOnlineStatus();
            _statusCacheWriter.UpdateStatus(shutdownCacheUpdate, originWatermark: null);

            _logger.LogInformation("[MoonrakerSubscriptionService] Broadcasting printerupdated (shutdown) for {PrinterId} via SignalR", printerId);
            await hub.Clients.Group(
                    Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printerId))
                .SendAsync("printerupdated", shutdownUpdate, ct);
            _logger.LogDebug("Sent shutdown status for printer {PrinterId}", printerId);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Shutdown status update for printer {PrinterId} was cancelled", printerId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send shutdown status for printer {PrinterId}: {Message}", printerId, ex.Message);
        }
    }

    /// <summary>
    /// Checks for print completion/failure state transitions and synchronizes job status in database.
    /// Called when printer state changes from "printing" to "standby/complete/idle" (completion)
    /// or from "printing" to "error/cancelled" (failure).
    /// </summary>
    /// <param name="printerId">The ID of the printer.</param>
    /// <param name="previousState">The previous printer state.</param>
    /// <param name="newState">The new printer state.</param>
    /// <param name="previousJobName">Backend identity captured before the transition.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task CheckAndSyncJobCompletionAsync(
        Guid printerId,
        string previousState,
        string newState,
        string? previousJobName,
        CancellationToken ct)
    {
        try
        {
            bool pausedFailure = string.Equals(previousState, "paused", StringComparison.OrdinalIgnoreCase) &&
                PrintJobCompletionService.IsFailureState(newState);
            if (!PrintJobCompletionService.IsPrintingState(previousState) && !pausedFailure)
            {
                return;
            }

            _logger.LogInformation("[MoonrakerSubscriptionService] Detected state transition for printer {PrinterId}: {PreviousState} -> {NewState}", printerId, previousState, newState);

            // Create a new scope to get the scoped service
            using IServiceScope scope = scopeFactory.CreateScope();
            IPrintJobCompletionService completionService = scope.ServiceProvider.GetRequiredService<IPrintJobCompletionService>();

            if (PrintJobCompletionService.IsCompletionState(newState))
            {
                // Print completed successfully
                bool marked = await completionService.MarkCurrentJobAsCompletedAsync(
                    printerId,
                    newState,
                    new PrinterTerminalObservation(previousJobName),
                    ct);
                if (marked)
                {
                    _logger.LogInformation("[MoonrakerSubscriptionService] Print job marked as completed for printer {PrinterId}", printerId);
                }
            }
            else if (PrintJobCompletionService.IsFailureState(newState))
            {
                // Print failed
                bool marked = await completionService.MarkCurrentJobAsFailedAsync(
                    printerId,
                    $"Printer state changed to {newState}",
                    new PrinterTerminalObservation(previousJobName)
                    {
                        IsCancellation = string.Equals(newState, "cancelled", StringComparison.OrdinalIgnoreCase),
                    },
                    ct);
                if (marked)
                {
                    _logger.LogWarning("[MoonrakerSubscriptionService] Print job marked as failed for printer {PrinterId} (state: {NewState})", printerId, newState);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[MoonrakerSubscriptionService] Failed to sync job completion for printer {PrinterId}: {Message}", printerId, ex.Message);
        }
    }

    /// <summary>
    /// Sets the polling mode for a printer based on Klippy state changes.
    /// Tracks whether WebSocket real-time updates or HTTP polling fallback should be used.
    /// </summary>
    /// <param name="printerId">The ID of the printer.</param>
    /// <param name="mode">The polling mode to set.</param>
    /// <param name="reason">The reason for the mode change (for logging).</param>
    private void SetPollingMode(Guid printerId, PollingMode mode, string reason)
    {
        try
        {
            _ = _pollingModes.AddOrUpdate(printerId, mode, (key, oldValue) => mode);

            _logger.LogInformation("Set polling mode for printer {PrinterId} to {Mode}: {Reason}", printerId, mode, reason);

            // Log state transition if mode changed
            if (_pollingModes.TryGetValue(printerId, out PollingMode previousMode) && previousMode != mode)
            {
                _logger.LogDebug("Polling mode transition for printer {PrinterId}: {PreviousMode} -> {Mode}", printerId, previousMode, mode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to set polling mode for printer {PrinterId} to {Mode}: {Message}", printerId, mode, ex.Message);
        }
    }

    // Removed unused GetPollingMode (CA S1144)

    /// <summary>
    /// Queries and caches initial toolhead data from Moonraker, particularly homed_axes.
    /// Called during subscription startup since Moonraker only sends incremental updates thereafter.
    /// </summary>
    /// <param name="printerId">The ID of the printer.</param>
    /// <param name="serverUrl">The Moonraker server URL.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task QueryAndCacheToolheadDataAsync(Guid printerId, string serverUrl, CancellationToken ct)
    {
        try
        {
            string? toolheadData = await QueryHomedAxesAsync(serverUrl, ct);
            if (!string.IsNullOrEmpty(toolheadData))
            {
                PrinterState state = _printerStates.GetOrAdd(printerId, _ => new PrinterState());
                state.HomedAxes = toolheadData;
                _logger.LogInformation("Cached initial homed_axes for printer {PrinterId}: '{HomedAxes}'", printerId.ToString(), toolheadData);
            }
        }
        catch (Exception toolheadEx)
        {
            _logger.LogDebug(toolheadEx, "Failed to cache initial toolhead data for printer {PrinterId}", printerId.ToString());
        }
    }

    /// <summary>
    /// Queries homed axes state via HTTP from Moonraker.
    /// Used because Moonraker doesn't send homed_axes in WebSocket subscriptions.
    /// </summary>
    /// <param name="serverUrl">The Moonraker server URL.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A string representing the homed axes (e.g., "xyz"), or null if unavailable.</returns>
    private async Task<string?> QueryHomedAxesAsync(string serverUrl, CancellationToken ct)
    {
        try
        {
            // Build HTTP query URL
            string normalized = serverUrl.TrimEnd('/');
            if (!normalized.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                normalized = "http://" + normalized;
            }

            UriBuilder ub = new(normalized);
            if (ub.Port == -1)
            {
                ub.Port = 7125;
            }

            Uri queryUri = new(ub.Uri, "/printer/objects/query?toolhead=homed_axes");

            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            using HttpClient httpClient = _httpClientFactory.CreateClient();
            using HttpResponseMessage resp = await httpClient.GetAsync(queryUri, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                await using Stream stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
                JsonElement root = doc.RootElement;

                if (root.TryGetProperty("result", out JsonElement result) &&
                    result.TryGetProperty("status", out JsonElement statusNode) &&
                    statusNode.TryGetProperty("toolhead", out JsonElement th) &&
                    th.TryGetProperty("homed_axes", out JsonElement homedAxes))
                {
                    return homedAxes.GetString();
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query homed axes");
            return null;
        }
    }

    /// <summary>
    /// Returns cached spool information for a printer, fetching from Moonraker only when the
    /// cache entry is missing or older than <see cref="SpoolInfoCacheTtl"/>. Status updates can
    /// arrive several times per second, so the fetch must not run per notification.
    /// </summary>
    /// <param name="printerId">The ID of the printer.</param>
    /// <param name="serverUrl">The Moonraker server URL.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Printer spool information, or null if no active spool or on error.</returns>
    private async Task<PrinterSpoolInfoDto?> GetSpoolInfoCachedAsync(Guid printerId, string serverUrl, CancellationToken ct)
    {
        if (_spoolInfoCache.TryGetValue(printerId, out (PrinterSpoolInfoDto? Info, DateTime FetchedUtc) cached) &&
            DateTime.UtcNow - cached.FetchedUtc < SpoolInfoCacheTtl)
        {
            return cached.Info;
        }

        PrinterSpoolInfoDto? info = await GetSpoolInfoAsync(serverUrl, ct);
        if (info is not { HasActiveSpool: true })
        {
            // Moonraker's Spoolman reports no active spool (or is unavailable): the toolhead-assigned
            // managed spool must still populate spoolInfo rather than being masked (HICKS-3948-03).
            info = await GetManagedSpoolInfoAsync(printerId, ct) ?? info;
        }

        _spoolInfoCache[printerId] = (info, DateTime.UtcNow);
        return info;
    }

    /// <summary>
    /// Resolves the PrintFarmer-managed spool loaded on the printer's toolheads.
    /// </summary>
    /// <param name="printerId">The ID of the printer.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The managed spool information, or null when none is assigned or lookup fails.</returns>
    private async Task<PrinterSpoolInfoDto?> GetManagedSpoolInfoAsync(Guid printerId, CancellationToken ct)
    {
        try
        {
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            ManagedSpoolProviderHelper? spoolProvider = scope.ServiceProvider.GetService<ManagedSpoolProviderHelper>();
            if (spoolProvider is null)
            {
                return null;
            }

            IUnitOfWork unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            Printer? printer = await unitOfWork.Printers.FindByIdWithToolheadsReadOnlyAsync(printerId, ct);
            return printer is null ? null : await spoolProvider.GetManagedSpoolInfoAsync(printer, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to resolve managed spool info for printer {PrinterId}", printerId);
            return null;
        }
    }

    /// <summary>
    /// Drops the cached spool info for a printer so the next status update fetches fresh data.
    /// Called on print state transitions, where the active spool is most likely to change.
    /// </summary>
    /// <param name="printerId">The ID of the printer.</param>
    private void InvalidateSpoolInfoCache(Guid printerId)
    {
        _ = _spoolInfoCache.TryRemove(printerId, out _);
    }

    /// <summary>
    /// Fetches active spool information from the Spoolman service for a Moonraker printer.
    /// Gets the active spool ID from Moonraker, then retrieves detailed spool information.
    /// </summary>
    /// <param name="serverUrl">The Moonraker server URL.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Printer spool information, or null if no active spool or on error.</returns>
    private async Task<PrinterSpoolInfoDto?> GetSpoolInfoAsync(string serverUrl, CancellationToken ct)
    {
        try
        {
            // Create scope to get moonraker client
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            IMoonrakerClient moonrakerClient = scope.ServiceProvider.GetRequiredService<IMoonrakerClient>();

            // Check if Spoolman is configured and connected on this printer
            SpoolmanStatus? spoolmanStatus = await moonrakerClient.GetSpoolmanStatusAsync(serverUrl, ct);
            if (spoolmanStatus == null || !spoolmanStatus.SpoolmanConnected)
            {
                return null; // Spoolman not configured or not connected
            }

            // Get the active spool ID from Moonraker
            int? activeSpoolId = await moonrakerClient.GetSpoolmanActiveSpoolAsync(serverUrl, ct);
            if (activeSpoolId == null)
            {
                return new PrinterSpoolInfoDto(HasActiveSpool: false);
            }

            // Fetch spool details from Spoolman via Moonraker proxy
            string? spoolDetailsJson = await moonrakerClient.GetSpoolmanSpoolByIdAsync(serverUrl, activeSpoolId.Value, ct);
            if (string.IsNullOrWhiteSpace(spoolDetailsJson))
            {
                return new PrinterSpoolInfoDto(HasActiveSpool: true, ActiveSpoolId: activeSpoolId);
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(spoolDetailsJson);
                JsonElement root = doc.RootElement;

                double? remainingWeight = root.TryGetProperty("remaining_weight", out JsonElement weightEl) && weightEl.ValueKind == JsonValueKind.Number ? weightEl.GetDouble() : (double?)null;

                // initial_weight is at root level in Spoolman spool JSON; fallback to filament.weight
                double? initialWeight = root.TryGetProperty("initial_weight", out JsonElement iwEl) && iwEl.ValueKind == JsonValueKind.Number
                    ? iwEl.GetDouble()
                    : (root.TryGetProperty("filament", out JsonElement filEl2) && filEl2.ValueKind == JsonValueKind.Object
                        && filEl2.TryGetProperty("weight", out JsonElement fwEl) && fwEl.ValueKind == JsonValueKind.Number
                        ? fwEl.GetDouble() : (double?)null);

                string? material = null;
                string? colorHex = null;
                string? vendor = null;
                string? filamentName = null;
                if (root.TryGetProperty("filament", out JsonElement filamentEl) && filamentEl.ValueKind == JsonValueKind.Object)
                {
                    material = filamentEl.TryGetProperty("material", out JsonElement matEl) ? matEl.GetString() : null;
                    colorHex = filamentEl.TryGetProperty("color_hex", out JsonElement colorEl) ? colorEl.GetString() : null;
                    filamentName = filamentEl.TryGetProperty("name", out JsonElement fnEl) ? fnEl.GetString() : null;
                    if (filamentEl.TryGetProperty("vendor", out JsonElement vendorEl) && vendorEl.ValueKind == JsonValueKind.Object)
                    {
                        vendor = vendorEl.TryGetProperty("name", out JsonElement vnEl) ? vnEl.GetString() : null;
                    }
                }

                return new PrinterSpoolInfoDto(
                    HasActiveSpool: true,
                    ActiveSpoolId: activeSpoolId,
                    SpoolName: filamentName,
                    Material: material,
                    ColorHex: colorHex != null ? $"#{colorHex}" : null,
                    FilamentName: filamentName,
                    Vendor: vendor,
                    RemainingWeightG: remainingWeight,
                    InitialWeightG: initialWeight);
            }
            catch (Exception parseEx)
            {
                _logger.LogWarning(parseEx, "GetSpoolInfoAsync: Failed to parse spool details");
                return new PrinterSpoolInfoDto(HasActiveSpool: true, ActiveSpoolId: activeSpoolId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetSpoolInfoAsync: Exception occurred during spool detection");

            // If any operations fail, Spoolman status is unknown
            return null;
        }
    }

    /// <summary>
    /// Triggers HTTP polling fallback when WebSocket parse errors exceed threshold or connection is stale.
    /// Uses the existing MoonrakerClient to fetch comprehensive status via HTTP.
    /// </summary>
    /// <param name="printer">The printer to poll.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task TriggerHttpPollingFallbackAsync(Printer printer, CancellationToken ct)
    {
        try
        {
            DateTime lastPollTime = _lastHttpPollTimes.GetValueOrDefault(printer.Id, DateTime.MinValue);
            TimeSpan timeSinceLastPoll = DateTime.UtcNow - lastPollTime;

            // Only poll if enough time has passed since last poll
            if (timeSinceLastPoll < HttpPollInterval)
            {
                return;
            }

            _logger.LogDebug("Starting HTTP polling fallback for printer {PrinterName}", printer.Name);

            // Use existing MoonrakerClient to fetch status via HTTP
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            IMoonrakerClient moonrakerClient = scope.ServiceProvider.GetRequiredService<IMoonrakerClient>();

            // Get comprehensive status using existing HTTP endpoint
            DateTime observationStartedAtUtc = DateTime.UtcNow;
            long? originWatermark = await OriginWatermark
                .CaptureAsync(watermarkReader, _logger, "Moonraker HTTP status", ct)
                .ConfigureAwait(false);
            PrinterState observedState = _printerStates.GetOrAdd(printer.Id, _ => new PrinterState());
            long factorObservation = observedState.BeginRuntimeFactorObservation();
            PrinterCompositeStatus compositeStatus = await moonrakerClient.GetCompositeStatusAsync(
                printer.BackendUrl,
                printer.Credential,
                ct);

            if (compositeStatus != null && compositeStatus.IsOnline)
            {
                // Convert CompositeStatus to StatusUpdate format and send via existing logic
                _logger.LogDebug("HTTP polling fallback retrieved status for printer {PrinterName}: State={CompositeStatusState}, IsOnline={CompositeStatusIsOnline}", printer.Name, compositeStatus.State, compositeStatus.IsOnline);

                // Create a status update using the composite status data
                PrinterSpoolInfoDto? spoolInfo = await GetSpoolInfoCachedAsync(printer.Id, printer.BackendUrl, ct);

                PrinterStatusUpdate statusUpdate = new(
                    printer.Id,
                    compositeStatus.IsOnline,
                    PrinterStateNormalizer.NormalizeState(compositeStatus.State),
                    compositeStatus.Progress,
                    compositeStatus.JobName,
                    compositeStatus.ThumbnailUrl,
                    compositeStatus.CameraStreamUrl,
                    compositeStatus.X,
                    compositeStatus.Y,
                    compositeStatus.Z,
                    compositeStatus.HotendTemp,
                    compositeStatus.BedTemp,
                    compositeStatus.HotendTarget,
                    compositeStatus.BedTarget,
                    null, // HomedAxes - Not available in CompositeStatus
                    spoolInfo,
                    FileName: PrinterStatusDto.ExtractFileName(compositeStatus.JobName),
                    ThumbnailCacheIdentity: compositeStatus.ThumbnailCacheIdentity,
                    ActiveExtruderId: compositeStatus.ActiveExtruderId);
                statusUpdate = WithHttpSensors(printer.Id, compositeStatus, statusUpdate, observedState, factorObservation);

                try
                {
                    if (hub == null)
                    {
                        _logger.LogError("Hub context is null in HTTP polling fallback for printer {PrinterName}", printer.Name);
                        return;
                    }

                    PrinterStatusDto cacheUpdate = statusUpdate.ToStatusDto(
                        compositeStatus.CameraSnapshotUrl,
                        compositeStatus.PrintTimeLeftSeconds);
                    GetOrCreateHealth(printer.Id, printer.Name).ObserveOnlineStatus();
                    _statusCacheWriter.UpdateStatus(
                        cacheUpdate with
                        {
                            RawActivityState = compositeStatus.RawActivityState,
                            ObservationStartedAtUtc = observationStartedAtUtc,
                            ActiveJobElapsedSeconds = compositeStatus.ActiveJobElapsedSeconds,
                        }, originWatermark);

                    // HTTP reachability proves Moonraker is online, not that known-shutdown Klippy is ready.
                    _ = _klippyReadyState.TryAdd(printer.Id, compositeStatus.IsOnline);

                    await hub.Clients.Group(
                            Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printer.Id))
                        .SendAsync("printerupdated", statusUpdate, ct);

                    await RefreshPrintObjectsOverHttpAsync(printer, moonrakerClient, observedState, statusUpdate.State, compositeStatus.JobName, ct);

                    // Update last poll time and reset parse error count since HTTP polling succeeded
                    _lastHttpPollTimes[printer.Id] = DateTime.UtcNow;
                    _ = _parseErrorCounts.TryRemove(printer.Id, out _);

                    _logger.LogDebug("HTTP polling fallback successful for printer {PrinterName}", printer.Name);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogDebug("HTTP polling fallback status update for printer {PrinterName} was cancelled", printer.Name);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "HTTP polling fallback failed to send status update for printer {PrinterName}: {ExceptionMessage}", printer.Name, ex.Message);
                }
            }
            else
            {
                _logger.LogWarning("HTTP polling fallback failed for printer {PrinterName} - no status returned or offline", printer.Name);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during HTTP polling fallback for printer {PrinterName}", printer.Name);
        }
    }

    /// <summary>
    /// While the WebSocket is down and a print is active, reads <c>exclude_object</c> over HTTP so
    /// open skip-object dialogs still see the current object change.
    /// </summary>
    private async Task RefreshPrintObjectsOverHttpAsync(
        Printer printer,
        IMoonrakerClient moonrakerClient,
        PrinterState state,
        string? normalizedState,
        string? jobName,
        CancellationToken ct)
    {
        if (!string.Equals(normalizedState, "Printing", StringComparison.Ordinal) &&
            !string.Equals(normalizedState, "Paused", StringComparison.Ordinal))
        {
            return;
        }

        long revision;
        lock (state.PrintObjectsLock)
        {
            revision = state.PrintObjectsRevision;
        }

        PrintJobObjectsUpdate? objects;
        try
        {
            objects = await moonrakerClient.GetPrintObjectsUpdateAsync(printer.BackendUrl, printer.Credential, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException ||
            (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Failed to refresh print objects for printer {PrinterId}", printer.Id);
            return;
        }

        if (objects is null)
        {
            return;
        }

        lock (state.PrintObjectsLock)
        {
            // A resumed WebSocket or another poll has already supplied a newer observation.
            if (state.PrintObjectsRevision != revision)
            {
                return;
            }

            revision = ++state.PrintObjectsRevision;
            state.ExcludeObjectCurrent = objects.CurrentObject;
            state.ExcludeObjectExcluded = objects.ExcludedObjects;
        }

        await EmitPrintObjectsIfChangedAsync(printer.Id, state, revision, objects.JobName ?? jobName, objects.JobStartTime, ct);
    }

    #region Connection Health

    /// <inheritdoc/>
    public IReadOnlyDictionary<Guid, PrinterConnectionHealth> GetConnectionHealth()
    {
        return _connectionHealth.ToDictionary(entry => entry.Key, entry =>
        {
            PrinterConnectionHealth snapshot = entry.Value.CreateSnapshot();
            snapshot.UpdateUptimePercent(TimeSpan.FromHours(1));

            // Sync connection mode from polling mode
            if (_pollingModes.TryGetValue(snapshot.PrinterId, out var mode))
            {
                snapshot.ConnectionMode = mode switch
                {
                    PollingMode.WebSocketRealTime => "WebSocket",
                    PollingMode.HttpPollingOnly => "HTTP Polling",
                    PollingMode.WebSocketWithFallback => "WebSocket + Fallback",
                    _ => "Unknown"
                };
            }

            // Sync metrics
            if (_connectionMetrics.TryGetValue(snapshot.PrinterId, out var metrics))
            {
                snapshot.ReconnectAttempts = metrics.ReconnectAttempts;
                snapshot.TotalReconnects = metrics.TotalReconnects;
                snapshot.ConsecutiveFailures = metrics.ConsecutiveFailures;
            }

            return snapshot;
        });
    }

    private PrinterConnectionHealth GetOrCreateHealth(Guid printerId, string printerName)
    {
        return _connectionHealth.GetOrAdd(printerId, id => new PrinterConnectionHealth
        {
            PrinterId = id,
            PrinterName = printerName,
            Backend = PrinterBackend.Moonraker
        });
    }

    private void RecordHealthTransition(Guid printerId, string printerName, PrinterConnectionState newState, string? reason)
    {
        var health = GetOrCreateHealth(printerId, printerName);
        health.RecordTransition(newState, reason);
    }

    private void StartOfflineGraceTimer(Guid printerId, string printerName, CancellationToken ct)
    {
        CancelOfflineGraceTimer(printerId);

        var graceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _offlineGraceTimers[printerId] = graceCts;

        _ = Task.Run(
            async () =>
        {
            try
            {
                await Task.Delay(OfflineGracePeriod, graceCts.Token);

                // Grace period expired — printer didn't recover, broadcast offline
                _logger.LogWarning("Offline grace period expired for printer {PrinterName}, confirming offline", printerName);
                await SendOfflineStatusAsync(printerId, printerName, "Grace period expired", ct);
            }
            catch (OperationCanceledException)
            {
                // Grace timer was cancelled — printer recovered, no action needed
                _logger.LogDebug("Offline grace timer cancelled for printer {PrinterName} (recovered)", printerName);
            }
            finally
            {
                _offlineGraceTimers.TryRemove(printerId, out _);
            }
        }, CancellationToken.None);
    }

    private void CancelOfflineGraceTimer(Guid printerId)
    {
        if (_offlineGraceTimers.TryRemove(printerId, out var existingCts))
        {
            try
            {
                existingCts.Cancel();
                existingCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    #endregion
}
