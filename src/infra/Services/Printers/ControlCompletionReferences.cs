// <copyright file="ControlCompletionReferences.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Issues opaque, expiring references to a provider command, bound to the printer and backend endpoint that recorded it.
/// </summary>
/// <remarks>
/// Some providers expose server-scoped command records, so a raw provider id is never accepted back
/// from a client. A reference only resolves for the printer it was issued for and only until it expires.
/// The endpoint fingerprint lets the reader refuse a record from a server the printer was repointed to.
/// </remarks>
public sealed class ControlCompletionReferences(IDataProtectionProvider dataProtectionProvider, TimeProvider? timeProvider = null)
{
    /// <summary>Data protection purpose isolating completion references from other protected payloads.</summary>
    public const string Purpose = "PrintFarmer.Printers.ControlCompletion.v1";

    /// <summary>How long a reference can be read after the command was accepted.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private const string Version = "v1";
    private const int MaxReferenceLength = 2048;
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ITimeLimitedDataProtector _protector =
        dataProtectionProvider.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    /// <summary>Creates a reference for a provider command.</summary>
    /// <param name="printerId">The printer that recorded the command.</param>
    /// <param name="endpointFingerprint">Fingerprint of the backend endpoint the command was sent to.</param>
    /// <param name="providerCommandId">The provider command id.</param>
    /// <returns>An opaque reference safe to return to the client.</returns>
    public string Protect(Guid printerId, string endpointFingerprint, string providerCommandId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerCommandId);
        if (endpointFingerprint.Contains('|', StringComparison.Ordinal))
        {
            throw new ArgumentException("The endpoint fingerprint cannot contain '|'.", nameof(endpointFingerprint));
        }

        DateTimeOffset issued = _clock.GetUtcNow();
        string issuedAt = issued.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return _protector.Protect(
            $"{Version}|{printerId:N}|{endpointFingerprint}|{issuedAt}|{providerCommandId}",
            issued + Lifetime);
    }

    /// <summary>Resolves a reference issued for <paramref name="printerId"/>.</summary>
    /// <param name="reference">The client-supplied reference.</param>
    /// <param name="printerId">The printer named by the request.</param>
    /// <param name="target">The provider command and the endpoint it was sent to, when the reference is valid.</param>
    /// <returns>False for malformed, expired, tampered or foreign-printer references.</returns>
    public bool TryUnprotect(string? reference, Guid printerId, [NotNullWhen(true)] out ControlCompletionTarget? target)
    {
        target = null;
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

        string[] parts = payload.Split('|', 5);
        if (parts.Length != 5 ||
            parts[0] != Version ||
            !Guid.TryParseExact(parts[1], "N", out Guid issuedFor) ||
            issuedFor != printerId ||
            string.IsNullOrWhiteSpace(parts[2]) ||
            !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out long issuedSeconds) ||
            string.IsNullOrWhiteSpace(parts[4]))
        {
            return false;
        }

        DateTimeOffset now = _clock.GetUtcNow();
        DateTimeOffset issued;
        try
        {
            issued = DateTimeOffset.FromUnixTimeSeconds(issuedSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        if (issued > now + ClockSkew || now - issued > Lifetime)
        {
            return false;
        }

        target = new ControlCompletionTarget(parts[4], parts[2]);
        return true;
    }
}

/// <summary>A provider command recovered from a completion reference.</summary>
/// <param name="ProviderCommandId">The provider command id.</param>
/// <param name="EndpointFingerprint">Fingerprint of the backend endpoint the command was sent to.</param>
public sealed record ControlCompletionTarget(string ProviderCommandId, string EndpointFingerprint);
