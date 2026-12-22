import Foundation

// MARK: - Demo Spool Service

final class DemoSpoolService: SpoolServiceProtocol, @unchecked Sendable {
    private let allSpools: [SpoolmanSpool]
    private let failFirstFilamentLoad: Bool
    private let failFirstVendorLoad: Bool
    private let unavailableContent: Set<DemoUnavailableContent>
    /// UI tests only: lets Barcode Intake reach its created-filament retry state.
    private let createsFilaments: Bool
    private let lock = NSLock()
    private var filamentLoadFailed = false
    private var vendorLoadFailed = false
    private var createdFilamentCount = 0

    init(
        spoolOverrides: [SpoolmanSpool] = [],
        failFirstFilamentLoad: Bool = false,
        failFirstVendorLoad: Bool = false,
        unavailableContent: Set<DemoUnavailableContent> = [],
        createsFilaments: Bool = false
    ) {
        self.failFirstFilamentLoad = failFirstFilamentLoad
        self.failFirstVendorLoad = failFirstVendorLoad
        self.unavailableContent = unavailableContent
        self.createsFilaments = createsFilaments
        let overrides = Dictionary(uniqueKeysWithValues: spoolOverrides.map { ($0.id, $0) })
        allSpools = DemoData.spools.map { overrides[$0.id] ?? $0 }
    }

    func listSpools(limit: Int, offset: Int, search: String?, material: String?, vendor: String?) async throws -> SpoolmanPagedResult<SpoolmanSpool> {
        if unavailableContent.contains(.spoolsFail) { throw DemoUnavailableContentError() }
        var filtered = unavailableContent.contains(.spoolsEmpty) ? [] : allSpools
        if let search, !search.isEmpty {
            filtered = filtered.filter { $0.name.localizedCaseInsensitiveContains(search) }
        }
        if let material, !material.isEmpty {
            filtered = filtered.filter { $0.material == material }
        }
        if let vendor, !vendor.isEmpty {
            filtered = filtered.filter { $0.vendor == vendor }
        }
        let total = filtered.count
        let page = Array(filtered.dropFirst(offset).prefix(limit))
        return SpoolmanPagedResult(items: page, totalCount: total)
    }

    func createSpool(_ request: SpoolmanSpoolRequest) async throws -> SpoolmanSpool {
        throw ServiceError.notImplemented("createSpool — read-only in demo mode")
    }

    func updateSpool(id: Int, _ request: SpoolmanSpoolRequest) async throws -> SpoolmanSpool {
        throw ServiceError.notImplemented("updateSpool — read-only in demo mode")
    }

    func deleteSpool(id: Int) async throws {}

    func listFilaments() async throws -> [SpoolmanFilament] {
        if unavailableContent.contains(.filamentsEmpty) { return [] }
        let failNow = lock.withLock {
            guard failFirstFilamentLoad, !filamentLoadFailed else { return false }
            filamentLoadFailed = true
            return true
        }
        if failNow { throw NetworkError.serverUnreachable }
        return [
            SpoolmanFilament(id: 1, name: "Prusament PLA", material: "PLA", colorHex: "#000000",
                             vendor: "Prusa Research", density: 1.24, diameter: 1.75, weight: 1000,
                             spoolWeight: 200, price: 24.99, settingsExtruderTemp: 215,
                             settingsBedTemp: 60, articleNumber: "PRM-PLA-BK", gtin: "00012345678905", comment: nil,
                             multiColorHexes: nil, externalId: nil),
            SpoolmanFilament(id: 2, name: "eSun PETG", material: "PETG", colorHex: "#FFFFFF",
                             vendor: "eSun", density: 1.27, diameter: 1.75, weight: 1000,
                             spoolWeight: 180, price: 19.99, settingsExtruderTemp: 240,
                             settingsBedTemp: 80, articleNumber: nil, gtin: nil, comment: nil,
                             multiColorHexes: nil, externalId: nil),
            SpoolmanFilament(id: 3, name: "Hatchbox ABS", material: "ABS", colorHex: "#FFFFFF",
                             vendor: "Hatchbox", density: 1.04, diameter: 1.75, weight: 1000,
                             spoolWeight: 220, price: 22.99, settingsExtruderTemp: 240,
                             settingsBedTemp: 100, articleNumber: nil, gtin: nil, comment: nil,
                             multiColorHexes: nil, externalId: nil),
            SpoolmanFilament(id: 4, name: "NinjaFlex TPU", material: "TPU", colorHex: "#1A1A1A",
                             vendor: "NinjaTek", density: 1.21, diameter: 1.75, weight: 750,
                             spoolWeight: 150, price: 45.99, settingsExtruderTemp: 220,
                             settingsBedTemp: 60, articleNumber: nil, gtin: nil, comment: "Flexible, print slow",
                             multiColorHexes: nil, externalId: nil),
            SpoolmanFilament(id: 5, name: "PolyLite ASA", material: "ASA", colorHex: "#FF6600",
                             vendor: "Polymaker", density: 1.07, diameter: 1.75, weight: 1000,
                             spoolWeight: 190, price: 27.99, settingsExtruderTemp: 260,
                             settingsBedTemp: 100, articleNumber: nil, gtin: nil, comment: nil,
                             multiColorHexes: nil, externalId: nil),
        ]
    }

