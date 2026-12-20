// <copyright file="ControlCompletionReferences.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Issues opaque, expiring references to an accepted provider command, bound to the printer that accepted it.
/// </summary>
/// <remarks>
/// Some providers expose server-scoped command records, so a raw provider id is never accepted back
/// from a client. A reference only resolves for the printer it was issued for and only until it expires.
/// </remarks>
public sealed class ControlCompletionReferences(IDataProtectionProvider dataProtectionProvider)
{
    /// <summary>Data protection purpose isolating completion references from other protected payloads.</summary>
    public const string Purpose = "PrintFarmer.Printers.ControlCompletion.v1";

    /// <summary>How long a reference can be read after the command was accepted.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private const string Version = "v1";
    private const int MaxReferenceLength = 2048;

    private readonly ITimeLimitedDataProtector _protector =
        dataProtectionProvider.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    /// <summary>Creates a reference for an accepted provider command.</summary>
    /// <param name="printerId">The printer that accepted the command.</param>
    /// <param name="providerCommandId">The provider command id.</param>
    /// <returns>An opaque reference safe to return to the client.</returns>
    public string Protect(Guid printerId, string providerCommandId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerCommandId);
        return _protector.Protect($"{Version}|{printerId:N}|{providerCommandId}", Lifetime);
    }

    /// <summary>Resolves a reference issued for <paramref name="printerId"/>.</summary>
    /// <param name="reference">The client-supplied reference.</param>
    /// <param name="printerId">The printer named by the request.</param>
    /// <param name="providerCommandId">The provider command id when the reference is valid.</param>
    /// <returns>False for malformed, expired, tampered or foreign-printer references.</returns>
    public bool TryUnprotect(string? reference, Guid printerId, [NotNullWhen(true)] out string? providerCommandId)
    {
        providerCommandId = null;
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > MaxReferenceLength)
        {
            return false;
        }

        string payload;
        try
        {
            payload = _protector.Unprotect(reference);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }

        string[] parts = payload.Split('|', 3);
        if (parts.Length != 3 ||
            parts[0] != Version ||
            !Guid.TryParseExact(parts[1], "N", out Guid issuedFor) ||
            issuedFor != printerId ||
            string.IsNullOrWhiteSpace(parts[2]))
        {
            return false;
        }

        providerCommandId = parts[2];
        return true;
    }
}
