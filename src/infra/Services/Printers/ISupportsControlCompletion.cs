// <copyright file="ISupportsControlCompletion.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>Physical completion of an accepted lifecycle command, as last reported by the provider.</summary>
public enum BackendControlCompletion
{
    /// <summary>The printer is still carrying the command out.</summary>
    Pending,

    /// <summary>
    /// The provider reports the command succeeded. For Prusa Connect Local this means the printer accepted it,
    /// not that its physical effect was observed.
    /// </summary>
    Completed,

    /// <summary>The printer reports the command failed or was refused.</summary>
    Failed,

    /// <summary>
    /// The result is unknown (timed out, outcome unknown, unreadable). The command may still have
    /// executed, so this must never be presented as "not executed".
    /// </summary>
    Unknown,
}

/// <summary>
/// Optional capability for providers that can report the physical completion of a command they accepted.
/// </summary>
/// <remarks>
/// Implementations perform exactly one bounded read: no polling and never resending the command.
/// Any read failure is <see cref="BackendControlCompletion.Unknown"/>.
/// </remarks>
public interface ISupportsControlCompletion
{
    /// <summary>Reads the physical completion of an accepted command once.</summary>
    /// <param name="baseUrl">The printer's backend URL.</param>
    /// <param name="providerCommandId">The provider command id from <see cref="BackendControlOutcome.ProviderCommandId"/>.</param>
    /// <param name="credential">Optional credential.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The completion; Unknown when it cannot be read.</returns>
    Task<BackendControlCompletion> GetControlCompletionAsync(
        string baseUrl,
        string providerCommandId,
        PrinterCredential? credential = null,
        CancellationToken ct = default);
}
