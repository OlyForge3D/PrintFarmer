import Foundation

// MARK: - Demo Barcode Intake Service

final class DemoBarcodeIntakeService: BarcodeIntakeServiceProtocol, @unchecked Sendable {
    /// UI-test fault injection for the remembered-code failure paths.
    enum Fault: String {
        /// The first alias save fails before reaching the server (definite, retryable).
        case aliasSaveUnreachable = "alias-save-unreachable"
        /// Every spool creation times out (outcome unknown, never retried).
        case spoolCreateTimeout = "spool-create-timeout"
    }

    private let fault: Fault?
    /// UI tests only: remembering or adding a spool for any other filament fails visibly.
    private let requiredFilamentId: Int?
    private var aliasSaveFailed = false

    init(fault: Fault? = nil, requiredFilamentId: Int? = nil) {
        self.fault = fault
        self.requiredFilamentId = requiredFilamentId
    }

    private func requireExpectedFilament(_ filamentId: Int) throws {
        guard let requiredFilamentId, filamentId != requiredFilamentId else { return }
        throw ServiceError.notImplemented("filament #\(filamentId) is not the UI-test fixture's filament")
    }

    private let demoFilament = SpoolmanFilament(
        id: 1,
        name: "Prusament PLA",
        material: "PLA",
        colorHex: "#000000",
        vendor: "Prusa Research",
        density: 1.24,
        diameter: 1.75,
        weight: 1000,
        spoolWeight: 200,
        price: 24.99,
        settingsExtruderTemp: 215,
        settingsBedTemp: 60,
        articleNumber: "DEMO-PLA-BK",
        gtin: "00012345678905",
        comment: nil,
        multiColorHexes: nil,
        externalId: nil
    )

    func resolveFilament(barcode: String) async throws -> SpoolmanFilament? {
        barcode == "012345678905" ? demoFilament : nil
    }

    func saveMapping(barcode: String, filamentId: Int) async throws -> SpoolmanFilament {
        demoFilament
    }

    private let lock = NSLock()
    private var aliases: [String: Int] = [:]

    func lookupCodeAlias(code: String) async throws -> ScanCodeAliasLookup {
        let filamentId = lock.withLock { aliases[code] }
        guard let filamentId else {
            return ScanCodeAliasLookup(code: code, state: .notRemembered, alias: nil)
        }
        return ScanCodeAliasLookup(
            code: code,
            state: .found,
            alias: ScanCodeAlias(id: 1, code: code, filamentId: filamentId, filament: demoFilament)
        )
    }

    func saveCodeAlias(code: String, filamentId: Int) async throws -> ScanCodeAlias {
        try requireExpectedFilament(filamentId)
        let failNow = lock.withLock {
            guard fault == .aliasSaveUnreachable, !aliasSaveFailed else { return false }
            aliasSaveFailed = true
            return true
        }
        if failNow { throw NetworkError.serverUnreachable }
        lock.withLock { aliases[code] = filamentId }
        return ScanCodeAlias(id: 1, code: code, filamentId: filamentId, filament: demoFilament)
    }

    func createSpool(filamentId: Int) async throws -> SpoolmanSpool {
        try requireExpectedFilament(filamentId)
        if fault == .spoolCreateTimeout { throw NetworkError.timeout }
        return try await importSpool(barcode: "", fields: SpoolImportFields())
    }

    func importSpool(barcode: String, fields: SpoolImportFields) async throws -> SpoolmanSpool {
        SpoolmanSpool(
            id: Int.random(in: 1_000...9_999),
            filamentId: demoFilament.id,
            name: demoFilament.name ?? "Demo Spool",
            material: demoFilament.material ?? "PLA",
            colorHex: demoFilament.colorHex,
            inUse: false,
            filamentName: demoFilament.name,
            vendor: demoFilament.vendor,
            registeredAt: nil,
            firstUsedAt: nil,
            lastUsedAt: nil,
            remainingWeightG: fields.remainingWeight ?? demoFilament.weight,
            initialWeightG: fields.initialWeight ?? demoFilament.weight,
            usedWeightG: 0,
            spoolWeightG: fields.spoolWeight ?? demoFilament.spoolWeight,
            remainingLengthMm: nil,
            usedLengthMm: nil,
            location: fields.location,
            lotNumber: fields.lotNumber,
            archived: false,
            price: fields.price ?? demoFilament.price,
            comment: fields.comment,
            hasNfcTag: false,
            usedPercent: 0,
            remainingPercent: 100
        )
    }
}
