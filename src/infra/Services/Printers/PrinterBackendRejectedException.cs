// <copyright file="PrinterBackendRejectedException.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Thrown by a backend client from a direct (bool-returning) control method when it can prove the
/// command was refused and not applied, for example a printer answer of <c>ok:false</c> or a server-side
/// validation failure before the command reached the printer.
/// </summary>
/// <remarks>
/// Opt-in: a backend that cannot prove the refusal must keep returning <see langword="false"/>, which the
/// API reports as an unknown outcome. Never throw this for lost, timed-out or unreadable responses.
/// </remarks>
public sealed class PrinterBackendRejectedException : Exception
{
    public PrinterBackendRejectedException()
        : this("backend_control_rejected", "The printer refused the command.")
    {
    }

    public PrinterBackendRejectedException(string message)
        : this("backend_control_rejected", message)
    {
    }

    public PrinterBackendRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = "backend_control_rejected";
    }

    public PrinterBackendRejectedException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    /// <summary>Backend-specific refusal code, recorded on the actuation attempt.</summary>
    public string Code { get; }
}
