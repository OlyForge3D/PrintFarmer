import Foundation
@testable import PrintFarmer

final class MockPartsInventoryService: PartsInventoryServiceProtocol, @unchecked Sendable {
    var partsToReturn: [PartInventoryResponse] = []
    var adjustmentToReturn: PartAdjustmentResponse?
    /// Optional async hook letting a test hold an `adjustPart` call in flight
    /// at a real suspension point.
    var adjustPartGate: (() async -> Void)?
    var harvestResponseToReturn: HarvestJobResponse?
    /// Optional async hook invoked after the call is recorded, before
    /// resolving success/error, so a test can hold a harvest in flight.
    var harvestGate: (() async -> Void)?

    var listPartsError: Error?
    var adjustPartError: Error?
    var harvestError: Error?

    private(set) var listPartsCalls: [Bool] = []
    private(set) var adjustPartCalls: [(sku: String, request: AdjustPartInventoryRequest)] = []
    private(set) var harvestCalls: [(jobId: UUID, request: HarvestJobRequest)] = []

    func listParts(includeInactive: Bool) async throws -> [PartInventoryResponse] {
        listPartsCalls.append(includeInactive)
        if let listPartsError { throw listPartsError }
        return partsToReturn
    }

    func adjustPart(sku: String, request: AdjustPartInventoryRequest) async throws -> PartAdjustmentResponse {
        adjustPartCalls.append((sku, request))
        if let adjustPartError { throw adjustPartError }
        guard let adjustmentToReturn else { throw NetworkError.notFound }
        await adjustPartGate?()
        try Task.checkCancellation()
        return adjustmentToReturn
    }

    func harvestJob(jobId: UUID, request: HarvestJobRequest) async throws -> HarvestJobResponse {
        harvestCalls.append((jobId, request))
        await harvestGate?()
        if let harvestError { throw harvestError }
        guard let harvestResponseToReturn else { throw NetworkError.notFound }
        return harvestResponseToReturn
    }
}
