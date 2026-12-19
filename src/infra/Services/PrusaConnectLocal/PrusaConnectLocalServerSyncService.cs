using System.Net;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.PrusaConnectLocal;

/// <summary>Outcome of one server synchronization.</summary>
/// <param name="ServerId">The server identifier.</param>
/// <param name="Succeeded">Whether the server could be enumerated.</param>
/// <param name="Error">The sanitized failure, when not succeeded.</param>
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
}

/// <summary>
/// Read-only enumeration of Prusa Connect Local servers that enrols each physical printer once.
/// </summary>
/// <remarks>
/// <para>Rules (issue #4242):</para>
/// <list type="bullet">
/// <item>A failed enumeration only records the error on the server; the ledger and printers are untouched,
/// and printer status keeps coming from the per-printer telemetry, which reports offline.</item>
/// <item>Devices missing from a successful enumeration are flagged not present; printers are never deleted.</item>
/// <item>An existing Prusa Connect Local printer for the same device and server origin is adopted, not duplicated.</item>
/// <item>A serial match with a printer on another backend makes the device a migration candidate; a match with
/// another Prusa Connect Local enrolment is a conflict. Neither is auto-added.</item>
/// <item>When a candidate printer's serial cannot be read, enrolment fails closed and is retried next sync.</item>
/// <item>New printers are In Service with auto-dispatch off.</item>
/// </list>
/// Syncs are serialized in-process so cross-server serial checks see each other's enrolments.
/// </remarks>
public sealed class PrusaConnectLocalServerSyncService(
    AppDbContext db,
    ISensitiveDataProtector protector,
    IPrinterSerialReader serialReader,
    IPrusaConnectLocalPrinterEnroller enroller,
    ILogger<PrusaConnectLocalServerSyncService> logger,
    IPrusaConnectLocalDeviceDirectory? directory = null,
    TimeProvider? timeProvider = null) : IPrusaConnectLocalServerSyncService
{
    private static readonly SemaphoreSlim SyncGate = new(1, 1);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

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
            PrusaConnectLocalSyncResult? result = await SyncAsync(id, ct).ConfigureAwait(false);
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
        await SyncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SyncCoreAsync(serverId, ct).ConfigureAwait(false);
        }
        finally
        {
            _ = SyncGate.Release();
        }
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

        DateTime now = _time.GetUtcNow().UtcDateTime;
        server.LastSyncAttemptAtUtc = now;
        if (!server.IsEnabled)
        {
            return await FailAsync(server, "Server is disabled.", ct).ConfigureAwait(false);
        }

        if (directory is null)
        {
            return await FailAsync(server, "The Prusa Connect Local backend is not available.", ct).ConfigureAwait(false);
        }

        if (!Uri.TryCreate(server.BaseUrl, UriKind.Absolute, out Uri? origin))
        {
            return await FailAsync(server, "Server URL is invalid.", ct).ConfigureAwait(false);
        }

        string? apiKey = DecryptKey(server.EncryptedApiKey);
        IReadOnlyList<PrusaConnectLocalDeviceInfo> listed;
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
            return await FailAsync(server, DescribeFailure(ex), ct).ConfigureAwait(false);
        }

        UpsertLedger(server, listed, now);

        List<Printer> printers = await db.Printers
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
        foreach (PrusaConnectLocalDevice device in server.Devices.Where(d => d.PresentOnServer).OrderBy(d => d.FirstSeenAtUtc).ToList())
        {
            Outcome outcome = await ResolveAsync(context, device, ct).ConfigureAwait(false);
            enrolled += outcome == Outcome.Enrolled ? 1 : 0;
            adopted += outcome == Outcome.Adopted ? 1 : 0;

            // Persist each decision so a later failure cannot lose an enrolment already created.
            _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        PropagateServerSettings(context);
        server.LastSyncSucceededAtUtc = now;
        server.LastSyncError = null;
        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);

        int conflicts = server.Devices.Count(d => d.PresentOnServer && d.State is
            PrusaConnectLocalDeviceState.MigrationCandidate or
            PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere or
            PrusaConnectLocalDeviceState.IdentityUnverified or
            PrusaConnectLocalDeviceState.EnrollmentFailed);
        return new PrusaConnectLocalSyncResult(server.Id, true, null, listed.Count, enrolled, adopted, conflicts);
    }

    private void UpsertLedger(PrusaConnectLocalServer server, IReadOnlyList<PrusaConnectLocalDeviceInfo> listed, DateTime now)
    {
        Dictionary<Guid, PrusaConnectLocalDevice> existing = server.Devices.ToDictionary(d => d.DeviceId);
        HashSet<Guid> seen = [];
        foreach (PrusaConnectLocalDeviceInfo info in listed)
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

        foreach (PrusaConnectLocalDevice row in server.Devices.Where(d => !seen.Contains(d.DeviceId)))
        {
            row.PresentOnServer = false;
            row.Connected = false;
        }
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
            if (!PrusaConnectLocalDeviceUrl.TryParse(printer.BackendUrl, out Uri? printerOrigin, out Guid printerDeviceId) ||
                printerDeviceId != device.DeviceId)
            {
                continue;
            }

            bool linkedElsewhere = context.LinkedByPrinter.TryGetValue(printer.Id, out PrusaConnectLocalDevice? other) && other.Id != device.Id;
            if (!linkedElsewhere && SameOrigin(printerOrigin, context.Origin))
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

        // Another server's ledger already enrolled this serial.
        if (device.Serial is not null)
        {
            PrusaConnectLocalDevice? enrolledElsewhere = await db.PrusaConnectLocalDevices
                .AsNoTracking()
                .Where(d => d.ServerId != device.ServerId && d.PrinterId != null && d.Serial == device.Serial)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (enrolledElsewhere is not null)
            {
                device.ConflictPrinterId = enrolledElsewhere.PrinterId;
                SetState(device, PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere, "A printer with this serial is enrolled through another Prusa Connect Local server.");
                return Outcome.None;
            }
        }

        // Printers on other transports (PrusaLink, or Prusa Connect Local printers outside the ledger).
        List<Printer> candidates = context.Printers
            .Where(p => !context.LinkedByPrinter.ContainsKey(p.Id))
            .ToList();
        bool unverified = false;
        Guid? unverifiedPrinterId = null;
        foreach (Printer candidate in candidates)
        {
            string? serial = await context.ReadSerialAsync(candidate, serialReader, ct).ConfigureAwait(false);
            if (serial is null)
            {
                unverified = true;
                unverifiedPrinterId ??= candidate.Id;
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

        if (candidates.Count > 0 && (unverified || device.Serial is null))
        {
            device.ConflictPrinterId = device.Serial is null ? null : unverifiedPrinterId;
            string detail = device.Serial is null
                ? "The server did not report a serial number, so duplicates cannot be ruled out."
                : "An existing printer's serial number could not be read. Retrying on the next sync.";
            SetState(device, PrusaConnectLocalDeviceState.IdentityUnverified, detail);
            return Outcome.None;
        }

        device.ConflictPrinterId = null;
        if (!context.Server.AutoEnrollEnabled)
        {
            SetState(device, PrusaConnectLocalDeviceState.Discovered, "Automatic enrolment is off for this server.");
            return Outcome.None;
        }

        try
        {
            Guid printerId = await enroller.EnrollAsync(
                new PrusaConnectLocalEnrollmentRequest(
                    context.Origin,
                    new PrusaConnectLocalDeviceInfo(device.DeviceId, device.Name, device.Model, device.Serial, device.Firmware, device.Connected),
                    context.ApiKey),
                ct).ConfigureAwait(false);
            device.PrinterId = printerId;
            SetState(device, PrusaConnectLocalDeviceState.Enrolled, "Added automatically.");
            context.LinkedByPrinter[printerId] = device;
            logger.LogInformation("Enrolled Prusa Connect Local device {DeviceId} from server {ServerId} as printer {PrinterId}", device.DeviceId, device.ServerId, printerId);
            return Outcome.Enrolled;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to enrol Prusa Connect Local device {DeviceId} from server {ServerId}", device.DeviceId, device.ServerId);
            SetState(device, PrusaConnectLocalDeviceState.EnrollmentFailed, "Creating the printer failed. Retrying on the next sync.");
            return Outcome.None;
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

            if (!PrusaConnectLocalDeviceUrl.TryParse(printer.BackendUrl, out Uri? printerOrigin, out _) ||
                !SameOrigin(printerOrigin, context.Origin))
            {
                printer.ServerUrl = PrusaConnectLocalDeviceUrl.Build(context.Origin, device.DeviceId);
                printer.BackendPort = context.Origin.Port;
            }

            string? printerKey = string.IsNullOrEmpty(printer.ApiKey) ? null : protector.Unprotect(printer.ApiKey) ?? printer.ApiKey;
            if (!string.Equals(printerKey, context.ApiKey, StringComparison.Ordinal))
            {
                printer.ApiKey = context.ApiKey is null ? null : protector.Protect(context.ApiKey);
            }
        }
    }

    private async Task<PrusaConnectLocalSyncResult> FailAsync(PrusaConnectLocalServer server, string error, CancellationToken ct)
    {
        server.LastSyncError = error;
        _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new PrusaConnectLocalSyncResult(server.Id, false, error, 0, 0, 0, 0);
    }

    private string? DecryptKey(string? encrypted) =>
        string.IsNullOrEmpty(encrypted) ? null : protector.Unprotect(encrypted);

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
        string.IsNullOrWhiteSpace(serial) ? null : serial.Trim();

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
