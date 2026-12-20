// <copyright file="PrintControlVerifier.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>Print activity a provider reported for a printer, reduced to what control verification needs.</summary>
public enum ObservedPrintActivity
{
    /// <summary>Any state that neither confirms nor refutes a lifecycle command.</summary>
    Other,

    /// <summary>A print is running.</summary>
    Printing,

    /// <summary>A print is paused.</summary>
    Paused,

    /// <summary>No print is running: stopped, idle or ready.</summary>
    Stopped,
}

/// <summary>Verified outcome of an accepted lifecycle command.</summary>
public enum PrintControlVerificationStatus
{
    /// <summary>Accepted, not yet confirmed.</summary>
    Pending,

    /// <summary>The printer reported the state the command asks for.</summary>
    Completed,

    /// <summary>The printer or its host explicitly failed or refused the command.</summary>
    Failed,

    /// <summary>No conclusive evidence. The command may still have executed.</summary>
    Unknown,
}

/// <summary>Wire reasons accompanying a <see cref="PrintControlVerificationStatus"/>.</summary>
public static class PrintControlVerificationReasons
{
    /// <summary>Still waiting for evidence.</summary>
    public const string AwaitingEvidence = "awaiting_evidence";

    /// <summary>The printer reported the requested state after the command was sent.</summary>
    public const string PrinterStateObserved = "printer_state_observed";

    /// <summary>The printer or its host failed or refused the command.</summary>
    public const string CommandFailed = "command_failed";

    /// <summary>A newer command was sent to the same printer before this one was confirmed.</summary>
    public const string Superseded = "superseded";

    /// <summary>The verification window ended without conclusive evidence.</summary>
    public const string NotObserved = "not_observed";

    /// <summary>The server holds no verification for this command, for example after a restart.</summary>
    public const string NotTracked = "not_tracked";
}

/// <summary>Snapshot of one command verification.</summary>
/// <param name="Id">Verification id, safe to share with every viewer of the printer.</param>
/// <param name="PrinterId">The printer the command was sent to.</param>
/// <param name="Operation">The lifecycle command.</param>
/// <param name="Status">The verified outcome so far.</param>
/// <param name="Reason">One of <see cref="PrintControlVerificationReasons"/>.</param>
/// <param name="PrinterAccepted">Whether the printer itself acknowledged the command (not physical evidence).</param>
/// <param name="UpdatedAt">When the status last changed.</param>
public sealed record PrintControlVerification(
    Guid Id,
    Guid PrinterId,
    BackendControlOperation Operation,
    PrintControlVerificationStatus Status,
    string Reason,
    bool PrinterAccepted,
    DateTimeOffset UpdatedAt)
{
    /// <summary>Maps the snapshot to its camelCase wire form.</summary>
    public ControlCompletionDto ToDto() => new(
        Status.ToString().ToLowerInvariant(),
        Reason,
        Id,
        PrinterId,
        Operation.ToString().ToLowerInvariant(),
        PrinterAccepted,
        UpdatedAt);
}

/// <summary>Evidence position and printer activity captured immediately before a command is sent.</summary>
/// <param name="Sequence">Only evidence after this position counts.</param>
/// <param name="Activity">The printer's last reported activity from the same endpoint, when known.</param>
/// <param name="Endpoint">Fingerprint of the endpoint the command was about to be sent to.</param>
public readonly record struct PrintControlEvidenceBaseline(long Sequence, ObservedPrintActivity? Activity, string? Endpoint = null);

/// <summary>Receives provider evidence about printers and the commands sent to them.</summary>
/// <remarks>
/// Evidence names the printer as the reporting worker knows it, so evidence from a worker still bound to a
/// printer's previous endpoint never applies to a command sent to its new one.
/// </remarks>
public interface IPrintControlEvidenceSink
{
    /// <summary>Records the print activity a provider just published for a printer.</summary>
    /// <param name="printer">The printer, with the endpoint the evidence came from.</param>
    /// <param name="activity">The activity it reported.</param>
    void ObservePrinterActivity(Printer printer, ObservedPrintActivity activity);

    /// <summary>Records how the provider settled one command.</summary>
    /// <param name="printer">The printer the command was sent to, with the endpoint the evidence came from.</param>
    /// <param name="providerCommandId">The provider command id.</param>
    /// <param name="settled">
    /// <see cref="BackendControlCompletion.Completed"/> when the printer accepted the command,
    /// <see cref="BackendControlCompletion.Failed"/> when it failed or was refused, otherwise Unknown.
    /// </param>
    void ObserveCommandSettled(Printer printer, string providerCommandId, BackendControlCompletion settled);
}

