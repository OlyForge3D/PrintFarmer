// <copyright file="ISupportsControlOutcomes.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Optional refinement of <see cref="ISupportsControlOperations"/> for providers that can prove
/// whether a lifecycle command was refused before it reached the printer.
/// </summary>
/// <remarks>
/// <see cref="BackendControlStatus.Rejected"/> must only be returned when the provider proves the
/// printer was not sent the command; any uncertain delivery is <see cref="BackendControlStatus.Unknown"/>
/// and must never be replayed automatically. <see cref="BackendControlStatus.Accepted"/> means the
/// printer took the command, not that its physical effect has completed.
/// </remarks>
public interface ISupportsControlOutcomes : ISupportsControlOperations
{
    /// <summary>Pauses the current print and reports the typed delivery outcome.</summary>
    Task<BackendControlOutcome> PauseWithOutcomeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default);

    /// <summary>Resumes the paused print and reports the typed delivery outcome.</summary>
    Task<BackendControlOutcome> ResumeWithOutcomeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default);

    /// <summary>Stops (cancels) the current print and reports the typed delivery outcome.</summary>
    Task<BackendControlOutcome> CancelWithOutcomeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default);
}
