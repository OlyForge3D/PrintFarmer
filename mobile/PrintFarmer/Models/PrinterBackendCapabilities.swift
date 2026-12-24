import Foundation

/// Explicit server evidence for commands, NOT a hardware-presence inventory.
/// False means unavailable or unknown; it does not prove that a heater/axis
/// is physically absent. A backend name or a generic control flag is not proof.
struct PrinterBackendCapabilities: Codable, Equatable, Sendable {
    let supportsMovement: Bool
    let supportsTemperatureControl: Bool
    let supportsBedTemperature: Bool
    let supportsFanControl: Bool
    var movementSupportStatus: PrinterMovementSupportStatus? = nil
    var supportsFanSpeedReadback: Bool = false
    var supportsSensorTelemetry: Bool = false
    var supportsSensorControl: Bool = false
    let supportsHoming: Bool
    let supportedAxes: [String]
    var supportsAbsoluteMovement: Bool = false
    var supportsDisableMotors: Bool = false
    var supportsExtrusion: Bool = false
    var supportsZOffset: Bool = false
    var supportsZOffsetAdjustment: Bool = false
    var supportsZOffsetReadback: Bool = false
    var supportsZOffsetFirmwareSave: Bool = false
    var supportsHomingXY: Bool = false
    var supportsHomingZ: Bool = false
    var supportsFilamentLoad: Bool = false
    var supportsFilamentUnload: Bool = false
    var supportsFilamentChange: Bool = false
    var supportsTemperatureControlDuringPrint: Bool = false
    var supportsHeaterShutdown: Bool = false
    var supportsSpeedFactorControl: Bool = false
    var supportsFlowFactorControl: Bool = false
    /// Smallest speed/flow increment the backend accepts; 0.01 unless the server says otherwise.
    var runtimeFactorStepPercent: Double = RuntimeFactor.defaultGranularityPercent
    /// Smallest speed/flow percentage the backend accepts; 1 unless the server says otherwise.
    var runtimeFactorMinimumPercent: Double = RuntimeFactor.minimumPercent
    var verifiedSafety: PrinterVerifiedSafetyDto?
    var supportsRelativeMovement: Bool { supportsMovement }
    var supportsHotendTemperature: Bool { supportsTemperatureControl }

    func supportsHome(axes: [String]) -> Bool {
        switch Set(axes.map { $0.uppercased() }) {
        case ["X", "Y", "Z"]: supportsHoming
        case ["X", "Y"]: supportsHomingXY
        case ["Z"]: supportsHomingZ
        default: false
        }
    }

    /// Keep the old entry point for callers, but never enable actuation from it.
    static func fallback(for backend: PrinterBackend) -> PrinterBackendCapabilities {
        PrinterBackendCapabilities(
            supportsMovement: false, supportsTemperatureControl: false,
            supportsBedTemperature: false, supportsFanControl: false,
            movementSupportStatus: .unknown,
            supportsHoming: false, supportedAxes: []
        )
    }
}

