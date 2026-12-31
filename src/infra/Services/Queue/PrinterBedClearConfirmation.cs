// <copyright file="PrinterBedClearConfirmation.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Microsoft.EntityFrameworkCore;

namespace Farm.Infrastructure.Services.Queue;

/// <summary>
/// Printer-level operator bed-clear confirmation: the authority that lets a printer whose
/// telemetry still reports <c>Complete</c> (the finished print may still be on the bed) be
/// dispatched again. A confirmation has no time limit, but it is valid only while the printer
/// stays in the same uninterrupted telemetry state it was recorded in and no newer terminal print
/// exists. Every unknown fails closed.
/// </summary>
public static class PrinterBedClearConfirmation
{
    /// <summary>Telemetry state that requires an operator bed-clear confirmation before dispatch.</summary>
    public const string CompleteTelemetryState = "Complete";

    /// <summary>Returns whether telemetry reports the post-print <c>Complete</c> state.</summary>
    public static bool IsCompleteState(string? state) =>
        string.Equals(state?.Trim(), CompleteTelemetryState, StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns whether the subject is a human operator rather than a system identity.</summary>
    public static bool IsOperatorSubject(string? actorSubject) =>
        !string.IsNullOrWhiteSpace(actorSubject) &&
        !QueueActorIdentity.IsTrustedSystemActor(actorSubject) &&
        !actorSubject.StartsWith("system:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Finds the printer's most recent terminal (completed, failed, or cancelled) print that
    /// actually started, ordered by its end time. Returns <see langword="null"/> when none exists.
    /// </summary>
    public static async Task<(Guid JobId, DateTime EndedAtUtc)?> FindLatestTerminalPrintAsync(
        AppDbContext db,
        Guid printerId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var latest = await db.PrintJobs
            .AsNoTracking()
            .Where(candidate =>
                candidate.AssignedPrinterId == printerId &&
                candidate.ActualStartTime != null &&
                (candidate.Status == PrintJobStatus.Completed ||
                 candidate.Status == PrintJobStatus.Failed ||
                 candidate.Status == PrintJobStatus.Cancelled))
            .Select(candidate => new
            {
                candidate.Id,
                EndedAtUtc = candidate.ActualEndTime ?? candidate.UpdatedAt,
            })
            .OrderByDescending(candidate => candidate.EndedAtUtc)
            .ThenByDescending(candidate => candidate.Id)
            .FirstOrDefaultAsync(ct);
        return latest is null ? null : (latest.Id, latest.EndedAtUtc);
    }

    /// <summary>
    /// Marks a new acknowledgement sample as a printer-level bed-clear confirmation bound to the
    /// printer's current latest terminal print. System actors never confirm a physical bed.
    /// </summary>
    public static async Task StampAsync(
        AppDbContext db,
        BedClearEvaluation evaluation,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evaluation);
        if (!IsOperatorSubject(evaluation.AcknowledgedBySubject))
        {
            return;
        }

        (Guid JobId, DateTime EndedAtUtc)? latest =
            await FindLatestTerminalPrintAsync(db, evaluation.PrinterId, ct);
        evaluation.ConfirmsPrinterBedClear = true;
        evaluation.ConfirmedAfterPrintJobId = latest?.JobId;
    }

    /// <summary>
    /// Returns the operator confirmation that currently authorizes dispatching a printer whose
    /// telemetry reports <c>Complete</c>, or <see langword="null"/> when none is valid.
    /// </summary>
    /// <remarks>
    /// Valid only when all hold: the snapshot is online, reports <c>Complete</c>, and carries a
    /// state epoch; the confirmation was recorded by an operator at or after that epoch began
    /// (so any intervening offline period, stale gap, or state/file change invalidates it) and
    /// not in the future; and it names the printer's current latest terminal print (or none when
    /// no terminal print exists) and post-dates that print's end, any accepted dispatch
    /// recovery and any requeue after Abort or a completed copy. Caller still applies freshness.
    /// </remarks>
    public static async Task<BedClearEvaluation?> FindValidAsync(
        AppDbContext db,
        Guid printerId,
        PrinterStatusSnapshot? snapshot,
        DateTime utcNow,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (snapshot is null ||
            !snapshot.Status.IsOnline ||
            !IsCompleteState(snapshot.Status.State) ||
            snapshot.StateEpochStartedAtUtc is not DateTime epochStartedAtUtc ||
            epochStartedAtUtc > utcNow)
        {
            return null;
        }

        (Guid JobId, DateTime EndedAtUtc)? latest =
            await FindLatestTerminalPrintAsync(db, printerId, ct);
        Guid? latestJobId = latest?.JobId;
        DateTime confirmedAfter = latest is { } terminal && terminal.EndedAtUtc > epochStartedAtUtc
            ? terminal.EndedAtUtc
            : epochStartedAtUtc;

        // Recovery, Abort and intermediate copies can requeue a job without changing the latest
        // terminal print. Check the acknowledgement time even for samples saved later.
        List<BedClearEvaluation> candidates = await db.BedClearEvaluations
            .AsNoTracking()
            .Where(evaluation =>
                evaluation.PrinterId == printerId &&
                evaluation.ConfirmsPrinterBedClear &&
                evaluation.ConfirmedAfterPrintJobId == latestJobId &&
                evaluation.AcknowledgedAtUtc >= confirmedAfter &&
                evaluation.AcknowledgedAtUtc <= utcNow &&
                !db.DispatchRecoveryJournalEntries.Any(entry =>
                    entry.PrinterId == printerId &&
                    entry.Transition == DispatchRecoveryService.TransitionAccepted &&
                    entry.ServerRecordedAtUtc >= evaluation.AcknowledgedAtUtc) &&
                !db.PrinterDispatchStates.Any(state =>
                    state.PrinterId == printerId &&
                    state.LastBedClearInvalidationAtUtc >= evaluation.AcknowledgedAtUtc))
            .OrderByDescending(evaluation => evaluation.AcknowledgedAtUtc)
            .Take(8)
            .ToListAsync(ct);

        return candidates.FirstOrDefault(evaluation =>
            IsOperatorSubject(evaluation.AcknowledgedBySubject) &&
            (latest is null || evaluation.AcknowledgedAtUtc > latest.Value.EndedAtUtc));
    }

    /// <summary>
    /// Diagnostics only: names the fence that keeps the printer's most recent bed-clear
    /// confirmation from authorizing dispatch. Never changes validity; call it only after
    /// <see cref="FindValidAsync"/> returned <see langword="null"/>.
    /// </summary>
    public static async Task<BedClearConfirmationDiagnosis> DiagnoseRejectionAsync(
        AppDbContext db,
        Guid printerId,
        PrinterStatusSnapshot? snapshot,
        DateTime utcNow,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        string? observedState = snapshot?.Status.State;
        DateTime? epochStartedAtUtc = snapshot?.StateEpochStartedAtUtc;
        if (snapshot is null)
        {
            return new BedClearConfirmationDiagnosis(BedClearRejectionReasons.NoSnapshot, observedState, epochStartedAtUtc);
        }

        if (!snapshot.Status.IsOnline)
        {
            return new BedClearConfirmationDiagnosis(BedClearRejectionReasons.PrinterOffline, observedState, epochStartedAtUtc);
        }

        if (!IsCompleteState(snapshot.Status.State))
        {
            return new BedClearConfirmationDiagnosis(BedClearRejectionReasons.NotComplete, observedState, epochStartedAtUtc);
        }

        if (epochStartedAtUtc is not DateTime epochStart || epochStart > utcNow)
        {
            return new BedClearConfirmationDiagnosis(BedClearRejectionReasons.NoEpoch, observedState, epochStartedAtUtc);
        }

        (Guid JobId, DateTime EndedAtUtc)? latest = await FindLatestTerminalPrintAsync(db, printerId, ct);
        var confirmation = await db.BedClearEvaluations
            .AsNoTracking()
            .Where(evaluation =>
                evaluation.PrinterId == printerId &&
                evaluation.ConfirmsPrinterBedClear)
            .OrderByDescending(evaluation => evaluation.AcknowledgedAtUtc)
            .Select(evaluation => new
            {
                evaluation.Id,
                evaluation.AcknowledgedAtUtc,
                evaluation.AcknowledgedBySubject,
                evaluation.ConfirmedAfterPrintJobId,
            })
            .FirstOrDefaultAsync(ct);

        var diagnosis = new BedClearConfirmationDiagnosis(
            BedClearRejectionReasons.NoneRecorded,
            observedState,
            epochStartedAtUtc,
            LatestTerminalJobId: latest?.JobId,
            LatestTerminalEndedAtUtc: latest?.EndedAtUtc);
        if (confirmation is null)
        {
            return diagnosis;
        }

        diagnosis = diagnosis with
        {
            ConfirmationId = confirmation.Id,
            ConfirmationAcknowledgedAtUtc = confirmation.AcknowledgedAtUtc,
            ConfirmedAfterPrintJobId = confirmation.ConfirmedAfterPrintJobId,
        };
        DateTime acknowledgedAtUtc = confirmation.AcknowledgedAtUtc;

        // A future acknowledgement (clock skew) is never valid and would otherwise be misreported.
        if (acknowledgedAtUtc > utcNow)
        {
            return diagnosis with { ReasonCode = BedClearRejectionReasons.FutureConfirmation };
        }

        if (latest is { } terminal && terminal.EndedAtUtc >= acknowledgedAtUtc)
        {
            return diagnosis with { ReasonCode = BedClearRejectionReasons.NewerTerminalPrint };
        }

        if (confirmation.ConfirmedAfterPrintJobId != latest?.JobId)
        {
            return diagnosis with { ReasonCode = BedClearRejectionReasons.TerminalBindingDrift };
        }

        if (acknowledgedAtUtc < epochStart)
        {
            return diagnosis with { ReasonCode = BedClearRejectionReasons.EpochReset };
        }

        bool recoveredAfter = await db.DispatchRecoveryJournalEntries
            .AsNoTracking()
            .AnyAsync(
                entry =>
                    entry.PrinterId == printerId &&
                    entry.Transition == DispatchRecoveryService.TransitionAccepted &&
                    entry.ServerRecordedAtUtc >= acknowledgedAtUtc,
                ct);
        if (recoveredAfter)
        {
            return diagnosis with { ReasonCode = BedClearRejectionReasons.Recovery };
        }

        bool invalidatedAfter = await db.PrinterDispatchStates
            .AsNoTracking()
            .AnyAsync(
                state =>
                    state.PrinterId == printerId &&
                    state.LastBedClearInvalidationAtUtc >= acknowledgedAtUtc,
                ct);
        if (invalidatedAfter)
        {
            return diagnosis with { ReasonCode = BedClearRejectionReasons.Invalidated };
        }

        return diagnosis with
        {
            ReasonCode = IsOperatorSubject(confirmation.AcknowledgedBySubject)
                ? BedClearRejectionReasons.Unclassified
                : BedClearRejectionReasons.WrongSubject,
        };
    }
}

/// <summary>Stable reason codes naming why a printer-level bed-clear confirmation was not applied.</summary>
public static class BedClearRejectionReasons
{
    /// <summary>No telemetry snapshot exists for the printer.</summary>
    public const string NoSnapshot = "no_snapshot";

