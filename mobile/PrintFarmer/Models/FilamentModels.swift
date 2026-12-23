import Foundation

// MARK: - Spoolman Spool (matches SpoolmanSpoolDto)

struct SpoolmanSpool: Codable, Identifiable, Sendable {
    let id: Int
    let filamentId: Int?
    let name: String
    let material: String
    let colorHex: String?
    let inUse: Bool
    let filamentName: String?
    let vendor: String?
    let registeredAt: String?
    let firstUsedAt: String?
    let lastUsedAt: String?

    // Weight & length
    let remainingWeightG: Double?
    let initialWeightG: Double?
    let usedWeightG: Double?
    let spoolWeightG: Double?
    let remainingLengthMm: Double?
    let usedLengthMm: Double?

    // Metadata
    let location: String?
    let lotNumber: String?
    let archived: Bool?
    let price: Double?
    let comment: String?

    // NFC
    let hasNfcTag: Bool?

    // Computed by backend
    let usedPercent: Double?
    let remainingPercent: Double?

    init(
        id: Int,
        filamentId: Int? = nil,
        name: String,
        material: String,
        colorHex: String?,
        inUse: Bool,
        filamentName: String?,
        vendor: String?,
        registeredAt: String?,
        firstUsedAt: String?,
        lastUsedAt: String?,
        remainingWeightG: Double?,
        initialWeightG: Double?,
        usedWeightG: Double?,
        spoolWeightG: Double?,
        remainingLengthMm: Double?,
        usedLengthMm: Double?,
        location: String?,
        lotNumber: String?,
        archived: Bool?,
        price: Double?,
        comment: String?,
        hasNfcTag: Bool?,
        usedPercent: Double?,
        remainingPercent: Double?
    ) {
        self.id = id
        self.filamentId = filamentId
        self.name = name
        self.material = material
        self.colorHex = colorHex
        self.inUse = inUse
        self.filamentName = filamentName
        self.vendor = vendor
        self.registeredAt = registeredAt
        self.firstUsedAt = firstUsedAt
        self.lastUsedAt = lastUsedAt
        self.remainingWeightG = remainingWeightG
        self.initialWeightG = initialWeightG
        self.usedWeightG = usedWeightG
        self.spoolWeightG = spoolWeightG
        self.remainingLengthMm = remainingLengthMm
        self.usedLengthMm = usedLengthMm
        self.location = location
        self.lotNumber = lotNumber
        self.archived = archived
        self.price = price
        self.comment = comment
        self.hasNfcTag = hasNfcTag
        self.usedPercent = usedPercent
        self.remainingPercent = remainingPercent
    }
}

// MARK: - Spoolman Filament (matches SpoolmanFilamentDto)

struct SpoolmanFilament: Codable, Identifiable, Sendable {
    let id: Int
    let name: String?
    let material: String?
    let colorHex: String?
    let vendor: String?
    let density: Double?
    let diameter: Double?
    let weight: Double?
    let spoolWeight: Double?
    let price: Double?
    let settingsExtruderTemp: Int?
    let settingsBedTemp: Int?
    /// Vendor-defined article number or SKU.
    let articleNumber: String?
    /// Retail barcode stored by Spoolman, typically normalized to GTIN-14 by the server.
    let gtin: String?
    let comment: String?
    let multiColorHexes: String?
    let externalId: String?
}

struct SpoolmanFilamentRequest: Codable, Sendable {
    var name: String?
    var vendorId: Int?
    var material: String
    var colorHex: String?
    var density: Double?
    var diameter: Double?
    var weight: Double?
    var spoolWeight: Double?
    var price: Double?
    var settingsExtruderTemp: Int?
    var settingsBedTemp: Int?
    /// Vendor-defined article number or SKU.
    var articleNumber: String?
    /// Retail barcode; PrintFarmer sends the scanned digits and lets the server normalize them.
    var gtin: String?
    var comment: String?
    var multiColorHexes: String?
    var externalId: String?

    init(
        name: String? = nil,
        vendorId: Int? = nil,
        material: String,
        colorHex: String? = nil,
        density: Double? = nil,
        diameter: Double? = nil,
        weight: Double? = nil,
        spoolWeight: Double? = nil,
        price: Double? = nil,
        settingsExtruderTemp: Int? = nil,
        settingsBedTemp: Int? = nil,
        articleNumber: String? = nil,
        gtin: String? = nil,
        comment: String? = nil,
        multiColorHexes: String? = nil,
        externalId: String? = nil
    ) {
        self.name = name
        self.vendorId = vendorId
        self.material = material
        self.colorHex = colorHex
        self.density = density
        self.diameter = diameter
        self.weight = weight
        self.spoolWeight = spoolWeight
        self.price = price
        self.settingsExtruderTemp = settingsExtruderTemp
        self.settingsBedTemp = settingsBedTemp
        self.articleNumber = articleNumber
        self.gtin = gtin
        self.comment = comment
        self.multiColorHexes = multiColorHexes
        self.externalId = externalId
    }
}

