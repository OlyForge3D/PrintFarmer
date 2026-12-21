using Farm.Infrastructure.Data;
using Farm.Infrastructure.Data.Interceptors;
using Farm.Infrastructure.Domain.Webhooks;
using Farm.Infrastructure.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace Farm.Infrastructure.Repositories.Webhooks;

/// <summary>
/// EF Core implementation of webhook repository.
/// Signing secrets are encrypted at rest on every write; WebhookService decrypts them before signing.
/// </summary>
public class EfWebhookRepository(AppDbContext db, ISensitiveDataProtector sensitiveDataProtector) : IWebhookRepository
{
    private readonly AppDbContext _db = db;
    private readonly ISensitiveDataProtector _sensitiveDataProtector = sensitiveDataProtector;

    public async Task<List<WebhookSubscription>> GetAllAsync(CancellationToken ct = default)
    {
        return await _db.WebhookSubscriptions
            .OrderByDescending(w => w.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task<WebhookSubscription?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        return await _db.WebhookSubscriptions.FindAsync([id], ct);
    }

    public async Task<bool> ExistsAsync(Guid id, CancellationToken ct = default)
    {
        return await _db.WebhookSubscriptions.AnyAsync(w => w.Id == id, ct);
    }

    public async Task AddAsync(WebhookSubscription webhook, CancellationToken ct = default)
    {
        _db.WebhookSubscriptions.Add(webhook);
        await SaveWithProtectedSecretsAsync(ct);
    }

    public async Task UpdateAsync(WebhookSubscription webhook, CancellationToken ct = default)
    {
        _db.WebhookSubscriptions.Update(webhook);
        await SaveWithProtectedSecretsAsync(ct);
    }

    public async Task DeleteAsync(WebhookSubscription webhook, CancellationToken ct = default)
    {
        _db.WebhookSubscriptions.Remove(webhook);
        await _db.SaveChangesAsync(ct);
    }

    public async Task<List<WebhookDeliveryLog>> GetDeliveryLogsAsync(Guid webhookId, int limit, CancellationToken ct = default)
    {
        return await _db.WebhookDeliveryLogs
            .Where(d => d.WebhookSubscriptionId == webhookId)
            .OrderByDescending(d => d.CreatedAt)
            .Take(Math.Clamp(limit, 1, 200))
            .ToListAsync(ct);
    }

    public Task SaveChangesAsync(CancellationToken ct = default)
    {
        return SaveWithProtectedSecretsAsync(ct);
    }

    private Task<int> SaveWithProtectedSecretsAsync(CancellationToken ct)
    {
        foreach (var entry in _db.ChangeTracker.Entries<WebhookSubscription>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified
                && !string.IsNullOrEmpty(entry.Entity.Secret)
                && !IsProtected(entry.Entity.Secret))
            {
                entry.Entity.Secret = _sensitiveDataProtector.Protect(entry.Entity.Secret);
            }
        }

        return _db.SaveChangesAsync(ct);
    }

    // The prefix/length heuristic alone would let a "CfDJ..." plaintext secret skip encryption,
    // so only a value that actually unprotects counts as already protected.
    private bool IsProtected(string value) =>
        SensitiveDataEncryptionInterceptor.IsAlreadyEncrypted(value)
        && !string.Equals(_sensitiveDataProtector.Unprotect(value), value, StringComparison.Ordinal);
}
