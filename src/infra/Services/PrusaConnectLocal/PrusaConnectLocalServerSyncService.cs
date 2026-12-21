using System.Net;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.PrusaConnectLocal;

/// <summary>Outcome of one server synchronization.</summary>
/// <param name="ServerId">The server identifier.</param>
/// <param name="Succeeded">Whether the server could be enumerated.</param>
/// <param name="Error">The sanitized failure when not succeeded, or the partial-listing warning when
/// the server's device list could not be proven complete.</param>
/// <param name="DevicesSeen">Devices listed by the server.</param>
/// <param name="Enrolled">Printers created in this run.</param>
/// <param name="Adopted">Existing printers linked in this run.</param>
/// <param name="Conflicts">Devices in a conflict or unverified state after this run.</param>
public sealed record PrusaConnectLocalSyncResult(
    Guid ServerId,
    bool Succeeded,
    string? Error,
    int DevicesSeen,
    int Enrolled,
    int Adopted,
    int Conflicts);

/// <summary>Synchronizes Prusa Connect Local servers with the enrolment ledger.</summary>
public interface IPrusaConnectLocalServerSyncService
{
    /// <summary>Enumerates one server and enrols new devices.</summary>
    /// <param name="serverId">The server identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result, or null when the server does not exist.</returns>
    Task<PrusaConnectLocalSyncResult?> SyncAsync(Guid serverId, CancellationToken ct);

    /// <summary>Synchronizes every enabled server.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>One result per enabled server.</returns>
    Task<IReadOnlyList<PrusaConnectLocalSyncResult>> SyncAllEnabledAsync(CancellationToken ct);

    /// <summary>Checks that a server can be enumerated with the given settings, without saving anything.</summary>
    /// <param name="request">The URL, optional key and optional existing server to test.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result, or null when <see cref="PrusaConnectLocalConnectionTestRequest.ServerId"/> does not exist.</returns>
    /// <exception cref="ArgumentException">The URL or key is invalid.</exception>
    Task<PrusaConnectLocalConnectionTestResult?> TestConnectionAsync(PrusaConnectLocalConnectionTestRequest request, CancellationToken ct);
}

/// <summary>Request to test a Prusa Connect Local server connection.</summary>
public sealed class PrusaConnectLocalConnectionTestRequest
{
    /// <summary>An existing server whose stored key may be used when <see cref="ApiKey"/> is blank.</summary>
    public Guid? ServerId { get; set; }

    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>The key to test. When blank, an existing server's stored key is used for its saved URL only.</summary>
    public string? ApiKey { get; set; }
}

/// <summary>Outcome of a connection test.</summary>
/// <param name="Succeeded">Whether the server could be enumerated.</param>
/// <param name="Error">The sanitized failure, when not succeeded.</param>
/// <param name="DevicesFound">Devices listed by the server.</param>
public sealed record PrusaConnectLocalConnectionTestResult(bool Succeeded, string? Error, int DevicesFound);

