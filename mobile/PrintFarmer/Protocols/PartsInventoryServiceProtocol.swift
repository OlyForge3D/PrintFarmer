import Foundation

// MARK: - Parts Inventory Service Protocol
//
// The iOS app no longer shows printed-parts inventory screens. This client is
// retained only so durable offline writes queued by earlier app versions
// (part adjustments and job harvests, #787) can still be reviewed and
// replayed after an upgrade. See `PartsInventoryModels.swift` for wire types.

protocol PartsInventoryServiceProtocol: Sendable {
    /// Lists printed-part SKUs. Used by the offline-queue review step to show
    /// current on-hand counts before an operator retries a parked write.
    func listParts(includeInactive: Bool) async throws -> [PartInventoryResponse]

    /// Applies a signed adjustment to a SKU's stock. Idempotent via
    /// `operationKey`.
    func adjustPart(sku: String, request: AdjustPartInventoryRequest) async throws -> PartAdjustmentResponse

    /// Harvests a completed print job into printed-part stock. Idempotent:
    /// replaying against an already-harvested job returns the original
    /// result (`alreadyHarvested == true`) without applying deltas twice.
    ///
    /// A `wrongBin` or `partMappingRequired` conflict surfaces as
    /// `NetworkError.partsInventoryConflict(_:)` with the exact adjudicated
    /// detail.
    func harvestJob(jobId: UUID, request: HarvestJobRequest) async throws -> HarvestJobResponse
}
