// <copyright file="BedClearConfirmationDiagnostics.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

using System.Collections.Concurrent;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Queue;

/// <summary>
/// Diagnostics only: logs why a printer-level bed-clear confirmation did not authorize dispatch.
/// Never changes validity and never throws for a diagnosis failure.
/// </summary>
public static class BedClearConfirmationDiagnostics
{
    /// <summary>Context for a dispatch claim that could not use a printer-level confirmation.</summary>
    public const string DispatchClaimContext = "dispatch_claim";

    /// <summary>Context for a polled bed-clear or auto-dispatch status read.</summary>
    public const string BedClearStatusContext = "bed_clear_status";

    private static readonly ConcurrentDictionary<Guid, string> LastLoggedStatusSignatures = new();

    /// <summary>
    /// Diagnoses and logs the rejection, returning its reason code. When
    /// <paramref name="logOnlyOnChange"/> is set (polled paths), a printer's diagnosis is logged
    /// only when its reason, confirmation, or epoch changes.
    /// </summary>
    public static async Task<string> DiagnoseAndLogAsync(
        AppDbContext db,
        ILogger logger,
        Guid printerId,
        PrinterStatusSnapshot? snapshot,
        DateTime utcNow,
        string context,
        Guid? jobId,
        string? startPathKind,
        bool logOnlyOnChange,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(logger);
        try
        {
            BedClearConfirmationDiagnosis diagnosis = await PrinterBedClearConfirmation.DiagnoseRejectionAsync(
                db,
                printerId,
                snapshot,
                utcNow,
                ct);
            string? signature = null;
            if (logOnlyOnChange)
            {
                signature = $"{diagnosis.ReasonCode}|{diagnosis.ConfirmationId}|{diagnosis.EpochStartedAtUtc:O}";
                if (LastLoggedStatusSignatures.TryGetValue(printerId, out string? previous) &&
                    string.Equals(previous, signature, StringComparison.Ordinal))
                {
                    return diagnosis.ReasonCode;
                }
            }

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
            logger.LogInformation(
                "BedClearConfirmationRejected {BedClearRejectionReason} for printer {PrinterId} ({PrinterName}, backend {PrinterBackend}, model {PrinterModel}) job {JobId} via {StartPathKind} in {DiagnosticContext}: state {ObservedState}, epoch started {EpochStartedAtUtc:O}, confirmation {ConfirmationId} acknowledged {ConfirmationAcknowledgedAtUtc:O} (age {ConfirmationAgeSeconds}s) bound to job {ConfirmedAfterPrintJobId}, latest terminal job {LatestTerminalJobId} ended {LatestTerminalEndedAtUtc:O}",
                diagnosis.ReasonCode,
                printerId,
                printer?.Name,
                printer is null ? null : (PrinterBackend)printer.Backend,
                printer?.ModelName,
                jobId,
                startPathKind,
                context,
                diagnosis.ObservedState,
                diagnosis.EpochStartedAtUtc,
                diagnosis.ConfirmationId,
                diagnosis.ConfirmationAcknowledgedAtUtc,
                diagnosis.ConfirmationAge(utcNow)?.TotalSeconds,
                diagnosis.ConfirmedAfterPrintJobId,
                diagnosis.LatestTerminalJobId,
                diagnosis.LatestTerminalEndedAtUtc);
            if (signature is not null)
            {
                LastLoggedStatusSignatures[printerId] = signature;
            }

            return diagnosis.ReasonCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "BedClearConfirmationDiagnosisFailed for printer {PrinterId} job {JobId} in {DiagnosticContext}",
                printerId,
                jobId,
                context);
            return BedClearRejectionReasons.DiagnosisFailed;
        }
    }

    /// <summary>Test hook: forgets deduplicated status diagnoses.</summary>
    internal static void ResetStatusDeduplication() => LastLoggedStatusSignatures.Clear();

    /// <summary>
    /// Diagnostics only: logs one printer-level "Mark bed clear" request and its outcome
    /// (<see cref="BedClearMarkOutcomes"/>). Never throws and ignores request cancellation, so
    /// the line is written even after the caller has gone and never replaces the outcome.
    /// </summary>
    public static async Task LogMarkRequestAsync(
        AppDbContext db,
        ILogger logger,
        Guid printerId,
        string? actorSubject,
        string outcome,
        string? reason,
        PrinterStatusSnapshot? snapshot,
        DateTime utcNow,
        BedClearEvaluation? confirmation)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(logger);
        (string? name, PrinterBackend? backend, string? model) = await PrinterMetadataAsync(db, logger, printerId);
        try
        {
            DateTime? observedAtUtc = snapshot?.ObservedAtUtc ?? snapshot?.LastSeenAtUtc;
            logger.LogInformation(
                "BedClearMarkRequest {BedClearMarkOutcome} {BedClearMarkReason} for printer {PrinterId} ({PrinterName}, backend {PrinterBackend}, model {PrinterModel}) by {ActorSubject}: online {Online}, state {ObservedState}, telemetry age {TelemetryAgeSeconds}s, epoch started {EpochStartedAtUtc:O}, confirmation {ConfirmationId} bound to job {ConfirmedAfterPrintJobId}",
                outcome,
                reason,
                printerId,
                name,
                backend,
                model,
                actorSubject,
                snapshot?.Status.IsOnline,
                snapshot?.Status.State,
                observedAtUtc is DateTime observed ? (utcNow - observed).TotalSeconds : null,
                snapshot?.StateEpochStartedAtUtc,
                confirmation?.Id,
                confirmation?.ConfirmedAfterPrintJobId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "BedClearMarkRequest logging failed for printer {PrinterId}", printerId);
        }
    }

    /// <summary>
    /// Diagnostics only: logs that an operator answered a per-job bed-clear prompt although a
    /// valid printer-level confirmation already authorized the printer. Best effort: never throws
    /// and ignores request cancellation, so it cannot change an acknowledgement already committed.
    /// </summary>
    public static async Task LogRedundantPromptAsync(
        AppDbContext db,
        ILogger logger,
        Guid printerId,
        Guid jobId,
        string context,
        BedClearEvaluation existingConfirmation,
        PrinterStatusSnapshot? snapshot,
        DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(existingConfirmation);
        (string? name, PrinterBackend? backend, string? model) = await PrinterMetadataAsync(db, logger, printerId);
        try
        {
            logger.LogInformation(
                "BedClearRedundantPrompt {BedClearPromptReason} for printer {PrinterId} ({PrinterName}, backend {PrinterBackend}, model {PrinterModel}) job {JobId} in {DiagnosticContext}: existing confirmation {ConfirmationId} from {ConfirmationSource} (job {ConfirmationPrintJobId}) by {ConfirmationActorSubject} acknowledged {ConfirmationAcknowledgedAtUtc:O} (age {ConfirmationAgeSeconds}s) bound to job {ConfirmedAfterPrintJobId}, state {ObservedState}, epoch started {EpochStartedAtUtc:O}",
                RedundantPromptReason,
                printerId,
                name,
                backend,
                model,
                jobId,
                context,
                existingConfirmation.Id,
                existingConfirmation.PrintJobId is null ? MarkBedClearSource : JobAcknowledgementSource,
                existingConfirmation.PrintJobId,
                existingConfirmation.AcknowledgedBySubject,
                existingConfirmation.AcknowledgedAtUtc,
                (utcNow - existingConfirmation.AcknowledgedAtUtc).TotalSeconds,
                existingConfirmation.ConfirmedAfterPrintJobId,
                snapshot?.Status.State,
                snapshot?.StateEpochStartedAtUtc);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "BedClearRedundantPrompt logging failed for printer {PrinterId} job {JobId}", printerId, jobId);
        }
    }

    /// <summary>Reason code for a per-job prompt answered while a printer-level confirmation was valid.</summary>
    public const string RedundantPromptReason = "redundant_prompt";

    /// <summary>Context for a per-job bed-clear acknowledgement request.</summary>
    public const string AcknowledgeContext = "acknowledge";

    /// <summary>Source of a confirmation recorded by the printer-level "Mark bed clear" action.</summary>
    public const string MarkBedClearSource = "mark_bed_clear";

    /// <summary>Source of a confirmation recorded by an earlier per-job acknowledgement.</summary>
    public const string JobAcknowledgementSource = "job_acknowledgement";

    private static async Task<(string? Name, PrinterBackend? Backend, string? Model)> PrinterMetadataAsync(
        AppDbContext db,
        ILogger logger,
        Guid printerId)
    {
        try
        {
            // Not linked to the request token: a disconnected caller must not suppress the line.
            var printer = await db.Printers
                .AsNoTracking()
                .Where(candidate => candidate.Id == printerId)
                .Select(candidate => new
                {
                    candidate.Name,
                    candidate.Backend,
                    ModelName = candidate.Model != null ? candidate.Model.Name : null,
                })
                .FirstOrDefaultAsync(CancellationToken.None);
            return printer is null ? (null, null, null) : (printer.Name, (PrinterBackend)printer.Backend, printer.ModelName);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Bed-clear diagnostics could not read printer {PrinterId} metadata", printerId);
            return (null, null, null);
        }
    }
}

/// <summary>Outcomes of a printer-level "Mark bed clear" request.</summary>
public static class BedClearMarkOutcomes
{
    /// <summary>The confirmation was recorded.</summary>
    public const string Recorded = "recorded";

    /// <summary>The request was rejected by a precondition.</summary>
    public const string Rejected = "rejected";

    /// <summary>The request failed unexpectedly, including revision conflicts (HTTP 409).</summary>
    public const string Failed = "failed";

    /// <summary>The caller cancelled the request before it completed.</summary>
    public const string Cancelled = "cancelled";
}

/// <summary>Reasons a printer-level "Mark bed clear" request was rejected.</summary>
public static class BedClearMarkReasons
{
    /// <summary>The printer does not exist.</summary>
    public const string PrinterNotFound = "printer_not_found";

    /// <summary>The actor is not a human operator.</summary>
    public const string NotOperator = "not_operator";

    /// <summary>A job still occupies the printer.</summary>
    public const string JobOccupiesPrinter = "job_occupies_printer";

    /// <summary>Telemetry is not fresh, online and Complete.</summary>
    public const string TelemetryNotFreshComplete = "telemetry_not_fresh_complete";
}