extension SpoolmanFilamentRequest {
    /// Spoolman's `FilamentParameters` declares `density` and `diameter` with no default
    /// (`density: float = Field(gt=0)`), so a create payload that omits either is rejected
    /// with HTTP 422. These fallbacks match the ones the backend's SpoolmanDB import uses.
    static let defaultDensityGramsPerCubicCentimeter: Double = 1.24
    static let defaultDiameterMillimeters: Double = 1.75

    /// Builds a create-filament request that is always valid for Spoolman: density and
    /// diameter fall back to sane defaults, and non-positive weights are dropped rather
    /// than sent as zeros (Spoolman requires `weight > 0` when present).
    static func newFilament(
        name: String,
        material: String,
        vendorId: Int? = nil,
        colorHex: String? = nil,
        density: Double? = nil,
        diameter: Double? = nil,
        weight: Double? = nil,
        spoolWeight: Double? = nil,
        articleNumber: String? = nil,
        gtin: String? = nil
    ) -> SpoolmanFilamentRequest {
        SpoolmanFilamentRequest(
            name: name,
            vendorId: vendorId,
            material: material,
            colorHex: colorHex,
            density: positive(density) ?? defaultDensityGramsPerCubicCentimeter,
            diameter: positive(diameter) ?? defaultDiameterMillimeters,
            weight: positive(weight),
            spoolWeight: nonNegative(spoolWeight),
            articleNumber: articleNumber,
            gtin: gtin
        )
    }

    private static func positive(_ value: Double?) -> Double? {
        guard let value, value.isFinite, value > 0 else { return nil }
        return value
    }

    private static func nonNegative(_ value: Double?) -> Double? {
        guard let value, value.isFinite, value >= 0 else { return nil }
        return value
    }
}

/// Field-specific corrections for new filament and spool entry, shared by Add Spool and
/// Barcode Intake so both explain the same rule on the invalid field (#4126, #4289).
/// Each returns nil for a valid value; NaN (an empty or unparseable entry) is invalid.
enum FilamentEntryRules {
    static let totalWeightCorrection = "Total weight must be greater than 0\u{00A0}g."
    static let spoolWeightCorrection = "Spool weight must be 0\u{00A0}g or more."
    static let densityCorrection = "Density must be greater than 0\u{00A0}g/cm³."
    static let diameterCorrection = "Diameter must be greater than 0\u{00A0}mm."

    static func totalWeightMessage(for grams: Double) -> String? {
        grams.isFinite && grams > 0 ? nil : totalWeightCorrection
    }

    /// Zero is a valid spool weight.
    static func spoolWeightMessage(for grams: Double) -> String? {
        grams.isFinite && grams >= 0 ? nil : spoolWeightCorrection
    }

    static func densityMessage(for gramsPerCubicCentimeter: Double) -> String? {
        gramsPerCubicCentimeter.isFinite && gramsPerCubicCentimeter > 0 ? nil : densityCorrection
    }

    static func diameterMessage(for millimeters: Double) -> String? {
        millimeters.isFinite && millimeters > 0 ? nil : diameterCorrection
    }
}

// MARK: - Spoolman Vendor (matches SpoolmanVendorDto)

struct SpoolmanVendor: Codable, Identifiable, Sendable {
    let id: Int
    let name: String
    let externalId: String?
}

// MARK: - Spoolman Material (matches SpoolmanMaterialDto)

struct SpoolmanMaterial: Codable, Identifiable, Sendable {
    let id: Int
    let name: String
    let density: Double?
    let colorHex: String?
}

// MARK: - Paged Result (matches SpoolmanPagedResult<T>)

struct SpoolmanPagedResult<T: Codable & Sendable>: Codable, Sendable {
    let items: [T]
    let totalCount: Int
}

// MARK: - Spool Request (matches SpoolmanSpoolRequest — create/update)

struct SpoolmanSpoolRequest: Codable, Sendable {
    var filamentId: Int?
    var remainingWeight: Double?
    var initialWeight: Double?
    var spoolWeight: Double?
    var location: String?
    var lotNumber: String?
    var price: Double?
    var comment: String?
    var archived: Bool?
    var hasNfcTag: Bool?
}

struct SpoolmanTagScanRequest: Codable, Sendable {
    let uid: String
    let format: String?
    let payloadB64: String?

    init(uid: String, format: String? = nil, payloadB64: String? = nil) {
        self.uid = uid
        self.format = format
        self.payloadB64 = payloadB64
    }
}

struct SpoolmanTagLinkRequest: Codable, Sendable {
    let uid: String
}

struct SpoolmanTagScanResponse: Codable, Sendable {
    let matchedSpoolId: Int?
    let matchedFilamentId: Int?
    let spool: SpoolmanSpool?
    let filament: SpoolmanFilament?
    let created: Bool?
}

// MARK: - Set Active Spool Request (matches SetActiveSpoolRequest)

struct SetActiveSpoolRequest: Codable, Sendable {
    let spoolId: Int?
}
