using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.PrusaConnectLocal;

/// <summary>Outcome of a server's last sync attempt.</summary>
public enum PrusaConnectLocalSyncStatus
{
    /// <summary>The server has never been synchronized.</summary>
    Never = 0,

    /// <summary>The last sync listed every device.</summary>
    Succeeded = 1,

    /// <summary>The last sync succeeded, but the device list was incomplete; <c>LastSyncError</c> holds the warning.</summary>
    Warning = 2,

    /// <summary>The last sync failed; <c>LastSyncError</c> holds the failure.</summary>
    Failed = 3,
}

/// <summary>A registered Prusa Connect Local server. The API key is never returned.</summary>
/// <remarks><c>LastSyncError</c> is a warning when <c>LastSyncStatus</c> is <see cref="PrusaConnectLocalSyncStatus.Warning"/>.</remarks>
public sealed record PrusaConnectLocalServerDto(
    Guid Id,
    string Name,
    string BaseUrl,
    bool HasApiKey,
    bool IsEnabled,
    bool AutoEnrollEnabled,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    DateTime? LastSyncAttemptAtUtc,
    DateTime? LastSyncSucceededAtUtc,
    string? LastSyncError,
    PrusaConnectLocalSyncStatus LastSyncStatus,
    int DeviceCount,
    int EnrolledCount,
    int AttentionCount,
    int MissingCount);

/// <summary>
/// A device in a server's enrolment ledger. <c>PrinterName</c> and <c>ConflictPrinterName</c> name the linked and
/// blocking printers when they still exist; <c>ConflictServerName</c> names another Prusa Connect Local server
/// through which the blocking printer is enrolled, if any. <c>ListedByLastSync</c> is false when the server's last
/// sync attempt did not list the device (a partial listing or a failed sync), so <c>Connected</c> is not current.
/// </summary>
public sealed record PrusaConnectLocalDeviceDto(
    Guid Id,
    Guid DeviceId,
    string? Name,
    string? Model,
    string? Serial,
    string? Firmware,
    bool Connected,
    bool PresentOnServer,
    DateTime FirstSeenAtUtc,
    DateTime LastSeenAtUtc,
    PrusaConnectLocalDeviceState State,
    string? StateDetail,
    Guid? PrinterId,
    Guid? ConflictPrinterId,
    bool ListedByLastSync,
    string? PrinterName = null,
    string? ConflictPrinterName = null,
    string? ConflictServerName = null,
    bool CanUndoResolution = false);

/// <summary>Request to register a server.</summary>
public sealed class CreatePrusaConnectLocalServerRequest
{
    public string Name { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>The bearer API key; omit for an open server.</summary>
    public string? ApiKey { get; set; }

    public bool IsEnabled { get; set; } = true;

    public bool AutoEnrollEnabled { get; set; } = true;
}

/// <summary>Partial update of a server. Null properties are left unchanged.</summary>
public sealed class UpdatePrusaConnectLocalServerRequest
{
    public string? Name { get; set; }

    public string? BaseUrl { get; set; }

    /// <summary>A new API key. Leave null to keep the stored key.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Removes the stored API key.</summary>
    public bool ClearApiKey { get; set; }

    public bool? IsEnabled { get; set; }

    public bool? AutoEnrollEnabled { get; set; }
}

/// <summary>Administers Prusa Connect Local servers and their device ledgers.</summary>
public interface IPrusaConnectLocalServerService
{
    Task<IReadOnlyList<PrusaConnectLocalServerDto>> ListAsync(CancellationToken ct);

    Task<PrusaConnectLocalServerDto?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Registers a server.</summary>
    /// <exception cref="ArgumentException">The request is invalid.</exception>
    /// <exception cref="InvalidOperationException">The server URL is already registered.</exception>
    Task<PrusaConnectLocalServerDto> CreateAsync(CreatePrusaConnectLocalServerRequest request, CancellationToken ct);

    /// <summary>Updates a server. Changing the URL of a server with a stored key requires a new key or clearApiKey.</summary>
    /// <exception cref="ArgumentException">The request is invalid.</exception>
    /// <exception cref="InvalidOperationException">The server URL is already registered.</exception>
    Task<PrusaConnectLocalServerDto?> UpdateAsync(Guid id, UpdatePrusaConnectLocalServerRequest request, CancellationToken ct);

