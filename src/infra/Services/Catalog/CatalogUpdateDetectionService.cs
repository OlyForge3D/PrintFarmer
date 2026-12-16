using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Domain.Notifications;
using Farm.Infrastructure.Repositories.Users;
using Farm.Infrastructure.Services.Background;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Farm.Infrastructure.Services.Catalog;

/// <summary>
/// Background service that periodically checks whether any printer's linked catalog
/// model has template values that differ from the printer's stored configuration.
/// When drift is detected, in-app notifications are created for all active users,
/// and — if <see cref="CatalogUpdateSettings.AutoApply"/> is enabled — the template
/// fills missing values automatically. Existing values still require explicit review.
/// </summary>
public class CatalogUpdateDetectionService(
    IServiceProvider serviceProvider,
    ILogger<CatalogUpdateDetectionService> logger,
    IOptionsMonitor<CatalogUpdateSettings> settingsMonitor,
    IBackgroundServiceMonitor serviceMonitor) : BackgroundService
{
    private const string ServiceId = "CatalogUpdateDetectionService";

    private readonly IServiceProvider _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
    private readonly ILogger<CatalogUpdateDetectionService> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly IOptionsMonitor<CatalogUpdateSettings> _settingsMonitor = settingsMonitor ?? throw new ArgumentNullException(nameof(settingsMonitor));
    private readonly IBackgroundServiceMonitor _serviceMonitor = serviceMonitor ?? throw new ArgumentNullException(nameof(serviceMonitor));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        CatalogUpdateSettings settings = _settingsMonitor.CurrentValue;

        _serviceMonitor.Register(
            ServiceId,
            "Catalog Update Detection",
            "Scans printers for available catalog model template updates and notifies users",
            "Catalog",
            "pf-icon-refresh",
            settings.IntervalSeconds,
            GetType());
        _serviceMonitor.ReportStarted(ServiceId);

        if (!settings.Enabled)
        {
            _logger.LogInformation("Catalog update detection service is disabled");
            _serviceMonitor.ReportEnabled(ServiceId, false);
            return;
        }

        _serviceMonitor.ReportEnabled(ServiceId, true);
        _logger.LogInformation(
            "Catalog update detection service started. Interval: {Interval}s, AutoApply: {AutoApply}",
            settings.IntervalSeconds,
            settings.AutoApply);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(settings.IntervalSeconds), stoppingToken);

                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                settings = _settingsMonitor.CurrentValue;
                if (!settings.Enabled)
                {
                    _logger.LogInformation("Catalog update detection disabled, pausing");
                    _serviceMonitor.ReportEnabled(ServiceId, false);
                    continue;
                }

                _serviceMonitor.ReportEnabled(ServiceId, true);
                await DetectAndHandleUpdatesAsync(settings, stoppingToken);
                _serviceMonitor.ReportSuccess(ServiceId, settings.IntervalSeconds);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Catalog update detection service stopping");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in catalog update detection service");
                _serviceMonitor.ReportError(ServiceId, ex.Message);
            }
        }

        _serviceMonitor.ReportStopped(ServiceId);
    }

    /// <summary>
    /// Internal (not private) so that <c>Farm.Infrastructure.Tests</c> (granted access via
    /// <c>InternalsVisibleTo</c> in <c>Properties/AssemblyInfo.TestsVisible.cs</c>) can exercise
    /// this method directly without running the full background-service polling loop.
    /// </summary>
    internal async Task DetectAndHandleUpdatesAsync(CatalogUpdateSettings settings, CancellationToken ct)
    {
        using IServiceScope scope = _serviceProvider.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        IUsersRepository usersRepository = scope.ServiceProvider.GetRequiredService<IUsersRepository>();

        // Load all enabled printers that have a real model assigned
        IQueryable<Printer> printerQuery = db.Printers
            .AsNoTracking()
            .Include(p => p.Model).ThenInclude(m => m!.SupportedFilamentTypes)
            .Include(p => p.Model).ThenInclude(m => m!.Toolheads).ThenInclude(t => t.NozzleModel)
            .Include(p => p.Toolheads).ThenInclude(t => t.NozzleModel)
            .Include(p => p.ServiceState)
            .AsSplitQuery()
            .Where(p => p.IsEnabled && p.Model != null);
        List<Printer> printers = await printerQuery.ToListAsync(ct);

        // Identify printers with template values that differ from their stored configuration.
        List<Printer> outdated = printers
            .Where(p => PrinterModelTemplateDiff.GetDifferences(p).Count > 0)
            .ToList();
        if (settings.AutoApply && outdated.Count > 0)
        {
            await AutoApplyUpdatesAsync(outdated, ct);

            // Auto-fill runs in isolated scopes. Notify only about the values still pending
            // after those writes, and bind the alert to the resulting review fingerprint.
            printers = await printerQuery.ToListAsync(ct);
            outdated = printers.Where(p => PrinterModelTemplateDiff.GetDifferences(p).Count > 0).ToList();
        }

        HashSet<(Guid PrinterId, Guid UserId)> alreadyNotified =
            await CatalogUpdateNotifications.ReconcileAsync(db, printers, _logger, ct);
        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync(ct);
        }

        if (outdated.Count == 0)
        {
            _logger.LogDebug("Catalog update detection: all {Total} printers are up to date", printers.Count);
            return;
        }

        _logger.LogInformation(
            "Catalog update detection: {Count}/{Total} printer(s) have catalog model updates available",
            outdated.Count,
            printers.Count);

        await NotifyUsersAsync(db, usersRepository, outdated, alreadyNotified, ct);
    }

    /// <summary>
    /// Fills missing catalog-managed values without replacing existing printer-specific values.
    /// Each printer is processed in its own service scope (fresh <see cref="AppDbContext"/> and
    /// <see cref="IPrintersService"/>) so that a failure applying one printer's template cannot
    /// leave partially-tracked changes in a shared change tracker that a later, successful
    /// iteration's <c>SaveChangesAsync</c> would unintentionally commit.
    /// </summary>
    private async Task AutoApplyUpdatesAsync(List<Printer> outdated, CancellationToken ct)
    {
        foreach (Printer readonly_p in outdated)
        {
            try
            {
                using IServiceScope iterationScope = _serviceProvider.CreateScope();
                AppDbContext db = iterationScope.ServiceProvider.GetRequiredService<AppDbContext>();
                IPrintersService printersService = iterationScope.ServiceProvider.GetRequiredService<IPrintersService>();

                // Reload with tracking for write operations
                Printer? p = await db.Printers
                    .Include(p => p.Model).ThenInclude(m => m!.SupportedFilamentTypes)
                    .Include(p => p.Model).ThenInclude(m => m!.Toolheads).ThenInclude(t => t.NozzleModel)
                    .Include(p => p.Toolheads).ThenInclude(t => t.NozzleModel)
                    .Include(p => p.ServiceState)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(x => x.Id == readonly_p.Id, ct);

                if (p is null || !p.IsEnabled)
                {
                    continue;
                }

                bool applied = printersService.ApplyMissingModelTemplateValues(p);
                if (applied)
                {
                    await db.SaveChangesAsync(ct);
                    _logger.LogInformation(
                        "[AutoApply] Filled missing catalog values for printer '{Name}' (model: '{Model}')",
                        p.Name, p.Model?.Name);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[AutoApply] Failed to apply catalog update to printer '{Name}'", readonly_p.Name);
            }
        }
    }

    /// <summary>
    /// Creates in-app notifications for active users about available catalog updates.
    /// Deduplicates per user and exact pending review; obsolete alerts are retired before this call.
    /// </summary>
    private async Task NotifyUsersAsync(
        AppDbContext db,
        IUsersRepository usersRepository,
        List<Printer> outdated,
        HashSet<(Guid PrinterId, Guid UserId)> alreadyNotified,
        CancellationToken ct)
    {
        IReadOnlyList<Farm.Infrastructure.Contracts.Auth.UserDto> allUsers = await usersRepository.GetUsersAsync(ct);
        IEnumerable<Farm.Infrastructure.Contracts.Auth.UserDto> activeUsers = allUsers.Where(u => u.IsActive);

        foreach (Printer printer in outdated)
        {
            string subject = $"Configuration update available: {printer.Name}";
            string body = $"The catalog model \"{printer.Model!.Name}\" has been updated. " +
                          $"Review the differing values for \"{printer.Name}\" and choose which saved settings to accept or keep.";

            string metadata = JsonSerializer.Serialize(new
            {
                printerId = printer.Id.ToString(),
                printerName = printer.Name,
                modelId = printer.ModelId.ToString(),
                modelName = printer.Model!.Name,
                reviewFingerprint = PrinterModelTemplateDiff.GetReviewFingerprint(printer)
            });

            foreach (Farm.Infrastructure.Contracts.Auth.UserDto user in activeUsers)
            {
                if (alreadyNotified.Contains((printer.Id, user.Id)))
                {
                    continue;
                }

                var notification = new Notification
                {
                    UserId = user.Id,
                    Type = NotificationType.CatalogUpdateAvailable,
                    Subject = subject,
                    Body = body,
                    Metadata = metadata,
                    CreatedAt = DateTime.UtcNow
                };

                db.Notifications.Add(notification);
            }

            _logger.LogInformation(
                "Created catalog update notifications for printer '{Name}' (model: '{Model}')",
                printer.Name, printer.Model.Name);
        }

        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync(ct);
        }
    }
}
