using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Domain.Notifications;
using Farm.Infrastructure.Services.Printers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Catalog;

/// <summary>Retires unread catalog alerts when their reviewed values are no longer pending.</summary>
internal static class CatalogUpdateNotifications
{
    public static async Task<HashSet<(Guid PrinterId, Guid UserId)>> ReconcileAsync(
        AppDbContext db,
        IReadOnlyCollection<Printer> printers,
        ILogger logger,
        CancellationToken ct)
    {
        Dictionary<Guid, string?> pending = printers.ToDictionary(
            printer => printer.Id,
            printer => PrinterModelTemplateDiff.GetDifferences(printer).Count == 0
                ? null
                : PrinterModelTemplateDiff.GetReviewFingerprint(printer));
        List<Notification> notifications = await db.Notifications
            .Where(notification => notification.Type == NotificationType.CatalogUpdateAvailable && !notification.IsRead)
            .ToListAsync(ct);
        var notified = new HashSet<(Guid PrinterId, Guid UserId)>();

        foreach (Notification notification in notifications)
        {
            try
            {
                using JsonDocument metadata = JsonDocument.Parse(notification.Metadata ?? "{}");
                if (metadata.RootElement.ValueKind != JsonValueKind.Object
                    || !metadata.RootElement.TryGetProperty("printerId", out JsonElement id)
                    || id.ValueKind != JsonValueKind.String
                    || !id.TryGetGuid(out Guid printerId)
                    || !pending.TryGetValue(printerId, out string? fingerprint))
                {
                    continue;
                }

                if (fingerprint is not null
                    && metadata.RootElement.TryGetProperty("reviewFingerprint", out JsonElement revision)
                    && revision.ValueKind == JsonValueKind.String
                    && string.Equals(revision.GetString(), fingerprint, StringComparison.Ordinal))
                {
                    notified.Add((printerId, notification.UserId));
                    continue;
                }

                notification.IsRead = true;
                notification.ReadAt = DateTime.UtcNow;
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "Cannot reconcile catalog notification {NotificationId}: invalid metadata", notification.Id);
            }
        }

        return notified;
    }
}
