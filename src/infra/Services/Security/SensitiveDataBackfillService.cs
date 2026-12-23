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
    /// <remarks><see cref="Changed"/> is informational: concurrently edited values are re-read and counted by their final state.</remarks>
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
/// counted as failed without stopping the remaining values. A value edited concurrently is re-read
/// and classified again, so the counts describe what is actually stored.
/// The run never throws except on caller cancellation; failures and timeouts are recorded in
/// <see cref="SensitiveDataBackfillStatus"/>.
/// </summary>
public sealed class SensitiveDataBackfillService(
    AppDbContext db,
    IDataProtectionProvider dataProtectionProvider,
    SensitiveDataBackfillStatus status,
    ILogger<SensitiveDataBackfillService> logger)
{
    // Data Protection payloads start with the base64 of the magic header 0x09F0C9F0, whose first
    // 30 bits always encode as "CfDJ8".
    private const string ProtectedPrefix = "CfDJ8";

    // SQL Server compares case-insensitively and ignores trailing spaces by default. A binary
    // collation plus a terminator makes the conditional update an exact, ordinal comparison.
    private const string SqlServerBinaryCollation = "Latin1_General_BIN2";
    private const string Terminator = "|";

    private const int MaxAttemptsPerValue = 3;

    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector(SensitiveDataProtector.Purpose);

    /// <summary>Gets the overall time budget for one run; an unfinished run is reported as failed.</summary>
    internal TimeSpan Deadline { get; init; } = TimeSpan.FromMinutes(2);

    private bool UseBinaryComparison =>
        string.Equals(db.Database.ProviderName, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal);

    /// <summary>
    /// Runs the backfill. Returns null when the run failed or did not finish within <see cref="Deadline"/>.
    /// </summary>
    public async Task<SensitiveDataBackfillResult?> RunAsync(CancellationToken ct = default)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Deadline);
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
                .Where(p => p.ApiKey != null)
                .Select(p => new Row(p.Id, p.ApiKey!))
                .ToListAsync(deadline.Token).ConfigureAwait(false);
            await BackfillAsync(tally, apiKeys, new Column(MaxLength<Printer>(nameof(Printer.ApiKey)), ReadPrinterApiKeyAsync, UpdatePrinterApiKeyAsync), deadline.Token).ConfigureAwait(false);

            List<Row> passwords = await db.Printers.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.Password != null)
                .Select(p => new Row(p.Id, p.Password!))
                .ToListAsync(deadline.Token).ConfigureAwait(false);
            await BackfillAsync(tally, passwords, new Column(MaxLength<Printer>(nameof(Printer.Password)), ReadPrinterPasswordAsync, UpdatePrinterPasswordAsync), deadline.Token).ConfigureAwait(false);

            List<Row> secrets = await db.WebhookSubscriptions.IgnoreQueryFilters().AsNoTracking()
                .Where(w => w.Secret != null)
                .Select(w => new Row(w.Id, w.Secret!))
                .ToListAsync(deadline.Token).ConfigureAwait(false);
            await BackfillAsync(tally, secrets, new Column(MaxLength<WebhookSubscription>(nameof(WebhookSubscription.Secret)), ReadWebhookSecretAsync, UpdateWebhookSecretAsync), deadline.Token).ConfigureAwait(false);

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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status.RecordFailed();
            throw;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            status.RecordFailed();
            logger.LogWarning("Sensitive data backfill did not finish within {Deadline}", Deadline);
            return null;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or NotSupportedException
            or CryptographicException or TimeoutException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Startup continues; the credential-encryption health check reports the failure.
            status.RecordFailed();
            logger.LogWarning("Sensitive data backfill failed: {ExceptionType}", ex.GetType().Name);
            return null;
        }
    }

    // Conditional updates never overwrite a value that changed after it was read.
    internal IQueryable<Printer> PrintersWithApiKey(Guid id, string original)
    {
        IQueryable<Printer> printers = db.Printers.IgnoreQueryFilters();
        if (UseBinaryComparison)
        {
            string terminated = original + Terminator;
            return printers.Where(p => p.Id == id && EF.Functions.Collate(p.ApiKey + Terminator, SqlServerBinaryCollation) == terminated);
        }

        return printers.Where(p => p.Id == id && p.ApiKey == original);
    }

    internal IQueryable<Printer> PrintersWithPassword(Guid id, string original)
    {
        IQueryable<Printer> printers = db.Printers.IgnoreQueryFilters();
        if (UseBinaryComparison)
        {
            string terminated = original + Terminator;
            return printers.Where(p => p.Id == id && EF.Functions.Collate(p.Password + Terminator, SqlServerBinaryCollation) == terminated);
        }

        return printers.Where(p => p.Id == id && p.Password == original);
    }

    internal IQueryable<WebhookSubscription> WebhooksWithSecret(Guid id, string original)
    {
        IQueryable<WebhookSubscription> webhooks = db.WebhookSubscriptions.IgnoreQueryFilters();
        if (UseBinaryComparison)
        {
            string terminated = original + Terminator;
            return webhooks.Where(w => w.Id == id && EF.Functions.Collate(w.Secret + Terminator, SqlServerBinaryCollation) == terminated);
        }

        return webhooks.Where(w => w.Id == id && w.Secret == original);
    }

    private Task<int> UpdatePrinterApiKeyAsync(Guid id, string original, string value, CancellationToken ct) =>
        PrintersWithApiKey(id, original).ExecuteUpdateAsync(s => s.SetProperty(p => p.ApiKey, value), ct);

    private Task<int> UpdatePrinterPasswordAsync(Guid id, string original, string value, CancellationToken ct) =>
        PrintersWithPassword(id, original).ExecuteUpdateAsync(s => s.SetProperty(p => p.Password, value), ct);

    private Task<int> UpdateWebhookSecretAsync(Guid id, string original, string value, CancellationToken ct) =>
        WebhooksWithSecret(id, original).ExecuteUpdateAsync(s => s.SetProperty(w => w.Secret, value), ct);

    private Task<string?> ReadPrinterApiKeyAsync(Guid id, CancellationToken ct) =>
        db.Printers.IgnoreQueryFilters().AsNoTracking().Where(p => p.Id == id).Select(p => p.ApiKey).FirstOrDefaultAsync(ct);

    private Task<string?> ReadPrinterPasswordAsync(Guid id, CancellationToken ct) =>
        db.Printers.IgnoreQueryFilters().AsNoTracking().Where(p => p.Id == id).Select(p => p.Password).FirstOrDefaultAsync(ct);

    private Task<string?> ReadWebhookSecretAsync(Guid id, CancellationToken ct) =>
        db.WebhookSubscriptions.IgnoreQueryFilters().AsNoTracking().Where(w => w.Id == id).Select(w => w.Secret).FirstOrDefaultAsync(ct);

    private async Task BackfillAsync(Tally tally, List<Row> rows, Column column, CancellationToken ct)
    {
        foreach (Row row in rows)
        {
            ct.ThrowIfCancellationRequested();
            bool changed = false;
            string? current = row.Value;
            for (int attempt = 1; attempt <= MaxAttemptsPerValue; attempt++)
            {
                if (string.IsNullOrEmpty(current))
                {
                    // Empty (filtered here, not in SQL, because SQL Server treats spaces-only as empty),
                    // or cleared/deleted concurrently: nothing remains to protect.
                    break;
                }

                if (current.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
                {
                    if (CanUnprotect(current))
                    {
                        tally.AlreadyProtected++;
                    }
                    else
                    {
                        tally.Unreadable++;
                    }

                    break;
                }

                string protectedValue = _protector.Protect(current);
                if (protectedValue.Length > column.MaxLength)
                {
                    tally.Failed++;
                    break;
                }

                int updated;
                try
                {
                    updated = await column.Update(row.Id, current, protectedValue, ct).ConfigureAwait(false);
                }
                catch (DbException ex)
                {
                    tally.Failed++;
                    logger.LogWarning("Sensitive data backfill could not store a value: {ExceptionType}", ex.GetType().Name);
                    break;
                }

                if (updated > 0)
                {
                    tally.Protected++;
                    break;
                }

                changed = true;
                if (attempt >= MaxAttemptsPerValue)
                {
                    // Still changing: the stored state is unknown, so it needs attention.
                    tally.Failed++;
                    break;
                }

                current = await column.Read(row.Id, ct).ConfigureAwait(false);
            }

            if (changed)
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

    private sealed record Column(
        int? MaxLength,
        Func<Guid, CancellationToken, Task<string?>> Read,
        Func<Guid, string, string, CancellationToken, Task<int>> Update);

    private sealed class Tally
    {
        public int Protected { get; set; }

        public int AlreadyProtected { get; set; }

        public int Unreadable { get; set; }

        public int Changed { get; set; }

        public int Failed { get; set; }
    }
}
