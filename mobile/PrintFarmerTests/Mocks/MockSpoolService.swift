import Foundation
@testable import PrintFarmer

final class MockSpoolService: SpoolServiceProtocol, @unchecked Sendable {
    var spoolsPageToReturn = SpoolmanPagedResult<SpoolmanSpool>(items: [], totalCount: 0)
    /// When set, `listSpools` returns these pages in order (one per call,
    /// indexed by call number) instead of always returning
    /// `spoolsPageToReturn` — lets tests simulate a paginated
    /// `spoolExists(id:)` walk across multiple server pages. Requesting
    /// more pages than were provided returns an empty, zero-`totalCount`
    /// page so a runaway test bug is loud rather than silently re-serving
    /// the last page forever.
    var spoolsPagesToReturn: [SpoolmanPagedResult<SpoolmanSpool>]?
    var spoolToReturn: SpoolmanSpool?
    var filamentToReturn: SpoolmanFilament?
    var filamentsToReturn: [SpoolmanFilament] = []
    var vendorsToReturn: [SpoolmanVendor] = []
    var materialsToReturn: [SpoolmanMaterial] = []
    var availableMaterialsToReturn: [String] = []
    var tagScanToReturn = SpoolmanTagScanResponse(
        matchedSpoolId: nil,
        matchedFilamentId: nil,
        spool: nil,
        filament: nil,
        created: false
    )
    var errorToThrow: Error?
    var createSpoolError: Error?
    var createFilamentError: Error?
    var createSpoolCallCount = 0
    var createFilamentCallCount = 0

    // Call tracking
    var listSpoolsCalled = false
    var onListSpools: (() -> Void)?
    var beforeListSpools: (@Sendable () async -> Void)?
    // swiftlint:disable:next large_tuple
    var listSpoolsArgs: (limit: Int, offset: Int, search: String?, material: String?, vendor: String?)?
    /// Every `listSpools` call's arguments, in order — needed to assert
    /// exact offsets/no-extra-requests for the paginated
    /// `spoolExists(id:)` walk (`listSpoolsArgs` alone only reflects the
    /// last call).
    // swiftlint:disable:next large_tuple
    var listSpoolsCallHistory: [(limit: Int, offset: Int, search: String?, material: String?, vendor: String?)] = []
    var createSpoolCalledWith: SpoolmanSpoolRequest?
    var createFilamentCalledWith: SpoolmanFilamentRequest?
    var updateSpoolCalledWith: (id: Int, request: SpoolmanSpoolRequest)?
    var deleteSpoolCalledWith: Int?
    var listFilamentsCalled = false
    var listVendorsCalled = false
    var listMaterialsCalled = false
    var listAvailableMaterialsCalled = false
    var tagScanCalledWith: SpoolmanTagScanRequest?
    var beforeScanTag: (@Sendable () async -> Void)?
    var linkedTag: (uid: String, spoolID: Int)?
    var unlinkedTag: (uid: String, spoolID: Int)?

    func listSpools(limit: Int, offset: Int, search: String?, material: String?, vendor: String?) async throws -> SpoolmanPagedResult<SpoolmanSpool> {
        listSpoolsCalled = true
        onListSpools?()
        listSpoolsArgs = (limit, offset, search, material, vendor)
        listSpoolsCallHistory.append((limit, offset, search, material, vendor))
        await beforeListSpools?()
        if let error = errorToThrow { throw error }
        if let pages = spoolsPagesToReturn {
            let callIndex = listSpoolsCallHistory.count - 1
            guard callIndex < pages.count else {
                return SpoolmanPagedResult<SpoolmanSpool>(items: [], totalCount: 0)
            }
            return pages[callIndex]
        }
        return spoolsPageToReturn
    }

    func createSpool(_ request: SpoolmanSpoolRequest) async throws -> SpoolmanSpool {
        createSpoolCallCount += 1
        createSpoolCalledWith = request
        if let error = createSpoolError { throw error }
        if let error = errorToThrow { throw error }
        guard let spool = spoolToReturn else { throw NetworkError.notFound }
        return spool
    }

    func updateSpool(id: Int, _ request: SpoolmanSpoolRequest) async throws -> SpoolmanSpool {
        updateSpoolCalledWith = (id, request)
        if let error = errorToThrow { throw error }
        guard let spool = spoolToReturn else { throw NetworkError.notFound }
        return spool
    }

    func deleteSpool(id: Int) async throws {
        deleteSpoolCalledWith = id
        if let error = errorToThrow { throw error }
    }

    func listFilaments() async throws -> [SpoolmanFilament] {
        listFilamentsCalled = true
        if let error = errorToThrow { throw error }
        return filamentsToReturn
    }

    func createFilament(_ request: SpoolmanFilamentRequest) async throws -> SpoolmanFilament {
        createFilamentCallCount += 1
        createFilamentCalledWith = request
        if let error = createFilamentError { throw error }
        if let error = errorToThrow { throw error }
        guard let filament = filamentToReturn else { throw NetworkError.notFound }
        return filament
    }

    func listVendors() async throws -> [SpoolmanVendor] {
        listVendorsCalled = true
        if let error = errorToThrow { throw error }
        return vendorsToReturn
    }

    func listMaterials() async throws -> [SpoolmanMaterial] {
        listMaterialsCalled = true
        if let error = errorToThrow { throw error }
        return materialsToReturn
    }

    func listAvailableMaterials() async throws -> [String] {
        listAvailableMaterialsCalled = true
        if let error = errorToThrow { throw error }
        return availableMaterialsToReturn
    }

    func scanTag(uid: String, format: String?, payloadB64: String?) async throws -> SpoolmanTagScanResponse {
        tagScanCalledWith = SpoolmanTagScanRequest(uid: uid, format: format, payloadB64: payloadB64)
        await beforeScanTag?()
        if let error = errorToThrow { throw error }
        return tagScanToReturn
    }

    func linkTag(uid: String, toSpoolID spoolID: Int) async throws {
        linkedTag = (uid, spoolID)
        if let error = errorToThrow { throw error }
    }

    func unlinkTag(uid: String, fromSpoolID spoolID: Int) async throws {
        unlinkedTag = (uid, spoolID)
        if let error = errorToThrow { throw error }
    }

    func reset() {
        spoolsPageToReturn = SpoolmanPagedResult<SpoolmanSpool>(items: [], totalCount: 0)
        spoolsPagesToReturn = nil
        spoolToReturn = nil
        filamentToReturn = nil
        filamentsToReturn = []
        vendorsToReturn = []
        materialsToReturn = []
        availableMaterialsToReturn = []
        tagScanToReturn = SpoolmanTagScanResponse(
            matchedSpoolId: nil,
            matchedFilamentId: nil,
            spool: nil,
            filament: nil,
            created: false
        )
        errorToThrow = nil
        createSpoolError = nil
        createFilamentError = nil
        createSpoolCallCount = 0
        createFilamentCallCount = 0
        listSpoolsCalled = false
        beforeScanTag = nil
        beforeListSpools = nil
        onListSpools = nil
        listSpoolsArgs = nil
        listSpoolsCallHistory = []
        createSpoolCalledWith = nil
        createFilamentCalledWith = nil
        updateSpoolCalledWith = nil
        deleteSpoolCalledWith = nil
        listFilamentsCalled = false
        listVendorsCalled = false
        listMaterialsCalled = false
        listAvailableMaterialsCalled = false
        tagScanCalledWith = nil
        linkedTag = nil
        unlinkedTag = nil
    }
}