/// <summary>
/// Read-only enumeration of Prusa Connect Local servers that enrols each physical printer once.
/// </summary>
/// <remarks>
/// <para>Rules (issue #4242):</para>
/// <list type="bullet">
/// <item>A failed enumeration only records the error on the server; the ledger and printers are untouched,
/// and printer status keeps coming from the per-printer telemetry, which reports offline.</item>
/// <item>Devices missing from a successful enumeration are flagged not present only when the listing is
/// proven complete (issue #4264). A partial listing upserts and enrols the devices it lists, leaves unlisted
/// ledger rows unchanged, and records <see cref="PartialListing"/> as the server's last sync error.
/// Printers are never deleted.</item>
/// <item>An existing Prusa Connect Local printer for the same device and server origin is adopted, not duplicated.</item>
/// <item>A serial match with a printer on another backend makes the device a migration candidate; a match with
/// another Prusa Connect Local enrolment is a conflict. Neither is auto-added.</item>
/// <item>When a candidate printer's serial cannot be read, enrolment fails closed and is retried next sync.</item>
/// <item>New printers are In Service with auto-dispatch off.</item>
/// </list>
/// <para>Syncs and ledger edits hold the cluster-wide <see cref="IPrusaConnectLocalSyncCoordinator"/> lease
/// (issue #4265), so instances never enrol the same device or serial twice. Every write of a pass is fenced
/// by that lease; a pass that loses it stops without writing.</para>
/// </remarks>
public sealed class PrusaConnectLocalServerSyncService(
    AppDbContext db,
    ISensitiveDataProtector protector,
    IPrinterSerialReader serialReader,
    IPrusaConnectLocalPrinterEnroller enroller,
    IPrusaConnectLocalSyncCoordinator coordinator,
    ILogger<PrusaConnectLocalServerSyncService> logger,
    IPrusaConnectLocalDeviceDirectory? directory = null,
    TimeProvider? timeProvider = null,
    Farm.Infrastructure.Services.Queue.IQueueSubscriptionMembershipNotifier? membershipNotifier = null,
    Farm.Infrastructure.Services.Cameras.IPrinterCameraSyncTrigger? cameraSyncTrigger = null) : IPrusaConnectLocalServerSyncService
{
    /// <summary>How long an administrator-requested sync or ledger edit waits for the lease.</summary>
    internal static readonly TimeSpan InteractiveLeaseWait = TimeSpan.FromSeconds(30);

    /// <summary>How long a background pass waits for the lease before skipping a server.</summary>
    internal static readonly TimeSpan BackgroundLeaseWait = TimeSpan.FromSeconds(5);

    internal const string SyncBusy = "Another synchronization is in progress. Try again shortly.";

    internal const string SyncInterrupted = "Synchronization stopped because another instance took over. It will be retried.";

    internal const string UnexpectedFailure = "Synchronization failed unexpectedly. Check the server logs.";

    internal const string KeyUnreadable = "The stored API key could not be decrypted. Re-enter the key.";

    internal const string KeyRequiredForNewUrl = PrusaConnectLocalServerService.KeyRequiredForNewUrl;

    internal const string PartialListing =
        "The server's device list was incomplete, so devices it did not list were left unchanged.";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private IPrusaConnectLocalSyncLease? _lease;

    internal TimeSpan InteractiveWait { get; init; } = InteractiveLeaseWait;

    internal TimeSpan BackgroundWait { get; init; } = BackgroundLeaseWait;

    /// <inheritdoc />
    public async Task<PrusaConnectLocalConnectionTestResult?> TestConnectionAsync(
        PrusaConnectLocalConnectionTestRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        string baseUrl = PrusaConnectLocalServerService.NormalizeBaseUrl(request.BaseUrl);
        string? apiKey = PrusaConnectLocalServerService.NormalizeApiKey(request.ApiKey);

        if (apiKey is null && request.ServerId is Guid serverId)
        {
            PrusaConnectLocalServer? server = await db.PrusaConnectLocalServers
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == serverId, ct)
                .ConfigureAwait(false);
            if (server is null)
            {
                return null;
            }

            if (!string.IsNullOrEmpty(server.EncryptedApiKey))
            {
                // Never send a stored key to an origin it was not saved for.
                if (!string.Equals(server.BaseUrl, baseUrl, StringComparison.Ordinal))
                {
                    return new PrusaConnectLocalConnectionTestResult(false, KeyRequiredForNewUrl, 0);
                }

                if (!TryDecryptKey(server.EncryptedApiKey, out apiKey))
                {
                    return new PrusaConnectLocalConnectionTestResult(false, KeyUnreadable, 0);
                }
            }
        }
        else if (request.ServerId is Guid existingId &&
            !await db.PrusaConnectLocalServers.AnyAsync(s => s.Id == existingId, ct).ConfigureAwait(false))
        {
            return null;
        }

        if (directory is null)
        {
            return new PrusaConnectLocalConnectionTestResult(false, "The Prusa Connect Local backend is not available.", 0);
        }

        try
        {
            PrusaConnectLocalDeviceListing listed = await directory
                .ListDevicesAsync(new Uri(baseUrl), apiKey, ct)
                .ConfigureAwait(false);
            return new PrusaConnectLocalConnectionTestResult(true, null, listed.Devices.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Prusa Connect Local connection test failed");
            return new PrusaConnectLocalConnectionTestResult(false, DescribeFailure(ex), 0);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PrusaConnectLocalSyncResult>> SyncAllEnabledAsync(CancellationToken ct)
    {
        List<Guid> ids = await db.PrusaConnectLocalServers
            .AsNoTracking()
            .Where(s => s.IsEnabled)
            .OrderBy(s => s.CreatedAtUtc)
            .Select(s => s.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        List<PrusaConnectLocalSyncResult> results = [];
        foreach (Guid id in ids)
        {
            await using IPrusaConnectLocalSyncLease? lease = await coordinator
                .TryAcquireAsync(BackgroundWait, ct)
                .ConfigureAwait(false);
            if (lease is null)
            {
                logger.LogInformation(
                    "Skipped Prusa Connect Local server {ServerId} this pass because another synchronization holds the lease",
                    id);
                continue;
            }

            PrusaConnectLocalSyncResult? result = await SyncUnderLeaseAsync(id, lease, ct).ConfigureAwait(false);
            if (result is not null)
            {
                results.Add(result);
            }
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalSyncResult?> SyncAsync(Guid serverId, CancellationToken ct)
    {
        await using IPrusaConnectLocalSyncLease? lease = await coordinator
            .TryAcquireAsync(InteractiveWait, ct)
            .ConfigureAwait(false);
        if (lease is null)
        {
            bool exists = await db.PrusaConnectLocalServers.AnyAsync(s => s.Id == serverId, ct).ConfigureAwait(false);
            return exists ? new PrusaConnectLocalSyncResult(serverId, false, SyncBusy, 0, 0, 0, 0) : null;
        }

        return await SyncUnderLeaseAsync(serverId, lease, ct).ConfigureAwait(false);
    }

    private async Task<PrusaConnectLocalSyncResult?> SyncUnderLeaseAsync(Guid serverId, IPrusaConnectLocalSyncLease lease, CancellationToken ct)
    {
        _lease = lease;
        try
        {
            return await SyncCoreAsync(serverId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (PrusaConnectLocalSyncLeaseLostException)
        {
            return Interrupted(serverId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Prusa Connect Local server {ServerId} synchronization failed", serverId);
            return await RecordUnexpectedFailureAsync(serverId, ct).ConfigureAwait(false);
        }
        finally
        {
            _lease = null;
        }
    }

    private PrusaConnectLocalSyncResult Interrupted(Guid serverId)
    {
        logger.LogWarning("Prusa Connect Local server {ServerId} synchronization stopped after losing the sync lease", serverId);
        db.ChangeTracker.Clear();
        return new PrusaConnectLocalSyncResult(serverId, false, SyncInterrupted, 0, 0, 0, 0);
    }

    /// <summary>Saves pending changes fenced by the pass's lease.</summary>
    /// <exception cref="PrusaConnectLocalSyncLeaseLostException">The lease was lost; nothing was saved.</exception>
    private async Task SaveFencedAsync(CancellationToken ct)
    {
        if (_lease is null || !await _lease.SaveChangesAsync(db, ct).ConfigureAwait(false))
        {
            throw new PrusaConnectLocalSyncLeaseLostException();
        }
    }

    private async Task<PrusaConnectLocalSyncResult?> RecordUnexpectedFailureAsync(Guid serverId, CancellationToken ct)
    {
        // Discard whatever the failed pass left tracked so the error itself can be saved.
        db.ChangeTracker.Clear();
        PrusaConnectLocalServer? server = await db.PrusaConnectLocalServers
            .FirstOrDefaultAsync(s => s.Id == serverId, ct)
            .ConfigureAwait(false);
        if (server is null)
        {
            return null;
        }

        DateTime? latestDeviceStamp = await db.PrusaConnectLocalDevices
            .Where(d => d.ServerId == serverId)
            .OrderByDescending(d => d.LastSeenAtUtc)
            .Select(d => (DateTime?)d.LastSeenAtUtc)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // Later than any row the failed pass already saved, so those rows read as not listed by this attempt.
        server.LastSyncAttemptAtUtc = NextAttemptTime(Latest(server.LastSyncAttemptAtUtc, latestDeviceStamp));
        server.LastSyncError = UnexpectedFailure;
        try
        {
            await SaveFencedAsync(ct).ConfigureAwait(false);
        }
        catch (PrusaConnectLocalSyncLeaseLostException)
        {
            return Interrupted(serverId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Could not record the synchronization failure for Prusa Connect Local server {ServerId}", serverId);
            db.ChangeTracker.Clear();
        }

        return new PrusaConnectLocalSyncResult(serverId, false, UnexpectedFailure, 0, 0, 0, 0);
    }

    private async Task<PrusaConnectLocalSyncResult?> SyncCoreAsync(Guid serverId, CancellationToken ct)
    {
        PrusaConnectLocalServer? server = await db.PrusaConnectLocalServers
            .Include(s => s.Devices)
            .FirstOrDefaultAsync(s => s.Id == serverId, ct)
            .ConfigureAwait(false);
        if (server is null)
        {
            return null;
        }

        // Recorded only when the sync finishes, so readers see the previous outcome while it runs (issue #4281).
        DateTime now = NextAttemptTime(Latest(server.LastSyncAttemptAtUtc, server.Devices.Count == 0 ? null : server.Devices.Max(d => d.LastSeenAtUtc)));
        if (!server.IsEnabled)
        {
            return await FailAsync(server, now, "Server is disabled.", ct).ConfigureAwait(false);
        }

        if (directory is null)
        {
            return await FailAsync(server, now, "The Prusa Connect Local backend is not available.", ct).ConfigureAwait(false);
        }

        if (!Uri.TryCreate(server.BaseUrl, UriKind.Absolute, out Uri? origin))
        {
            return await FailAsync(server, now, "Server URL is invalid.", ct).ConfigureAwait(false);
        }

        if (!TryDecryptKey(server.EncryptedApiKey, out string? apiKey))
        {
            return await FailAsync(server, now, KeyUnreadable, ct).ConfigureAwait(false);
        }

        PrusaConnectLocalDeviceListing listed;
        try
        {
            listed = await directory.ListDevicesAsync(origin, apiKey, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Prusa Connect Local server {ServerId} could not be enumerated", server.Id);
            return await FailAsync(server, now, DescribeFailure(ex), ct).ConfigureAwait(false);
        }

        HashSet<Guid> seen = UpsertLedger(server, listed, now);

        // Persist the listing first so a rolled-back enrolment can never take new ledger rows with it.
        await SaveFencedAsync(ct).ConfigureAwait(false);
        string? partialWarning = null;
        if (!listed.IsComplete)
        {
            logger.LogWarning(
                "Prusa Connect Local server {ServerId} returned an incomplete device listing ({Completeness}, {DeviceCount} devices); unlisted devices were left unchanged",
                server.Id,
                listed.Completeness,
                listed.Devices.Count);
            partialWarning = PartialListing;
        }

        List<Printer> printers = await db.Printers
            .Include(p => p.Model)
            .Where(p => p.Backend == (int)PrinterBackend.PrusaConnectLocal || p.Backend == (int)PrinterBackend.PrusaLink)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        Dictionary<Guid, PrusaConnectLocalDevice> linkedByPrinter = await db.PrusaConnectLocalDevices
            .Where(d => d.PrinterId != null)
            .ToDictionaryAsync(d => d.PrinterId!.Value, ct)
            .ConfigureAwait(false);

        SyncContext context = new(server, origin, apiKey, printers, linkedByPrinter);
        int enrolled = 0;
        int adopted = 0;

        // Only devices in this listing are resolved; rows a partial listing left unchanged keep their last decision.
        foreach (PrusaConnectLocalDevice device in server.Devices.Where(d => seen.Contains(d.DeviceId)).OrderBy(d => d.FirstSeenAtUtc).ToList())
        {
            Outcome outcome = await ResolveAsync(context, device, ct).ConfigureAwait(false);
            enrolled += outcome == Outcome.Enrolled ? 1 : 0;
            adopted += outcome == Outcome.Adopted ? 1 : 0;

            // Persist each decision so a later failure cannot lose an enrolment already created.
            await SaveFencedAsync(ct).ConfigureAwait(false);
        }

        PropagateServerSettings(context);
        server.LastSyncAttemptAtUtc = now;
        server.LastSyncSucceededAtUtc = now;
        server.LastSyncError = partialWarning;
        await SaveFencedAsync(ct).ConfigureAwait(false);

        int conflicts = server.Devices.Count(d => d.PresentOnServer && d.State is
            PrusaConnectLocalDeviceState.MigrationCandidate or
            PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere or
            PrusaConnectLocalDeviceState.IdentityUnverified or
            PrusaConnectLocalDeviceState.EnrollmentFailed);
        return new PrusaConnectLocalSyncResult(server.Id, true, partialWarning, listed.Devices.Count, enrolled, adopted, conflicts);
    }

    private HashSet<Guid> UpsertLedger(PrusaConnectLocalServer server, PrusaConnectLocalDeviceListing listing, DateTime now)
    {
        Dictionary<Guid, PrusaConnectLocalDevice> existing = server.Devices.ToDictionary(d => d.DeviceId);
        HashSet<Guid> seen = [];
        foreach (PrusaConnectLocalDeviceInfo info in listing.Devices)
        {
            if (info.DeviceId == Guid.Empty || !seen.Add(info.DeviceId))
            {
                continue;
            }

            if (!existing.TryGetValue(info.DeviceId, out PrusaConnectLocalDevice? row))
            {
                row = new PrusaConnectLocalDevice
                {
                    Id = Guid.NewGuid(),
                    ServerId = server.Id,
                    DeviceId = info.DeviceId,
                    FirstSeenAtUtc = now,
                    State = PrusaConnectLocalDeviceState.Discovered,
                };

                // Add through the DbSet: a preset key reached only via navigation is treated as an existing row.
                _ = db.PrusaConnectLocalDevices.Add(row);
                server.Devices.Add(row);
            }

            row.Name = Truncate(info.Name, 200);
            row.Model = Truncate(info.Model, 100);
            row.Serial = Truncate(NormalizeSerial(info.Serial), 100);
            row.Firmware = Truncate(info.Firmware, 100);
            row.Connected = info.Connected;
            row.PresentOnServer = true;
            row.LastSeenAtUtc = now;
        }

        // A device absent from a listing not proven complete may still be on the server (issue #4264).
        if (!listing.IsComplete)
        {
            return seen;
        }

        foreach (PrusaConnectLocalDevice row in server.Devices.Where(d => !seen.Contains(d.DeviceId)))
        {
            row.PresentOnServer = false;
            row.Connected = false;
        }

        return seen;
    }

    private async Task<Outcome> ResolveAsync(SyncContext context, PrusaConnectLocalDevice device, CancellationToken ct)
    {
        if (device.PrinterId is Guid linkedId)
        {
            if (context.Printers.Exists(p => p.Id == linkedId) || await db.Printers.AnyAsync(p => p.Id == linkedId, ct).ConfigureAwait(false))
            {
                SetState(device, PrusaConnectLocalDeviceState.Enrolled, null);
                return Outcome.None;
            }

            device.PrinterId = null;
            device.RollbackSnapshot = null;
        }

        if (device.State is PrusaConnectLocalDeviceState.Enrolled or PrusaConnectLocalDeviceState.Removed)
        {
            // The enrolled printer was deleted: respect that until an administrator retries the device.
            SetState(device, PrusaConnectLocalDeviceState.Removed, "The enrolled printer was deleted. Retry the device to enrol it again.");
            return Outcome.None;
        }

        // Phase-1 enrolments: an existing Prusa Connect Local printer for this device UUID.
        foreach (Printer printer in context.Printers.Where(p => p.Backend == (int)PrinterBackend.PrusaConnectLocal))
        {
            bool sameDevice =
                (PrusaConnectLocalDeviceUrl.TryParse(printer.BackendUrl, out _, out Guid printerDeviceId) && printerDeviceId == device.DeviceId) ||
                (PrusaConnectLocalDeviceUrl.TryParse(printer.OriginalServerUrl, out _, out Guid originalDeviceId) && originalDeviceId == device.DeviceId);
            if (!sameDevice)
            {
                continue;
            }

            bool linkedElsewhere = context.LinkedByPrinter.TryGetValue(printer.Id, out PrusaConnectLocalDevice? other) && other.Id != device.Id;
            if (!linkedElsewhere && PrinterUsesOrigin(printer, context.Origin, device.DeviceId))
            {
                device.PrinterId = printer.Id;
                device.ConflictPrinterId = null;
                context.LinkedByPrinter[printer.Id] = device;
                SetState(device, PrusaConnectLocalDeviceState.Enrolled, "Linked to an existing printer.");
                return Outcome.Adopted;
            }

            device.ConflictPrinterId = printer.Id;
            SetState(device, PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere, "This device is already enrolled through a different server address.");
            return Outcome.None;
        }

        // Another ledger row (on any server) already enrolled this serial.
        if (device.Serial is not null)
        {
            PrusaConnectLocalDevice? enrolledElsewhere = await db.PrusaConnectLocalDevices
                .AsNoTracking()
                .Where(d => d.Id != device.Id && d.PrinterId != null && d.Serial == device.Serial)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (enrolledElsewhere is not null)
            {
                device.ConflictPrinterId = enrolledElsewhere.PrinterId;
                string conflictDetail = enrolledElsewhere.ServerId == device.ServerId
                    ? "A printer with this serial is already enrolled from this server under another device identifier."
                    : "A printer with this serial is enrolled through another Prusa Connect Local server.";
                SetState(device, PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere, conflictDetail);
                return Outcome.None;
            }
        }

        // Printers on other transports (PrusaLink, or Prusa Connect Local printers outside the ledger), plus
        // enrolled printers whose ledger row has no serial and so cannot be ruled out by the check above.
        List<Printer> candidates = context.Printers
            .Where(p => !context.LinkedByPrinter.TryGetValue(p.Id, out PrusaConnectLocalDevice? linked) ||
                (linked.Id != device.Id && linked.Serial is null))
            .ToList();
        List<Printer> unreadable = [];
        foreach (Printer candidate in candidates)
        {
            string? serial = await context.ReadSerialAsync(candidate, serialReader, ct).ConfigureAwait(false);
            if (serial is null)
            {
                // A disabled printer cannot answer; it must not block enrolment forever.
                if (candidate.IsEnabled)
                {
                    unreadable.Add(candidate);
                }

                continue;
            }

            if (device.Serial is not null && string.Equals(serial, device.Serial, StringComparison.OrdinalIgnoreCase))
            {
                device.ConflictPrinterId = candidate.Id;
                if (candidate.Backend == (int)PrinterBackend.PrusaLink)
                {
                    SetState(device, PrusaConnectLocalDeviceState.MigrationCandidate, "This printer is already managed through PrusaLink. Switching backends is a follow-up.");
                }
                else
                {
                    SetState(device, PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere, "This printer is already enrolled through another Prusa Connect Local address.");
                }

                return Outcome.None;
            }
        }

        // PrusaLink and Prusa Connect Local report serials in different formats, so a mismatch never rules a
        // PrusaLink printer out. Any same-model PrusaLink printer may be this device and needs an operator.
        List<Printer> possiblySame = candidates
            .Where(p => p.Backend == (int)PrinterBackend.PrusaLink && MayBeSameModel(device.Model, p, includeUpgrades: true))
            .OrderByDescending(p => p.IsEnabled)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (possiblySame.Count > 0)
        {
            device.ConflictPrinterId = possiblySame[0].Id;
            string detail = $"The serial number of {DescribeBlockers(possiblySame)} (PrusaLink) cannot be compared with this device, so duplicates cannot be ruled out.";
            SetState(device, PrusaConnectLocalDeviceState.IdentityUnverified, Truncate(detail, 500));
            return Outcome.None;
        }

        if (candidates.Count > 0 && (unreadable.Count > 0 || device.Serial is null))
        {
            device.ConflictPrinterId = device.Serial is null ? null : unreadable[0].Id;
            string detail = device.Serial is null
                ? "The server did not report a serial number, so duplicates cannot be ruled out."
                : $"The serial number of {DescribeBlockers(unreadable)} could not be read, so duplicates cannot be ruled out. Retrying on the next sync.";
            SetState(device, PrusaConnectLocalDeviceState.IdentityUnverified, Truncate(detail, 500));
            return Outcome.None;
        }

        device.ConflictPrinterId = null;
        if (!context.Server.AutoEnrollEnabled)
        {
            SetState(device, PrusaConnectLocalDeviceState.Discovered, "Automatic enrolment is off for this server.");
            return Outcome.None;
        }

        // Settle this device's pending decision so the enrolment transaction holds only the enrolment.
        await SaveFencedAsync(ct).ConfigureAwait(false);
        HashSet<object> trackedBefore = db.ChangeTracker.Entries().Select(e => e.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            // The fence locks the lease row until commit, so no other instance can enrol concurrently.
            if (!await _lease!.FenceAsync(db, ct).ConfigureAwait(false))
            {
                throw new PrusaConnectLocalSyncLeaseLostException();
            }

            Guid printerId = await enroller.EnrollAsync(
                new PrusaConnectLocalEnrollmentRequest(
                    context.Origin,
                    new PrusaConnectLocalDeviceInfo(device.DeviceId, device.Name, device.Model, device.Serial, device.Firmware, device.Connected),
                    context.ApiKey),
                ct).ConfigureAwait(false);
            device.PrinterId = printerId;
            SetState(device, PrusaConnectLocalDeviceState.Enrolled, "Added automatically.");
            context.LinkedByPrinter[printerId] = device;

            // Save inside the try so a failing insert is contained to this device.
            _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            await NotifyEnrolledAsync(printerId, ct).ConfigureAwait(false);
            logger.LogInformation("Enrolled Prusa Connect Local device {DeviceId} from server {ServerId} as printer {PrinterId}", device.DeviceId, device.ServerId, printerId);
            return Outcome.Enrolled;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (PrusaConnectLocalSyncLeaseLostException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to enrol Prusa Connect Local device {DeviceId} from server {ServerId}", device.DeviceId, device.ServerId);
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                // Rows the enrolment created were rolled back; tracking them would poison every later save in this pass.
                foreach (Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry in db.ChangeTracker.Entries()
                    .Where(e => !trackedBefore.Contains(e.Entity))
                    .ToList())
                {
                    entry.State = EntityState.Detached;
                }

                if (device.PrinterId is Guid failedId)
                {
                    _ = context.LinkedByPrinter.Remove(failedId);
                    device.PrinterId = null;
                }
            }

            SetState(device, PrusaConnectLocalDeviceState.EnrollmentFailed, "Creating the printer failed. Retrying on the next sync.");
            return Outcome.None;
        }
    }

    /// <summary>
    /// Sends the printer-created notifications that printer creation skips inside the enrolment transaction,
    /// now that the printer is committed and visible to other connections.
    /// </summary>
    private async Task NotifyEnrolledAsync(Guid printerId, CancellationToken ct)
    {
        cameraSyncTrigger?.RequestSync(printerId);
        if (membershipNotifier is null)
        {
            return;
        }

        try
        {
            await membershipNotifier.NotifyMembershipChangedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The printer is committed; a missed hint only delays clients until their next refresh.
            logger.LogWarning(ex, "Could not announce enrolled printer {PrinterId} to queue clients", printerId);
        }
    }

    /// <summary>
    /// Keeps linked printers on the server's address and key; the server record is the source of truth.
    /// </summary>
    private void PropagateServerSettings(SyncContext context)
    {
        foreach (PrusaConnectLocalDevice device in context.Server.Devices.Where(d => d.PrinterId is not null))
        {
            Printer? printer = context.Printers.Find(p => p.Id == device.PrinterId);
            if (printer is null || printer.Backend != (int)PrinterBackend.PrusaConnectLocal)
            {
                continue;
            }

            if (!PrinterUsesOrigin(printer, context.Origin, device.DeviceId))
            {
                printer.ServerUrl = PrusaConnectLocalDeviceUrl.Build(context.Origin, device.DeviceId);
                printer.OriginalServerUrl = printer.ServerUrl;
                printer.BackendPort = context.Origin.Port;
            }

            // The web UI is the server's own printer page; a port left from another backend would misdirect it.
            if (printer.FrontendPort is not null)
            {
                printer.FrontendPort = null;
            }

            string? printerKey = string.IsNullOrEmpty(printer.ApiKey) ? null : protector.Unprotect(printer.ApiKey) ?? printer.ApiKey;
            if (!string.Equals(printerKey, context.ApiKey, StringComparison.Ordinal))
            {
                printer.ApiKey = context.ApiKey is null ? null : protector.Protect(context.ApiKey);
            }
        }
    }

    private async Task<PrusaConnectLocalSyncResult> FailAsync(PrusaConnectLocalServer server, DateTime attemptAtUtc, string error, CancellationToken ct)
    {
        server.LastSyncAttemptAtUtc = attemptAtUtc;
        server.LastSyncError = error;
        await SaveFencedAsync(ct).ConfigureAwait(false);
        return new PrusaConnectLocalSyncResult(server.Id, false, error, 0, 0, 0, 0);
    }

    private static DateTime? Latest(DateTime? a, DateTime? b) => a is null ? b : b is null || a >= b ? a : b;

    /// <summary>
    /// An attempt time strictly later than every earlier attempt and device sighting, so a repeated or backward
    /// clock reading cannot make a failure match an earlier success or an old sighting look listed (issue #4281).
    /// The step is one millisecond so it survives every database's timestamp precision.
    /// </summary>
    private DateTime NextAttemptTime(DateTime? latestStamp)
    {
        DateTime now = _time.GetUtcNow().UtcDateTime;
        if (latestStamp is not DateTime latest)
        {
            return now;
        }

        DateTime floor = DateTime.SpecifyKind(latest, DateTimeKind.Utc).AddMilliseconds(1);
        return now < floor ? floor : now;
    }

    private bool TryDecryptKey(string? encrypted, out string? key)
    {
        if (string.IsNullOrEmpty(encrypted))
        {
            key = null;
            return true;
        }

        // The protector returns its input unchanged when decryption fails; never send ciphertext as a key.
        key = protector.Unprotect(encrypted);
        return !string.IsNullOrEmpty(key) && !string.Equals(key, encrypted, StringComparison.Ordinal);
    }

    internal static string DescribeFailure(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
            "Authentication failed. Check the API key.",
        HttpRequestException { StatusCode: HttpStatusCode code } =>
            $"The server returned HTTP {(int)code}.",
        TaskCanceledException or TimeoutException => "The server did not respond in time.",
        _ => "The server could not be reached or returned an unexpected response.",
    };

    internal static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
        a.Port == b.Port;

    internal static string? NormalizeSerial(string? serial) =>
        string.IsNullOrWhiteSpace(serial) ? null : serial.Trim().ToUpperInvariant();

    /// <summary>Whether a printer addresses the server origin, through its stored or originally entered URL.</summary>
    internal static bool PrinterUsesOrigin(Printer printer, Uri origin, Guid deviceId)
    {
        if (PrusaConnectLocalDeviceUrl.TryParse(printer.BackendUrl, out Uri? stored, out Guid storedId) &&
            storedId == deviceId && SameOrigin(stored, origin))
        {
            return true;
        }

        // Printer creation may rewrite a hostname to an IP; the original URL keeps the entered host.
        return PrusaConnectLocalDeviceUrl.TryParse(printer.OriginalServerUrl, out Uri? original, out Guid originalId) &&
            originalId == deviceId && SameOrigin(original, origin);
    }

    /// <summary>Prusa Connect Local model codes and the PrintFarmer catalog model each one denotes.</summary>
    internal static readonly IReadOnlyDictionary<string, string> CatalogModelByDeviceModel =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["COREONE"] = "Prusa CORE One",
            ["COREONEL"] = "Prusa CORE One L",
            ["MK3.5"] = "Prusa MK3.5",
            ["MK4"] = "Prusa MK4",
            ["MK4S"] = "Prusa MK4S",
            ["MINI"] = "Prusa MINI",
            ["XL"] = "Prusa XL",
        };

    private static readonly HashSet<string> MappedCatalogModels =
        new(CatalogModelByDeviceModel.Values, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Models a printer can be upgraded between in place (MK4 to MK4S to CORE One kits), so a printer catalogued
    /// under one may now report another. Models absent here form their own family.
    /// </summary>
    private static readonly Dictionary<string, string> UpgradeFamilyByCatalogModel =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Prusa MK4"] = "MK4",
            ["Prusa MK4S"] = "MK4",
            ["Prusa CORE One"] = "MK4",
        };

    private static string UpgradeFamily(string catalogModel) =>
        UpgradeFamilyByCatalogModel.TryGetValue(catalogModel, out string? family) ? family : catalogModel;

    /// <summary>
    /// Whether a printer could be the same physical model as a device. Unknown device models, and printers whose
    /// catalog model is not one the table maps to, are never ruled out. With <paramref name="includeUpgrades"/>,
    /// models a printer can be upgraded between in place also match: sync uses this so an upgraded PrusaLink printer
    /// still holds its device, while resolution candidates stay exact so a switch never keeps another model's
    /// build envelope.
    /// </summary>
    internal static bool MayBeSameModel(string? deviceModel, Printer printer, bool includeUpgrades = false)
    {
        string? printerModel = printer.Model?.Name?.Trim();
        if (string.IsNullOrWhiteSpace(deviceModel) ||
            !CatalogModelByDeviceModel.TryGetValue(deviceModel.Trim(), out string? catalogModel) ||
            string.IsNullOrEmpty(printerModel) ||
            !MappedCatalogModels.Contains(printerModel))
        {
            return true;
        }

        return includeUpgrades
            ? string.Equals(UpgradeFamily(catalogModel), UpgradeFamily(printerModel), StringComparison.OrdinalIgnoreCase)
            : string.Equals(catalogModel, printerModel, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The catalog model a device reports when a printer is a different model of its upgrade family (so it holds
    /// the device during sync but cannot be switched to it until its model is updated); otherwise null.
    /// </summary>
    internal static string? UpgradeOnlyCatalogModel(string? deviceModel, Printer printer) =>
        MayBeSameModel(deviceModel, printer, includeUpgrades: true) && !MayBeSameModel(deviceModel, printer)
            ? CatalogModelByDeviceModel[deviceModel!.Trim()]
            : null;

    /// <summary>Whether both models are mapped, so <see cref="MayBeSameModel"/> compared them rather than assuming a match.</summary>
    internal static bool ModelsComparable(string? deviceModel, Printer printer) =>
        !string.IsNullOrWhiteSpace(deviceModel) &&
        CatalogModelByDeviceModel.ContainsKey(deviceModel.Trim()) &&
        printer.Model?.Name?.Trim() is { Length: > 0 } printerModel &&
        MappedCatalogModels.Contains(printerModel);

    private static string DescribeBlockers(List<Printer> printers)
    {
        IEnumerable<string> names = printers.Take(3).Select(p => $"\"{Truncate(p.Name, 64)}\"");
        string list = string.Join(", ", names);
        return printers.Count > 3 ? $"printers {list} and {printers.Count - 3} more" : printers.Count == 1 ? $"printer {list}" : $"printers {list}";
    }

    private static string? Truncate(string? value, int max) =>
        value is null || value.Length <= max ? value : value[..max];

    private static void SetState(PrusaConnectLocalDevice device, PrusaConnectLocalDeviceState state, string? detail)
    {
        device.State = state;
        device.StateDetail = detail;
    }

    private enum Outcome
    {
        None,
        Enrolled,
        Adopted,
    }

    private sealed class SyncContext(
        PrusaConnectLocalServer server,
        Uri origin,
        string? apiKey,
        List<Printer> printers,
        Dictionary<Guid, PrusaConnectLocalDevice> linkedByPrinter)
    {
        private readonly Dictionary<Guid, string?> _serials = [];

        public PrusaConnectLocalServer Server { get; } = server;

        public Uri Origin { get; } = origin;

        public string? ApiKey { get; } = apiKey;

        public List<Printer> Printers { get; } = printers;

        public Dictionary<Guid, PrusaConnectLocalDevice> LinkedByPrinter { get; } = linkedByPrinter;

        public async Task<string?> ReadSerialAsync(Printer printer, IPrinterSerialReader reader, CancellationToken ct)
        {
            if (!_serials.TryGetValue(printer.Id, out string? serial))
            {
                serial = NormalizeSerial(await reader.TryReadSerialAsync(printer, ct).ConfigureAwait(false));
                _serials[printer.Id] = serial;
            }

            return serial;
        }
    }
}