/// <summary>
/// Verifies, on the server and without any client involvement, whether an accepted lifecycle command took effect.
/// </summary>
/// <remarks>
/// <para>
/// Evidence is pushed by the provider's existing event pipeline: published printer activity and settled-command
/// events. One bounded read of the provider's command record runs <see cref="RecordCheckDelay"/> after the
/// command was sent; it is a starting point, not a deadline. A command still unconfirmed after
/// <see cref="Window"/> becomes Unknown. Nothing polls, retries or resends a command, and nothing here gates or
/// blocks other actions.
/// </para>
/// <para>
/// Only physical state completes a command: a printer acknowledging a command is recorded but is not proof
/// that the print paused, resumed or stopped. Completion requires a transition: the printer must be seen
/// outside the requested state at or after the send, then in it, both from the endpoint the command was sent
/// to. Only an explicit failure or refusal fails it, and that failure overrides any earlier verdict.
/// Verifications live in memory; after a restart they are reported as not tracked, never as failed.
/// </para>
/// </remarks>
public sealed class PrintControlVerifier : IPrintControlEvidenceSink, IDisposable
{
    /// <summary>SignalR event sent to the printer group whenever a verification changes.</summary>
    public const string ChangedEvent = "printcontrolcompletionchanged";

    /// <summary>When the single provider record read runs after the command was sent.</summary>
    public static readonly TimeSpan RecordCheckDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long evidence is awaited. Covers the provider's 60 second command deadline plus the following telemetry.
    /// </summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(90);

    private const int MaxPerPrinter = 16;
    private const int MaxEarlySettled = 256;
    private static readonly TimeSpan EarlySettledLifetime = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<PrintControlVerifier> _logger;
    private readonly IHubContext<PrinterHub>? _hub;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, List<Entry>> _byPrinter = [];
    private readonly Dictionary<Guid, ActivityLog> _activity = [];
    private readonly Dictionary<(Guid PrinterId, string Endpoint, string CommandId), (BackendControlCompletion Settled, DateTimeOffset At)> _earlySettled = [];
    private long _sequence;
    private bool _disposed;