extension PrinterBackendCapabilities {
    init(wire: PrinterBackendCapabilitiesWireDto) {
        self.init(
            supportsMovement: wire.supportsRelativeMovement == true,
            supportsTemperatureControl: wire.supportsHotendTemperature == true,
            supportsBedTemperature: wire.supportsBedTemperature == true,
            supportsFanControl: wire.supportsFanControl == true,
            supportsHoming: wire.supportsHoming == true,
            supportedAxes: (wire.supportedAxes ?? []).map { $0.uppercased() }.filter { ["X", "Y", "Z"].contains($0) }
        )
        if let movementSupportStatus = wire.movementSupportStatus {
            self.movementSupportStatus = movementSupportStatus
        } else if wire.supportsMovement == true {
            self.movementSupportStatus = .supported
        } else {
            switch wire.backend {
            case .prusaLink?, .unknown?, nil:
                self.movementSupportStatus = .unknown
            default:
                self.movementSupportStatus = .unsupported
            }
        }
        supportsAbsoluteMovement = wire.supportsAbsoluteMovement == true
        supportsDisableMotors = wire.supportsDisableMotors == true
        supportsExtrusion = wire.supportsExtrusion == true
        supportsZOffset = wire.supportsZOffset == true
        supportsZOffsetAdjustment = wire.supportsZOffsetAdjustment == true
        supportsZOffsetReadback = wire.supportsZOffsetReadback == true
        supportsFanSpeedReadback = wire.supportsFanSpeedReadback == true
        supportsSensorTelemetry = wire.supportsSensorTelemetry == true
        supportsSensorControl = wire.supportsSensorControl == true
        supportsZOffsetFirmwareSave = wire.supportsZOffsetFirmwareSave == true
        supportsHomingXY = wire.supportsHomingXY == true
        supportsHomingZ = wire.supportsHomingZ == true
        supportsFilamentLoad = wire.supportsFilamentLoad == true
        supportsFilamentUnload = wire.supportsFilamentUnload == true
        supportsFilamentChange = wire.supportsFilamentChange == true
        supportsTemperatureControlDuringPrint = wire.supportsTemperatureControlDuringPrint == true
        supportsHeaterShutdown = wire.supportsHeaterShutdown == true
        supportsSpeedFactorControl = wire.supportsSpeedFactorControl == true
        supportsFlowFactorControl = wire.supportsFlowFactorControl == true
        runtimeFactorStepPercent = RuntimeFactor.granularity(wire.runtimeFactorStepPercent)
        runtimeFactorMinimumPercent = RuntimeFactor.minimum(wire.runtimeFactorMinimumPercent)
        verifiedSafety = wire.verifiedSafety
    }
}

// MARK: - Runtime factors

/// Live speed/flow percentage overrides published by backend #3474.
enum RuntimeFactor: String, CaseIterable, Identifiable, Sendable {
    case speed, flow

    static let minimumPercent = 1.0
    static let maximumPercent = 200.0
    static let stepPercent = 5.0
    /// Write precision assumed when the server does not advertise `runtimeFactorStepPercent`.
    static let defaultGranularityPercent = 0.01
    /// Readback precision used to correlate a write with live status.
    static let readbackTolerance = 0.01

    /// Accepts a server step only if it is a whole number of hundredths within the range.
    static func granularity(_ value: Double?) -> Double {
        guard let value, value.isFinite, value >= defaultGranularityPercent,
              value <= maximumPercent - minimumPercent,
              abs(value * 100 - (value * 100).rounded()) < 1e-6 else { return defaultGranularityPercent }
        return value
    }

    /// Accepts a server minimum only if it is finite and inside the shared range; otherwise 1.
    static func minimum(_ value: Double?) -> Double {
        guard let value, value.isFinite, value >= minimumPercent, value < maximumPercent else { return minimumPercent }
        return value
    }

    var id: String { rawValue }
    var title: String { self == .speed ? "Speed" : "Flow" }
    var pathComponent: String { "\(rawValue)-factor" }

    /// Mirrors backend `PrinterRuntimeFactorLimits.IsValid`: finite, minimum...200, two decimals.
    /// `minimum` is the backend-advertised floor (1 unless the server says otherwise).
    static func isValidPercent(_ percent: Double, minimum: Double = minimumPercent) -> Bool {
        guard percent.isFinite, (Self.minimum(minimum)...maximumPercent).contains(percent) else { return false }
        return Decimal(percent).rounded(2) == Decimal(percent)
    }

    func isSupported(by capabilities: PrinterBackendCapabilities?) -> Bool {
        switch self {
        case .speed: return capabilities?.supportsSpeedFactorControl == true
        case .flow: return capabilities?.supportsFlowFactorControl == true
        }
    }

    func percent(of printer: Printer) -> Double? {
        let value = self == .speed ? printer.speedFactorPercent : printer.flowFactorPercent
        guard let value, value.isFinite else { return nil }
        return value
    }

    func percent(of status: PrinterStatusDetail) -> Double? {
        let value = self == .speed ? status.speedFactorPercent : status.flowFactorPercent
        guard let value, value.isFinite else { return nil }
        return value
    }