    /// <summary>Removes the server and its ledger. Enrolled printers are kept.</summary>
    /// <exception cref="PrusaConnectLocalSyncBusyException">A synchronization held the sync lease too long.</exception>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct);

    Task<IReadOnlyList<PrusaConnectLocalDeviceDto>?> ListDevicesAsync(Guid serverId, CancellationToken ct);

    /// <summary>Clears a device's conflict or removed state so the next sync re-evaluates it.</summary>
    /// <exception cref="PrusaConnectLocalSyncBusyException">A synchronization held the sync lease too long.</exception>
    Task<PrusaConnectLocalDeviceDto?> RetryDeviceAsync(Guid serverId, Guid deviceRowId, CancellationToken ct);

    /// <summary>Reads one ledger row with its printer and server names.</summary>
    Task<PrusaConnectLocalDeviceDto?> GetDeviceAsync(Guid serverId, Guid deviceRowId, CancellationToken ct);
}

/// <inheritdoc />
public sealed class PrusaConnectLocalServerService(
    AppDbContext db,
    ISensitiveDataProtector protector,
    IPrusaConnectLocalSyncCoordinator coordinator,
    TimeProvider? timeProvider = null,
    ILogger<PrusaConnectLocalServerService>? logger = null) : IPrusaConnectLocalServerService
{
    private const int MaxNameLength = 200;
    private const int MaxApiKeyLength = 512;

    /// <summary>Returned when a stored key would be used with, or kept for, a different server origin.</summary>
    internal const string KeyRequiredForNewUrl = "Enter the API key to use a different URL.";

    /// <summary>Keeps the derived device URL (origin + 52-character device path) within the printer URL limit.</summary>
    internal const int MaxBaseUrlLength = 200;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    internal TimeSpan LeaseWait { get; init; } = PrusaConnectLocalServerSyncService.InteractiveLeaseWait;

    /// <inheritdoc />
    public async Task<IReadOnlyList<PrusaConnectLocalServerDto>> ListAsync(CancellationToken ct)
    {
        List<PrusaConnectLocalServer> servers = await db.PrusaConnectLocalServers
            .AsNoTracking()
            .Include(s => s.Devices)
            .OrderBy(s => s.Name)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return servers.Select(ToDto).ToList();
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalServerDto?> GetAsync(Guid id, CancellationToken ct)
    {
        PrusaConnectLocalServer? server = await db.PrusaConnectLocalServers
            .AsNoTracking()
            .Include(s => s.Devices)
            .FirstOrDefaultAsync(s => s.Id == id, ct)
            .ConfigureAwait(false);
        return server is null ? null : ToDto(server);
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalServerDto> CreateAsync(CreatePrusaConnectLocalServerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        string name = ValidateName(request.Name);
        string baseUrl = NormalizeBaseUrl(request.BaseUrl);
        await EnsureUniqueAsync(baseUrl, null, ct).ConfigureAwait(false);

        DateTime now = _time.GetUtcNow().UtcDateTime;
        PrusaConnectLocalServer server = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            BaseUrl = baseUrl,
            EncryptedApiKey = ProtectKey(request.ApiKey),
            IsEnabled = request.IsEnabled,
            AutoEnrollEnabled = request.AutoEnrollEnabled,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        _ = db.PrusaConnectLocalServers.Add(server);
        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return ToDto(server);
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalServerDto?> UpdateAsync(Guid id, UpdatePrusaConnectLocalServerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        PrusaConnectLocalServer? server = await db.PrusaConnectLocalServers
            .Include(s => s.Devices)
            .FirstOrDefaultAsync(s => s.Id == id, ct)
            .ConfigureAwait(false);
        if (server is null)
        {
            return null;
        }

        if (request.ClearApiKey && request.ApiKey is not null)
        {
            throw new ArgumentException("Provide either a new API key or clearApiKey, not both.");
        }

        if (request.Name is not null)
        {
            server.Name = ValidateName(request.Name);
        }

        if (request.BaseUrl is not null)
        {
            string baseUrl = NormalizeBaseUrl(request.BaseUrl);
            await EnsureUniqueAsync(baseUrl, server.Id, ct).ConfigureAwait(false);

            // A stored key must never follow the server to an origin it was not entered for.
            if (!string.Equals(baseUrl, server.BaseUrl, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(server.EncryptedApiKey) &&
                NormalizeApiKey(request.ApiKey) is null &&
                !request.ClearApiKey)
            {
                throw new ArgumentException(KeyRequiredForNewUrl);
            }

            server.BaseUrl = baseUrl;
        }

        if (request.ClearApiKey)
        {
            server.EncryptedApiKey = null;
        }
        else if (request.ApiKey is not null)
        {
            server.EncryptedApiKey = ProtectKey(request.ApiKey);
        }

        server.IsEnabled = request.IsEnabled ?? server.IsEnabled;
        server.AutoEnrollEnabled = request.AutoEnrollEnabled ?? server.AutoEnrollEnabled;
        server.UpdatedAtUtc = _time.GetUtcNow().UtcDateTime;
        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return ToDto(server);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        await using IPrusaConnectLocalSyncLease lease = await AcquireLeaseAsync(ct).ConfigureAwait(false);
        PrusaConnectLocalServer? server = await db.PrusaConnectLocalServers
                .Include(s => s.Devices)
                .FirstOrDefaultAsync(s => s.Id == id, ct)
                .ConfigureAwait(false);
        if (server is null)
        {
            return false;
        }

        List<Guid?> switchedPrinters = server.Devices
            .Where(d => d.RollbackSnapshot is not null)
            .Select(d => d.PrinterId)
            .ToList();
        if (switchedPrinters.Count > 0)
        {
            // The switched printers stay on this connection; only their way back is lost.
            logger?.LogWarning(
                "Deleting Prusa Connect Local server {ServerId} discards the earlier connections of switched printers {PrinterIds}",
                id,
                switchedPrinters);
        }

        db.PrusaConnectLocalDevices.RemoveRange(server.Devices);
        _ = db.PrusaConnectLocalServers.Remove(server);
        await SaveFencedAsync(lease, ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PrusaConnectLocalDeviceDto>?> ListDevicesAsync(Guid serverId, CancellationToken ct)
    {
        (bool found, DateTime? before) = await ReadLastSyncAttemptAsync(serverId, ct).ConfigureAwait(false);
        if (!found)
        {
            return null;
        }

        // A sync finishing between the reads could make a row it omitted look listed, so re-read until both agree.
        // If syncs keep landing, the later attempt can only show rows as Unknown, never stale as current.
        List<PrusaConnectLocalDevice> devices;
        DateTime? after;
        int reads = 0;
        do
        {
            devices = await db.PrusaConnectLocalDevices
                .AsNoTracking()
                .Where(d => d.ServerId == serverId)
                .OrderBy(d => d.Name)
                .ThenBy(d => d.DeviceId)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            (found, after) = await ReadLastSyncAttemptAsync(serverId, ct).ConfigureAwait(false);
            if (!found)
            {
                return null;
            }

            if (after == before)
            {
                break;
            }

            before = after;
        }
        while (++reads < 3);

        return await ToDtosAsync(serverId, devices, after, ct).ConfigureAwait(false);
    }

    private async Task<(bool Found, DateTime? LastSyncAttemptAtUtc)> ReadLastSyncAttemptAsync(Guid serverId, CancellationToken ct)
    {
        var server = await db.PrusaConnectLocalServers
            .AsNoTracking()
            .Where(s => s.Id == serverId)
            .Select(s => new { s.LastSyncAttemptAtUtc })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return (server is not null, server?.LastSyncAttemptAtUtc);
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalDeviceDto?> RetryDeviceAsync(Guid serverId, Guid deviceRowId, CancellationToken ct)
    {
        await using IPrusaConnectLocalSyncLease lease = await AcquireLeaseAsync(ct).ConfigureAwait(false);
        PrusaConnectLocalDevice? device = await db.PrusaConnectLocalDevices
            .FirstOrDefaultAsync(d => d.ServerId == serverId && d.Id == deviceRowId, ct)
            .ConfigureAwait(false);
        if (device is null)
        {
            return null;
        }

        if (device.State != PrusaConnectLocalDeviceState.Enrolled || device.PrinterId is null)
        {
            device.State = PrusaConnectLocalDeviceState.Discovered;
            device.StateDetail = "Will be re-evaluated on the next sync.";
            device.ConflictPrinterId = null;
            device.PrinterId = null;
            await SaveFencedAsync(lease, ct).ConfigureAwait(false);
        }

        (_, DateTime? lastSyncAttemptAtUtc) = await ReadLastSyncAttemptAsync(serverId, ct).ConfigureAwait(false);
        return (await ToDtosAsync(serverId, [device], lastSyncAttemptAtUtc, ct).ConfigureAwait(false))[0];
    }

    /// <summary>Ledger edits hold the same cluster-wide lease as synchronization (issue #4265).</summary>
    private async Task<IPrusaConnectLocalSyncLease> AcquireLeaseAsync(CancellationToken ct) =>
        await coordinator.TryAcquireAsync(LeaseWait, ct).ConfigureAwait(false)
            ?? throw new PrusaConnectLocalSyncBusyException();

    private async Task SaveFencedAsync(IPrusaConnectLocalSyncLease lease, CancellationToken ct)
    {
        if (!await lease.SaveChangesAsync(db, ct).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            throw new PrusaConnectLocalSyncBusyException();
        }
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalDeviceDto?> GetDeviceAsync(Guid serverId, Guid deviceRowId, CancellationToken ct)
    {
        PrusaConnectLocalDevice? device = await db.PrusaConnectLocalDevices
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.ServerId == serverId && d.Id == deviceRowId, ct)
            .ConfigureAwait(false);
        if (device is null)
        {
            return null;
        }

        (_, DateTime? lastSyncAttemptAtUtc) = await ReadLastSyncAttemptAsync(serverId, ct).ConfigureAwait(false);
        return (await ToDtosAsync(serverId, [device], lastSyncAttemptAtUtc, ct).ConfigureAwait(false))[0];
    }

    /// <summary>Normalizes a server URL to its origin, rejecting anything but a plain http(s) origin.</summary>
    /// <param name="value">The URL entered by the administrator.</param>
    /// <returns>The origin without a trailing slash.</returns>
    internal static string NormalizeBaseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsolutePath != "/")
        {
            throw new ArgumentException("Server URL must be an http(s) origin such as http://10.0.0.70:8080, without a path, credentials or query.");
        }

        string origin = uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        if (origin.Length > MaxBaseUrlLength)
        {
            throw new ArgumentException($"Server URL must be at most {MaxBaseUrlLength} characters.");
        }

        return origin;
    }

    private static string ValidateName(string? name)
    {
        string trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > MaxNameLength)
        {
            throw new ArgumentException($"Name is required and must be at most {MaxNameLength} characters.");
        }

        return trimmed;
    }

    private string? ProtectKey(string? apiKey)
    {
        string? normalized = NormalizeApiKey(apiKey);
        return normalized is null ? null : protector.Protect(normalized);
    }

    /// <summary>Trims an entered API key, treating blank as no key.</summary>
    /// <exception cref="ArgumentException">The key is too long or contains control characters.</exception>
    internal static string? NormalizeApiKey(string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return null;
        }

        string trimmed = apiKey.Trim();
        if (trimmed.Length > MaxApiKeyLength || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException("API key is invalid.");
        }

        return trimmed;
    }

    private async Task<IReadOnlyList<PrusaConnectLocalDeviceDto>> ToDtosAsync(
        Guid serverId,
        IReadOnlyList<PrusaConnectLocalDevice> devices,
        DateTime? lastSyncAttemptAtUtc,
        CancellationToken ct)
    {
        List<Guid> printerIds = devices
            .SelectMany(d => new[] { d.PrinterId, d.ConflictPrinterId })
            .OfType<Guid>()
            .Distinct()
            .ToList();
        List<Guid> conflictIds = devices.Select(d => d.ConflictPrinterId).OfType<Guid>().Distinct().ToList();

        Dictionary<Guid, string> printerNames = printerIds.Count == 0
            ? []
            : await db.Printers
                .AsNoTracking()
                .Where(p => printerIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.Name, ct)
                .ConfigureAwait(false);

        // The other server through which a conflicting printer is enrolled.
        Dictionary<Guid, string> conflictServers = [];
        if (conflictIds.Count > 0)
        {
            var links = await db.PrusaConnectLocalDevices
                .AsNoTracking()
                .Where(d => d.PrinterId != null && conflictIds.Contains(d.PrinterId.Value) && d.ServerId != serverId)
                .OrderBy(d => d.Server!.Name)
                .Select(d => new { PrinterId = d.PrinterId!.Value, ServerName = d.Server!.Name })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var link in links)
            {
                _ = conflictServers.TryAdd(link.PrinterId, link.ServerName);
            }
        }

        return devices.Select(d => ToDto(d, lastSyncAttemptAtUtc) with
        {
            PrinterName = d.PrinterId is Guid p ? printerNames.GetValueOrDefault(p) : null,
            ConflictPrinterName = d.ConflictPrinterId is Guid c ? printerNames.GetValueOrDefault(c) : null,
            ConflictServerName = d.ConflictPrinterId is Guid s ? conflictServers.GetValueOrDefault(s) : null,
        }).ToList();
    }

    private async Task EnsureUniqueAsync(string baseUrl, Guid? excludeId, CancellationToken ct)
    {
        bool exists = await db.PrusaConnectLocalServers
            .AnyAsync(s => s.BaseUrl == baseUrl && (excludeId == null || s.Id != excludeId), ct)
            .ConfigureAwait(false);
        if (exists)
        {
            throw new InvalidOperationException("A Prusa Connect Local server with this URL is already registered.");
        }
    }

    private static PrusaConnectLocalServerDto ToDto(PrusaConnectLocalServer s) => new(
        s.Id,
        s.Name,
        s.BaseUrl,
        !string.IsNullOrEmpty(s.EncryptedApiKey),
        s.IsEnabled,
        s.AutoEnrollEnabled,
        s.CreatedAtUtc,
        s.UpdatedAtUtc,
        s.LastSyncAttemptAtUtc,
        s.LastSyncSucceededAtUtc,
        s.LastSyncError,
        DescribeLastSync(s),
        s.Devices.Count,
        s.Devices.Count(d => d.State == PrusaConnectLocalDeviceState.Enrolled && d.PrinterId != null),
        s.Devices.Count(d => d.PresentOnServer && d.State is
            PrusaConnectLocalDeviceState.MigrationCandidate or
            PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere or
            PrusaConnectLocalDeviceState.IdentityUnverified or
            PrusaConnectLocalDeviceState.EnrollmentFailed),
        s.Devices.Count(d => !d.PresentOnServer));

    /// <summary>
    /// A sync records its attempt time only when it finishes, stamping <c>LastSyncSucceededAtUtc</c> with the same
    /// value only on success, so a running sync still reports the previous outcome. Each attempt time is strictly
    /// later than every earlier stamp, so a failure never matches an earlier success. A success that still recorded
    /// <c>LastSyncError</c> is the partial-listing warning (issue #4281).
    /// </summary>
    internal static PrusaConnectLocalSyncStatus DescribeLastSync(PrusaConnectLocalServer s)
    {
        if (s.LastSyncAttemptAtUtc is null)
        {
            return PrusaConnectLocalSyncStatus.Never;
        }

        if (s.LastSyncSucceededAtUtc != s.LastSyncAttemptAtUtc)
        {
            return PrusaConnectLocalSyncStatus.Failed;
        }

        return s.LastSyncError is null ? PrusaConnectLocalSyncStatus.Succeeded : PrusaConnectLocalSyncStatus.Warning;
    }

    /// <summary>Rows are only stamped by syncs, so a row seen before the last attempt was not listed by it.</summary>
    private static PrusaConnectLocalDeviceDto ToDto(PrusaConnectLocalDevice d, DateTime? lastSyncAttemptAtUtc) => new(
        d.Id,
        d.DeviceId,
        d.Name,
        d.Model,
        d.Serial,
        d.Firmware,
        d.Connected,
        d.PresentOnServer,
        d.FirstSeenAtUtc,
        d.LastSeenAtUtc,
        d.State,
        d.StateDetail,
        d.PrinterId,
        d.ConflictPrinterId,
        lastSyncAttemptAtUtc is not DateTime attempt || d.LastSeenAtUtc >= attempt,
        CanUndoResolution: d.RollbackSnapshot is not null && d.State == PrusaConnectLocalDeviceState.Enrolled && d.PrinterId is not null);
}
