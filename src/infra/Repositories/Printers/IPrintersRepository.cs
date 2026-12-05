using Farm.Infrastructure;
using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Repositories.Printers;

/// <summary>
/// Repository interface for printer configuration persistence and retrieval.
/// Provides CRUD operations for printer entities with related data (manufacturer, model, toolheads).
/// </summary>
public interface IPrintersRepository
{
    /// <summary>
    /// Gets all printers without related entities.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>List of all printer entities.</returns>
    Task<List<Printer>> GetAllAsync(CancellationToken ct);

    /// <summary>
    /// Gets the IDs of all printers without materializing printer rows or credentials.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>All printer IDs.</returns>
    Task<List<Guid>> GetAllIdsAsync(CancellationToken ct);

    /// <summary>
    /// Gets the printers whose IDs are in <paramref name="ids"/>, without related entities,
    /// with credentials populated. Unknown IDs are ignored; an empty input performs no query.
    /// </summary>
    /// <param name="ids">The printer IDs to load.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The matching printer entities.</returns>
    Task<List<Printer>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>
    /// Gets all printers with related entities (Manufacturer, Model) included.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>List of printers with includes.</returns>
    Task<List<Printer>> GetAllWithIncludesAsync(CancellationToken ct);

    /// <summary>
    /// Finds a printer by ID without related entities.
    /// </summary>
    /// <param name="id">The printer's unique identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The printer if found, otherwise null.</returns>
    Task<Printer?> FindByIdAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Loads the tracked dispatch-state row for a printer when one exists.
    /// </summary>
    Task<PrinterDispatchState?> FindDispatchStateAsync(Guid printerId, CancellationToken ct);

    /// <summary>
    /// Finds a printer by ID with related entities (Manufacturer, Model) included.
    /// </summary>
    /// <param name="id">The printer's unique identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The printer with includes if found, otherwise null.</returns>
    Task<Printer?> FindByIdWithIncludesAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Adds a new printer to the database.
    /// </summary>
    /// <param name="p">The printer entity to add.</param>
    /// <param name="ct">Cancellation token.</param>
    Task AddAsync(Printer p, CancellationToken ct);

    /// <summary>
    /// Removes a printer from the database.
    /// </summary>
    /// <param name="p">The printer entity to remove.</param>
    /// <param name="ct">Cancellation token.</param>
    Task RemoveAsync(Printer p, CancellationToken ct);

    /// <summary>
    /// Detaches a printer entity from EF Core change tracking.
    /// </summary>
    /// <param name="p">The printer entity to detach.</param>
    void Detach(Printer p);

    /// <summary>
    /// Persists pending changes to the database.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task SaveChangesAsync(CancellationToken ct);

    /// <summary>
    /// Gets printers suitable for export with related entities (AsNoTracking).
    /// </summary>
    /// <param name="ids">Optional array of specific printer IDs to export.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>List of printers with export-ready data.</returns>
    Task<List<Printer>> GetPrintersForExportAsync(Guid[]? ids, CancellationToken ct);

    /// <summary>
    /// Checks if a printer exists with the given name or server URL.
    /// </summary>
    /// <param name="name">The printer name to check.</param>
    /// <param name="serverUrl">The server URL to check.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if a printer exists with either name or URL.</returns>
    Task<bool> ExistsByNameOrServerUrlAsync(string name, string serverUrl, CancellationToken ct);

    /// <summary>
    /// Gets the total count of printers.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of printers in the database.</returns>
    Task<int> CountAsync(CancellationToken ct);

    /// <summary>
    /// Gets all printers with a specific backend type.
    /// </summary>
    /// <param name="backend">The backend type to filter by.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>List of printers with the specified backend.</returns>
    Task<List<Printer>> GetByBackendAsync(PrinterBackend backend, CancellationToken ct);

    /// <summary>
    /// Gets all printers with a specific backend type and their toolhead topology.
    /// </summary>
    /// <param name="backend">The backend type to filter by.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>List of printers with the specified backend and toolheads included.</returns>
    Task<List<Printer>> GetByBackendWithToolheadsAsync(PrinterBackend backend, CancellationToken ct);

    /// <summary>
    /// Finds a printer with its toolheads and decrypted credential as an untracked,
    /// read-only snapshot, matching the shape returned by <see cref="GetByBackendWithToolheadsAsync"/>.
    /// </summary>
    /// <param name="id">The printer ID.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The untracked printer, or null if not found.</returns>
    Task<Printer?> FindByIdWithToolheadsReadOnlyAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Finds a printer by its server URL/IP address.
    /// </summary>
    /// <param name="serverUrl">The server URL to search for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The printer if found, otherwise null.</returns>
    Task<Printer?> FindByServerUrlAsync(string serverUrl, CancellationToken ct);

    /// <summary>
    /// Detaches all tracked entities to prevent concurrent operation errors.
    /// </summary>
    void DetachAllEntities();

    /// <summary>
    /// Gets all printers with Toolheads included, with tracking enabled for template updates.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    Task<List<Printer>> GetAllForTemplateUpdateAsync(CancellationToken ct);

    /// <summary>
    /// Gets a single printer with Toolheads included, with tracking enabled for template updates.
    /// </summary>
    /// <param name="id">The unique identifier of the printer.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<Printer?> FindByIdForTemplateUpdateAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Encrypts sensitive fields (ApiKey, Password) on all tracked Printer entities
    /// that are being added or modified. Call this before SaveChangesAsync.
    /// This is the encryption counterpart to PopulateCredential/DecryptIfNeeded.
    /// </summary>
    void EncryptSensitiveFieldsOnTrackedEntities();