    /// <summary>Creates the verifier.</summary>
    /// <param name="scopes">Creates the scope for the single record read.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="hub">Broadcasts changes to the printer's viewers, when available.</param>
    /// <param name="timeProvider">Clock and timers.</param>
    public PrintControlVerifier(
        IServiceScopeFactory scopes,
        ILogger<PrintControlVerifier> logger,
        IHubContext<PrinterHub>? hub = null,
        TimeProvider? timeProvider = null)
    {
        _scopes = scopes;
        _logger = logger;
        _hub = hub;
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The endpoint fingerprint the verifier binds commands and evidence to.</summary>
    /// <param name="printer">The printer as known to the caller.</param>
    /// <returns>The fingerprint of its backend endpoint.</returns>
    public static string EndpointFingerprint(Printer printer)
    {
        ArgumentNullException.ThrowIfNull(printer);
        return Queue.ControlPrinterSnapshot.Fingerprint(printer.Backend, printer.BackendPort, printer.ServerUrl);
    }

    /// <summary>Whether the operation is one this verifier can confirm from printer activity.</summary>
    /// <param name="operation">The lifecycle command.</param>
    /// <returns>True for pause, resume, cancel and abort.</returns>
    public static bool CanVerify(BackendControlOperation operation) =>
        operation is BackendControlOperation.Pause or BackendControlOperation.Resume
            or BackendControlOperation.Cancel or BackendControlOperation.Abort;

    /// <summary>
    /// Captures the evidence position and the printer's last reported activity. Call it immediately before the
    /// provider send starts and pass the result to <see cref="Begin"/>.
    /// </summary>
    /// <param name="printerId">The printer.</param>
    /// <param name="endpointFingerprint">Fingerprint of the endpoint the command is about to be sent to.</param>
    /// <returns>The baseline; its activity is null when none was reported for that endpoint.</returns>
    public PrintControlEvidenceBaseline CaptureBaseline(Guid printerId, string endpointFingerprint)
    {
        lock (_gate)
        {
            return new(
                _sequence,
                _activity.TryGetValue(printerId, out ActivityLog? log) && log.Endpoint == endpointFingerprint ? log.Latest : null,
                endpointFingerprint);
        }
    }

    /// <summary>
    /// Starts verifying a command the provider accepted, or whose delivery is unknown but which it recorded.
    /// Any earlier unconfirmed command on the same printer becomes Unknown (superseded).
    /// </summary>
    /// <remarks>
    /// Only a transition counts: the requested state completes the command once the printer has been seen in
    /// another state after the send, or was already in another state when it was sent. A printer that merely
    /// keeps reporting the state it was already in never completes it.
    /// </remarks>
    /// <param name="printerId">The printer.</param>
    /// <param name="endpointFingerprint">Fingerprint of the endpoint the command was sent to.</param>
    /// <param name="operation">The lifecycle command.</param>
    /// <param name="providerCommandId">The provider command id.</param>
    /// <param name="baseline"><see cref="CaptureBaseline"/> taken immediately before the send.</param>
    /// <returns>The verification, or null when the command cannot be verified.</returns>
    public PrintControlVerification? Begin(
        Guid printerId,
        string endpointFingerprint,
        BackendControlOperation operation,
        string providerCommandId,
        PrintControlEvidenceBaseline baseline)
    {
        if (!CanVerify(operation) || string.IsNullOrWhiteSpace(providerCommandId) || string.IsNullOrWhiteSpace(endpointFingerprint))
        {
            return null;
        }

        List<PrintControlVerification> changed = [];
        PrintControlVerification created;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            List<Entry> entries = EntriesFor(printerId);
            foreach (Entry earlier in entries.Where(e => e.Status == PrintControlVerificationStatus.Pending))
            {
                Settle(earlier, PrintControlVerificationStatus.Unknown, PrintControlVerificationReasons.Superseded, changed);
            }

            Entry entry = new(Guid.NewGuid(), printerId, endpointFingerprint, operation, providerCommandId, _clock.GetUtcNow())
            {
                LeftTarget = baseline.Activity is { } before && !Confirms(operation, before),
            };
            entries.Add(entry);
            while (entries.Count > MaxPerPrinter)
            {
                entries[0].DisposeTimers();
                entries.RemoveAt(0);
            }

            // Activity and settled events can be published before the provider's reply reaches us.
            if (_activity.TryGetValue(printerId, out ActivityLog? log) && log.Endpoint == endpointFingerprint)
            {
                ReplayActivity(entry, log, baseline.Sequence, changed);
            }

            if (_earlySettled.Remove((printerId, endpointFingerprint, providerCommandId), out var early))
            {
                ApplySettled(entry, early.Settled, changed);
            }

            if (entry.Status == PrintControlVerificationStatus.Pending)
            {
                entry.RecordCheck = _clock.CreateTimer(_ => StartRecordCheck(entry), null, RecordCheckDelay, Timeout.InfiniteTimeSpan);
                entry.Deadline = _clock.CreateTimer(_ => Expire(entry), null, Window, Timeout.InfiniteTimeSpan);
            }

            created = entry.Snapshot();
        }

        Broadcast(changed.Where(c => c.Id != created.Id).Append(created));
        return created;
    }

    /// <summary>Finds the verification of a command, when this server still holds it.</summary>
    /// <param name="printerId">The printer.</param>
    /// <param name="providerCommandId">The provider command id.</param>
    /// <param name="endpointFingerprint">The endpoint the command was sent to.</param>
    /// <returns>The latest snapshot, or null when not tracked.</returns>
    public PrintControlVerification? Find(Guid printerId, string providerCommandId, string endpointFingerprint)
    {
        lock (_gate)
        {
            return FindEntry(printerId, endpointFingerprint, providerCommandId)?.Snapshot();
        }
    }

    /// <inheritdoc />
    public void ObservePrinterActivity(Printer printer, ObservedPrintActivity activity)
    {
        string endpoint = EndpointFingerprint(printer);
        List<PrintControlVerification> changed = [];
        lock (_gate)
        {
            if (!_activity.TryGetValue(printer.Id, out ActivityLog? log) || log.Endpoint != endpoint)
            {
                // A different endpoint's history says nothing about this one.
                log = new ActivityLog(endpoint);
                _activity[printer.Id] = log;
            }

            log.Record(activity, ++_sequence);
            if (_byPrinter.TryGetValue(printer.Id, out List<Entry>? entries))
            {
                foreach (Entry entry in entries.Where(e =>
                    e.Status == PrintControlVerificationStatus.Pending && e.Endpoint == endpoint))
                {
                    ApplyActivity(entry, activity, changed);
                }
            }
        }

        Broadcast(changed);
    }

