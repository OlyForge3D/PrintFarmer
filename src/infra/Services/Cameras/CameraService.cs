using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Logging;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.StorageManagement;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Cameras;

/// <summary>
/// Service for managing standalone cameras and aggregating all camera feeds.
/// </summary>
public class CameraService : ICameraService
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly AppDbContext _db;
    private readonly ILogger<CameraService> _logger;
    private readonly IPrintersService _printersService;
    private readonly IStoragePathService _storagePathService;
    private readonly IHubContext<PrinterHub>? _hubContext;
    private readonly IGo2RtcService? _go2RtcService;

    public CameraService(
        IUnitOfWork unitOfWork,
        AppDbContext db,
        ILogger<CameraService> logger,
        IPrintersService printersService,
        IStoragePathService storagePathService,
        IHubContext<PrinterHub>? hubContext = null,
        IGo2RtcService? go2RtcService = null)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(printersService);
        ArgumentNullException.ThrowIfNull(storagePathService);

        _unitOfWork = unitOfWork;
        _db = db;
        _logger = logger;
        _printersService = printersService;
        _storagePathService = storagePathService;
        _hubContext = hubContext;
        _go2RtcService = go2RtcService;
    }

    private static bool IsRtsp(string? url) =>
        !string.IsNullOrWhiteSpace(url) && url.TrimStart().StartsWith("rtsp:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Browsers cannot play RTSP, so an RTSP stream is registered with the go2rtc relay, which
    /// serves its frames through a snapshot URL. A new or changed RTSP stream the relay cannot
    /// carry is rejected rather than saved unplayable; an unchanged one (for example a Buddy
    /// camera) stays editable even while the relay is unavailable. Call this after every step that
    /// can reject the save, and pass the result to <see cref="CameraRelayWrites.SaveWithRelayUndoAsync"/>.
    /// </summary>
    /// <returns>What to undo if the save fails, or null if the relay was not changed.</returns>
    private async Task<RelayUndo?> ApplyRelayAsync(Camera camera, string? previousStreamUrl, CancellationToken ct)
    {
        if (_go2RtcService is null)
        {
            return null;
        }

        if (!IsRtsp(camera.StreamUrl))
        {
            if (!IsRtsp(previousStreamUrl))
            {
                return null;
            }

            if (!await _go2RtcService.RemoveStreamAsync(camera.Id, ct))
            {
                _logger.LogWarning("go2rtc did not confirm removal of the stream for camera {CameraId}; its source may remain registered until go2rtc restarts", camera.Id);
            }

            return new RelayUndo(_go2RtcService, camera.Id, previousStreamUrl);
        }

        bool changed = !string.Equals(camera.StreamUrl, previousStreamUrl, StringComparison.Ordinal);
        if (!_go2RtcService.IsEnabled)
        {
            if (changed)
            {
                throw new CameraRelayException("RTSP streams require the go2rtc relay, which is not enabled.");
            }

            return null;
        }

        RelayRegistration registration = await _go2RtcService.AddStreamAsync(camera.Id, camera.StreamUrl!, ct);
        RelayUndo? undo = changed && registration.Attempted
            ? new RelayUndo(_go2RtcService, camera.Id, IsRtsp(previousStreamUrl) ? previousStreamUrl : null)
            : null;
        if (registration.SnapshotUrl is null)
        {
            if (undo is not null)
            {
                await undo.RestoreAsync(_logger);
            }

            ct.ThrowIfCancellationRequested();
            if (changed)
            {
                throw new CameraRelayException("The go2rtc relay could not register this RTSP stream.");
            }

            _logger.LogWarning("go2rtc could not re-register the RTSP stream for camera {CameraId}", camera.Id);
            return null;
        }

        if (!camera.HasConfiguredSnapshot() || Go2RtcService.IsRelaySnapshotUrl(camera.SnapshotUrl, camera.Id))
        {
            camera.SnapshotUrl = registration.SnapshotUrl;
        }

        return undo;
    }

    private async Task<Camera?> FindForWriteAsync(Guid id, CancellationToken ct, CameraAccessCheck? canAccess = null)
    {
        // The controller's access check can have tracked this camera and its printer links before a
        // competing save. Reloading a link whose row was deleted detaches it and fixes up navigations.
        foreach (EntityEntry<CameraPrinter> link in _db.ChangeTracker.Entries<CameraPrinter>()
            .Where(e => e.Entity.CameraId == id).ToList())
        {
            await link.ReloadAsync(ct);
        }

        if (_db.Cameras.Local.FindEntry(id) is { } tracked)
        {
            await tracked.ReloadAsync(ct);
        }

        Camera? current = await FindByIdAsync(id, ct);

        // The last visible link may have disappeared since the controller's initial check.
        if (current is not null && canAccess is not null && !await canAccess(current, ct))
        {
            return null;
        }

        return current;
    }

    private static CameraDto ToDto(Camera camera) => CameraDtoMapper.ToDto(camera);

    /// <inheritdoc />
    public async Task<List<Camera>> GetAllAsync(CancellationToken ct)
    {
        try
        {
            return await _unitOfWork.Cameras.GetAllAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving cameras");
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<List<Camera>> GetEnabledAsync(CancellationToken ct)
    {
        try
        {
            return await _unitOfWork.Cameras.GetEnabledAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving enabled cameras");
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<Camera?> FindByIdAsync(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Camera ID cannot be empty", nameof(id));
        }

        try
        {
            return await _unitOfWork.Cameras.FindByIdAsync(id, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error finding camera with ID {Id}", id);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<Camera?> FindByNameAsync(string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Camera name cannot be empty", nameof(name));
        }

        try
        {
            return await _unitOfWork.Cameras.FindByNameAsync(name, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error finding camera with name {Name}", LogSanitizer.Sanitize(name));
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExistsByNameAsync(string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        try
        {
            return await _unitOfWork.Cameras.ExistsByNameAsync(name, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking camera existence by name {Name}", LogSanitizer.Sanitize(name));
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<CameraDto> CreateAsync(CreateCameraDto dto, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dto);

        if (string.IsNullOrWhiteSpace(dto.Name))
        {
            throw new ArgumentException("Camera name is required", nameof(dto));
        }

        try
        {
            // Check for duplicate name
            if (await ExistsByNameAsync(dto.Name, ct))
            {
                throw new InvalidOperationException($"A camera with name '{dto.Name}' already exists");
            }

            Printer? printer = null;
            if (dto.PrinterIds is null && dto.PrinterId.HasValue)
            {
                printer = await _printersService.FindByIdAsync(dto.PrinterId.Value, ct);
                if (printer == null)
                {
                    throw new InvalidOperationException($"Printer with ID '{dto.PrinterId.Value}' not found");
                }
            }

            Camera camera = new()
            {
                Id = Guid.NewGuid(),
                Name = dto.Name.Trim(),
                Description = dto.Description?.Trim(),
                StreamUrl = CameraContractClassifier.NormalizeTarget(dto.StreamUrl),
                SnapshotUrl = CameraContractClassifier.NormalizeTarget(dto.SnapshotUrl),
                IsEnabled = dto.IsEnabled,
                SortOrder = dto.SortOrder,
                Location = dto.Location?.Trim(),
                Source = dto.Source ?? CameraSource.Standalone,
                CameraType = dto.CameraType ?? CameraType.General,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            if (dto.PrinterIds is not null)
            {
                await ApplyPrinterLinksAsync(camera, dto.PrinterIds, dto.IsPrimary == true, preservedPrinterIds: null, ct);
            }
            else if (printer is not null)
            {
                bool hasPrimary = await _unitOfWork.Cameras.HasPrimaryCameraAsync(printer.Id, ct);
                camera.LinkToPrinter(printer.Id, isPrimary: dto.IsPrimary == true || !hasPrimary).Printer = printer;
                await ClearDismissalAsync(camera, printer.Id, ct);
                if (dto.IsPrimary == true)
                {
                    await DemoteOtherPrimariesAsync(printer.Id, camera.Id, ct);
                }
            }

            await ApplyLocationRuleAsync(camera, dto.LocationId, clearLocation: false, previousEffectiveLocationId: null, ct);

            RelayUndo? relayUndo = await ApplyRelayAsync(camera, previousStreamUrl: null, ct);

            _unitOfWork.Cameras.Add(camera);
            await _unitOfWork.SaveWithRelayUndoAsync(relayUndo, _logger, ct);
            await NotifyCamerasUpdatedAfterCommitAsync(camera.PrinterLinks.Select(l => l.PrinterId));

            _logger.LogInformation("Created camera {CameraName} with ID {CameraId}", LogSanitizer.Sanitize(camera.Name), camera.Id);

            return ToDto(camera);
        }
        catch (Exception ex) when (ex is not InvalidOperationException && ex is not ArgumentException)
        {
            _logger.LogError(ex, "Error creating camera {DtoName}", LogSanitizer.Sanitize(dto.Name));
            throw;
        }
    }

    /// <inheritdoc />
    public Task<CameraDto?> UpdateAsync(Guid id, UpdateCameraDto dto, CancellationToken ct) =>
        UpdateAsync(id, dto, [], ct);

    /// <inheritdoc />
    public async Task<CameraDto?> UpdateAsync(Guid id, UpdateCameraDto dto, IReadOnlyCollection<Guid> preservedPrinterIds, CancellationToken ct, CameraUpdateAccessCheck? checkAccess = null)
    {
        ArgumentNullException.ThrowIfNull(dto);
        ArgumentNullException.ThrowIfNull(preservedPrinterIds);

        if (id == Guid.Empty)
        {
            throw new ArgumentException("Camera ID cannot be empty", nameof(id));
        }

        if (dto.RepresentativePrinterId is Guid requestedRepresentative
            && (requestedRepresentative == Guid.Empty || dto.PrinterIds?.Contains(requestedRepresentative) != true))
        {
            throw new ArgumentException("Representative printer must be included in PrinterIds.", nameof(dto));
        }

        try
        {
            using IDisposable write = await CameraRelayWrites.Gate.AcquireAsync(id, ct);

            // The editor may have opened long before the PUT. Its snapshot describes intent, not access.
            List<Guid>? shownPrinterIds = null;
            if (dto.PrinterIds is not null && dto.OriginalPrinterIds is not null)
            {
                shownPrinterIds = dto.OriginalPrinterIds.Where(p => p != Guid.Empty).Distinct().ToList();
            }
            else if (_db.Cameras.Local.FindEntry(id) is { } shown && shown.Collection(c => c.PrinterLinks).IsLoaded)
            {
                shownPrinterIds = shown.Entity.OrderedPrinterLinks()
                    .Select(l => l.PrinterId)
                    .Except(preservedPrinterIds)
                    .ToList();
            }

            Guid? shownPrimaryId = shownPrinterIds is { Count: > 0 } ? shownPrinterIds[0] : null;
            Camera? camera = await FindForWriteAsync(id, ct);
            if (camera is null)
            {
                return null;
            }

            IReadOnlyCollection<Guid>? hidden = checkAccess is null ? [] : await checkAccess(camera, ct);
            if (hidden is null)
            {
                return null;
            }

            List<Guid> printersBefore = camera.OrderedPrinterLinks().Select(l => l.PrinterId).ToList();

            // Only apply the caller's changes. Neither DTO shape may restore a removed link
            // or drop a printer added since the original read.
            HashSet<Guid> removed = shownPrinterIds is null ? [] : [.. shownPrinterIds.Except(printersBefore)];
            HashSet<Guid> restricted = [.. preservedPrinterIds, .. hidden];
            HashSet<Guid> preserved = [.. restricted];
            if (shownPrinterIds is not null)
            {
                preserved.UnionWith(printersBefore.Except(shownPrinterIds));
            }

            List<Guid>? submitted = null;
            Guid? representativePrinterId = null;
            if (dto.PrinterIds is not null && (dto.IsPrimary == true || dto.RepresentativePrinterId.HasValue
                || shownPrinterIds is null || !dto.PrinterIds.SequenceEqual(shownPrinterIds)))
            {
                submitted = dto.PrinterIds.Where(p => p != Guid.Empty).Distinct().ToList();
                representativePrinterId = dto.RepresentativePrinterId is Guid representative
                    && !removed.Contains(representative)
                        ? representative
                        : null;
                if (representativePrinterId is Guid selected)
                {
                    submitted.Remove(selected);
                    submitted.Insert(0, selected);
                }
            }

            Guid? legacyPrinterId = dto.PrinterIds is null && dto.PrinterId is Guid assigned && assigned != shownPrimaryId
                && assigned != camera.GetPrimaryPrinterId() && !removed.Contains(assigned)
                    ? assigned
                    : null;
            List<Guid>? requested = submitted?.Except(removed).ToList() ?? (legacyPrinterId is Guid legacy ? [legacy] : null);
            List<(Guid PrinterId, int SortOrder)>? linkOrder = null;
            if (requested is not null)
            {
                Guid? leader = submitted is not null && shownPrinterIds is not null
                    ? ChosenLeader(submitted, requested, shownPrinterIds, representativePrinterId, out _)
                    : null;
                List<Guid> order = submitted is not null && shownPrinterIds is not null
                    ? MergePrinterOrder(submitted, requested, shownPrinterIds, printersBefore, preserved,
                        representativePrinterId, restricted)
                    : requested;
                List<Guid> linked = [.. order.Union(printersBefore.Where(preserved.Contains))];

                // Earlier restrictions decide what this edit must keep; access now decides whether the caller can see the result.
                HashSet<Guid> hiddenNow = [.. checkAccess is null ? preservedPrinterIds : hidden];
                if (linked.Count > 0 && linked.All(hiddenNow.Contains))
                {
                    // Rejected before anything is staged: the caller could not see the camera it saved.
                    throw new CameraPrinterAccessRequiredException();
                }

                linkOrder = PlanPrinterLinkOrder(camera, linked, restricted, leader);
            }

            string? previousStreamUrl = camera.StreamUrl;
            string? stream = dto.StreamUrl is null ? previousStreamUrl : CameraContractClassifier.NormalizeTarget(dto.StreamUrl);
            string? snapshot = dto.SnapshotUrl is null ? camera.SnapshotUrl : CameraContractClassifier.NormalizeTarget(dto.SnapshotUrl);
            bool editingEndpoints = dto.StreamUrl is not null || dto.SnapshotUrl is not null;
            if (editingEndpoints && !IsRtsp(stream) && Go2RtcService.IsRelaySnapshotUrl(snapshot, id))
            {
                // A stale frame may outlive an earlier switch from RTSP to HTTP.
                snapshot = null;
            }

            if (editingEndpoints && string.IsNullOrWhiteSpace(stream) && string.IsNullOrWhiteSpace(snapshot))
            {
                throw new CameraSourceRequiredException();
            }

            // Check for duplicate name if name is being changed
            if (!string.IsNullOrWhiteSpace(dto.Name))
            {
                string name = dto.Name.Trim();
                if (!name.Equals(camera.Name, StringComparison.OrdinalIgnoreCase) && await ExistsByNameAsync(name, ct))
                {
                    throw new InvalidOperationException($"A camera with name '{dto.Name}' already exists");
                }

                camera.Name = name;
            }

            if (dto.Description is not null)
            {
                camera.Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim();
            }

            camera.StreamUrl = stream;
            camera.SnapshotUrl = snapshot;

            if (dto.IsEnabled.HasValue)
            {
                camera.IsEnabled = dto.IsEnabled.Value;
            }

            if (dto.SortOrder.HasValue)
            {
                camera.SortOrder = dto.SortOrder.Value;
            }

            if (dto.Location is not null)
            {
                camera.Location = string.IsNullOrWhiteSpace(dto.Location) ? null : dto.Location.Trim();
            }

            if (dto.Source.HasValue)
            {
                camera.Source = dto.Source.Value;
            }

            if (dto.CameraType.HasValue)
            {
                camera.CameraType = dto.CameraType.Value;
            }

            Guid? previousEffectiveLocationId = camera.GetEffectiveLocationId();
            if (legacyPrinterId is Guid printerId)
            {
                Printer? printer = await _printersService.FindByIdAsync(printerId, ct);
                if (printer == null)
                {
                    throw new InvalidOperationException($"Printer with ID '{printerId}' not found");
                }
            }

            if (requested is not null)
            {
                await ApplyPrinterLinksAsync(camera, requested, dto.IsPrimary == true, preserved, ct, linkOrder);
            }

            await ApplyLocationRuleAsync(camera, dto.LocationId, dto.ClearLocationId == true, previousEffectiveLocationId, ct);

            // Last step that can reject the save, so a rejected save never touches the relay.
            RelayUndo? relayUndo = await ApplyRelayAsync(camera, previousStreamUrl, ct);

            MarkUserModified(camera);
            camera.UpdatedAt = DateTime.UtcNow;

            await _unitOfWork.SaveWithRelayUndoAsync(relayUndo, _logger, ct);
            await NotifyCamerasUpdatedAfterCommitAsync(printersBefore.Concat(camera.PrinterLinks.Select(l => l.PrinterId)));

            _logger.LogInformation("Updated camera {CameraName} with ID {CameraId}", LogSanitizer.Sanitize(camera.Name), camera.Id);

            return ToDto(camera);
        }
        catch (Exception ex) when (ex is not InvalidOperationException && ex is not ArgumentException)
        {
            _logger.LogError(ex, "Error updating camera {Id}", id);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct, CameraAccessCheck? canAccess = null)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Camera ID cannot be empty", nameof(id));
        }

        try
        {
            using IDisposable write = await CameraRelayWrites.Gate.AcquireAsync(id, ct);
            Camera? camera = await FindForWriteAsync(id, ct, canAccess);
            if (camera == null)
            {
                return false;
            }

            // Pre-delete snapshot files and DB rows before removing the camera entity.
            // The Camera→CameraSnapshot FK is Restrict, so EF Core will throw a FK
            // violation if any snapshot rows still reference this camera when it is removed.
            await SnapshotCleanupHelper.DeleteSnapshotsForCameraAsync(id, _db, _storagePathService, _logger, ct);

            foreach (CameraPrinter link in camera.PrinterLinks.Where(l => l.IsPrimary).ToList())
            {
                await PromoteNextPrimaryAsync(link.PrinterId, camera.Id, ct);
            }

            foreach (CameraPrinter link in camera.PrinterLinks)
            {
                await DismissDiscoveredCameraAsync(camera, link.PrinterId, ct);
            }

            List<Guid> affectedPrinters = camera.PrinterLinks.Select(l => l.PrinterId).ToList();
            _unitOfWork.Cameras.Remove(camera);
            await _unitOfWork.SaveChangesAsync(ct);
            if (_go2RtcService is not null && IsRtsp(camera.StreamUrl))
            {
                await _go2RtcService.RemoveAfterDeleteAsync(camera.Id, _logger);
            }

            await NotifyCamerasUpdatedAfterCommitAsync(affectedPrinters);

            _logger.LogInformation("Deleted camera {CameraName} with ID {CameraId}", LogSanitizer.Sanitize(camera.Name), camera.Id);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting camera {Id}", id);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<CameraDto?> ToggleEnabledAsync(Guid id, bool isEnabled, CancellationToken ct, CameraAccessCheck? canAccess = null)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Camera ID cannot be empty", nameof(id));
        }

        try
        {
            using IDisposable write = await CameraRelayWrites.Gate.AcquireAsync(id, ct);
            Camera? camera = await FindForWriteAsync(id, ct, canAccess);
            if (camera == null)
            {
                return null;
            }

            camera.IsEnabled = isEnabled;
            MarkUserModified(camera);
            camera.UpdatedAt = DateTime.UtcNow;

            await _unitOfWork.SaveChangesAsync(ct);
            await NotifyCamerasUpdatedAfterCommitAsync(camera.PrinterLinks.Select(l => l.PrinterId));

            _logger.LogInformation("Toggled camera {CameraName} enabled status to {IsEnabled}", LogSanitizer.Sanitize(camera.Name), isEnabled);

            return ToDto(camera);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error toggling camera {Id} enabled status", id);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<CameraDto[]> GetAllDtosAsync(CancellationToken ct)
    {
        try
        {
            List<Camera> cameras = await GetAllAsync(ct);
            return cameras.Select(ToDto).ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting all camera DTOs");
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<CameraDto[]> GetEnabledCamerasAsync(CancellationToken ct)
    {
        try
        {
            List<Camera> cameras = await GetEnabledAsync(ct);
            return cameras.Select(ToDto).ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting enabled camera DTOs");
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<List<CameraDto>> GetByPrinterIdAsync(Guid printerId, CancellationToken ct)
    {
        if (printerId == Guid.Empty)
        {
            throw new ArgumentException("Printer ID cannot be empty", nameof(printerId));
        }

        try
        {
            List<Camera> cameras = await _unitOfWork.Cameras.GetByPrinterIdAsync(printerId, ct);
            return cameras.Select(ToDto).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving cameras for printer {PrinterId}", printerId);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<CameraDto> CreateForPrinterAsync(Guid printerId, CreateCameraDto dto, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dto);

        if (printerId == Guid.Empty)
        {
            throw new ArgumentException("Printer ID cannot be empty", nameof(printerId));
        }

        if (string.IsNullOrWhiteSpace(dto.Name))
        {
            throw new ArgumentException("Camera name is required", nameof(dto));
        }

        try
        {
            Printer? printer = await _printersService.FindByIdAsync(printerId, ct);
            if (printer == null)
            {
                throw new InvalidOperationException($"Printer with ID '{printerId}' not found");
            }

            // Check for duplicate name
            if (await ExistsByNameAsync(dto.Name, ct))
            {
                throw new InvalidOperationException($"A camera with name '{dto.Name}' already exists");
            }

            Camera camera = new()
            {
                Id = Guid.NewGuid(),
                Name = dto.Name.Trim(),
                Description = dto.Description?.Trim(),
                StreamUrl = CameraContractClassifier.NormalizeTarget(dto.StreamUrl),
                SnapshotUrl = CameraContractClassifier.NormalizeTarget(dto.SnapshotUrl),
                IsEnabled = dto.IsEnabled,
                SortOrder = dto.SortOrder,
                Location = dto.Location?.Trim(),
                Source = dto.Source ?? CameraSource.Standalone,
                CameraType = dto.CameraType ?? CameraType.General,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            bool hasPrimaryCamera = await _unitOfWork.Cameras.HasPrimaryCameraAsync(printerId, ct);
            camera.LinkToPrinter(printerId, isPrimary: !hasPrimaryCamera).Printer = printer;
            await ClearDismissalAsync(camera, printerId, ct);

            RelayUndo? relayUndo = await ApplyRelayAsync(camera, previousStreamUrl: null, ct);

            _unitOfWork.Cameras.Add(camera);
            await _unitOfWork.SaveWithRelayUndoAsync(relayUndo, _logger, ct);

            _logger.LogInformation("Created camera {CameraName} with ID {CameraId} for printer {PrinterId}", LogSanitizer.Sanitize(camera.Name), camera.Id, printerId);

            return ToDto(camera);
        }
        catch (Exception ex) when (ex is not InvalidOperationException && ex is not ArgumentException)
        {
            _logger.LogError(ex, "Error creating camera {DtoName} for printer {PrinterId}", LogSanitizer.Sanitize(dto.Name), printerId);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<List<DisplayCameraDto>> GetDisplayCamerasAsync(CancellationToken ct)
    {
        try
        {
            List<Camera> cameras = await _unitOfWork.Cameras.GetEnabledWithPrinterAsync(ct);
            return cameras.Select(CameraDtoMapper.ToDisplayDto).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting display cameras");
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<List<CameraDto>> QueryDtosAsync(Guid? printerId, Guid? locationId, bool enabledOnly, CancellationToken ct)
    {
        List<Camera> cameras = await _unitOfWork.Cameras.QueryAsync(printerId, locationId, enabledOnly, ct);
        return cameras.Select(ToDto).ToList();
    }

    /// <inheritdoc />
    public async Task<List<DisplayCameraDto>> QueryDisplayCamerasAsync(Guid? printerId, Guid? locationId, CancellationToken ct)
    {
        List<Camera> cameras = await _unitOfWork.Cameras.QueryAsync(printerId, locationId, enabledOnly: true, ct);
        return cameras.Select(CameraDtoMapper.ToDisplayDto).ToList();
    }

    /// <inheritdoc />
    public async Task<CameraDto?> LinkToPrinterAsync(Guid cameraId, Guid printerId, bool? isPrimary, CancellationToken ct, CameraAccessCheck? canAccess = null)
    {
        using IDisposable write = await CameraRelayWrites.Gate.AcquireAsync(cameraId, ct);
        Camera? camera = await FindForWriteAsync(cameraId, ct, canAccess);
        if (camera is null)
        {
            return null;
        }

        Printer printer = await _db.Printers.Include(p => p.Location).FirstOrDefaultAsync(p => p.Id == printerId, ct)
            ?? throw new ArgumentException($"Printer with ID '{printerId}' not found", nameof(printerId));

        Guid? previousEffectiveLocationId = camera.GetEffectiveLocationId();
        CameraPrinter? existing = camera.PrinterLinks.FirstOrDefault(l => l.PrinterId == printerId);
        if (existing is null)
        {
            bool makePrimary = isPrimary == true || !await _unitOfWork.Cameras.HasPrimaryCameraAsync(printerId, ct);
            int nextSortOrder = camera.PrinterLinks.Count == 0 ? 0 : camera.PrinterLinks.Max(l => l.SortOrder) + 1;
            camera.LinkToPrinter(printerId, makePrimary, nextSortOrder).Printer = printer;
            await ClearDismissalAsync(camera, printerId, ct);
            if (makePrimary)
            {
                await DemoteOtherPrimariesAsync(printerId, camera.Id, ct);
            }
        }
        else if (isPrimary == true && !existing.IsPrimary)
        {
            existing.IsPrimary = true;
            await DemoteOtherPrimariesAsync(printerId, camera.Id, ct);
        }
        else if (isPrimary == false && existing.IsPrimary && await PromoteNextPrimaryAsync(printerId, camera.Id, ct))
        {
            // Demoting is only honoured when another camera can take over as the printer's primary.
            existing.IsPrimary = false;
        }

        await ApplyLocationRuleAsync(camera, null, clearLocation: false, previousEffectiveLocationId, ct);
        MarkUserModified(camera);
        camera.UpdatedAt = DateTime.UtcNow;
        await _unitOfWork.SaveChangesAsync(ct);
        await NotifyCamerasUpdatedAfterCommitAsync([printerId]);

        _logger.LogInformation("Linked camera {CameraId} to printer {PrinterId}", camera.Id, printerId);
        return ToDto(camera);
    }

    /// <inheritdoc />
    public async Task<CameraPrinterRemovalResult> UnlinkFromPrinterAsync(Guid cameraId, Guid printerId, CancellationToken ct, CameraAccessCheck? canAccess = null)
    {
        using IDisposable write = await CameraRelayWrites.Gate.AcquireAsync(cameraId, ct);
        Camera? camera = await FindForWriteAsync(cameraId, ct, canAccess);
        if (camera is null)
        {
            return CameraPrinterRemovalResult.CameraNotFound;
        }

        if (!await UnlinkCoreAsync(camera, printerId, ct))
        {
            return CameraPrinterRemovalResult.NotLinked;
        }

        await _unitOfWork.SaveChangesAsync(ct);
        await NotifyCamerasUpdatedAfterCommitAsync([printerId]);
        _logger.LogInformation("Unlinked camera {CameraId} from printer {PrinterId}", camera.Id, printerId);
        return CameraPrinterRemovalResult.Unlinked;
    }

    /// <inheritdoc />
    public async Task<CameraPrinterRemovalResult> RemoveFromPrinterAsync(Guid printerId, Guid cameraId, CancellationToken ct, CameraAccessCheck? canAccess = null)
    {
        using IDisposable write = await CameraRelayWrites.Gate.AcquireAsync(cameraId, ct);
        Camera? camera = await FindForWriteAsync(cameraId, ct, canAccess);
        if (camera is null)
        {
            return CameraPrinterRemovalResult.CameraNotFound;
        }

        if (!await UnlinkCoreAsync(camera, printerId, ct))
        {
            return CameraPrinterRemovalResult.NotLinked;
        }

        // Auto-discovered cameras exist only because of a printer; once no printer references them they
        // are deleted. User-created (standalone-source) cameras are kept as unlinked cameras.
        if (camera.Source != CameraSource.Standalone && camera.PrinterLinks.Count == 0)
        {
            await SnapshotCleanupHelper.DeleteSnapshotsForCameraAsync(camera.Id, _db, _storagePathService, _logger, ct);
            _unitOfWork.Cameras.Remove(camera);
            await _unitOfWork.SaveChangesAsync(ct);
            if (_go2RtcService is not null && IsRtsp(camera.StreamUrl))
            {
                await _go2RtcService.RemoveAfterDeleteAsync(camera.Id, _logger);
            }

            await NotifyCamerasUpdatedAfterCommitAsync([printerId]);
            _logger.LogInformation("Deleted auto-discovered camera {CameraId} after removing it from printer {PrinterId}", camera.Id, printerId);
            return CameraPrinterRemovalResult.Deleted;
        }

        await _unitOfWork.SaveChangesAsync(ct);
        await NotifyCamerasUpdatedAfterCommitAsync([printerId]);
        _logger.LogInformation("Removed camera {CameraId} from printer {PrinterId}", camera.Id, printerId);
        return CameraPrinterRemovalResult.Unlinked;
    }

    private async Task<bool> UnlinkCoreAsync(Camera camera, Guid printerId, CancellationToken ct)
    {
        CameraPrinter? link = camera.PrinterLinks.FirstOrDefault(l => l.PrinterId == printerId);
        if (link is null)
        {
            return false;
        }

        Guid? previousEffectiveLocationId = camera.GetEffectiveLocationId();
        await RemoveLinkAsync(camera, link, ct);
        await ApplyLocationRuleAsync(camera, null, clearLocation: false, previousEffectiveLocationId, ct);
        MarkUserModified(camera);
        camera.UpdatedAt = DateTime.UtcNow;
        return true;
    }

    internal static List<Guid> MergePrinterOrder(
        List<Guid> submitted,
        List<Guid> requested,
        List<Guid> shown,
        IEnumerable<Guid> current,
        HashSet<Guid> preserved,
        Guid? representativePrinterId = null,
        HashSet<Guid>? restricted = null)
    {
        List<Guid> retained = shown.Intersect(submitted).ToList();
        List<Guid> kept = retained.Where(requested.Contains).ToList();

        // The other links keep their current order unless the caller also changed their order relative to each other.
        Guid? leader = ChosenLeader(submitted, requested, shown, representativePrinterId, out bool movedFirst);
        bool reordered = !submitted.Where(p => kept.Contains(p) && p != leader).SequenceEqual(kept.Where(p => p != leader));
        List<Guid> linkedBefore = current.ToList();
        List<Guid> visible = [.. linkedBefore.Where(p => restricted?.Contains(p) != true)];

        // New links placed before a kept link lead it. With nothing kept, they only replace a leader the caller removed.
        bool anchored = retained.Count > 0
            || (visible.Count > 0 && shown.Contains(visible[0]) && !submitted.Contains(visible[0]));

        // Links someone else added while the caller edited keep their current place even if the caller also
        // submitted them, so the caller's other additions can't take their lead without an explicit choice.
        // Re-placed links can't land before additions the caller listed ahead of every link it kept or
        // resubmitted, so only those additions may lead.
        HashSet<Guid> concurrentlyLinked = [.. requested.Where(p => p != leader && visible.Contains(p) && !shown.Contains(p))];
        int nextSlot = movedFirst ? 1
            : anchored ? submitted.TakeWhile(p => !retained.Contains(p) && !concurrentlyLinked.Contains(p)).Count()
            : 0;
        int leadingSlot = nextSlot;

        // New links the caller listed right after a concurrent link follow it wherever it stays.
        HashSet<Guid> added = [.. requested.Where(p => p != leader && !visible.Contains(p) && !preserved.Contains(p))];
        HashSet<Guid> followers = [];
        bool following = false;
        foreach (Guid p in submitted)
        {
            if (concurrentlyLinked.Contains(p))
            {
                following = true;
            }
            else if (shown.Contains(p) || p == leader)
            {
                following = false;
            }
            else if (following && added.Contains(p))
            {
                followers.Add(p);
            }
        }

        List<Guid> surviving = visible.Where(p => requested.Contains(p) || preserved.Contains(p)).ToList();
        HashSet<Guid> survivors = [.. surviving];
        List<Guid> order = [.. requested.Where(p => !concurrentlyLinked.Contains(p) && !followers.Contains(p))];
        if (!reordered)
        {
            var ordered = new Queue<Guid>(surviving.Where(p => retained.Contains(p) && p != leader));
            for (int i = 0; i < order.Count; i++)
            {
                if (retained.Contains(order[i]) && order[i] != leader)
                {
                    order[i] = ordered.Dequeue();
                }
            }
        }

        // Keep unseen insertions in their current slots relative to surviving neighbors, hidden ones included.
        // The leader moved, so it is no longer a neighbor of the links that followed it.
        int Anchor(Guid id)
        {
            int previous = linkedBefore.IndexOf(id) - 1;
            while (previous >= 0 && restricted?.Contains(linkedBefore[previous]) != true
                && (!survivors.Contains(linkedBefore[previous]) || linkedBefore[previous] == leader))
            {
                previous--;
            }

            return previous;
        }

        List<Guid> unseen = [.. surviving.Where(p => !order.Contains(p))];
        HashSet<Guid> afterHidden = [];
        foreach (Guid id in unseen)
        {
            int anchor = Anchor(id);
            if (anchor >= 0 && (restricted?.Contains(linkedBefore[anchor]) == true || afterHidden.Contains(linkedBefore[anchor])))
            {
                afterHidden.Add(id);
            }
        }

        // A hidden link keeps its place among the surviving links, so after an explicit reorder, links that follow
        // one are placed last, once the other insertions can no longer shift that place.
        IEnumerable<Guid> placing = reordered
            ? unseen.Where(p => !afterHidden.Contains(p)).Concat(unseen.Where(afterHidden.Contains))
            : unseen;
        foreach (Guid id in placing)
        {
            int anchor = Anchor(id);
            int slot = 0;
            if (anchor >= 0 && restricted?.Contains(linkedBefore[anchor]) == true)
            {
                // Right after that place: after as many of the other surviving links as preceded the hidden link.
                int survivorsAhead = linkedBefore.Take(anchor).Count(p => survivors.Contains(p) && p != leader);
                for (int seen = 0; seen < survivorsAhead && slot < order.Count; slot++)
                {
                    if (survivors.Contains(order[slot]) && order[slot] != leader)
                    {
                        seen++;
                    }
                }
            }
            else if (anchor >= 0)
            {
                slot = order.IndexOf(linkedBefore[anchor]) + 1;
            }

            // A link that leads the current order keeps leading, even if the link the caller
            // placed a new one after has since disappeared.
            int minimumSlot = leader.HasValue && order.Count > 0 && order[0] == leader.Value ? 1 : 0;

            // After an explicit reorder, earlier insertions don't bound later ones: each follows its own neighbor.
            slot = Math.Max(Math.Max(reordered ? leadingSlot : nextSlot, minimumSlot), slot);
            order.Insert(slot, id);
            nextSlot = slot + 1;
        }

        // Once every link has its place, a new printer goes after everything listed ahead of it, including links
        // someone else reordered or linked while the caller edited, so new printers keep the order they were listed in.
        // Links the caller didn't list stay right after the link they follow.
        HashSet<Guid> listed = [.. submitted];
        HashSet<Guid> ahead = [];
        foreach (Guid addition in submitted)
        {
            if (added.Contains(addition) && order.FindLastIndex(ahead.Contains) > order.IndexOf(addition))
            {
                order.Remove(addition);
                int slot = order.FindLastIndex(ahead.Contains) + 1;
                while (slot < order.Count && !listed.Contains(order[slot]))
                {
                    slot++;
                }

                order.Insert(slot, addition);
            }

            ahead.Add(addition);
        }

        return order;
    }

    internal static Guid? ChosenLeader(
        List<Guid> submitted, List<Guid> requested, List<Guid> shown, Guid? representativePrinterId, out bool movedFirst)
    {
        // Infer intent before filtering removed links: [A,B] and [B,A] both become [B] if A disappeared,
        // but only [B,A] still asks for B to lead. A move involving only vanished links asks for nothing.
        List<Guid> retained = shown.Intersect(submitted).ToList();
        movedFirst = retained.Count > 0 && submitted[0] != retained[0]
            && retained.Contains(submitted[0]) && requested.Contains(submitted[0]);

        // Choosing a leader only asks for that printer to lead.
        return representativePrinterId ?? (movedFirst ? submitted[0] : null);
    }

    internal static List<(Guid PrinterId, int SortOrder)> PlanPrinterLinkOrder(
        Camera camera, List<Guid> printerIds, HashSet<Guid> restricted, Guid? leader = null)
    {
        List<CameraPrinter> current = camera.OrderedPrinterLinks().Where(l => printerIds.Contains(l.PrinterId)).ToList();
        Dictionary<Guid, int> fixedRanks = current.Where(l => restricted.Contains(l.PrinterId))
            .ToDictionary(l => l.PrinterId, l => l.SortOrder);
        if (fixedRanks.Count > 0)
        {
            // Fixed slots count only surviving links. In [X,A] the new X must not consume A's slot. A leader the
            // caller moved first no longer holds its old place, so it doesn't take a hidden link's place either,
            // but links that already followed it stay after it.
            HashSet<Guid> survivors = current.Select(l => l.PrinterId).ToHashSet();
            printerIds.RemoveAll(fixedRanks.ContainsKey);
            int slot = 0;
            foreach (CameraPrinter link in current)
            {
                if (fixedRanks.ContainsKey(link.PrinterId))
                {
                    printerIds.Insert(slot, link.PrinterId);
                }
                else if (link.PrinterId == leader)
                {
                    slot = Math.Max(slot, printerIds.IndexOf(link.PrinterId) + 1);
                    continue;
                }
                else
                {
                    while (!survivors.Contains(printerIds[slot]) || printerIds[slot] == leader)
                    {
                        slot++;
                    }
                }

                slot++;
            }
        }

        // A rank also orders cameras on that printer. Don't compact it for a no-op or a removal.
        if (current.Select(l => l.PrinterId).SequenceEqual(printerIds))
        {
            return current.Where(l => !fixedRanks.ContainsKey(l.PrinterId)).Select(l => (l.PrinterId, l.SortOrder)).ToList();
        }

        if (current.Count == 0)
        {
            return printerIds.Select((id, index) => (id, index)).ToList();
        }

        Dictionary<Guid, int> storedRanks = current.ToDictionary(l => l.PrinterId, l => l.SortOrder);
        KeepCompatibleRanks(printerIds, storedRanks, fixedRanks);

        // Prefer distinct ranks in each gap. At a tight boundary, allow ties only in printer ID order.
        int[] ranks = new int[printerIds.Count];
        long next = (long)int.MaxValue + 1;
        for (int i = printerIds.Count - 1; i >= 0; i--)
        {
            next = fixedRanks.TryGetValue(printerIds[i], out int rank) ? rank : Math.Max(int.MinValue, next - 1);
            ranks[i] = (int)next;
        }

        List<(Guid PrinterId, int SortOrder)> order = [];
        long previous = -1;
        for (int i = 0; i < printerIds.Count; i++)
        {
            Guid id = printerIds[i];
            long minimum = i == 0 ? int.MinValue : previous + (printerIds[i - 1].CompareTo(id) < 0 ? 0 : 1);
            bool isFixed = fixedRanks.ContainsKey(id);
            long preferred = storedRanks.TryGetValue(id, out int stored) ? Math.Max(stored, previous + 1) : previous + 1;
            long rank = isFixed ? ranks[i] : Math.Clamp(ranks[i], minimum, preferred);
            if (rank < minimum || rank > int.MaxValue)
            {
                throw new CameraPrinterOrderConflictException();
            }

            if (!restricted.Contains(id))
            {
                order.Add((id, (int)rank));
            }

            previous = rank;
        }

        return order;
    }

    private static void KeepCompatibleRanks(
        List<Guid> printerIds, Dictionary<Guid, int> storedRanks, Dictionary<Guid, int> fixedRanks)
    {
        // A descending GUID pair needs a rank increase. Subtracting those required steps
        // makes two stored ranks compatible exactly when their adjusted ranks don't decrease.
        long steps = 0;
        long lower = int.MinValue;
        int[] predecessor = new int[printerIds.Count];
        List<(long Rank, int Index)> tails = [];
        for (int i = 0; i <= printerIds.Count; i++)
        {
            bool end = i == printerIds.Count;
            if (!end && i > 0 && printerIds[i - 1].CompareTo(printerIds[i]) > 0)
            {
                steps++;
            }

            int rank = int.MaxValue;
            if (!end && !storedRanks.TryGetValue(printerIds[i], out rank))
            {
                continue;
            }

            // Keep the longest compatible subsequence between restricted links. Each tail is
            // the smallest possible last rank for that length; the unique index allows equal ranks.
            long adjusted = rank - steps;
            int length = ~tails.BinarySearch((adjusted, i));
            int previous = length == 0 ? -1 : tails[length - 1].Index;
            if (end || fixedRanks.ContainsKey(printerIds[i]))
            {
                if (adjusted < lower)
                {
                    throw new CameraPrinterOrderConflictException();
                }

                for (int kept = previous; kept >= 0; kept = predecessor[kept])
                {
                    Guid id = printerIds[kept];
                    fixedRanks.Add(id, storedRanks[id]);
                }

                tails.Clear();
                lower = adjusted;
            }
            else if (adjusted >= lower)
            {
                predecessor[i] = previous;
                if (length == tails.Count)
                {
                    tails.Add((adjusted, i));
                }
                else
                {
                    tails[length] = (adjusted, i);
                }
            }
        }
    }

    /// <summary>
    /// Replaces the camera's printer links with <paramref name="printerIds"/> while keeping exactly one
    /// primary camera per affected printer. The first link in the merged order is the representative
    /// printer. Restricted links retain their sort order and position among surviving links and are not targets
    /// of a primary change. Concurrent insertions keep their positions among surviving links.
    /// </summary>
    private async Task ApplyPrinterLinksAsync(
        Camera camera,
        IReadOnlyCollection<Guid> printerIds,
        bool makePrimary,
        IReadOnlyCollection<Guid>? preservedPrinterIds,
        CancellationToken ct,
        IReadOnlyList<(Guid PrinterId, int SortOrder)>? order = null)
    {
        List<Guid> requested = printerIds.Where(id => id != Guid.Empty).Distinct().ToList();
        HashSet<Guid> preserved = preservedPrinterIds is null ? [] : [.. preservedPrinterIds.Where(id => !requested.Contains(id))];
        List<Printer> printers = requested.Count == 0
            ? []
            : await _db.Printers.Include(p => p.Location).Where(p => requested.Contains(p.Id)).ToListAsync(ct);
        Guid? missing = requested.Cast<Guid?>().FirstOrDefault(id => printers.All(p => p.Id != id));
        if (missing.HasValue)
        {
            throw new ArgumentException($"Printer with ID '{missing.Value}' not found", nameof(printerIds));
        }

        foreach (CameraPrinter link in camera.PrinterLinks.Where(l => !requested.Contains(l.PrinterId) && !preserved.Contains(l.PrinterId)).ToList())
        {
            await RemoveLinkAsync(camera, link, ct);
        }

        order ??= PlanPrinterLinkOrder(camera, requested, []);
        foreach ((Guid printerId, int sortOrder) in order)
        {
            CameraPrinter? existing = camera.PrinterLinks.FirstOrDefault(l => l.PrinterId == printerId);
            if (existing is not null)
            {
                existing.SortOrder = sortOrder;

                if (makePrimary && !preserved.Contains(printerId) && !existing.IsPrimary)
                {
                    existing.IsPrimary = true;
                    await DemoteOtherPrimariesAsync(printerId, camera.Id, ct);
                }

                continue;
            }

            bool primary = makePrimary || !await _unitOfWork.Cameras.HasPrimaryCameraAsync(printerId, ct);
            camera.LinkToPrinter(printerId, primary, sortOrder).Printer = printers.First(p => p.Id == printerId);
            await ClearDismissalAsync(camera, printerId, ct);
            if (primary)
            {
                await DemoteOtherPrimariesAsync(printerId, camera.Id, ct);
            }
        }
    }

    /// <summary>
    /// Raises <c>camerasupdated</c> for each affected printer with its current linked camera ids, so open
    /// printer views refresh after a user-initiated change. No-op when SignalR is not available.
    /// </summary>
    private async Task NotifyCamerasUpdatedAfterCommitAsync(IEnumerable<Guid> printerIds)
    {
        if (_hubContext is null)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await CamerasUpdatedNotifier.NotifyCurrentLinksAsync(_hubContext, _db, printerIds, _logger, timeout.Token);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "Camera update notification was canceled after the change was committed");
        }
    }

    private async Task RemoveLinkAsync(Camera camera, CameraPrinter link, CancellationToken ct)
    {
        if (link.IsPrimary)
        {
            await PromoteNextPrimaryAsync(link.PrinterId, camera.Id, ct);
        }

        camera.PrinterLinks.Remove(link);
        _unitOfWork.Cameras.RemoveLink(link);
        await DismissDiscoveredCameraAsync(camera, link.PrinterId, ct);
    }

    /// <summary>
    /// Remembers that the user removed an auto-discovered camera from a printer so background camera
    /// sync does not re-create it. Standalone and Prusa Buddy cameras are not sync-created and are skipped.
    /// </summary>
    private async Task DismissDiscoveredCameraAsync(Camera camera, Guid printerId, CancellationToken ct)
    {
        if (!PrinterCameraSynchronizer.IsDismissible(camera))
        {
            return;
        }

        DismissedPrinterCamera? dismissal = await FindDismissalAsync(printerId, camera.Source, ct);
        if (dismissal is null)
        {
            dismissal = new DismissedPrinterCamera
            {
                Id = Guid.NewGuid(),
                PrinterId = printerId,
                Source = camera.Source,
            };
            _db.DismissedPrinterCameras.Add(dismissal);
        }

        dismissal.Name = camera.Name;
        dismissal.DismissedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Manually linking a camera that occupies a printer's discovered-camera slot clears the matching
    /// dismissal, so the user's explicit choice wins over an earlier removal.
    /// </summary>
    private async Task ClearDismissalAsync(Camera camera, Guid printerId, CancellationToken ct)
    {
        if (!PrinterCameraSynchronizer.IsDismissible(camera))
        {
            return;
        }

        DismissedPrinterCamera? dismissal = await FindDismissalAsync(printerId, camera.Source, ct);
        if (dismissal is not null)
        {
            _db.DismissedPrinterCameras.Remove(dismissal);
        }
    }

    private async Task<DismissedPrinterCamera?> FindDismissalAsync(Guid printerId, CameraSource source, CancellationToken ct)
    {
        // Local covers dismissals added earlier in this unit of work (not yet saved).
        return _db.DismissedPrinterCameras.Local.FirstOrDefault(d => d.PrinterId == printerId && d.Source == source)
            ?? await _db.DismissedPrinterCameras.FirstOrDefaultAsync(d => d.PrinterId == printerId && d.Source == source, ct);
    }

    private async Task DemoteOtherPrimariesAsync(Guid printerId, Guid cameraId, CancellationToken ct)
    {
        IEnumerable<CameraPrinter> links = await _unitOfWork.Cameras.GetPrinterLinksAsync(printerId, ct);
        foreach (CameraPrinter other in links.Where(l => l.CameraId != cameraId && l.IsPrimary))
        {
            other.IsPrimary = false;
        }
    }

    /// <summary>
    /// Makes the next camera of the printer (excluding <paramref name="excludedCameraId"/>) its primary camera.
    /// Returns false when no other camera is linked to the printer.
    /// </summary>
    private async Task<bool> PromoteNextPrimaryAsync(Guid printerId, Guid excludedCameraId, CancellationToken ct)
    {
        List<CameraPrinter> others = (await _unitOfWork.Cameras.GetPrinterLinksAsync(printerId, ct))
            .Where(l => l.CameraId != excludedCameraId)
            .ToList();
        if (others.Count == 0)
        {
            return false;
        }

        if (!others.Any(l => l.IsPrimary))
        {
            CameraPrinter next = others
                .OrderBy(l => l.SortOrder)
                .ThenBy(l => l.Camera?.SortOrder ?? 0)
                .ThenBy(l => l.Camera?.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(l => l.CameraId)
                .First();
            next.IsPrimary = true;
        }

        return true;
    }

    /// <summary>
    /// Enforces the camera location rule: with exactly one linked printer the location derives from that
    /// printer and <see cref="Camera.LocationId"/> is cleared (any supplied value is ignored); otherwise the
    /// location is user-settable. When the camera stops deriving its location, the previously effective
    /// location is kept so the camera does not silently lose its placement.
    /// </summary>
    private async Task ApplyLocationRuleAsync(
        Camera camera,
        Guid? requestedLocationId,
        bool clearLocation,
        Guid? previousEffectiveLocationId,
        CancellationToken ct)
    {
        if (camera.PrinterLinks.Count == 1)
        {
            camera.LocationId = null;
            camera.AssignedLocation = null;
            return;
        }

        if (clearLocation)
        {
            camera.LocationId = null;
            camera.AssignedLocation = null;
            return;
        }

        Guid? target = requestedLocationId ?? camera.LocationId ?? previousEffectiveLocationId;
        if (target == camera.LocationId)
        {
            return;
        }

        if (target is Guid locationId)
        {
            Location location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == locationId, ct)
                ?? throw new ArgumentException($"Location with ID '{locationId}' not found", nameof(requestedLocationId));
            camera.LocationId = location.Id;
            camera.AssignedLocation = location;
        }
    }

    private static void MarkUserModified(Camera camera)
    {
        // Only discovered cameras are re-synchronised from printers; flag user edits so sync preserves them.
        if (camera.Source != CameraSource.Standalone)
        {
            camera.UserModified = true;
        }
    }
}
