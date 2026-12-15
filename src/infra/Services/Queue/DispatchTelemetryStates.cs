// <copyright file="DispatchTelemetryStates.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

namespace Farm.Infrastructure.Services.Queue;

/// <summary>
/// Shared telemetry-state classification for the bed-clear acknowledgement and dispatch claim
/// gates, so both evaluate the same state lists.
/// </summary>
public static class DispatchTelemetryStates
{
    private static readonly HashSet<string> ExplicitIdleStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "idle",
        "ready",
        "standby",
        "operational",
    };

    /// <summary>Returns whether telemetry reports an explicitly idle printer.</summary>
    public static bool IsExplicitlyIdle(string? state) =>
        !string.IsNullOrWhiteSpace(state) && ExplicitIdleStates.Contains(state.Trim());

    /// <summary>
    /// Returns whether telemetry reports a finished print (canonical <c>Complete</c>, which
    /// backends also report as <c>Finished</c>) that an operator may clear with a job-specific
    /// bed-clear acknowledgement. A raw <c>Stopped</c> state is normalized to <c>Complete</c> for
    /// display but is deliberately excluded: a stopped print is not a confirmed finished print.
    /// </summary>
    public static bool IsBedClearAcknowledgeablePostPrint(PrinterStatusDto status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return PrinterBedClearConfirmation.IsCompleteState(status.State) &&
               !string.Equals(
                   status.RawActivityState?.Trim(),
                   "stopped",
                   StringComparison.OrdinalIgnoreCase);
    }
}