    /// The next write target one step from the observed readback, snapped to the
    /// backend's `granularity` and kept inside the backend write bounds (`minimum`...200).
    /// Readback beyond 200% (never clamped for display) can still step down to 200%. Nil
    /// when no step is possible.
    static func steppedPercent(
        from current: Double?, delta: Double, granularity: Double = defaultGranularityPercent,
        minimum: Double = minimumPercent
    ) -> Double? {
        guard let current, current.isFinite, delta.isFinite, delta != 0 else { return nil }
        let step = Self.granularity(granularity)
        let floor = Self.minimum(minimum)
        let snapped = ((current + delta) / step).rounded() * step
        let raw = (snapped * 100).rounded() / 100
        let next = min(max(raw, floor), maximumPercent)
        guard delta > 0 ? next > current : next < current, isValidPercent(next, minimum: floor) else { return nil }
        return next
    }
}

private extension Decimal {
    func rounded(_ scale: Int) -> Decimal {
        var input = self
        var output = Decimal()
        NSDecimalRound(&output, &input, scale, .plain)
        return output
    }
}

// MARK: - Wire DTO

/// Mirrors backend `PrinterBackendCapabilitiesDto`. Decoded from
/// `/api/printers/{id}/backend-capabilities`. Optional operation flags allow
/// old servers to decode without optimistically enabling physical commands.
struct PrinterBackendCapabilitiesWireDto: Codable, Sendable {
    let printerId: UUID
    let printerName: String?
    let backend: PrinterBackend?
    let supportsMovement: Bool?
    let movementSupportStatus: PrinterMovementSupportStatus?
    let supportsTemperatureControl: Bool?
    let supportsFanControl: Bool?
    let supportsFanSpeedReadback: Bool?
    let supportsSensorTelemetry: Bool?
    let supportsSensorControl: Bool?
    let supportsCamera: Bool?
    let supportsFileDownload: Bool?
    let supportsFileList: Bool?
    let supportsFileUpload: Bool?
    let supportsStartPrint: Bool?
    let supportsControlOperations: Bool?
    let supportsFileMetadata: Bool?
    let supportsPrinterInformation: Bool?
    let supportsHistory: Bool?
    let supportsFilamentControl: Bool?
    let supportsRelativeMovement: Bool?
    let supportsAbsoluteMovement: Bool?
    let supportsDisableMotors: Bool?
    let supportsExtrusion: Bool?
    let supportsZOffset: Bool?
    let supportsZOffsetAdjustment: Bool?
    let supportsZOffsetReadback: Bool?
    let supportsZOffsetFirmwareSave: Bool?
    let supportsHoming: Bool?
    let supportsHomingXY: Bool?
    let supportsHomingZ: Bool?
    let supportsHotendTemperature: Bool?
    let supportsBedTemperature: Bool?
    let supportsFilamentLoad: Bool?
    let supportsFilamentUnload: Bool?
    let supportsFilamentChange: Bool?
    var supportsTemperatureControlDuringPrint: Bool?
    var supportsHeaterShutdown: Bool?
    var supportsSpeedFactorControl: Bool?
    var supportsFlowFactorControl: Bool?
    var runtimeFactorStepPercent: Double?
    var runtimeFactorMinimumPercent: Double?
    let supportedAxes: [String]?
    var verifiedSafety: PrinterVerifiedSafetyDto?
}

enum PrinterMovementSupportStatus: String, Codable, Sendable {
    case supported = "Supported"
    case unsupported = "Unsupported"
    case unknown = "Unknown"