    /// <inheritdoc />
    public void ObserveCommandSettled(Printer printer, string providerCommandId, BackendControlCompletion settled)
    {
        if (string.IsNullOrWhiteSpace(providerCommandId))
        {
            return;
        }

        string endpoint = EndpointFingerprint(printer);
        List<PrintControlVerification> changed = [];
        lock (_gate)
        {
            Entry? entry = FindEntry(printer.Id, endpoint, providerCommandId);
            if (entry is not null)
            {
                ApplySettled(entry, settled, changed);
            }
            else
            {
                RememberEarly(printer.Id, endpoint, providerCommandId, settled);
            }
        }

        Broadcast(changed);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (Entry entry in _byPrinter.Values.SelectMany(e => e))
            {
                entry.DisposeTimers();
            }
        }

        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    /// <summary>Runs the single bounded provider record read for a still-unconfirmed command.</summary>
    internal async Task CheckRecordAsync(Entry entry)
    {
        CancellationToken ct;
        lock (_gate)
        {
            if (_disposed || entry.Status != PrintControlVerificationStatus.Pending)
            {
                return;
            }

            ct = _shutdown.Token;
        }

        BackendControlCompletion record;
        try
        {
            using IServiceScope scope = _scopes.CreateScope();
            IPrintersService printers = scope.ServiceProvider.GetRequiredService<IPrintersService>();
            record = await printers
                .ReadControlCompletionAsync(entry.PrinterId, entry.CommandId, entry.Endpoint, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Command record read failed for printer {PrinterId}", entry.PrinterId);
            return;
        }

        List<PrintControlVerification> changed = [];
        lock (_gate)
        {
            if (!_disposed)
            {
                ApplySettled(entry, record, changed);
            }
        }

        Broadcast(changed);
    }

    /// <summary>Ends the verification window of a still-unconfirmed command.</summary>
    internal void Expire(Entry entry)
    {
        List<PrintControlVerification> changed = [];
        lock (_gate)
        {
            if (!_disposed && entry.Status == PrintControlVerificationStatus.Pending)
            {
                Settle(entry, PrintControlVerificationStatus.Unknown, PrintControlVerificationReasons.NotObserved, changed);
            }
        }

        Broadcast(changed);
    }

    private static bool Confirms(BackendControlOperation operation, ObservedPrintActivity activity) => operation switch
    {
        BackendControlOperation.Pause => activity == ObservedPrintActivity.Paused,
        BackendControlOperation.Resume => activity == ObservedPrintActivity.Printing,
        BackendControlOperation.Cancel or BackendControlOperation.Abort => activity == ObservedPrintActivity.Stopped,
        _ => false,
    };

    private void StartRecordCheck(Entry entry) =>
        _ = CheckRecordAsync(entry).ContinueWith(
            t => _logger.LogWarning(t.Exception, "Command record check faulted for printer {PrinterId}", entry.PrinterId),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

    private List<Entry> EntriesFor(Guid printerId)
    {
        if (!_byPrinter.TryGetValue(printerId, out List<Entry>? entries))
        {
            entries = [];
            _byPrinter[printerId] = entries;
        }

        return entries;
    }

    private void ApplySettled(Entry entry, BackendControlCompletion settled, List<PrintControlVerification> changed)
    {
        switch (settled)
        {
            case BackendControlCompletion.Failed when entry.Status != PrintControlVerificationStatus.Failed:
                // An explicit, command-specific failure outranks a coincidental state or an inconclusive end.
                Settle(entry, PrintControlVerificationStatus.Failed, PrintControlVerificationReasons.CommandFailed, changed);
                break;
            case BackendControlCompletion.Completed when !entry.PrinterAccepted && entry.Status != PrintControlVerificationStatus.Failed:
                // The printer acknowledged the command; only its state can show the effect.
                entry.PrinterAccepted = true;
                entry.UpdatedAt = _clock.GetUtcNow();
                changed.Add(entry.Snapshot());
                break;
        }
    }

    private void ApplyActivity(Entry entry, ObservedPrintActivity activity, List<PrintControlVerification> changed)
    {
        if (!Confirms(entry.Operation, activity))
        {
            entry.LeftTarget = true;
        }
        else if (entry.LeftTarget)
        {
            Settle(entry, PrintControlVerificationStatus.Completed, PrintControlVerificationReasons.PrinterStateObserved, changed);
        }
    }

    /// <summary>Applies activity published after the send but before <see cref="Begin"/>, in the order observed.</summary>
    private void ReplayActivity(Entry entry, ActivityLog log, long sinceSequence, List<PrintControlVerification> changed)
    {
        long target = log.LastSeen.Where(a => Confirms(entry.Operation, a.Key)).Select(a => a.Value).DefaultIfEmpty(0).Max();
        long other = log.LastSeen.Where(a => !Confirms(entry.Operation, a.Key)).Select(a => a.Value).DefaultIfEmpty(0).Max();
        if (other > sinceSequence)
        {
            // Only the last sequence per state is kept, so an earlier other-then-target pair may be missed: conservative.
            entry.LeftTarget = true;
        }

        if (entry.LeftTarget && target > sinceSequence && target > other)
        {
            Settle(entry, PrintControlVerificationStatus.Completed, PrintControlVerificationReasons.PrinterStateObserved, changed);
        }
    }

    private Entry? FindEntry(Guid printerId, string endpointFingerprint, string providerCommandId) =>
        _byPrinter.TryGetValue(printerId, out List<Entry>? entries)
            ? entries.LastOrDefault(e =>
                string.Equals(e.CommandId, providerCommandId, StringComparison.Ordinal) &&
                string.Equals(e.Endpoint, endpointFingerprint, StringComparison.Ordinal))
            : null;

    private void Settle(Entry entry, PrintControlVerificationStatus status, string reason, List<PrintControlVerification> changed)
    {
        entry.Status = status;
        entry.Reason = reason;
        entry.UpdatedAt = _clock.GetUtcNow();
        entry.DisposeTimers();
        changed.Add(entry.Snapshot());
    }

    private void RememberEarly(Guid printerId, string endpointFingerprint, string providerCommandId, BackendControlCompletion settled)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        foreach (var stale in _earlySettled.Where(e => now - e.Value.At > EarlySettledLifetime).Select(e => e.Key).ToList())
        {
            _earlySettled.Remove(stale);
        }

        if (_earlySettled.Count >= MaxEarlySettled)
        {
            _earlySettled.Remove(_earlySettled.MinBy(e => e.Value.At).Key);
        }

        _earlySettled[(printerId, endpointFingerprint, providerCommandId)] = (settled, now);
    }

    private void Broadcast(IEnumerable<PrintControlVerification> changed)
    {
        if (_hub is null)
        {
            return;
        }

        foreach (PrintControlVerification verification in changed)
        {
            _ = SendAsync(verification);
        }
    }

    private async Task SendAsync(PrintControlVerification verification)
    {
        try
        {
            await _hub!.Clients.Group(AuthorizedHubGroups.Printer(verification.PrinterId))
                .SendAsync(ChangedEvent, verification.ToDto(), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not broadcast control verification for printer {PrinterId}", verification.PrinterId);
        }
    }

    /// <summary>Mutable verification state; guarded by the verifier lock.</summary>
    internal sealed class Entry(
        Guid id, Guid printerId, string endpointFingerprint, BackendControlOperation operation, string commandId, DateTimeOffset startedAt)
    {
        public Guid Id { get; } = id;

        public Guid PrinterId { get; } = printerId;

        public string Endpoint { get; } = endpointFingerprint;

        public BackendControlOperation Operation { get; } = operation;

        public string CommandId { get; } = commandId;

        public PrintControlVerificationStatus Status { get; set; } = PrintControlVerificationStatus.Pending;

        public string Reason { get; set; } = PrintControlVerificationReasons.AwaitingEvidence;

        public bool PrinterAccepted { get; set; }

        /// <summary>Whether the printer was seen outside the requested state at or after the send.</summary>
        public bool LeftTarget { get; set; }

        public DateTimeOffset UpdatedAt { get; set; } = startedAt;

        public ITimer? RecordCheck { get; set; }

        public ITimer? Deadline { get; set; }

        public PrintControlVerification Snapshot() =>
            new(Id, PrinterId, Operation, Status, Reason, PrinterAccepted, UpdatedAt);

        public void DisposeTimers()
        {
            RecordCheck?.Dispose();
            Deadline?.Dispose();
            RecordCheck = null;
            Deadline = null;
        }
    }

    /// <summary>Activity reported for one printer from one endpoint; guarded by the verifier lock.</summary>
    private sealed class ActivityLog(string endpoint)
    {
        public string Endpoint { get; } = endpoint;

        public ObservedPrintActivity? Latest { get; private set; }

        /// <summary>The last evidence sequence at which each activity was reported.</summary>
        public Dictionary<ObservedPrintActivity, long> LastSeen { get; } = [];

        public void Record(ObservedPrintActivity activity, long sequence)
        {
            Latest = activity;
            LastSeen[activity] = sequence;
        }
    }
}