    /// <summary>
    /// Finds every toolhead (across all printers) that currently has the specified Spoolman spool
    /// loaded, with <see cref="Toolhead.Printer"/> populated. Used to enforce spool exclusivity
    /// (a spool can be loaded on only one toolhead farm-wide).
    /// </summary>
    /// <param name="spoolId">The Spoolman spool ID to search for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The toolheads holding this spool; empty when it is not loaded anywhere.</returns>
    Task<IReadOnlyList<Toolhead>> FindToolheadsByCurrentSpoolIdAsync(int spoolId, CancellationToken ct);

    /// <summary>
    /// Checks if a printer exists by ID.
    /// </summary>
    /// <param name="id">The printer's unique identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if a printer exists with the given ID.</returns>
    Task<bool> ExistsAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Finds a printer by ID with Toolheads collection included.
    /// Used for toolhead management operations (spool assignment, MMU configuration).
    /// </summary>
    /// <param name="id">The printer's unique identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The printer with Toolheads included if found, otherwise null.</returns>
    Task<Printer?> FindByIdWithToolheadsAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Adds toolhead entities directly to the database context.
    /// Use this instead of <c>printer.Toolheads.Add()</c> when the printer was loaded from DB
    /// and should NOT be marked as Modified (avoids RowVersion concurrency conflicts).
    /// EF Core relationship fixup will automatically add these to the parent's navigation collection.
    /// </summary>
    /// <param name="toolheads">The toolhead entities to add (must have PrinterId set).</param>
    void AddToolheads(IEnumerable<Toolhead> toolheads);

    /// <summary>
    /// Gets the <paramref name="maxCount"/> printers most overdue for a print-statistics sync,
    /// ordered by <c>PrinterServiceState.LastStatsSyncAttemptedAt</c> ascending (never-attempted
    /// first), with <see cref="Printer.Id"/> as a stable tiebreaker so ties do not stall rotation.
    /// Only <paramref name="maxCount"/> rows are materialized in SQL via keyset-style ordering plus
    /// <c>Take</c> — unlike <see cref="GetAllAsync"/>, this never loads the full table (issue
    /// #2061). Used by <c>PrintStatsSyncHostedService</c> so every printer's statistics are synced
    /// within a bounded number of intervals instead of only the first N. The staleness key is a
    /// dedicated rotation cursor rather than <c>PrinterStatistics.LastSyncTime</c> (which only
    /// advances on an actual successful backend read) so a printer whose sync keeps failing still
    /// rotates out of the front of the queue every tick instead of permanently starving the rest of
    /// the fleet; see <see cref="MarkStatsSyncAttemptedAsync"/>.
    /// </summary>
    /// <param name="maxCount">The maximum number of printers to return.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Up to <paramref name="maxCount"/> printers, least-recently-attempted first, with credentials populated.</returns>
    Task<List<Printer>> GetForStatsSyncRotationAsync(int maxCount, CancellationToken ct);

    /// <summary>
    /// Records that <c>PrintStatsSyncHostedService</c> just attempted to sync a printer's
    /// statistics, advancing its rotation cursor (<c>PrinterServiceState.LastStatsSyncAttemptedAt</c>)
    /// so subsequent iterations prioritize other printers — regardless of whether the attempt
    /// itself succeeded or failed. Creates the printer's <c>PrinterServiceState</c> row if it does
    /// not yet exist (issue #2061).
    /// </summary>
    /// <param name="printerId">The printer whose sync was just attempted.</param>
    /// <param name="attemptedAtUtc">The UTC timestamp of the attempt.</param>
    /// <param name="ct">Cancellation token.</param>
    Task MarkStatsSyncAttemptedAsync(Guid printerId, DateTime attemptedAtUtc, CancellationToken ct);

    /// <summary>
    /// Gets the <paramref name="maxCount"/> printers most overdue for a maintenance alert
    /// evaluation, ordered by <c>PrinterServiceState.LastMaintenanceAlertEvaluatedAt</c> ascending
    /// (never-evaluated first), with <see cref="Printer.Id"/> as a stable tiebreaker. Only
    /// <paramref name="maxCount"/> rows are materialized in SQL (issue #2061). Returns a minimal
    /// projection (no credentials, no other columns) since maintenance evaluation only needs the
    /// printer's identity. Used by <c>MaintenanceAlertHostedService</c> so every printer's
    /// maintenance schedules are evaluated within a bounded number of intervals instead of only
    /// the first N.
    /// </summary>
    /// <param name="maxCount">The maximum number of printers to return.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Up to <paramref name="maxCount"/> printer candidates, oldest-evaluated first.</returns>
    Task<List<PrinterRotationCandidate>> GetForMaintenanceAlertRotationAsync(int maxCount, CancellationToken ct);

    /// <summary>
    /// Records that the maintenance alert engine just evaluated a printer, advancing its rotation
    /// cursor (<c>PrinterServiceState.LastMaintenanceAlertEvaluatedAt</c>) so subsequent iterations
    /// prioritize other printers. Creates the printer's <c>PrinterServiceState</c> row if it does
    /// not yet exist (issue #2061).
    /// </summary>
    /// <param name="printerId">The printer that was just evaluated.</param>
    /// <param name="evaluatedAtUtc">The UTC timestamp of the evaluation.</param>
    /// <param name="ct">Cancellation token.</param>
    Task MarkMaintenanceAlertEvaluatedAsync(Guid printerId, DateTime evaluatedAtUtc, CancellationToken ct);
}
