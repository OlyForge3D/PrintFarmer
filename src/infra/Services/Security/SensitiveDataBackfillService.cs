using System.Data.Common;
using System.Security.Cryptography;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Domain.Webhooks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Security;

/// <summary>
/// Counts from one backfill run. Never contains credential values.
/// </summary>
public sealed record SensitiveDataBackfillResult(int Protected, int AlreadyProtected, int Unreadable, int Changed, int Failed = 0)
{
    /// <summary>Gets a value indicating whether stored values remain that need administrator attention.</summary>
    public bool NeedsAttention => Unreadable > 0 || Failed > 0;
}

/// <summary>
/// Latest backfill outcome for health reporting.
/// </summary>
public sealed class SensitiveDataBackfillStatus
{
    private volatile SensitiveDataBackfillSnapshot? _snapshot;

    public SensitiveDataBackfillSnapshot? Current => _snapshot;

    public void RecordCompleted(SensitiveDataBackfillResult result) => _snapshot = new SensitiveDataBackfillSnapshot(result, Failed: false);

    public void RecordFailed() => _snapshot = new SensitiveDataBackfillSnapshot(null, Failed: true);
}

/// <summary>
/// Latest backfill outcome; <see cref="Result"/> is null when the run failed.
/// </summary>
public sealed record SensitiveDataBackfillSnapshot(SensitiveDataBackfillResult? Result, bool Failed);

/// <summary>
/// Protects legacy plaintext printer credentials and webhook secrets that predate encryption at rest.
/// Each value is protected at most once, with the same purpose used by <see cref="SensitiveDataProtector"/>.
/// Values that look protected but cannot be unprotected are left unchanged and only counted.
/// A value that cannot be stored (for example, protected output exceeding the column length) is
/// counted as failed without stopping the remaining values.
/// </summary>
public sealed class SensitiveDataBackfillService(
    AppDbContext db,
    IDataProtectionProvider dataProtectionProvider,
    SensitiveDataBackfillStatus status,
    ILogger<SensitiveDataBackfillService> logger)
{
    // Data Protection payloads start with the base64 of the magic header 0x09F0C9F0.
    private const string ProtectedPrefix = "CfDJ";

    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector(SensitiveDataProtector.Purpose);

    public async Task<SensitiveDataBackfillResult> RunAsync(CancellationToken ct = default)
    {
        try
        {
            if (!db.Database.IsRelational())
            {
                SensitiveDataBackfillResult empty = new(0, 0, 0, 0);
                status.RecordCompleted(empty);
                return empty;
            }

            Tally tally = new();

            List<Row> apiKeys = await db.Printers.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.ApiKey != null && p.ApiKey != string.Empty)
                .Select(p => new Row(p.Id, p.ApiKey!))
                .ToListAsync(ct).ConfigureAwait(false);
            await BackfillAsync(tally, apiKeys, MaxLength<Printer>(nameof(Printer.ApiKey)), UpdatePrinterApiKeyAsync, ct).ConfigureAwait(false);

            List<Row> passwords = await db.Printers.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.Password != null && p.Password != string.Empty)
                .Select(p => new Row(p.Id, p.Password!))
                .ToListAsync(ct).ConfigureAwait(false);
            await BackfillAsync(tally, passwords, MaxLength<Printer>(nameof(Printer.Password)), UpdatePrinterPasswordAsync, ct).ConfigureAwait(false);

            List<Row> secrets = await db.WebhookSubscriptions.IgnoreQueryFilters().AsNoTracking()
                .Where(w => w.Secret != null && w.Secret != string.Empty)
                .Select(w => new Row(w.Id, w.Secret!))
                .ToListAsync(ct).ConfigureAwait(false);
            await BackfillAsync(tally, secrets, MaxLength<WebhookSubscription>(nameof(WebhookSubscription.Secret)), UpdateWebhookSecretAsync, ct).ConfigureAwait(false);

            SensitiveDataBackfillResult result = new(tally.Protected, tally.AlreadyProtected, tally.Unreadable, tally.Changed, tally.Failed);
            status.RecordCompleted(result);
            if (result.Protected > 0 || result.Changed > 0 || result.NeedsAttention)
            {
                logger.LogInformation(
                    "Sensitive data backfill: {Protected} protected, {AlreadyProtected} already protected, {Unreadable} unreadable, {Changed} changed concurrently, {Failed} failed",
                    result.Protected,
                    result.AlreadyProtected,
                    result.Unreadable,
                    result.Changed,
                    result.Failed);
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            status.RecordFailed();
            logger.LogWarning("Sensitive data backfill failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    // Conditional updates never overwrite a value that changed after it was read.
    private Task<int> UpdatePrinterApiKeyAsync(Guid id, string original, string value, CancellationToken ct) =>
        db.Printers.IgnoreQueryFilters()
            .Where(p => p.Id == id && p.ApiKey == original)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ApiKey, value), ct);

    private Task<int> UpdatePrinterPasswordAsync(Guid id, string original, string value, CancellationToken ct) =>
        db.Printers.IgnoreQueryFilters()
            .Where(p => p.Id == id && p.Password == original)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Password, value), ct);

    private Task<int> UpdateWebhookSecretAsync(Guid id, string original, string value, CancellationToken ct) =>
        db.WebhookSubscriptions.IgnoreQueryFilters()
            .Where(w => w.Id == id && w.Secret == original)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.Secret, value), ct);

    private async Task BackfillAsync(
        Tally tally,
        List<Row> rows,
        int? maxLength,
        Func<Guid, string, string, CancellationToken, Task<int>> update,
        CancellationToken ct)
    {
        foreach (Row row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row.Value.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            {
                if (CanUnprotect(row.Value))
                {
                    tally.AlreadyProtected++;
                }
                else
                {
                    tally.Unreadable++;
                }

                continue;
            }

            string protectedValue = _protector.Protect(row.Value);
            if (protectedValue.Length > maxLength)
            {
                tally.Failed++;
                continue;
            }

            int updated;
            try
            {
                updated = await update(row.Id, row.Value, protectedValue, ct).ConfigureAwait(false);
            }
            catch (DbException ex)
            {
                tally.Failed++;
                logger.LogWarning("Sensitive data backfill could not store a value: {ExceptionType}", ex.GetType().Name);
                continue;
            }

            if (updated > 0)
            {
                tally.Protected++;
            }
            else
            {
                tally.Changed++;
            }
        }
    }

    private int? MaxLength<TEntity>(string property) =>
        db.Model.FindEntityType(typeof(TEntity))?.FindProperty(property)?.GetMaxLength();

    private bool CanUnprotect(string value)
    {
        try
        {
            _ = _protector.Unprotect(value);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed record Row(Guid Id, string Value);

    private sealed class Tally
    {
        public int Protected { get; set; }

        public int AlreadyProtected { get; set; }

        public int Unreadable { get; set; }

        public int Changed { get; set; }

        public int Failed { get; set; }
    }
}
