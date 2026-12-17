using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Cameras;

/// <summary>
/// Rechecks the caller's access to the refreshed camera and its current links while holding the write gate.
/// Camera-scoped controller writes must supply this check; trusted internal callers may omit it.
/// </summary>
public delegate Task<bool> CameraAccessCheck(Camera camera, CancellationToken ct);

/// <summary>Returns currently hidden links, or null if the camera or any requested printer is inaccessible.</summary>
public delegate Task<IReadOnlyCollection<Guid>?> CameraUpdateAccessCheck(Camera camera, CancellationToken ct);

/// <summary>
/// Service for managing standalone cameras and aggregating all camera feeds.
/// Provides CRUD operations for standalone cameras and retrieves combined
/// camera feeds from both standalone cameras and printer-attached cameras.
/// </summary>
public interface ICameraService
{
    /// <summary>
    /// Gets all standalone cameras.
    /// </summary>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<List<Camera>> GetAllAsync(CancellationToken ct);

    /// <summary>
    /// Gets all enabled standalone cameras.
    /// </summary>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<List<Camera>> GetEnabledAsync(CancellationToken ct);

    /// <summary>
    /// Finds a camera by its ID.
    /// </summary>
    /// <param name="id">The unique identifier of the camera.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<Camera?> FindByIdAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Finds a camera by name.
    /// </summary>
    /// <param name="name">The name of the camera to find.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<Camera?> FindByNameAsync(string name, CancellationToken ct);

    /// <summary>
    /// Checks if a camera with the given name already exists.
    /// </summary>
    /// <param name="name">The name to check for existence.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<bool> ExistsByNameAsync(string name, CancellationToken ct);

    /// <summary>
    /// Creates a new standalone camera from a DTO.
    /// </summary>
    /// <param name="dto">The data transfer object containing camera creation data.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<CameraDto> CreateAsync(CreateCameraDto dto, CancellationToken ct);

    /// <summary>
    /// Updates an existing camera.
    /// </summary>
    /// <param name="id">The unique identifier of the camera to update.</param>
    /// <param name="dto">The data transfer object containing updated camera data.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<CameraDto?> UpdateAsync(Guid id, UpdateCameraDto dto, CancellationToken ct);

    /// <summary>
    /// Updates an existing camera while keeping its links to <paramref name="preservedPrinterIds"/> even when
    /// the requested printer set omits them (used for printers the caller cannot see). Preserved links
    /// keep their sort rank and position among surviving links.
    /// </summary>
    /// <param name="id">The unique identifier of the camera to update.</param>
    /// <param name="dto">The data transfer object containing updated camera data.</param>
    /// <param name="preservedPrinterIds">Existing printer links that must not be removed. Without <paramref name="checkAccess"/>, they are also the links the caller cannot view.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <param name="checkAccess">Rechecks visibility and requested destinations under the camera write gate. The links it reports as hidden are also preserved, and only they count as hidden when deciding whether the caller could still view the result.</param>
    /// <exception cref="CameraPrinterOrderConflictException">The requested order cannot preserve those ranks.</exception>
    /// <exception cref="CameraPrinterAccessRequiredException">The camera would remain linked only to printers the caller cannot view at write time.</exception>
    Task<CameraDto?> UpdateAsync(Guid id, UpdateCameraDto dto, IReadOnlyCollection<Guid> preservedPrinterIds, CancellationToken ct, CameraUpdateAccessCheck? checkAccess = null);

    /// <summary>
    /// Deletes a camera by its ID.
    /// </summary>
    /// <param name="id">The unique identifier of the camera to delete.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <param name="canAccess">Checks current printer visibility before cleanup or deletion.</param>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct, CameraAccessCheck? canAccess = null);

    /// <summary>
    /// Toggles the enabled status of a camera.
    /// </summary>
    /// <param name="id">The unique identifier of the camera.</param>
    /// <param name="isEnabled">The new enabled status.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <param name="canAccess">Checks current printer visibility before changing the camera.</param>
    Task<CameraDto?> ToggleEnabledAsync(Guid id, bool isEnabled, CancellationToken ct, CameraAccessCheck? canAccess = null);

    /// <summary>
    /// Gets all cameras as DTOs.
    /// </summary>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<CameraDto[]> GetAllDtosAsync(CancellationToken ct);

    /// <summary>
    /// Gets all enabled cameras as DTOs.
    /// </summary>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<CameraDto[]> GetEnabledCamerasAsync(CancellationToken ct);

    /// <summary>
    /// Gets all cameras attached to a specific printer.
    /// </summary>
    /// <param name="printerId">The unique identifier of the printer.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<List<CameraDto>> GetByPrinterIdAsync(Guid printerId, CancellationToken ct);

    /// <summary>
    /// Creates a new camera attached to a specific printer.
    /// </summary>
    /// <param name="printerId">The unique identifier of the printer.</param>
    /// <param name="dto">The data transfer object containing camera creation data.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<CameraDto> CreateForPrinterAsync(Guid printerId, CreateCameraDto dto, CancellationToken ct);

    /// <summary>
    /// Gets all enabled cameras (standalone and printer-attached) with printer names resolved.
    /// Used for the Camera View display page.
    /// </summary>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<List<DisplayCameraDto>> GetDisplayCamerasAsync(CancellationToken ct);

    /// <summary>
    /// Gets cameras filtered by linked printer and/or effective location.
    /// </summary>
    /// <param name="printerId">When set, only cameras linked to this printer.</param>
    /// <param name="locationId">When set, only cameras whose effective location is this location.</param>
    /// <param name="enabledOnly">When true, only enabled cameras.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    Task<List<CameraDto>> QueryDtosAsync(Guid? printerId, Guid? locationId, bool enabledOnly, CancellationToken ct);

    /// <summary>
    /// Gets enabled display cameras filtered by linked printer and/or effective location.
    /// </summary>
    Task<List<DisplayCameraDto>> QueryDisplayCamerasAsync(Guid? printerId, Guid? locationId, CancellationToken ct);

    /// <summary>
    /// Links a camera to a printer (idempotent). When <paramref name="isPrimary"/> is true the camera becomes
    /// the printer's primary camera; when omitted it becomes primary only if the printer has none.
    /// Returns null when the camera does not exist; throws <see cref="ArgumentException"/> for an unknown printer.
    /// </summary>
    Task<CameraDto?> LinkToPrinterAsync(Guid cameraId, Guid printerId, bool? isPrimary, CancellationToken ct, CameraAccessCheck? canAccess = null);

    /// <summary>
    /// Unlinks a camera from a printer, keeping the camera. Promotes another camera to primary when needed.
    /// </summary>
    Task<CameraPrinterRemovalResult> UnlinkFromPrinterAsync(Guid cameraId, Guid printerId, CancellationToken ct, CameraAccessCheck? canAccess = null);

    /// <summary>
    /// Printer-scoped removal used by Edit Printer: unlinks the camera from the printer and deletes it when it
    /// was auto-discovered (non-standalone source) and no printer links remain.
    /// </summary>
    Task<CameraPrinterRemovalResult> RemoveFromPrinterAsync(Guid printerId, Guid cameraId, CancellationToken ct, CameraAccessCheck? canAccess = null);
}
