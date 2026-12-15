import Foundation

// MARK: - Demo Parts Inventory Service
//
// Static, no-network stand-in for `PartsInventoryService` used by the demo
// ServiceContainer, so offline-queue review and replay of printed-parts
// writes never make an HTTP request in demo mode.

final class DemoPartsInventoryService: PartsInventoryServiceProtocol, @unchecked Sendable {

    private static let defaultDate = Date()
    private let now: Date

    init(fixtureDate: Date? = nil) {
        self.now = fixtureDate ?? Self.defaultDate
    }

    private let sampleBinID = UUID(uuidString: "00000000-0000-0000-0000-0000000000B1")!
    private let sampleBinCode = "BIN-A1"
    private let sampleBinName = "Shelf A1"

    private var sampleParts: [PartInventoryResponse] { [
        PartInventoryResponse(
            id: UUID(uuidString: "00000000-0000-0000-0000-0000000000A1")!,
            sku: "BRKT-01",
            name: "Mounting Bracket",
            description: "Printed mounting bracket, PETG",
            modelFileRef: nil,
            defaultBinId: sampleBinID,
            defaultBinCode: sampleBinCode,
            defaultBinName: sampleBinName,
            onHand: 4,
            reorderPoint: 10,
            needsReorder: true,
            isActive: true,
            createdAt: now,
            updatedAt: now
        ),
        PartInventoryResponse(
            id: UUID(uuidString: "00000000-0000-0000-0000-0000000000A2")!,
            sku: "CLIP-02",
            name: "Cable Clip",
            description: nil,
            modelFileRef: nil,
            defaultBinId: sampleBinID,
            defaultBinCode: sampleBinCode,
            defaultBinName: sampleBinName,
            onHand: 32,
            reorderPoint: 15,
            needsReorder: false,
            isActive: true,
            createdAt: now,
            updatedAt: now
        ),
    ] }

    func listParts(includeInactive: Bool) async throws -> [PartInventoryResponse] {
        sampleParts
    }

    func adjustPart(sku: String, request: AdjustPartInventoryRequest) async throws -> PartAdjustmentResponse {
        PartAdjustmentResponse(
            id: UUID(),
            partInventoryId: sampleParts.first?.id ?? UUID(),
            sku: sku,
            binId: sampleBinID,
            binCode: request.binCode ?? sampleBinCode,
            delta: request.delta,
            resultingBalance: max(0, (sampleParts.first(where: { $0.sku == sku })?.onHand ?? 0) + request.delta),
            reason: request.reason,
            printJobId: request.jobId,
            operationKey: request.operationKey,
            notes: request.notes,
            userId: "demo",
            createdAt: now
        )
    }

    func harvestJob(jobId: UUID, request: HarvestJobRequest) async throws -> HarvestJobResponse {
        HarvestJobResponse(
            printJobId: jobId,
            harvestedAt: now,
            binId: sampleBinID,
            binCode: request.binCode ?? sampleBinCode,
            alreadyHarvested: false,
            adjustments: [],
            outputs: []
        )
    }
}
