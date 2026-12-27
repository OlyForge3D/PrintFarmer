using Farm.Infrastructure.Data;
using Farm.Infrastructure.Data.Interceptors;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;

namespace Farm.Infrastructure.Repositories.Printers;

public class EfPrintersRepository(AppDbContext db, ISensitiveDataProtector sensitiveDataProtector) : IPrintersRepository
{
    private const int PrinterIdChunkSize = 500;

    private readonly AppDbContext _db = db;
    private readonly ISensitiveDataProtector _sensitiveDataProtector = sensitiveDataProtector;

    public async Task<List<Printer>> GetAllAsync(CancellationToken ct)
    {
        List<Printer> printers = await _db.Printers.AsNoTracking().ToListAsync(ct);
        printers.ForEach(PopulateCredential);
        return printers;
    }

    public async Task<List<Guid>> GetAllIdsAsync(CancellationToken ct)
    {
        return await _db.Printers.AsNoTracking().Select(p => p.Id).ToListAsync(ct);
    }

    public async Task<List<Printer>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var printers = new List<Printer>();

        // Chunk to stay well below provider parameter limits (SQL Server: 2100).
        foreach (Guid[] chunk in ids.Distinct().Chunk(PrinterIdChunkSize))
        {
            printers.AddRange(await _db.Printers
                .AsNoTracking()
                .Where(p => chunk.Contains(p.Id))
                .ToListAsync(ct));
        }