    /// <summary>Telemetry reports the printer offline.</summary>
    public const string PrinterOffline = "printer_offline";

    /// <summary>Telemetry is not in the <c>Complete</c> state, so the confirmation is never consulted.</summary>
    public const string NotComplete = "not_complete";

    /// <summary>The snapshot carries no usable state epoch.</summary>
    public const string NoEpoch = "no_epoch";

    /// <summary>No printer-level confirmation has been recorded.</summary>
    public const string NoneRecorded = "none_recorded";

    /// <summary>A terminal print ended at or after the confirmation, so a new confirmation is required.</summary>
    public const string NewerTerminalPrint = "newer_terminal_print";

    /// <summary>The confirmation names a print other than the latest terminal print, without a newer print ending.</summary>
    public const string TerminalBindingDrift = "terminal_binding_drift";

    /// <summary>The confirmation predates the current telemetry state epoch.</summary>
    public const string EpochReset = "epoch_reset";

    /// <summary>An accepted dispatch recovery was recorded at or after the confirmation.</summary>
    public const string Recovery = "recovery";

    /// <summary>The printer's bed-clear state was invalidated at or after the confirmation.</summary>
    public const string Invalidated = "invalidated";

    /// <summary>The confirmation was not recorded by a human operator.</summary>
    public const string WrongSubject = "wrong_subject";