    init(from decoder: Decoder) throws {
        self = Self(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .unknown
    }
}

// Mirrors src/infra/Models/PrinterSafetyContracts.cs, including string enums.
// Unknown enum values fail closed; missing versioned envelopes remain optional.
enum VerifiedSafetySupport: String, Codable, Sendable {
    case supported = "Supported", unsupported = "Unsupported", unknown = "Unknown"
    init(from decoder: Decoder) throws {
        self = Self(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .unknown
    }
}

enum VerifiedSafetyFactState: String, Codable, Sendable {
    case verified = "Verified", unknown = "Unknown"
    init(from decoder: Decoder) throws {
        self = Self(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .unknown
    }
}

enum VerifiedSafetyDiscoveryState: String, Codable, Sendable {
    case verified = "Verified", partial = "Partial", unavailable = "Unavailable"
    init(from decoder: Decoder) throws {
        self = Self(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .unavailable
    }
}

struct SafetyVector3Dto: Codable, Equatable, Sendable {
    var x: Double
    var y: Double
    var z: Double
    var isFinite: Bool { x.isFinite && y.isFinite && z.isFinite }
}

struct SafetyTravelEnvelopeDto: Codable, Equatable, Sendable {
    var minimum: SafetyVector3Dto
    var maximum: SafetyVector3Dto
    var isValid: Bool {
        minimum.isFinite && maximum.isFinite &&
        minimum.x <= maximum.x && minimum.y <= maximum.y && minimum.z <= maximum.z
    }
    func contains(_ point: SafetyVector3Dto) -> Bool {
        isValid && point.isFinite &&
        (minimum.x...maximum.x).contains(point.x) &&
        (minimum.y...maximum.y).contains(point.y) &&
        (minimum.z...maximum.z).contains(point.z)
    }
}

struct VerifiedSafetyDiscoveryDto: Codable, Equatable, Sendable {
    var state: VerifiedSafetyDiscoveryState
    var observedAtUtc: Date?
    var sourceRevision: String?
}

struct VerifiedSafetyOperationCapabilityDto: Codable, Equatable, Sendable {
    var support: VerifiedSafetySupport
    var source: String?
    var observedAtUtc: Date?
}

struct VerifiedSafetyOperationsDto: Codable, Equatable, Sendable {
    var absoluteMovement: VerifiedSafetyOperationCapabilityDto
    var firmwareZOffsetSave: VerifiedSafetyOperationCapabilityDto
    var filamentLoad: VerifiedSafetyOperationCapabilityDto
    var filamentUnload: VerifiedSafetyOperationCapabilityDto
    var filamentChange: VerifiedSafetyOperationCapabilityDto
}

struct VerifiedSafetyFact<Value: Codable & Equatable & Sendable>: Codable, Equatable, Sendable {
    var state: VerifiedSafetyFactState
    var value: Value?
    var source: String?
    var observedAtUtc: Date?
}

typealias VerifiedSafetyScalarFactDto = VerifiedSafetyFact<Double>
typealias VerifiedSafetyVectorFactDto = VerifiedSafetyFact<SafetyVector3Dto>
typealias VerifiedSafetyEnvelopeFactDto = VerifiedSafetyFact<SafetyTravelEnvelopeDto>

struct VerifiedSafetyExtrusionDto: Codable, Equatable, Sendable {
    var minimumSafeMeasuredHotendTemperatureC: VerifiedSafetyScalarFactDto
}

struct VerifiedSafetyPositioningDto: Codable, Equatable, Sendable {
    var coordinateOriginMm: VerifiedSafetyVectorFactDto
    var travelEnvelopeMm: VerifiedSafetyEnvelopeFactDto
    var minimumClearanceZMm: VerifiedSafetyScalarFactDto
}

struct PrinterVerifiedSafetyDto: Codable, Equatable, Sendable {
    var contractVersion: Int
    var discovery: VerifiedSafetyDiscoveryDto
    var operations: VerifiedSafetyOperationsDto
    var extrusion: VerifiedSafetyExtrusionDto
    var positioning: VerifiedSafetyPositioningDto
}

struct SafetyTelemetryFact<Value: Codable & Equatable & Sendable>: Codable, Equatable, Sendable {
    var value: Value?
    var observedAtUtc: Date?
    var staleAfterSeconds: Int
    var source: String?

    func isFresh(at now: Date) -> Bool {
        guard value != nil, let observedAtUtc, staleAfterSeconds > 0,
              let source, !source.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return false }
        return observedAtUtc <= now && now.timeIntervalSince(observedAtUtc) <= Double(staleAfterSeconds)
    }
}

typealias SafetyScalarTelemetryFactDto = SafetyTelemetryFact<Double>
typealias SafetyAxesTelemetryFactDto = SafetyTelemetryFact<[String]>
typealias SafetyVectorTelemetryFactDto = SafetyTelemetryFact<SafetyVector3Dto>

struct PrinterSafetyTelemetryDto: Codable, Equatable, Sendable {
    var measuredHotendTemperatureC: SafetyScalarTelemetryFactDto
    var targetHotendTemperatureC: SafetyScalarTelemetryFactDto
    var homedAxes: SafetyAxesTelemetryFactDto
    var coordinateOriginOffsetMm: SafetyVectorTelemetryFactDto
}