        printers.ForEach(PopulateCredential);
        return printers;
    }

    public async Task<List<Printer>> GetAllWithIncludesAsync(CancellationToken ct)
    {
        List<Printer> printers = await _db.Printers
            .AsNoTracking()
            .Include(p => p.Manufacturer)
            .Include(p => p.Model).ThenInclude(m => m!.SupportedFilamentTypes)
            .Include(p => p.Model).ThenInclude(m => m!.Toolheads).ThenInclude(t => t.NozzleModel)
            .Include(p => p.Location)
            .Include(p => p.ServiceState)
            .Include(p => p.BedType)
            .Include(p => p.Toolheads)
            .AsSplitQuery()
            .ToListAsync(ct);
        printers.ForEach(PopulateCredential);
        return printers;
    }

    public async Task<List<Printer>> GetAllForTemplateUpdateAsync(CancellationToken ct)
    {
        List<Printer> printers = await _db.Printers
            .Include(p => p.Model).ThenInclude(m => m!.SupportedFilamentTypes)
            .Include(p => p.Model).ThenInclude(m => m!.Toolheads).ThenInclude(t => t.NozzleModel)
            .Include(p => p.Toolheads)
            .Include(p => p.ServiceState)
            .AsSplitQuery()
            .ToListAsync(ct);  // With tracking for updates
        foreach (Printer p in printers)
        {
            PopulateCredential(p);
        }

        return printers;
    }

    public async Task<Printer?> FindByIdForTemplateUpdateAsync(Guid id, CancellationToken ct)
    {
        Printer? printer = await _db.Printers
            .Include(p => p.Model).ThenInclude(m => m!.SupportedFilamentTypes)
            .Include(p => p.Model).ThenInclude(m => m!.Toolheads).ThenInclude(t => t.NozzleModel)
            .Include(p => p.Toolheads).ThenInclude(t => t.NozzleModel)
            .Include(p => p.Cameras)
            .Include(p => p.ServiceState)
            .AsSplitQuery()
            .FirstOrDefaultAsync(p => p.Id == id, ct);  // With tracking for updates
        if (printer != null)
        {
            PopulateCredential(printer);
        }

        return printer;
    }

    public async Task<Printer?> FindByIdAsync(Guid id, CancellationToken ct)
    {
        Printer? printer = await _db.Printers.FindAsync(new object?[] { id }, ct);
        if (printer != null)
        {
            PopulateCredential(printer);
        }

        return printer;
    }

    public async Task<PrinterDispatchState?> FindDispatchStateAsync(
        Guid printerId,
        CancellationToken ct) =>
        await _db.PrinterDispatchStates.FindAsync([printerId], ct);

    public async Task<Printer?> FindByIdWithIncludesAsync(Guid id, CancellationToken ct)
    {
        // AsNoTracking: all callers are read-only (details DTO, config read, status check)
        // Model and printer toolhead collections are both loaded for catalog-value comparison;
        // split the query to avoid multiplying those collections into a cartesian product.
        Printer? printer = await _db.Printers
            .AsNoTracking()
            .Include(p => p.Manufacturer)
            .Include(p => p.Model).ThenInclude(m => m!.SupportedFilamentTypes)
            .Include(p => p.Model).ThenInclude(m => m!.Toolheads).ThenInclude(t => t.NozzleModel)
            .Include(p => p.ServiceState).ThenInclude(s => s!.ObicoServer)
            .Include(p => p.Toolheads).ThenInclude(t => t.HotendModel)
            .Include(p => p.Toolheads).ThenInclude(t => t.ExtruderModel)
            .Include(p => p.Toolheads).ThenInclude(t => t.ToolheadModelDef)
            .Include(p => p.Toolheads).ThenInclude(t => t.NozzleModel)
                .ThenInclude(n => n!.NozzleMaterial)
            .Include(p => p.BedType)
            .AsSplitQuery()
            .FirstOrDefaultAsync(p => p.Id == id, ct);

        if (printer != null)
        {
            PopulateCredential(printer);
        }

        return printer;
    }

    public async Task AddAsync(Printer p, CancellationToken ct)
    {
        _ = _db.Printers.Add(p);
        _ = await _db.SaveChangesAsync(ct);
    }

    public async Task RemoveAsync(Printer p, CancellationToken ct)
    {
        // Ensure we have a tracked instance of the printer to remove (in case p is untracked)
        Printer? trackedPrinter = await FindByIdAsync(p.Id, ct);
        if (trackedPrinter == null)
        {
            // Printer doesn't exist, nothing to remove
            return;
        }

        // F4 — Wrap all compensating deletes + the parent removal in a single transaction so
        // a failure late in the sequence rolls back the earlier ExecuteDeleteAsync writes.
        // Cooperate with an existing outer transaction: only own the transaction if we
        // opened it. If a caller (e.g. DataImport Replace mode) has already begun a
        // transaction, we ride on theirs and let them decide commit/rollback.
        IDbContextTransaction? ownedTransaction = await BeginOwnedTransactionAsync(ct);
        try
        {
            // Serialize deletion against admission's barrier revision CAS. Deletion must
            // never erase an unresolved command's fence while its sender may still act.
            await _db.PrinterDispatchStates.Where(state => state.PrinterId == trackedPrinter.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(state => state.Revision, state => state.Revision + 1), ct);
            if (await _db.PrinterDispatchStates.AsNoTracking().AnyAsync(
                    state => state.PrinterId == trackedPrinter.Id && state.PhysicalControlCommandId != null, ct))
            {
                throw new PrinterControlException(409, "physical_control_barrier", "Resolve the physical control operation before deleting this printer.");
            }

            // F2 + Dallas Fix 4 — Clear direct PartOutputMappings whose GcodeFileId points to
            // any GcodeFile SourcePrinter'd by this printer, BEFORE bulk-deleting those
            // GcodeFiles. The direct PartOutputMappings.GcodeFileId FK is Restrict (not
            // Cascade) after Dallas's full-chain adjudication for #953, so the bulk GcodeFile
            // delete below would otherwise FK-fail on any mapping still referencing a doomed
            // source GcodeFile. Mappings that reach the GcodeFile indirectly via
            // PrintProjectFileId are NOT touched here — they cascade normally when the
            // PrintProjectFile is deleted.
            await _db.PartOutputMappings
                .Where(m => m.GcodeFileId != null
                    && _db.GcodeFiles.Any(gf => gf.Id == m.GcodeFileId!.Value && gf.SourcePrinterId == trackedPrinter.Id))
                .ExecuteDeleteAsync(ct);

            // Clean up dependent records that have NoAction delete behavior to prevent FK
            // constraint violations. EF Core 10: use ExecuteDeleteAsync for efficient bulk
            // deletes without loading entities into memory.

            // Remove GcodeFile records that reference this printer as source
            await _db.GcodeFiles
                .Where(gf => gf.SourcePrinterId == trackedPrinter.Id)
                .ExecuteDeleteAsync(ct);

            // Remove PrintJob records assigned to this printer
            await _db.PrintJobs
                .Where(j => j.AssignedPrinterId == trackedPrinter.Id)
                .ExecuteDeleteAsync(ct);

            // Remove MaintenanceLog records for this printer BEFORE alerts and schedules.
            // MaintenanceLog.PrinterId is Restrict (not Cascade), so logs must be deleted
            // explicitly before removing the printer. Logs are deleted first because they can
            // reference alerts via ResolvedAlertId (also Restrict).
            await _db.MaintenanceLogs
                .Where(l => l.PrinterId == trackedPrinter.Id)
                .ExecuteDeleteAsync(ct);

            // Remove MaintenanceAlert records for this printer BEFORE schedules and printer.
            // MaintenanceAlert.PrinterId is Restrict (not Cascade), so alerts must be deleted
            // explicitly before removing the printer.
            await _db.MaintenanceAlerts
                .Where(a => a.PrinterId == trackedPrinter.Id)
                .ExecuteDeleteAsync(ct);

            // Remove PrinterMaintenanceSchedule records for this printer BEFORE Printers.Remove.
            // The Schedule.PrinterId FK is Restrict (not Cascade) to break the SQL Server
            // multi-cascading-path graph Printers ⇒ Schedules ⇒ MaintenanceAlerts (SetNull)
            // that triggered error 1785 on fresh SQL Server InitialV1 (#953). Deleting schedules
            // here matches the surrounding cleanup pattern.
            await _db.PrinterMaintenanceSchedules
                .Where(s => s.PrinterId == trackedPrinter.Id)
                .ExecuteDeleteAsync(ct);

            await DeleteCalibrationProjectsAsync(trackedPrinter.Id, ct);

            // SpoolmanSpool references will be set to NULL by the database (SetNull behavior), so no need to handle them

            // Now remove the tracked printer
            _ = _db.Printers.Remove(trackedPrinter);
            _ = await _db.SaveChangesAsync(ct);

            if (ownedTransaction is not null)
            {
                await ownedTransaction.CommitAsync(ct);
            }
        }
        catch
        {
            if (ownedTransaction is not null)
            {
                try
                {
                    await ownedTransaction.RollbackAsync(CancellationToken.None);
                }
                catch
                {
                    // Rollback best-effort; original exception propagates.
                }
            }

            throw;
        }
        finally
        {
            if (ownedTransaction is not null)
            {
                await ownedTransaction.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Begins a new database transaction if the provider is relational AND no outer
    /// transaction is already in progress; otherwise returns null so we ride on the
    /// existing outer transaction (owned by the caller — e.g. DataImport Replace mode).
    /// SQLite in-memory tests that don't set up transactions return null and rely on the
    /// implicit per-SaveChanges transaction semantics of SQLite. Modeled on the
    /// <c>EfUserTaskRepository.BeginOwnedTransactionAsync</c> pattern already in this repo.
    /// </summary>
    private async Task<IDbContextTransaction?> BeginOwnedTransactionAsync(CancellationToken ct)
    {
        if (!_db.Database.IsRelational() || _db.Database.CurrentTransaction is not null)
        {
            return null;
        }

        return await _db.Database.BeginTransactionAsync(ct);
    }

    private async Task DeleteCalibrationProjectsAsync(Guid printerId, CancellationToken ct)
    {
        List<Guid> projectIds = await _db.CalibrationProjects
            .Where(project => project.PrinterId == printerId)
            .Select(project => project.Id)
            .ToListAsync(ct);
        if (projectIds.Count == 0)
        {
            return;
        }

        await _db.CalibrationOrchestrations
            .Where(orchestration => projectIds.Contains(orchestration.ProjectId))
            .ExecuteDeleteAsync(ct);
        await _db.CalibrationPhotos
            .Where(photo => projectIds.Contains(photo.ProjectId))
            .ExecuteDeleteAsync(ct);
        await _db.CalibrationObservations
            .Where(observation => projectIds.Contains(observation.ProjectId))
            .ExecuteDeleteAsync(ct);
        await _db.CalibrationAttemptEvents
            .Where(@event => projectIds.Contains(@event.ProjectId))
            .ExecuteDeleteAsync(ct);
        await _db.CalibrationAttempts
            .Where(attempt => projectIds.Contains(attempt.ProjectId))
            .ExecuteDeleteAsync(ct);
        await _db.CalibrationDrafts
            .Where(draft => projectIds.Contains(draft.ProjectId))
            .ExecuteDeleteAsync(ct);
        await _db.CalibrationIdempotencyRecords
            .Where(record => record.ProjectId != null && projectIds.Contains(record.ProjectId.Value))
            .ExecuteDeleteAsync(ct);
        await _db.CalibrationChanges
            .Where(change => projectIds.Contains(change.ProjectId))
            .ExecuteDeleteAsync(ct);
        await _db.CalibrationProjects
            .Where(project => projectIds.Contains(project.Id))
            .ExecuteDeleteAsync(ct);
    }

    public async Task SaveChangesAsync(CancellationToken ct) => await _db.SaveChangesAsync(ct);

    public void Detach(Printer p)
    {
        // Remove the entity from the tracker so it can be re-added without conflicts
        EntityEntry<Printer> entry = _db.Entry(p);
        if (entry != null && entry.State != EntityState.Detached)
        {
            entry.State = EntityState.Detached;
        }
    }

    public async Task<List<Printer>> GetPrintersForExportAsync(Guid[]? ids, CancellationToken ct)
    {
        IQueryable<Printer> q = _db.Printers
            .AsNoTracking()
            .Include(p => p.Manufacturer)
            .Include(p => p.Model)
            .Include(p => p.Location)
            .AsSplitQuery();
        if (ids != null && ids.Length > 0)
        {
            q = q.Where(p => ids.Contains(p.Id));
        }

        List<Printer> printers = await q.ToListAsync(ct);
        printers.ForEach(PopulateCredential);
        return printers;
    }

    public async Task<bool> ExistsByNameOrServerUrlAsync(string name, string serverUrl, CancellationToken ct)
    {
        return await _db.Printers.AnyAsync(p => p.Name == name || p.ServerUrl == serverUrl, ct);
    }

    public async Task<int> CountAsync(CancellationToken ct)
    {
        return await _db.Printers.CountAsync(ct);
    }

    public async Task<List<Printer>> GetByBackendAsync(PrinterBackend backend, CancellationToken ct)
    {
        List<Printer> printers = await _db.Printers
            .AsNoTracking()
            .Where(p => p.Backend == (int)backend)
            .ToListAsync(ct);
        printers.ForEach(PopulateCredential);
        return printers;
    }

    public async Task<List<Printer>> GetByBackendWithToolheadsAsync(PrinterBackend backend, CancellationToken ct)
    {
        List<Printer> printers = await _db.Printers
            .AsNoTracking()
            .Include(p => p.Toolheads)
            .Where(p => p.Backend == (int)backend)
            .ToListAsync(ct);
        printers.ForEach(PopulateCredential);
        return printers;
    }

    public async Task<Printer?> FindByIdWithToolheadsReadOnlyAsync(Guid id, CancellationToken ct)
    {
        Printer? printer = await _db.Printers
            .AsNoTracking()
            .Include(p => p.Toolheads)
            .FirstOrDefaultAsync(p => p.Id == id, ct)
            .ConfigureAwait(false);
        if (printer != null)
        {
            PopulateCredential(printer);
        }

        return printer;
    }

    /// <summary>
    /// Finds a printer by its ServerUrl efficiently using a direct database query.
    /// This is much more efficient than loading all printers into memory.
    /// </summary>
    /// <param name="serverUrl">The server URL to search for.</param>
    /// <param name="ct">Cancellation token for the async operation.</param>
    public async Task<Printer?> FindByServerUrlAsync(string serverUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            return null;
        }

        // Normalize the URL for comparison (strip trailing slashes)
        string normalizedUrl = serverUrl.TrimEnd('/');

        // Query directly by ServerUrl - much more efficient than GetAllAsync + FirstOrDefault
        Printer? printer = await _db.Printers
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.ServerUrl == normalizedUrl || p.ServerUrl == serverUrl, ct);

        if (printer != null)
        {
            PopulateCredential(printer);
        }

        return printer;
    }

    /// <summary>
    /// Detaches all tracked entities from the DbContext to prevent "second operation" errors
    /// in loops where multiple operations are performed on the same context.
    /// This clears the change tracker without persisting any uncommitted changes.
    /// </summary>
    public void DetachAllEntities()
    {
        foreach (EntityEntry? entry in _db.ChangeTracker.Entries().ToList())
        {
            entry.State = Microsoft.EntityFrameworkCore.EntityState.Detached;
        }
    }

    /// <summary>
    /// Populates the transient Credential property on a printer entity.
    /// Creates a PrinterCredential with ApiKey, Username, and Password as applicable.
    /// Backend clients can then use whatever properties they need for authentication.
    /// Also decrypts Password and ApiKey fields on the entity for editing scenarios.
    /// </summary>
    private void PopulateCredential(Printer p)
    {
        string? storedPassword = p.Password;
        string? storedApiKey = p.ApiKey;

        // Decrypt sensitive fields directly on the entity for editing/display
        p.Password = DecryptIfNeeded(storedPassword);
        p.ApiKey = DecryptIfNeeded(storedApiKey);
        KeepDecryptedSecretsUnmodified(p, storedApiKey, storedPassword);

        // Build the PrinterCredential with all available auth properties
        p.Credential = PrinterCredential.FromAll(p.ApiKey, p.Username, p.Password);
    }

    /// <summary>
    /// In-place decryption must not look like an edit: otherwise every later save of a tracked
    /// printer re-encrypts its unchanged secrets (fresh ciphertext, revision bump, file-index
    /// fingerprint reset). Treats the decrypted plaintext as the original value, so only a real
    /// change is encrypted and written (issue #4426).
    /// </summary>
    private void KeepDecryptedSecretsUnmodified(Printer p, string? storedApiKey, string? storedPassword)
    {
        if (string.Equals(storedApiKey, p.ApiKey, StringComparison.Ordinal)
            && string.Equals(storedPassword, p.Password, StringComparison.Ordinal))
        {
            return;
        }

        EntityEntry<Printer> entry = _db.Entry(p);
        if (entry.State is EntityState.Detached or EntityState.Added)
        {
            return;
        }

        KeepUnmodified(entry.Property(x => x.ApiKey), storedApiKey);
        KeepUnmodified(entry.Property(x => x.Password), storedPassword);
    }

    private static void KeepUnmodified(PropertyEntry<Printer, string?> property, string? stored)
    {
        // A pending change (stored value differs from the database original) stays modified so
        // it is still encrypted and written.
        if (string.Equals(property.CurrentValue, stored, StringComparison.Ordinal)
            || !string.Equals(property.OriginalValue, stored, StringComparison.Ordinal))
        {
            return;
        }

        property.OriginalValue = property.CurrentValue;
        property.IsModified = false;
    }

    /// <summary>
    /// Decrypts a potentially encrypted value. Returns the original value if decryption fails
    /// (e.g., if the data is already in plaintext for backward compatibility).
    /// </summary>
    private string? DecryptIfNeeded(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        // Skip decryption attempt for values that are clearly not encrypted.
        // This avoids expensive CryptographicException throws for plaintext credentials.
        if (!IsLikelyEncrypted(value))
        {
            return value;
        }

        // Try to decrypt - if it fails, the data might be plaintext (migration scenario)
        string? decrypted = _sensitiveDataProtector.Unprotect(value);

        // If decryption returned null, assume the data is plaintext
        return decrypted ?? value;
    }

    /// <summary>
    /// Encrypts sensitive fields (ApiKey, Password) that were added or modified on tracked
    /// Printer entities. Call this before SaveChangesAsync. Unchanged secrets are left alone:
    /// they are already ciphertext in the database, and legacy plaintext rows are encrypted by
    /// SensitiveDataBackfillService.
    /// This is the encryption counterpart to PopulateCredential/DecryptIfNeeded.
    /// </summary>
    public void EncryptSensitiveFieldsOnTrackedEntities()
    {
        List<EntityEntry<Printer>> trackedPrinters = _db.ChangeTracker.Entries<Printer>()
            .Where(e => e.State == EntityState.Added || e.State == EntityState.Modified)
            .ToList();

        foreach (EntityEntry<Printer> entry in trackedPrinters)
        {
            Printer printer = entry.Entity;
            bool added = entry.State == EntityState.Added;

            if (added || entry.Property(p => p.ApiKey).IsModified)
            {
                printer.ApiKey = EncryptIfNeeded(printer.ApiKey);
            }

            if (added || entry.Property(p => p.Password).IsModified)
            {
                printer.Password = EncryptIfNeeded(printer.Password);
            }
        }
    }

    /// <summary>
    /// Encrypts a value if it's not null/empty and not already encrypted.
    /// This is the encryption counterpart to DecryptIfNeeded.
    /// </summary>
    private string? EncryptIfNeeded(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        // Already real ciphertext for this key ring; a "CfDJ..." plaintext is still encrypted.
        if (SensitiveDataEncryptionInterceptor.IsProtected(value, _sensitiveDataProtector))
        {
            return value;
        }

        // Encrypt the plaintext value
        return _sensitiveDataProtector.Protect(value);
    }

    /// <summary>
    /// Heuristically determines if a value is already encrypted.
    /// Data Protection API encrypted values are base64 strings that start with "CfDJ" and are typically 100+ chars.
    /// </summary>
    private static bool IsLikelyEncrypted(string value)
    {
        // Data Protection API encrypted strings are base64 encoded and start with "CfDJ"
        // They are typically 100+ characters long
        return value.Length > 100 && value.StartsWith("CfDJ", StringComparison.Ordinal);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Toolhead>> FindToolheadsByCurrentSpoolIdAsync(int spoolId, CancellationToken ct)
    {
        return await _db.Set<Toolhead>()
            .AsNoTracking()
            .Include(t => t.Printer)
            .Where(t => t.CurrentSpoolId == spoolId)
            .OrderBy(t => t.PrinterId)
            .ThenBy(t => t.Index)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> ExistsAsync(Guid id, CancellationToken ct)
    {
        return await _db.Printers.AnyAsync(p => p.Id == id, ct);
    }

    /// <inheritdoc/>
    public async Task<Printer?> FindByIdWithToolheadsAsync(Guid id, CancellationToken ct)
    {
        return await _db.Printers
            .Include(p => p.Toolheads)
            .FirstOrDefaultAsync(p => p.Id == id, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void AddToolheads(IEnumerable<Toolhead> toolheads)
    {
        _db.Set<Toolhead>().AddRange(toolheads);
    }

    /// <inheritdoc/>
    public async Task<List<Printer>> GetForStatsSyncRotationAsync(int maxCount, CancellationToken ct)
    {
        // Ordering uses a dedicated rotation cursor (PrinterServiceState.LastStatsSyncAttemptedAt)
        // rather than PrinterStatistics.LastSyncTime, which only advances on an ACTUAL successful
        // backend read and keeps its own meaning elsewhere for backend-history math (e.g.
        // ExternalPrintHours attribution). Decoupling the two means a printer whose sync keeps
        // failing (backend offline, auth error, ...) still rotates out of the front of the queue
        // every tick instead of permanently starving everyone behind it — see
        // MarkStatsSyncAttemptedAsync, called unconditionally (success or failure) by
        // PrintStatsSyncHostedService (issue #2061 review finding).
        //
        // Never-attempted printers (no PrinterServiceState row yet, or a null
        // LastStatsSyncAttemptedAt) sort first via an explicit has-value bucket rather than a
        // DateTime.MinValue sentinel: DateTime.MinValue has Kind=Unspecified, and PostgreSQL's
        // `timestamp with time zone` column type (this repository's column type) rejects
        // Kind=Unspecified values at the Npgsql layer — a MinValue sentinel would throw on every
        // tick against the primary deployment provider. The bucket flag needs no DateTime value at
        // all for the "never attempted" case, so no sentinel is required.
        //
        // Id is a stable tiebreaker so printers sharing a timestamp still rotate instead of
        // stalling on the same page every tick (issue #2061).
        List<Printer> printers = await _db.Printers
            .AsNoTracking()
            .OrderBy(p => p.ServiceState == null || p.ServiceState.LastStatsSyncAttemptedAt == null ? 0 : 1)
            .ThenBy(p => p.ServiceState == null ? (DateTime?)null : p.ServiceState.LastStatsSyncAttemptedAt)
            .ThenBy(p => p.Id)
            .Take(maxCount)
            .ToListAsync(ct);
        printers.ForEach(PopulateCredential);
        return printers;
    }

    /// <inheritdoc/>
    public async Task MarkStatsSyncAttemptedAsync(Guid printerId, DateTime attemptedAtUtc, CancellationToken ct)
    {
        PrinterServiceState? state = await _db.PrinterServiceStates
            .FirstOrDefaultAsync(s => s.PrinterId == printerId, ct);

        if (state == null)
        {
            state = new PrinterServiceState { PrinterId = printerId };
            _db.PrinterServiceStates.Add(state);
        }

        state.LastStatsSyncAttemptedAt = attemptedAtUtc;
        await _db.SaveChangesAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<List<PrinterRotationCandidate>> GetForMaintenanceAlertRotationAsync(int maxCount, CancellationToken ct)
    {
        // Same never-attempted/tiebreak/no-sentinel reasoning as GetForStatsSyncRotationAsync
        // above, keyed off PrinterServiceState.LastMaintenanceAlertEvaluatedAt instead (issue
        // #2061). No credential decryption here: maintenance evaluation only needs the printer's
        // identity.
        return await _db.Printers
            .AsNoTracking()
            .OrderBy(p => p.ServiceState == null || p.ServiceState.LastMaintenanceAlertEvaluatedAt == null ? 0 : 1)
            .ThenBy(p => p.ServiceState == null ? (DateTime?)null : p.ServiceState.LastMaintenanceAlertEvaluatedAt)
            .ThenBy(p => p.Id)
            .Take(maxCount)
            .Select(p => new PrinterRotationCandidate(p.Id, p.Name))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public async Task MarkMaintenanceAlertEvaluatedAsync(Guid printerId, DateTime evaluatedAtUtc, CancellationToken ct)
    {
        PrinterServiceState? state = await _db.PrinterServiceStates
            .FirstOrDefaultAsync(s => s.PrinterId == printerId, ct);

        if (state == null)
        {
            state = new PrinterServiceState { PrinterId = printerId };
            _db.PrinterServiceStates.Add(state);
        }

        state.LastMaintenanceAlertEvaluatedAt = evaluatedAtUtc;
        await _db.SaveChangesAsync(ct);
    }
}
