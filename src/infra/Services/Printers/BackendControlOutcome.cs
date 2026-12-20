// <copyright file="BackendControlOutcome.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

namespace Farm.Infrastructure.Services.Printers;

/// <summary>Hardware lifecycle operation executed by the durable queue control consumer.</summary>
public enum BackendControlOperation
{
    Pause,
    Resume,
    Cancel,
    Abort,
    EmergencyStop,
}

/// <summary>Typed delivery result for a backend lifecycle command.</summary>
public enum BackendControlStatus
{
    Accepted,
    Rejected,
    Unknown,
}

/// <summary>
/// Separates explicit pre-call rejection from a response-lost/transport outcome that must
/// be reconciled and never blindly retried.
/// </summary>
public sealed record BackendControlOutcome(
    BackendControlStatus Status,
    string? ErrorCode = null,
    string? ErrorDetail = null)
{
    /// <summary>
    /// Provider identifier for an accepted command, or for an unknown delivery the provider still recorded,
    /// used for a later physical-completion read.
    /// Server-scoped on some providers, so it must never be accepted back from a client unbound to its printer.
    /// </summary>
    public string? ProviderCommandId { get; init; }

    /// <summary>Whether the provider reported the accepted command is still being carried out.</summary>
    public bool CompletionPending { get; init; }

    /// <summary>
    /// Evidence baseline captured immediately before the provider client was called, after every lookup and
    /// preflight check. Null when the service did not reach a verifiable provider call.
    /// </summary>
    public PrintControlEvidenceBaseline? EvidenceBaseline { get; init; }

    public static BackendControlOutcome Accepted() =>
        new(BackendControlStatus.Accepted);

    public static BackendControlOutcome Accepted(string? providerCommandId, bool completionPending) =>
        new(BackendControlStatus.Accepted)
        {
            ProviderCommandId = string.IsNullOrWhiteSpace(providerCommandId) ? null : providerCommandId,
            CompletionPending = completionPending,
        };

    public static BackendControlOutcome Rejected(string code, string detail) =>
        new(BackendControlStatus.Rejected, code, detail);

    public static BackendControlOutcome Unknown(string detail) =>
        new(BackendControlStatus.Unknown, "backend_control_unknown", detail);
}
