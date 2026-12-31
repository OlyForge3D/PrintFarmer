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
}