    func createFilament(_ request: SpoolmanFilamentRequest) async throws -> SpoolmanFilament {
        guard createsFilaments else {
            throw ServiceError.notImplemented("createFilament — read-only in demo mode")
        }
        // A retry must reuse the created filament, so a second creation fails visibly.
        let isFirst = lock.withLock {
            createdFilamentCount += 1
            return createdFilamentCount == 1
        }
        guard isFirst else {
            throw ServiceError.notImplemented("createFilament — duplicate filament in UI-test fixture")
        }
        return SpoolmanFilament(id: Self.createdFilamentId, name: request.name ?? request.material, material: request.material,
                                colorHex: request.colorHex, vendor: nil, density: request.density,
                                diameter: request.diameter, weight: request.weight,
                                spoolWeight: request.spoolWeight, price: nil, settingsExtruderTemp: nil,
                                settingsBedTemp: nil, articleNumber: nil, gtin: request.gtin, comment: nil,
                                multiColorHexes: nil, externalId: nil)
    }

    /// The id of the one filament `createsFilaments` allows.
    static let createdFilamentId = 100

    func listVendors() async throws -> [SpoolmanVendor] {
        let failNow = lock.withLock {
            guard failFirstVendorLoad, !vendorLoadFailed else { return false }
            vendorLoadFailed = true
            return true
        }
        if failNow { throw NetworkError.serverUnreachable }
        return [
            SpoolmanVendor(id: 1, name: "Prusa Research", externalId: nil),
            SpoolmanVendor(id: 2, name: "eSun", externalId: nil),
            SpoolmanVendor(id: 3, name: "Hatchbox", externalId: nil),
            SpoolmanVendor(id: 4, name: "NinjaTek", externalId: nil),
            SpoolmanVendor(id: 5, name: "Polymaker", externalId: nil),
        ]
    }

    func listMaterials() async throws -> [SpoolmanMaterial] {
        [
            SpoolmanMaterial(id: 1, name: "PLA", density: 1.24, colorHex: nil),
            SpoolmanMaterial(id: 2, name: "PETG", density: 1.27, colorHex: nil),
            SpoolmanMaterial(id: 3, name: "ABS", density: 1.04, colorHex: nil),
            SpoolmanMaterial(id: 4, name: "TPU", density: 1.21, colorHex: nil),
            SpoolmanMaterial(id: 5, name: "ASA", density: 1.07, colorHex: nil),
        ]
    }

    func listAvailableMaterials() async throws -> [String] {
        if unavailableContent.contains(.materialsFail) { throw DemoUnavailableContentError() }
        if unavailableContent.contains(.materialsEmpty) { return [] }
        return ["PLA", "PETG", "ABS", "TPU", "ASA"]
    }

    func scanTag(uid: String, format: String?, payloadB64: String?) async throws -> SpoolmanTagScanResponse {
        throw ServiceError.notImplemented("NFC tag lookup — unavailable in demo mode")
    }

    func linkTag(uid: String, toSpoolID spoolID: Int) async throws {
        throw ServiceError.notImplemented("NFC tag linking — unavailable in demo mode")
    }

    func unlinkTag(uid: String, fromSpoolID spoolID: Int) async throws {
        throw ServiceError.notImplemented("NFC tag unlinking — unavailable in demo mode")
    }
}
