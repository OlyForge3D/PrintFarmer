using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.PrusaConnectLocal;

/// <summary>
/// A printer an administrator may identify a device as. <c>UnavailableReason</c> is set when the printer is
/// listed for context but cannot be picked now.
/// </summary>
public sealed record PrusaConnectLocalResolutionCandidateDto(
    Guid PrinterId,
    string Name,
    PrinterBackend Backend,
    string? ModelName,
    bool ModelKnown,
    bool IsEnabled,
    string? Host,
    string? UnavailableReason);

/// <summary>Identifies a device as an existing printer, or adds it as a new printer.</summary>
public sealed class ResolvePrusaConnectLocalDeviceRequest
{
    /// <summary>The existing printer the device is. Mutually exclusive with <see cref="AddAsNew"/>.</summary>
    public Guid? PrinterId { get; set; }

    /// <summary>Adds the device as a new printer.</summary>
    public bool AddAsNew { get; set; }
}

/// <summary>
/// Outcome of a manual resolution. <c>Error</c> is an operator-facing refusal; <c>ErrorCode</c> marks refusals a
/// client must handle specially.
/// </summary>
public sealed record PrusaConnectLocalResolutionResult(
    PrusaConnectLocalDeviceDto? Device,
    string? Error,
    bool NotFound = false,
    string? ErrorCode = null)
{
    /// <summary>
    /// A printer was added but could not be linked. No longer emitted now that add-as-new is one fenced
    /// transaction; kept so clients that handle it stay compatible.
    /// </summary>
    public const string AddedButUnlinked = "addedButUnlinked";

    internal static PrusaConnectLocalResolutionResult Missing { get; } = new(null, null, NotFound: true);

    internal static PrusaConnectLocalResolutionResult Refused(string error, string? code = null) => new(null, error, ErrorCode: code);
}

/// <summary>Manual resolution of devices the sync could not match on its own.</summary>
public interface IPrusaConnectLocalDeviceResolutionService
{
    /// <summary>Lists same-model printers the device may be. Null when the server or device does not exist.</summary>
    Task<IReadOnlyList<PrusaConnectLocalResolutionCandidateDto>?> ListCandidatesAsync(Guid serverId, Guid deviceRowId, CancellationToken ct);

    /// <summary>
    /// Links the device to an existing printer, switching that printer to this device in place (keeping its
    /// identity, history and settings), or adds it as a new printer.
    /// </summary>
    Task<PrusaConnectLocalResolutionResult> ResolveAsync(Guid serverId, Guid deviceRowId, ResolvePrusaConnectLocalDeviceRequest request, string actor, CancellationToken ct);

    /// <summary>Restores the printer's previous connection and returns the device to needing resolution.</summary>
    Task<PrusaConnectLocalResolutionResult> UndoAsync(Guid serverId, Guid deviceRowId, string actor, CancellationToken ct);
}

