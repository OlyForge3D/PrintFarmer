using System.Collections.Concurrent;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.Mutations;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Farm.Backend.Plugin.TestEmulator;

/// <summary>
/// Background service that polls the TestEmulatorStateManager and broadcasts
/// status updates via SignalR, following the PrusaLinkPollingService pattern.
/// </summary>
public sealed class TestEmulatorPollingService(
    IHubContext<PrinterHub> hub,
    ILogger<TestEmulatorPollingService> logger,
    IPrinterStatusCacheWriter statusCacheWriter,
    TestEmulatorStateManager stateManager,
    IMutationWatermarkReader? watermarkReader = null) : IHostedService, IDisposable
{
    private static readonly TimeSpan PollingInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CompleteDwellTime = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// The last "printerupdated" payload actually broadcast per printer, used to suppress
    /// byte-identical re-broadcasts. Cleared implicitly on backend restart (new service instance),
    /// so the first message for a printer is never suppressed. Stale entries for printers no
    /// longer registered with <see cref="TestEmulatorStateManager"/> are pruned every poll cycle
    /// via <see cref="PruneStaleBroadcastCache"/> to avoid unbounded growth.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, PrinterStatusUpdate> _lastBroadcastUpdates = new();

    private Task? _mainLoop;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("TestEmulatorPollingService starting");
#pragma warning disable VSTHRD003
        _ = _mainLoop = Task.Run(() => RunAsync(_cts.Token), _cts.Token);
#pragma warning restore VSTHRD003
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("TestEmulatorPollingService stopping");
        try
        {
            await _cts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed — safe to ignore
        }

        try
        {
            if (_mainLoop is not null)
            {
#pragma warning disable VSTHRD003
                await _mainLoop;
#pragma warning restore VSTHRD003
            }
        }
        catch (OperationCanceledException)
        {
            // Expected
        }
    }

    public void Dispose()
    {
        _cts?.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        logger.LogInformation("TestEmulatorPollingService main loop started");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    IReadOnlyCollection<Guid> activePrinterIds = stateManager.GetAllPrinterIds();
                    foreach (Guid printerId in activePrinterIds)
                    {
                        await TickPrinterAsync(printerId, ct);
                    }

                    PruneStaleBroadcastCache(activePrinterIds);

                    await Task.Delay(PollingInterval, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error in TestEmulatorPollingService loop");
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("TestEmulatorPollingService main loop cancelled");
        }
    }

    /// <summary>
    /// Removes broadcast-cache entries for printers that are no longer registered with the
    /// state manager (e.g. removed/churned emulator printers), preventing unbounded growth
    /// of <see cref="_lastBroadcastUpdates"/> over the process lifetime.
    /// </summary>
    private void PruneStaleBroadcastCache(IReadOnlyCollection<Guid> activePrinterIds)
    {
        if (_lastBroadcastUpdates.IsEmpty)
        {
            return;
        }

        var activeSet = activePrinterIds as HashSet<Guid> ?? [.. activePrinterIds];
        foreach (Guid cachedPrinterId in _lastBroadcastUpdates.Keys.Where(cachedPrinterId => !activeSet.Contains(cachedPrinterId)))
        {
            _lastBroadcastUpdates.TryRemove(cachedPrinterId, out _);
        }
    }

    private async Task TickPrinterAsync(Guid printerId, CancellationToken ct)
    {
        DateTime observationStartedAtUtc = DateTime.UtcNow;
        long? originWatermark = await OriginWatermark
            .CaptureAsync(watermarkReader, logger, "test-emulator status", ct)
            .ConfigureAwait(false);
        EmulatedPrinterState? state = stateManager.GetState(printerId);
        if (state is null)
        {
            return;
        }

        // Advance the state machine
        AdvanceStateMachine(printerId, state);

        bool isOnline = state.State != EmulatorPrinterState.Offline;
        string? rawState = state.State switch
        {
            EmulatorPrinterState.Idle => "idle",
            EmulatorPrinterState.Printing => "printing",
            EmulatorPrinterState.Paused => "paused",
            EmulatorPrinterState.Complete => "complete",
            EmulatorPrinterState.Error => "error",
            EmulatorPrinterState.Offline => null,
            _ => null
        };

        double? progress = state.State is EmulatorPrinterState.Printing or EmulatorPrinterState.Paused
            ? Math.Round(state.Progress, 1)
            : null;

        string? jobName = state.State is EmulatorPrinterState.Printing or EmulatorPrinterState.Paused
            ? state.JobName
            : null;

        bool isHeating = state.State is EmulatorPrinterState.Printing or EmulatorPrinterState.Paused;
        double? hotendTarget = isHeating ? EmulatedPrinterState.TargetHotendTemp : null;
        double? bedTarget = isHeating ? EmulatedPrinterState.TargetBedTemp : null;
        double hotendTemp = Math.Round(state.GetHotendTemp(), 1);
        double bedTemp = Math.Round(state.GetBedTemp(), 1);
        IReadOnlyList<PrinterSensorDto> sensors = state.GetSensors(hotendTemp, bedTemp, isOnline ? DateTime.UtcNow : null);

        var cacheUpdate = new PrinterStatusDto(
            Id: printerId,
            IsOnline: isOnline,
            State: PrinterStateNormalizer.NormalizeState(rawState),
            Progress: progress,
            JobName: jobName,
            ThumbnailUrl: null,
            CameraStreamUrl: null,
            CameraSnapshotUrl: null,
            X: null,
            Y: null,
            Z: null,
            HotendTemp: hotendTemp,
            HotendObservedAtUtc: PrinterSensorNormalizer.MeasurementTime(sensors, "nozzle", hotendTemp),
            BedObservedAtUtc: PrinterSensorNormalizer.MeasurementTime(sensors, "bed", bedTemp),
            BedTemp: bedTemp,
            HotendTarget: hotendTarget,
            BedTarget: bedTarget,
            SpoolInfo: null)
        {
            Sensors = sensors,
        };
        statusCacheWriter.UpdateStatus(cacheUpdate with { ObservationStartedAtUtc = observationStartedAtUtc }, originWatermark);

        var signalRUpdate = new PrinterStatusUpdate(
            Id: printerId,
            IsOnline: isOnline,
            State: PrinterStateNormalizer.NormalizeState(rawState),
            Progress: progress,
            JobName: jobName,
            ThumbnailUrl: null,
            CameraStreamUrl: null,
            X: null,
            Y: null,
            Z: null,
            HotendTemp: hotendTemp,
            HotendObservedAtUtc: cacheUpdate.HotendObservedAtUtc,
            BedObservedAtUtc: cacheUpdate.BedObservedAtUtc,
            BedTemp: bedTemp,
            HotendTarget: hotendTarget,
            BedTarget: bedTarget,
            HomedAxes: null,
            SpoolInfo: null,
            FileName: PrinterStatusDto.ExtractFileName(jobName))
        {
            Sensors = sensors,
        };

        PrinterStatusUpdate? lastBroadcast = _lastBroadcastUpdates.GetValueOrDefault(printerId);
        if (PrinterStatusBroadcastGate.ShouldBroadcast(lastBroadcast, signalRUpdate))
        {
            await hub.Clients.Group(AuthorizedHubGroups.Printer(printerId))
                .SendAsync("printerupdated", signalRUpdate, ct);
            _lastBroadcastUpdates[printerId] = signalRUpdate;
        }
    }

    /// <summary>
    /// Advances the state machine for a single printer: progress increments, completion, reset.
    /// </summary>
    private void AdvanceStateMachine(Guid printerId, EmulatedPrinterState state)
    {
        switch (state.State)
        {
            case EmulatorPrinterState.Printing when state.PrintStartedAt.HasValue:
            {
                double elapsed = (DateTime.UtcNow - state.PrintStartedAt.Value).TotalSeconds;
                double newProgress = Math.Min((elapsed / state.PrintDurationSeconds) * 100.0, 100.0);
                state.Progress = newProgress;

                if (newProgress >= 100.0)
                {
                    stateManager.MarkComplete(printerId);
                    logger.LogInformation("TestEmulator printer {PrinterId} completed print", printerId);
                }

                break;
            }

            case EmulatorPrinterState.Complete when state.CompletedAt.HasValue:
            {
                if (DateTime.UtcNow - state.CompletedAt.Value >= CompleteDwellTime)
                {
                    stateManager.ResetToIdle(printerId);
                    logger.LogInformation("TestEmulator printer {PrinterId} reset to Idle after completion dwell", printerId);
                }

                break;
            }
        }
    }
}
