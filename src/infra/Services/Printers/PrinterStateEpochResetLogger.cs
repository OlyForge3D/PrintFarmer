// <copyright file="PrinterStateEpochResetLogger.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

using System.Threading.Channels;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>A post-print telemetry state-epoch reset, recorded for bed-clear diagnostics.</summary>
public sealed record PrinterStateEpochResetEvent(
    Guid PrinterId,
    string Cause,
    DateTime ObservedAtUtc,
    bool? PreviousOnline,
    bool NewOnline,
    string? PreviousState,
    string? NewState,
    string? PreviousRawState,
    string? NewRawState,
    string? PreviousFileName,
    string? NewFileName,
    double? ObservationGapSeconds,
    DateTime? PreviousEpochStartedAtUtc);

/// <summary>Receives state-epoch resets. <see cref="Publish"/> must never block.</summary>
public interface IPrinterStateEpochResetSink
{
    /// <summary>Enqueues a reset for logging.</summary>
    void Publish(PrinterStateEpochResetEvent reset);
}

/// <summary>
/// Diagnostics only: logs post-print state-epoch resets with printer backend and model, off the
/// telemetry path. Repeats of an identical transition (printer, cause, online, state and file
/// before and after) are rate-limited; the queue is bounded and drops the oldest.
/// </summary>
public sealed class PrinterStateEpochResetLogger : BackgroundService, IPrinterStateEpochResetSink
{
    /// <summary>Minimum interval between logs of one identical transition.</summary>
    public static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan MetadataCacheLifetime = TimeSpan.FromMinutes(5);

    internal const int MaxRateEntries = 1024;

    private readonly Channel<(PrinterStateEpochResetEvent Reset, int Suppressed)> _queue =
        Channel.CreateBounded<(PrinterStateEpochResetEvent, int)>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

    private readonly Lock _rateLock = new();
    private readonly Dictionary<ResetRateKey, (DateTime LoggedAtUtc, int Suppressed)> _rate = new();
    private readonly Dictionary<Guid, (string? Name, PrinterBackend? Backend, string? Model, DateTime LoadedAtUtc)> _metadata = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PrinterStateEpochResetLogger> _logger;
    private readonly TimeProvider _timeProvider;

    public PrinterStateEpochResetLogger(
        IServiceScopeFactory scopeFactory,
        ILogger<PrinterStateEpochResetLogger> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public void Publish(PrinterStateEpochResetEvent reset)
    {
        ArgumentNullException.ThrowIfNull(reset);
        DateTime utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        int suppressed;
        lock (_rateLock)
        {
            // Keyed on the whole transition so a distinct reset (for example leaving Complete just
            // after entering it, or a different file) is never hidden behind an earlier reset with
            // the same cause.
            var key = new ResetRateKey(
                reset.PrinterId,
                reset.Cause,
                reset.PreviousOnline,
                reset.NewOnline,
                reset.PreviousState?.Trim().ToUpperInvariant(),
                reset.NewState?.Trim().ToUpperInvariant(),
                reset.PreviousFileName,
                reset.NewFileName);
            if (_rate.TryGetValue(key, out var entry) && utcNow - entry.LoggedAtUtc < RateLimitWindow)
            {
                _rate[key] = (entry.LoggedAtUtc, entry.Suppressed + 1);
                return;
            }

            suppressed = entry.Suppressed;
            if (_rate.Count >= MaxRateEntries)
            {
                // File names make keys per print; drop expired windows to stay bounded.
                foreach (ResetRateKey expired in _rate
                    .Where(pair => utcNow - pair.Value.LoggedAtUtc >= RateLimitWindow)
                    .Select(pair => pair.Key)
                    .ToList())
                {
                    _ = _rate.Remove(expired);
                }

                if (_rate.Count >= MaxRateEntries)
                {
                    // Hard cap: evict the oldest window so a new transition is still logged.
                    _ = _rate.Remove(_rate.MinBy(pair => pair.Value.LoggedAtUtc).Key);
                }
            }

            _rate[key] = (utcNow, 0);
        }

        _ = _queue.Writer.TryWrite((reset, suppressed));
    }

    /// <summary>Logs one queued reset; exposed for tests.</summary>
    internal async Task LogAsync(PrinterStateEpochResetEvent reset, int suppressed, CancellationToken ct)
    {
        (string? name, PrinterBackend? backend, string? model) = await GetMetadataAsync(reset.PrinterId, ct);
        _logger.LogInformation(
            "PrinterStateEpochReset {StateEpochResetCause} for printer {PrinterId} ({PrinterName}, backend {PrinterBackend}, model {PrinterModel}): online {PreviousOnline} -> {NewOnline}, state '{PreviousState}' -> '{NewState}', raw '{PreviousRawState}' -> '{NewRawState}', file '{PreviousFileName}' -> '{NewFileName}', gap {ObservationGapSeconds}s, previous epoch {PreviousEpochStartedAtUtc:O}, new epoch {NewEpochStartedAtUtc:O}, {SuppressedResetCount} similar resets suppressed",
            reset.Cause,
            reset.PrinterId,
            name,
            backend,
            model,
            reset.PreviousOnline,
            reset.NewOnline,
            reset.PreviousState,
            reset.NewState,
            reset.PreviousRawState,
            reset.NewRawState,
            reset.PreviousFileName,
            reset.NewFileName,
            reset.ObservationGapSeconds,
            reset.PreviousEpochStartedAtUtc,
            reset.ObservedAtUtc,
            suppressed);
    }

    /// <summary>Number of tracked rate-limit windows; exposed for tests.</summary>
    internal int RateEntryCount
    {
        get
        {
            lock (_rateLock)
            {
                return _rate.Count;
            }
        }
    }

    /// <summary>Returns the next queued reset, if any; exposed for tests.</summary>
    internal bool TryDequeue(out PrinterStateEpochResetEvent reset, out int suppressed)
    {
        if (_queue.Reader.TryRead(out var item))
        {
            (reset, suppressed) = item;
            return true;
        }

        reset = null!;
        suppressed = 0;
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach ((PrinterStateEpochResetEvent reset, int suppressed) in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await LogAsync(reset, suppressed, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "PrinterStateEpochReset logging failed for printer {PrinterId}", reset.PrinterId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task<(string? Name, PrinterBackend? Backend, string? Model)> GetMetadataAsync(
        Guid printerId,
        CancellationToken ct)
    {
        DateTime utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        if (_metadata.TryGetValue(printerId, out var cached) && utcNow - cached.LoadedAtUtc < MetadataCacheLifetime)
        {
            return (cached.Name, cached.Backend, cached.Model);
        }

        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var printer = await db.Printers
                .AsNoTracking()
                .Where(candidate => candidate.Id == printerId)
                .Select(candidate => new
                {
                    candidate.Name,
                    candidate.Backend,
                    ModelName = candidate.Model != null ? candidate.Model.Name : null,
                })
                .FirstOrDefaultAsync(ct);
            cached = (printer?.Name, printer is null ? null : (PrinterBackend)printer.Backend, printer?.ModelName, utcNow);
            _metadata[printerId] = cached;
            return (cached.Name, cached.Backend, cached.Model);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PrinterStateEpochReset metadata lookup failed for printer {PrinterId}", printerId);
            return (null, null, null);
        }
    }

    private readonly record struct ResetRateKey(
        Guid PrinterId,
        string Cause,
        bool? PreviousOnline,
        bool NewOnline,
        string? PreviousState,
        string? NewState,
        string? PreviousFileName,
        string? NewFileName);
}