/// <inheritdoc />
public sealed class PrusaConnectLocalDeviceResolutionService(
    AppDbContext db,
    ISensitiveDataProtector protector,
    IPrinterMonitoringReader monitoring,
    IPrusaConnectLocalPrinterEnroller enroller,
    IPrusaConnectLocalServerService servers,
    ILogger<PrusaConnectLocalDeviceResolutionService> logger,
    IPrusaConnectLocalSyncCoordinator coordinator,
    IPrinterCacheInvalidator? cacheInvalidator = null,
    TimeProvider? timeProvider = null,
    IPrinterBackendCapabilitiesService? capabilities = null,
    Farm.Infrastructure.Services.Queue.IQueueSubscriptionMembershipNotifier? membershipNotifier = null,
    Farm.Infrastructure.Services.Cameras.IPrinterCameraSyncTrigger? cameraSyncTrigger = null) : IPrusaConnectLocalDeviceResolutionService
{
    internal const string NotResolvable = "Only devices that need resolution can be resolved.";
    internal const string KeyUnreadable = "The server's stored API key cannot be read. Enter the API key again.";
    internal const string NothingToUndo = "There is no earlier connection to switch back to.";
    internal const string SnapshotUnreadable = "The earlier connection can no longer be read, so it cannot be restored.";
    internal const string ActiveWork = "It has an active or assigned print job. Try again when it is idle.";
    internal const string UnresolvedStart = "A print start on it has not been resolved yet. Resolve it in the queue first.";

    private static readonly PrusaConnectLocalDeviceState[] ResolvableStates =
    [
        PrusaConnectLocalDeviceState.IdentityUnverified,
        PrusaConnectLocalDeviceState.MigrationCandidate,
        PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere,
    ];

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<IReadOnlyList<PrusaConnectLocalResolutionCandidateDto>?> ListCandidatesAsync(Guid serverId, Guid deviceRowId, CancellationToken ct)
    {
        PrusaConnectLocalDevice? device = await db.PrusaConnectLocalDevices
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.ServerId == serverId && d.Id == deviceRowId, ct)
            .ConfigureAwait(false);
        if (device is null)
        {
            return null;
        }

        List<Printer> printers = await db.Printers
            .AsNoTracking()
            .Include(p => p.Model)
            .Where(p => p.Backend == (int)PrinterBackend.PrusaLink || p.Backend == (int)PrinterBackend.PrusaConnectLocal)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        Dictionary<Guid, string?> linkedTo = await db.PrusaConnectLocalDevices
            .AsNoTracking()
            .Where(d => d.PrinterId != null && d.Id != device.Id)
            .ToDictionaryAsync(d => d.PrinterId!.Value, d => d.Name, ct)
            .ConfigureAwait(false);

        List<PrusaConnectLocalResolutionCandidateDto> candidates = [];
        List<Printer> listed = printers
            .Where(p => PrusaConnectLocalServerSyncService.MayBeSameModel(device.Model, p, includeUpgrades: true))
            .ToList();
        List<Guid> pickable = listed
            .Where(p => !linkedTo.ContainsKey(p.Id) && PrusaConnectLocalServerSyncService.UpgradeOnlyCatalogModel(device.Model, p) is null)
            .Select(p => p.Id)
            .ToList();
        IReadOnlyDictionary<Guid, string> busy = await DescribeBusyAsync(pickable, ct).ConfigureAwait(false);
        foreach (Printer printer in listed)
        {
            string? reason = linkedTo.TryGetValue(printer.Id, out string? otherDevice)
                ? $"Already linked to Prusa Connect Local device \"{otherDevice ?? "unnamed"}\"."
                : PrusaConnectLocalServerSyncService.UpgradeOnlyCatalogModel(device.Model, printer) is string deviceCatalogModel
                    ? $"Different model ({printer.Model?.Name?.Trim()}). Update its model to {deviceCatalogModel} first."
                    : busy.GetValueOrDefault(printer.Id);
            candidates.Add(new PrusaConnectLocalResolutionCandidateDto(
                printer.Id,
                printer.Name,
                (PrinterBackend)printer.Backend,
                printer.Model?.Name,
                PrusaConnectLocalServerSyncService.ModelsComparable(device.Model, printer),
                printer.IsEnabled,
                Uri.TryCreate(printer.OriginalServerUrl ?? printer.ServerUrl, UriKind.Absolute, out Uri? uri) ? uri.Authority : null,
                reason));
        }

        return candidates
            .OrderBy(c => c.UnavailableReason is not null)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalResolutionResult> ResolveAsync(
        Guid serverId,
        Guid deviceRowId,
        ResolvePrusaConnectLocalDeviceRequest request,
        string actor,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.AddAsNew == request.PrinterId.HasValue)
        {
            throw new ArgumentException("Choose either an existing printer or addAsNew.");
        }

        await using IPrusaConnectLocalSyncLease lease = await AcquireLeaseAsync(ct).ConfigureAwait(false);
        PrusaConnectLocalDevice? device = await db.PrusaConnectLocalDevices
            .Include(d => d.Server)
            .FirstOrDefaultAsync(d => d.ServerId == serverId && d.Id == deviceRowId, ct)
            .ConfigureAwait(false);
        if (device?.Server is null)
        {
            return PrusaConnectLocalResolutionResult.Missing;
        }

        if (!device.PresentOnServer || device.PrinterId is not null || !ResolvableStates.Contains(device.State))
        {
            return PrusaConnectLocalResolutionResult.Refused(NotResolvable);
        }

        if (!device.Server.IsEnabled)
        {
            return PrusaConnectLocalResolutionResult.Refused($"Enable \"{device.Server.Name}\" before resolving its devices.");
        }

        // Only an unverified identity may be a new printer. The other states are an exact serial or device match.
        if (request.AddAsNew && device.State != PrusaConnectLocalDeviceState.IdentityUnverified)
        {
            string conflict = await PrinterNameAsync(device.ConflictPrinterId, ct).ConfigureAwait(false) ?? "an existing printer";
            return PrusaConnectLocalResolutionResult.Refused(
                $"\"{device.Name ?? "This device"}\" matches \"{conflict}\" exactly, so it cannot be added as a new printer.");
        }

        if (!Uri.TryCreate(device.Server.BaseUrl, UriKind.Absolute, out Uri? origin) || !TryReadServerKey(device.Server, out string? apiKey))
        {
            return PrusaConnectLocalResolutionResult.Refused(KeyUnreadable);
        }

        DateTime now = _time.GetUtcNow().UtcDateTime;
        Guid printerId;

        // Like automatic enrolment, the fence keeps the lease row locked until commit, so a sync on another
        // instance cannot enrol this device meanwhile, and an added printer is created and linked atomically.
        await using (IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            if (!await lease.FenceAsync(db, ct).ConfigureAwait(false))
            {
                db.ChangeTracker.Clear();
                throw new PrusaConnectLocalSyncBusyException();
            }

            PrinterBackend? previousBackend = null;
            string? error;
            if (request.AddAsNew)
            {
                error = await AddAsNewAsync(device, origin, apiKey, ct).ConfigureAwait(false);
            }
            else
            {
                (error, previousBackend) = await SwitchPrinterAsync(device, request.PrinterId!.Value, origin, apiKey, ct).ConfigureAwait(false);
            }

            if (error is not null)
            {
                return PrusaConnectLocalResolutionResult.Refused(error);
            }

            device.ConflictPrinterId = null;
            device.State = PrusaConnectLocalDeviceState.Enrolled;
            device.ResolvedAtUtc = now;
            device.ResolvedBy = Truncate(actor, 256);
            await AddAuditAsync(
                device,
                request.AddAsNew ? PrusaConnectLocalResolutionAction.AddedAsNew : PrusaConnectLocalResolutionAction.SwitchedInPlace,
                previousBackend,
                ct).ConfigureAwait(false);
            printerId = device.PrinterId!.Value;
            try
            {
                _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateException ex)
            {
                // Nothing was committed, including a printer the enroller added.
                db.ChangeTracker.Clear();
                if (request.AddAsNew)
                {
                    logger.LogWarning(ex, "Adding Prusa Connect Local device {DeviceId} as a new printer failed", device.DeviceId);
                    return PrusaConnectLocalResolutionResult.Refused("Creating the printer failed. Try again.");
                }

                if (ex is DbUpdateConcurrencyException)
                {
                    return PrusaConnectLocalResolutionResult.Refused("The printer changed while it was being switched. Try again.");
                }

                logger.LogWarning(ex, "Saving the resolution of Prusa Connect Local device {DeviceId} failed", device.DeviceId);
                return PrusaConnectLocalResolutionResult.Refused("The change could not be saved. Try again.");
            }
        }

        cacheInvalidator?.Invalidate(printerId);
        capabilities?.InvalidateVerifiedSafety(printerId);
        if (request.AddAsNew)
        {
            await NotifyAddedAsync(printerId).ConfigureAwait(false);
        }

        logger.LogInformation(
            "Prusa Connect Local device {DeviceId} on server {ServerId} resolved by {Actor} as printer {PrinterId} ({Resolution})",
            device.DeviceId,
            serverId,
            device.ResolvedBy,
            printerId,
            request.AddAsNew ? "added as new" : "switched in place");
        return new PrusaConnectLocalResolutionResult(await servers.GetDeviceAsync(serverId, deviceRowId, ct).ConfigureAwait(false), null);
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalResolutionResult> UndoAsync(Guid serverId, Guid deviceRowId, string actor, CancellationToken ct)
    {
        await using IPrusaConnectLocalSyncLease lease = await AcquireLeaseAsync(ct).ConfigureAwait(false);
        PrusaConnectLocalDevice? device = await db.PrusaConnectLocalDevices
            .Include(d => d.Server)
            .FirstOrDefaultAsync(d => d.ServerId == serverId && d.Id == deviceRowId, ct)
            .ConfigureAwait(false);
        if (device?.Server is null)
        {
            return PrusaConnectLocalResolutionResult.Missing;
        }

        Printer? printer = device.PrinterId is Guid id
            ? await db.Printers.FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false)
            : null;
        if (device.State != PrusaConnectLocalDeviceState.Enrolled || device.RollbackSnapshot is null || printer is null)
        {
            return PrusaConnectLocalResolutionResult.Refused(NothingToUndo);
        }

        // An edit after the switch is intentional; restoring the snapshot over it would silently undo that edit.
        if (printer.Backend != (int)PrinterBackend.PrusaConnectLocal ||
            !Uri.TryCreate(device.Server.BaseUrl, UriKind.Absolute, out Uri? origin) ||
            !string.Equals(printer.ServerUrl, PrusaConnectLocalDeviceUrl.Build(origin, device.DeviceId), StringComparison.OrdinalIgnoreCase))
        {
            return PrusaConnectLocalResolutionResult.Refused(
                $"\"{printer.Name}\" was changed after it was switched, so switching back would overwrite those changes.");
        }

        ConnectionSnapshot? snapshot = ReadSnapshot(device.RollbackSnapshot);
        if (snapshot is null)
        {
            return PrusaConnectLocalResolutionResult.Refused(SnapshotUnreadable);
        }

        string? urlOwner = await UrlOwnerAsync(snapshot.ServerUrl, printer.Id, ct).ConfigureAwait(false);
        if (urlOwner is not null)
        {
            return PrusaConnectLocalResolutionResult.Refused(
                $"\"{printer.Name}\" cannot be switched back because \"{urlOwner}\" now uses its earlier address.");
        }

        string? busy = await DescribeBusyAsync(printer, ct).ConfigureAwait(false);
        if (busy is not null)
        {
            return PrusaConnectLocalResolutionResult.Refused($"\"{printer.Name}\" cannot be switched back now. {busy}");
        }

        var switchedFrom = (PrinterBackend)printer.Backend;
        snapshot.ApplyTo(printer);
        ClearBackendIdentity(printer);
        device.PrinterId = null;
        device.ConflictPrinterId = printer.Id;
        device.RollbackSnapshot = null;
        device.State = PrusaConnectLocalDeviceState.IdentityUnverified;
        device.StateDetail = "Switched back by an administrator. Resolve the device to link it again.";
        device.ResolvedAtUtc = _time.GetUtcNow().UtcDateTime;
        device.ResolvedBy = Truncate(actor, 256);
        AddAudit(device, PrusaConnectLocalResolutionAction.SwitchedBack, printer, switchedFrom);
        bool saved;
        try
        {
            saved = await lease.SaveChangesAsync(db, ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PrusaConnectLocalResolutionResult.Refused("The printer changed while it was being switched back. Try again.");
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Switching printer {PrinterId} back from Prusa Connect Local failed", printer.Id);
            db.ChangeTracker.Clear();
            return PrusaConnectLocalResolutionResult.Refused("The change could not be saved. Try again.");
        }

        if (!saved)
        {
            db.ChangeTracker.Clear();
            throw new PrusaConnectLocalSyncBusyException();
        }

        cacheInvalidator?.Invalidate(printer.Id);
        capabilities?.InvalidateVerifiedSafety(printer.Id);
        logger.LogInformation(
            "Prusa Connect Local device {DeviceId} on server {ServerId}: {Actor} switched printer {PrinterId} back to its earlier connection",
            device.DeviceId,
            serverId,
            device.ResolvedBy,
            printer.Id);
        return new PrusaConnectLocalResolutionResult(await servers.GetDeviceAsync(serverId, deviceRowId, ct).ConfigureAwait(false), null);
    }

    /// <summary>Resolutions hold the same cluster-wide lease as synchronization (issue #4265).</summary>
    private async Task<IPrusaConnectLocalSyncLease> AcquireLeaseAsync(CancellationToken ct) =>
        await coordinator.TryAcquireAsync(PrusaConnectLocalServerSyncService.InteractiveLeaseWait, ct).ConfigureAwait(false)
            ?? throw new PrusaConnectLocalSyncBusyException();

    /// <summary>
    /// Sends the printer-created notifications that printer creation skips inside the resolution transaction,
    /// as automatic enrolment does. The printer is committed, so a failure here never fails the request.
    /// </summary>
    private async Task NotifyAddedAsync(Guid printerId)
    {
        cameraSyncTrigger?.RequestSync(printerId);
        if (membershipNotifier is null)
        {
            return;
        }

        try
        {
            await membershipNotifier.NotifyMembershipChangedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A missed hint only delays clients until their next refresh.
            logger.LogWarning(ex, "Could not announce added printer {PrinterId} to queue clients", printerId);
        }
    }

    private async Task<(string? Error, PrinterBackend? PreviousBackend)> SwitchPrinterAsync(PrusaConnectLocalDevice device, Guid printerId, Uri origin, string? apiKey, CancellationToken ct)
    {
        Printer? printer = await db.Printers
            .Include(p => p.Model)
            .FirstOrDefaultAsync(p => p.Id == printerId, ct)
            .ConfigureAwait(false);
        if (printer is null ||
            (printer.Backend != (int)PrinterBackend.PrusaLink && printer.Backend != (int)PrinterBackend.PrusaConnectLocal))
        {
            return ("Choose a Prusa printer of the same model.", null);
        }

        if (PrusaConnectLocalServerSyncService.UpgradeOnlyCatalogModel(device.Model, printer) is string deviceCatalogModel)
        {
            return ($"\"{printer.Name}\" is a {printer.Model?.Name?.Trim()}. Update its model to {deviceCatalogModel} first.", null);
        }

        if (!PrusaConnectLocalServerSyncService.MayBeSameModel(device.Model, printer))
        {
            return ("Choose a Prusa printer of the same model.", null);
        }

        string? otherDevice = await db.PrusaConnectLocalDevices
            .AsNoTracking()
            .Where(d => d.PrinterId == printer.Id && d.Id != device.Id)
            .Select(d => d.Name ?? "unnamed")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (otherDevice is not null)
        {
            return ($"\"{printer.Name}\" is already linked to Prusa Connect Local device \"{otherDevice}\".", null);
        }

        string? busy = await DescribeBusyAsync(printer, ct).ConfigureAwait(false);
        if (busy is not null)
        {
            return ($"\"{printer.Name}\" cannot be switched now. {busy}", null);
        }

        string deviceUrl = PrusaConnectLocalDeviceUrl.Build(origin, device.DeviceId);
        if (deviceUrl.Length > PrusaConnectLocalPrinterEnroller.MaxPrinterUrlLength)
        {
            return ("The device address is too long for a printer.", null);
        }

        string? urlOwner = await UrlOwnerAsync(deviceUrl, printer.Id, ct).ConfigureAwait(false);
        if (urlOwner is not null)
        {
            return ($"\"{urlOwner}\" already uses this device's address.", null);
        }

        int previousBackend = printer.Backend;
        bool wasPrusaLink = previousBackend == (int)PrinterBackend.PrusaLink;
        device.RollbackSnapshot = protector.Protect(JsonSerializer.Serialize(ConnectionSnapshot.From(printer)));

        // Changing the backend advances ConfigurationRevision (AppDbContext), and the endpoint fingerprint changes,
        // so a dispatch claim that raced the busy check above is fenced.
        printer.Backend = (int)PrinterBackend.PrusaConnectLocal;
        printer.ServerUrl = deviceUrl;
        printer.OriginalServerUrl = deviceUrl;
        printer.BackendPort = origin.Port;
        printer.FrontendPort = null;
        printer.ApiKey = apiKey is null ? null : protector.Protect(apiKey);
        printer.Username = null;
        printer.Password = null;
        ClearBackendIdentity(printer);

        device.PrinterId = printer.Id;
        device.StateDetail = wasPrusaLink
            ? "Linked by an administrator. Switched from PrusaLink."
            : "Linked by an administrator.";
        return (null, (PrinterBackend)previousBackend);
    }

    private async Task<string?> AddAsNewAsync(PrusaConnectLocalDevice device, Uri origin, string? apiKey, CancellationToken ct)
    {
        Guid printerId;
        try
        {
            printerId = await enroller.EnrollAsync(
                new PrusaConnectLocalEnrollmentRequest(
                    origin,
                    new PrusaConnectLocalDeviceInfo(device.DeviceId, device.Name, device.Model, device.Serial, device.Firmware, device.Connected),
                    apiKey),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Adding Prusa Connect Local device {DeviceId} as a new printer failed", device.DeviceId);
            db.ChangeTracker.Clear();
            return "Creating the printer failed. Try again.";
        }

        device.PrinterId = printerId;
        device.RollbackSnapshot = null;
        device.StateDetail = "Added as a new printer by an administrator.";
        return null;
    }

    private async Task AddAuditAsync(
        PrusaConnectLocalDevice device,
        PrusaConnectLocalResolutionAction action,
        PrinterBackend? previousBackend,
        CancellationToken ct)
    {
        Printer? printer = await db.Printers.FindAsync([device.PrinterId!.Value], ct).ConfigureAwait(false);
        AddAudit(device, action, printer, previousBackend, device.PrinterId!.Value);
    }

    /// <summary>Records the action in the same save as the change, so the trail cannot disagree with the data.</summary>
    private void AddAudit(
        PrusaConnectLocalDevice device,
        PrusaConnectLocalResolutionAction action,
        Printer? printer,
        PrinterBackend? previousBackend,
        Guid? printerId = null) =>
        db.PrusaConnectLocalResolutionAuditEntries.Add(new PrusaConnectLocalResolutionAuditEntry
        {
            Id = Guid.NewGuid(),
            OccurredAtUtc = device.ResolvedAtUtc ?? _time.GetUtcNow().UtcDateTime,
            Actor = device.ResolvedBy ?? string.Empty,
            Action = action,
            ServerId = device.ServerId,
            ServerName = Truncate(device.Server?.Name, 200),
            DeviceId = device.DeviceId,
            DeviceName = Truncate(device.Name, 200),
            PrinterId = printer?.Id ?? printerId!.Value,
            PrinterName = Truncate(printer?.Name, 256),
            PreviousBackend = previousBackend,
            NewBackend = printer is null ? PrinterBackend.PrusaConnectLocal : (PrinterBackend)printer.Backend,
        });

    /// <summary>Why each busy printer cannot change connection now, in two queries. Idle printers are omitted.</summary>
    private async Task<IReadOnlyDictionary<Guid, string>> DescribeBusyAsync(List<Guid> printerIds, CancellationToken ct)
    {
        Dictionary<Guid, string> reasons = [];
        if (printerIds.Count == 0)
        {
            return reasons;
        }

        IReadOnlySet<Guid> active = await monitoring.GetPrintersWithActiveWorkAsync(printerIds, ct).ConfigureAwait(false);
        List<Guid> unresolved = await db.QueueDispatchAttempts
            .AsNoTracking()
            .Where(a => printerIds.Contains(a.PrinterId) &&
                (a.Outcome == DispatchAttemptOutcome.InProgress ||
                    a.Outcome == DispatchAttemptOutcome.Unknown ||
                    a.RequiresReconciliation))
            .Select(a => a.PrinterId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (Guid id in unresolved)
        {
            reasons[id] = UnresolvedStart;
        }

        foreach (Guid id in active)
        {
            reasons[id] = ActiveWork;
        }

        return reasons;
    }

    /// <summary>Why a printer cannot change connection now, or null when it is idle. Out of service is not busy.</summary>
    private async Task<string?> DescribeBusyAsync(Printer printer, CancellationToken ct)
    {
        if (await monitoring.HasActiveWorkAsync(printer.Id, ct).ConfigureAwait(false))
        {
            return ActiveWork;
        }

        bool unresolvedStart = await db.QueueDispatchAttempts
            .AsNoTracking()
            .AnyAsync(
                a => a.PrinterId == printer.Id &&
                    (a.Outcome == DispatchAttemptOutcome.InProgress ||
                        a.Outcome == DispatchAttemptOutcome.Unknown ||
                        a.RequiresReconciliation),
                ct)
            .ConfigureAwait(false);
        return unresolvedStart ? UnresolvedStart : null;
    }

    /// <summary>
    /// The reported API versions belong to the previous backend; the poller re-reads them. Capabilities derived from
    /// the backend are refreshed the same way a printer edit does.
    /// </summary>
    private static void ClearBackendIdentity(Printer printer)
    {
        printer.BackendVersion = null;
        printer.BackendApiVersion = null;
        _ = PerToolAttributionCapability.Refresh(printer);
    }

    private async Task<string?> PrinterNameAsync(Guid? printerId, CancellationToken ct) =>
        printerId is Guid id
            ? await db.Printers.AsNoTracking().Where(p => p.Id == id).Select(p => p.Name).FirstOrDefaultAsync(ct).ConfigureAwait(false)
            : null;

    /// <summary>The name of another printer already using <paramref name="url"/> (unique per printer), or null.</summary>
    private async Task<string?> UrlOwnerAsync(string url, Guid exceptPrinterId, CancellationToken ct) =>
        await db.Printers
            .AsNoTracking()
            .Where(p => p.Id != exceptPrinterId && p.ServerUrl == url)
            .Select(p => p.Name)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    private bool TryReadServerKey(PrusaConnectLocalServer server, out string? key)
    {
        if (string.IsNullOrEmpty(server.EncryptedApiKey))
        {
            key = null;
            return true;
        }

        // The protector returns its input unchanged when decryption fails; never use ciphertext as a key.
        key = protector.Unprotect(server.EncryptedApiKey);
        return !string.IsNullOrEmpty(key) && !string.Equals(key, server.EncryptedApiKey, StringComparison.Ordinal);
    }

    private ConnectionSnapshot? ReadSnapshot(string stored)
    {
        string? json = protector.Unprotect(stored);
        if (string.IsNullOrEmpty(json) || string.Equals(json, stored, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ConnectionSnapshot>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Truncate(string? value, int max) =>
        value is null || value.Length <= max ? value : value[..max];

    /// <summary>
    /// A printer's connection as stored. Credentials keep their stored form and the whole snapshot is protected.
    /// </summary>
    internal sealed record ConnectionSnapshot(
        int Backend,
        string ServerUrl,
        string? OriginalServerUrl,
        int BackendPort,
        string? ApiKey,
        string? Username,
        string? Password,
        int? FrontendPort = null,
        bool FrontendPortCaptured = false)
    {
        public static ConnectionSnapshot From(Printer printer) => new(
            printer.Backend,
            printer.ServerUrl,
            printer.OriginalServerUrl,
            printer.BackendPort,
            printer.ApiKey,
            printer.Username,
            printer.Password,
            printer.FrontendPort,
            FrontendPortCaptured: true);

        public void ApplyTo(Printer printer)
        {
            printer.Backend = Backend;
            printer.ServerUrl = ServerUrl;
            printer.OriginalServerUrl = OriginalServerUrl;
            printer.BackendPort = BackendPort;
            printer.ApiKey = ApiKey;
            printer.Username = Username;
            printer.Password = Password;

            // A snapshot taken before the frontend port was captured leaves it unchanged.
            if (FrontendPortCaptured)
            {
                printer.FrontendPort = FrontendPort;
            }
        }
    }
}