    /// <summary>The most recent confirmation is acknowledged after the evaluation time.</summary>
    public const string FutureConfirmation = "future_confirmation";

    /// <summary>No individual fence explains the rejection.</summary>
    public const string Unclassified = "unclassified";

    /// <summary>Diagnosis itself failed; validity was decided independently.</summary>
    public const string DiagnosisFailed = "diagnosis_failed";
}

/// <summary>Diagnostic detail explaining why a printer-level bed-clear confirmation was not applied.</summary>
/// <param name="ReasonCode">One of <see cref="BedClearRejectionReasons"/>.</param>
/// <param name="ObservedState">Telemetry state at evaluation.</param>
/// <param name="EpochStartedAtUtc">Current telemetry state epoch start.</param>
/// <param name="ConfirmationId">Most recent printer-level confirmation, when one exists.</param>
/// <param name="ConfirmationAcknowledgedAtUtc">When that confirmation was acknowledged.</param>
/// <param name="ConfirmedAfterPrintJobId">Terminal print that confirmation was bound to.</param>
/// <param name="LatestTerminalJobId">Printer's current latest terminal print.</param>
/// <param name="LatestTerminalEndedAtUtc">End time used to order that print.</param>
public sealed record BedClearConfirmationDiagnosis(
    string ReasonCode,
    string? ObservedState,
    DateTime? EpochStartedAtUtc,
    Guid? ConfirmationId = null,
    DateTime? ConfirmationAcknowledgedAtUtc = null,
    Guid? ConfirmedAfterPrintJobId = null,
    Guid? LatestTerminalJobId = null,
    DateTime? LatestTerminalEndedAtUtc = null)
{
    /// <summary>Age of the confirmation at <paramref name="utcNow"/>, or <see langword="null"/>.</summary>
    public TimeSpan? ConfirmationAge(DateTime utcNow) =>
        ConfirmationAcknowledgedAtUtc is DateTime acknowledgedAtUtc ? utcNow - acknowledgedAtUtc : null;
}
