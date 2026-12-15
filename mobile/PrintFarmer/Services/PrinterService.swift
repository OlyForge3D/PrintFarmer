import Foundation

// MARK: - Printer Service

actor PrinterService: PrinterServiceProtocol {
    private let apiClient: APIClient

    init(apiClient: APIClient) {
        self.apiClient = apiClient
    }

    func list(includeDisabled: Bool = false) async throws -> [Printer] {
        let query = includeDisabled ? "?includeDisabled=true" : ""
        return try await apiClient.get("/api/printers\(query)")
    }

    func get(id: UUID) async throws -> Printer {
        try await apiClient.get("/api/printers/\(id)")
    }

    /// Fetches the extended printer detail envelope with per-toolhead F6
    /// data. See `PrinterServiceProtocol.getDetails(id:)`.
    func getDetails(id: UUID) async throws -> PrinterDetails {
        try await apiClient.get("/api/printers/\(id)/details")
    }

    func update(
        id: UUID,
        _ request: UpdatePrinterRequest,
        reviewedRowVersion: String
    ) async throws -> Printer {
        try await apiClient.put(
            "/api/printers/\(id)",
            body: request,
            headers: preconditionHeaders(reviewedRowVersion)
        )
    }

    func delete(id: UUID) async throws {
        try await apiClient.delete("/api/printers/\(id)")
    }

    func setMaintenanceMode(
        id: UUID,
        inMaintenance: Bool,
        reviewedRowVersion: String
    ) async throws -> Printer {
        try await apiClient.put(
            "/api/printers/\(id)/maintenance",
            body: inMaintenance,
            headers: preconditionHeaders(reviewedRowVersion)
        )
    }

    // MARK: - Printer Commands

    func pause(id: UUID) async throws -> CommandResult {
        try await apiClient.directPrintCommand("/api/printers/\(id)/pause")
    }

    func resume(id: UUID) async throws -> CommandResult {
        try await apiClient.directPrintCommand("/api/printers/\(id)/resume")
    }

    func cancel(id: UUID) async throws -> CommandResult {
        try await apiClient.directPrintCommand("/api/printers/\(id)/cancel")
    }

    func stop(id: UUID) async throws -> CommandResult {
        try await apiClient.directPrintCommand("/api/printers/\(id)/stop")
    }

    func emergencyStop(id: UUID) async throws -> CommandResult {
        try await apiClient.directPrintCommand("/api/printers/\(id)/emergency-stop")
    }

    // MARK: - Status & Data

    func getStatus(id: UUID) async throws -> PrinterStatusDetail {
        var status: PrinterStatusDetail = try await apiClient.get("/api/printers/\(id)/status")
        if let progress = status.progress {
            status.progress = min(max(progress, 0), 100) / 100
        }
        return status
    }

    func listCameraUrls() async throws -> [PrinterCameraUrls] {
        try await apiClient.get("/api/printers/camera-urls")
    }

    func getCameraUrl(id: UUID) async throws -> PrinterCameraUrl {
        try await apiClient.get("/api/printers/\(id)/camera/url")
    }

    func getSnapshot(id: UUID) async throws -> Data {
        try await apiClient.getData("/api/printers/\(id)/snapshot")
    }

    func getCurrentJobThumbnail(id: UUID, path: String) async throws -> Data {
        try await apiClient.getCurrentJobThumbnail(printerID: id, path: path)
    }

    func getCurrentJob(id: UUID) async throws -> PrintJobStatusInfo? {
        try await apiClient.get("/api/printers/\(id)/printjob")
    }

    func getHistory(id: UUID, limit: Int? = nil) async throws -> PrinterHistoryList {
        let query = limit.map { "?limit=\($0)" } ?? ""
        return try await apiClient.get("/api/printers/\(id)/history\(query)")
    }

    // MARK: - Queue Overview

    func getQueueOverview(model: String? = nil, nozzle: Double? = nil, material: String? = nil) async throws -> [QueueOverview] {
        var params: [String] = []
        if let model { params.append("model=\(model)") }
        if let nozzle { params.append("nozzle=\(nozzle)") }
        if let material { params.append("material=\(material)") }
        let query = params.isEmpty ? "" : "?\(params.joined(separator: "&"))"
        return try await apiClient.get("/api/job-queue\(query)")
    }

    // MARK: - Filament / Spool

    func setActiveSpool(
        printerId: UUID,
        spoolId: Int?,
        reviewedRowVersion: String
    ) async throws -> CommandResult {
        let body = SetActiveSpoolRequest(spoolId: spoolId)
        return try await apiClient.post(
            "/api/printers/\(printerId)/active-spool",
            body: body,
            headers: preconditionHeaders(reviewedRowVersion)
        )
    }

    /// Final server bookkeeping bind of a spool to a specific toolhead index
    /// (#711/#710 contract). This is the ONLY toolhead command that the offline
    /// queue may replay (F10-Q2, #790): it carries an idempotency key in the
    /// `Idempotency-Key` header so a replay after a transport-ambiguous first
    /// attempt applies exactly once inside the server's retention window. No
    /// physical filament/motion/temperature command is involved.
    func bindToolheadSpool(
        printerId: UUID,
        toolheadIndex: Int,
        request: ToolheadSpoolBindRequest,
        idempotencyKey: String
    ) async throws -> CommandResult {
        try await apiClient.put(
            "/api/printers/\(printerId)/toolheads/\(toolheadIndex)/spool",
            body: request,
            headers: ["Idempotency-Key": idempotencyKey]
        )
    }

    func listAvailableSpools(printerId: UUID) async throws -> [SpoolmanSpool] {
        try await apiClient.get("/api/printers/\(printerId)/spoolman/spools")
    }

    func loadFilament(printerId: UUID) async throws -> CommandResult {
        try await apiClient.post("/api/printers/\(printerId)/filament-load")
    }

    func unloadFilament(printerId: UUID) async throws -> CommandResult {
        let result = try await unloadFilament(printerId: printerId, toolheadIndex: nil)
        return CommandResult(success: result.success, message: result.message)
    }

    func unloadFilament(printerId: UUID, toolheadIndex: Int?) async throws -> FilamentUnloadResult {
        try Task.checkCancellation()
        if let toolheadIndex, toolheadIndex < 0 {
            throw PrinterControlError.invalidRequest("Toolhead index must be nonnegative.")
        }
        let query = toolheadIndex.map { "?toolheadIndex=\($0)" } ?? ""
        return try await apiClient.post("/api/printers/\(printerId)/filament-unload\(query)")
    }

    func changeFilament(printerId: UUID) async throws -> CommandResult {
        try await apiClient.post("/api/printers/\(printerId)/filament-change")
    }

    // MARK: - Capabilities

    /// Fetch fresh evidence, not a permanent printer-ID-only cache: IDs may
    /// repeat across registered servers and backend configuration can change.
    func getBackendCapabilities(printerId: UUID) async throws -> PrinterBackendCapabilities {
        try Task.checkCancellation()
        do {
            let wire: PrinterBackendCapabilitiesWireDto = try await apiClient.get(
                "/api/printers/\(printerId)/backend-capabilities"
            )
            try Task.checkCancellation()
            guard wire.printerId == printerId else { throw NetworkError.invalidResponse }
            return PrinterBackendCapabilities(wire: wire)
        } catch let error as NetworkError {
            switch error {
            case .notFound:
                return .fallback(for: .unknown)
            default:
                throw error
            }
        }
    }

    // MARK: - Temperature & Motion Controls

    func setTemperatures(printerId: UUID, hotend: Double?, bed: Double?) async throws {
        let body = SetTemperaturesRequest(hotend: hotend, bed: bed)
        let result: CommandResult = try await apiClient.post("/api/printers/\(printerId)/temps", body: body)
        try requireAccepted(result)
    }

    func turnOffHeaters(printerId: UUID) async throws {
        let result: CommandResult = try await apiClient.post("/api/printers/\(printerId)/heaters/off")
        try requireAccepted(result)
    }

    func setSensorValue(printerId: UUID, sensorId: String, quantity: SensorQuantity, value: Double) async throws -> CommandResult {
        try Task.checkCancellation()
        guard value.isFinite, quantity != .unknown,
              quantity != .enabled || value == 0 || value == 1 else {
            throw PrinterControlError.invalidRequest("Sensor value is not valid.")
        }
        let result: CommandResult = try await apiClient.post(
            "/api/printers/\(printerId)/sensors/\(Self.rfc3986Encode(sensorId))",
            body: SensorControlRequest(quantity: quantity.rawValue, value: value)
        )
        try requireAccepted(result)
        return result
    }

    func setFanSpeed(printerId: UUID, speedPercent: Int) async throws -> CommandResult {
        try Task.checkCancellation()
        guard (0...100).contains(speedPercent) else {
            throw PrinterControlError.invalidRequest("Fan speed must be between 0 and 100 percent.")
        }
        let result: CommandResult = try await apiClient.post(
            "/api/printers/\(printerId)/fan",
            body: FanSpeedRequest(speedPercent: speedPercent)
        )
        try requireAccepted(result)
        return result
    }

    func adjustZOffset(printerId: UUID, offsetMm: Double) async throws -> CommandResult {
        try Task.checkCancellation()
        guard offsetMm.isFinite, offsetMm != 0, (-0.2...0.2).contains(offsetMm) else {
            throw PrinterControlError.invalidRequest("Z-offset adjustment must be nonzero and within -0.2...0.2 mm.")
        }
        let result: CommandResult = try await apiClient.post(
            "/api/printers/\(printerId)/z-offset/adjust",
            body: ZOffsetAdjustmentRequest(offsetMm: offsetMm)
        )
        try requireAccepted(result)
        return result
    }

    func setRuntimeFactor(printerId: UUID, factor: RuntimeFactor, percent: Double) async throws -> CommandResult {
        try Task.checkCancellation()
        guard RuntimeFactor.isValidPercent(percent) else {
            throw PrinterControlError.invalidRequest(
                "\(factor.title) must be between 1 and 200 percent with at most two decimals."
            )
        }
        let result: CommandResult = try await apiClient.post(
            "/api/printers/\(printerId)/\(factor.pathComponent)",
            body: RuntimeFactorRequest(percent: percent)
        )
        try requireAccepted(result)
        return result
    }

    func home(printerId: UUID, axes: [String]) async throws {
        let selected = Set(axes.map { $0.uppercased() })
        guard selected == ["X", "Y", "Z"] || selected == ["X", "Y"] || selected == ["Z"] else {
            throw PrinterControlError.invalidRequest("Home supports All, XY or Z only.")
        }
        let path = PrinterService.homePath(forAxes: axes, printerId: printerId)
        let result: CommandResult = try await apiClient.directCommand(path)
        try requireAccepted(result)
    }

    func homeXY(printerId: UUID) async throws {
        try await home(printerId: printerId, axes: ["X", "Y"])
    }

    func homeZ(printerId: UUID) async throws {
        try await home(printerId: printerId, axes: ["Z"])
    }

    func move(printerId: UUID, axis: String, distanceMm: Double, feedrateMmMin: Int) async throws {
        let body = MovePrinterRequest(axis: axis, distanceMm: distanceMm, feedrateMmMin: feedrateMmMin)
        let result: CommandResult = try await apiClient.directCommand("/api/printers/\(printerId)/move", body: body)
        try requireAccepted(result)
    }

    func moveTo(printerId: UUID, x: Double?, y: Double?, z: Double?, feedrateMmMin: Int?) async throws -> CommandResult {
        try Task.checkCancellation()
        guard [x, y, z].contains(where: { $0 != nil }),
              [x, y, z].compactMap({ $0 }).allSatisfy(\.isFinite),
              feedrateMmMin.map({ $0 > 0 }) ?? true else {
            throw PrinterControlError.invalidRequest("Provide a finite coordinate and a positive feedrate.")
        }
        let body = MoveToPrinterRequest(x: x, y: y, z: z, f: feedrateMmMin)
        return try await apiClient.directCommand("/api/printers/\(printerId)/moveto", body: body)
    }

    func extrude(printerId: UUID, distanceMm: Double, feedrateMmPerMinute: Int) async throws -> CommandResult {
        try Task.checkCancellation()
        guard distanceMm.isFinite, distanceMm != 0, abs(distanceMm) <= 100,
              (1...6000).contains(feedrateMmPerMinute) else {
            throw PrinterControlError.invalidRequest("Extrusion requires a nonzero distance within -100...100 mm and feedrate 1...6000 mm/min.")
        }
        let body = ExtrudeFilamentRequest(distanceMm: distanceMm, feedrateMmPerMinute: feedrateMmPerMinute)
        return try await apiClient.post("/api/printers/\(printerId)/extrude", body: body)
    }

    func disableMotors(printerId: UUID) async throws -> CommandResult {
        try Task.checkCancellation()
        return try await apiClient.post("/api/printers/\(printerId)/disable-motors")
    }

    func saveZOffset(printerId: UUID, offsetMm: Double, saveToFirmware: Bool, reviewedRowVersion: String) async throws -> CommandResult {
        try Task.checkCancellation()
        guard offsetMm.isFinite, (-5...5).contains(offsetMm),
              !reviewedRowVersion.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              reviewedRowVersion != "*",
              !reviewedRowVersion.contains(where: { $0 == "\"" || $0.isNewline }) else {
            throw PrinterControlError.invalidRequest("A bounded offset and reviewed printer rowVersion are required.")
        }
        return try await apiClient.post(
            "/api/printers/\(printerId)/z-offset",
            body: ZOffsetSaveRequest(offsetMm: offsetMm, saveToFirmware: saveToFirmware),
            headers: preconditionHeaders(reviewedRowVersion)
        )
    }

    private func requireAccepted(_ result: CommandResult) throws {
        guard result.success else { throw PrinterControlError.rejected(result.message) }
    }

    /// Routes a home request to the correct backend endpoint based on the axes set.
    /// Backend exposes three distinct routes: `/home` (all), `/homexy`, `/homez` — no body.
    static func homePath(forAxes axes: [String], printerId: UUID) -> String {
        let set = Set(axes.map { $0.uppercased() })
        if set == ["X", "Y"] {
            return "/api/printers/\(printerId)/homexy"
        }
        if set == ["Z"] {
            return "/api/printers/\(printerId)/homez"
        }
        return "/api/printers/\(printerId)/home"
    }

    // MARK: - Fallback groups (issue #711, F6)

    func listFallbackGroups(printerId: UUID) async throws -> [FilamentFallbackGroup] {
        try await apiClient.get("/api/printers/\(printerId)/fallback-groups")
    }

    func getFallbackGroup(printerId: UUID, groupId: UUID) async throws -> FilamentFallbackGroup {
        try await apiClient.get("/api/printers/\(printerId)/fallback-groups/\(groupId)")
    }

    func createFallbackGroup(
        printerId: UUID,
        _ request: CreateFilamentFallbackGroupRequest
    ) async throws -> FilamentFallbackGroup {
        try await apiClient.post("/api/printers/\(printerId)/fallback-groups", body: request)
    }

    func updateFallbackGroup(
        printerId: UUID,
        groupId: UUID,
        _ request: UpdateFilamentFallbackGroupRequest
    ) async throws -> FilamentFallbackGroup {
        try await apiClient.put("/api/printers/\(printerId)/fallback-groups/\(groupId)", body: request)
    }

    func deleteFallbackGroup(printerId: UUID, groupId: UUID) async throws {
        try await apiClient.delete("/api/printers/\(printerId)/fallback-groups/\(groupId)")
    }

    func getAvailableFallback(
        printerId: UUID,
        sourceToolheadId: UUID,
        material: String
    ) async throws -> AvailableFallbackMember? {
        // Strict RFC 3986 encoding for `material`: only unreserved characters
        // (ALPHA / DIGIT / "-" / "." / "_" / "~") pass through. This is
        // deliberately narrower than `.urlQueryAllowed`, which leaves the
        // sub-delims (`&`, `=`, `+`, etc.) unescaped and lets a free-text
        // material like `PLA&x=1` inject a spurious query parameter or
        // `PLA+` decode to `PLA ` on the server. `sourceToolheadId` is a
        // UUID string composed entirely of unreserved characters, so it is
        // safe to interpolate directly.
        let encodedMaterial = Self.rfc3986Encode(material)
        let path = "/api/printers/\(printerId)/fallback-groups/available"
            + "?sourceToolheadId=\(sourceToolheadId.uuidString)"
            + "&material=\(encodedMaterial)"
        return try await apiClient.get(path) as AvailableFallbackMember?
    }

    /// RFC 3986 unreserved characters — the only characters that are safe
    /// unescaped in a URL query component. Any other character (including
    /// the sub-delimiters `& = + ? # / , ; :` and the space) is percent
    /// encoded.
    private static let rfc3986Unreserved: CharacterSet = {
        var set = CharacterSet()
        set.insert(charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZ")
        set.insert(charactersIn: "abcdefghijklmnopqrstuvwxyz")
        set.insert(charactersIn: "0123456789")
        set.insert(charactersIn: "-._~")
        return set
    }()

    /// Percent-encodes `value` for use as a URL query value under RFC 3986.
    /// The `addingPercentEncoding` call cannot fail for this allowed set
    /// (all UTF-8 byte sequences are representable), but if it ever did we
    /// fall back to a defensively double-escaped placeholder rather than
    /// emitting the raw value.
    private static func rfc3986Encode(_ value: String) -> String {
        value.addingPercentEncoding(withAllowedCharacters: rfc3986Unreserved)
            ?? value.unicodeScalars.reduce(into: "") { acc, scalar in
                if rfc3986Unreserved.contains(scalar) {
                    acc.append(Character(scalar))
                } else {
                    for byte in String(scalar).utf8 {
                        acc.append(String(format: "%%%02X", byte))
                    }
                }
            }
    }

    private func preconditionHeaders(_ rowVersion: String) -> [String: String] {
        ["If-Match": "\"\(rowVersion)\""]
    }
}

// MARK: - Request bodies

/// Encodes only non-nil fields per backend `TempTargets(double? Hotend, double? Bed)` contract.
struct SetTemperaturesRequest: Encodable {
    let hotend: Double?
    let bed: Double?

    enum CodingKeys: String, CodingKey {
        case hotend
        case bed
    }

    func encode(to encoder: Encoder) throws {
        var container = encoder.container(keyedBy: CodingKeys.self)
        if let hotend { try container.encode(hotend, forKey: .hotend) }
        if let bed { try container.encode(bed, forKey: .bed) }
    }
}

struct SensorControlRequest: Encodable, Sendable {
    let quantity: String
    let value: Double

    private enum CodingKeys: String, CodingKey { case quantity, value }

    func encode(to encoder: Encoder) throws {
        var container = encoder.container(keyedBy: CodingKeys.self)
        try container.encode(quantity, forKey: .quantity)
        if quantity == SensorQuantity.enabled.rawValue {
            try container.encode(value == 1, forKey: .value)
        } else {
            try container.encode(value, forKey: .value)
        }
    }
}

struct FanSpeedRequest: Encodable, Sendable {
    let speedPercent: Int
}

struct ZOffsetAdjustmentRequest: Encodable, Sendable {
    let offsetMm: Double
}

/// Encodes backend `RuntimeFactorRequest(double? Percent)` for speed and flow.
struct RuntimeFactorRequest: Encodable, Sendable {
    let percent: Double
}

/// Encodes a single-axis relative move into backend `MoveRequest(double? X, double? Y, double? Z, double? F)`.
/// Caller-supplied axis ("X"/"Y"/"Z") populates the matching field; others are omitted.
struct MovePrinterRequest: Encodable {
    let axis: String
    let distanceMm: Double
    let feedrateMmMin: Int

    enum CodingKeys: String, CodingKey {
        case x
        case y
        case z
        case f
    }

    func encode(to encoder: Encoder) throws {
        var container = encoder.container(keyedBy: CodingKeys.self)
        switch axis.uppercased() {
        case "X": try container.encode(distanceMm, forKey: .x)
        case "Y": try container.encode(distanceMm, forKey: .y)
        case "Z": try container.encode(distanceMm, forKey: .z)
        default: throw PrinterControlError.invalidRequest("Movement axis must be X, Y or Z.")
        }

        try container.encode(Double(feedrateMmMin), forKey: .f)
    }
}

struct MoveToPrinterRequest: Encodable, Sendable {
    let x: Double?
    let y: Double?
    let z: Double?
    let f: Int?
}

struct ExtrudeFilamentRequest: Encodable, Sendable {
    let distanceMm: Double
    let feedrateMmPerMinute: Int
}

struct ZOffsetSaveRequest: Encodable, Sendable {
    let offsetMm: Double
    let saveToFirmware: Bool
}

struct FilamentUnloadResult: Codable, Sendable {
    let success: Bool
    let message: String?
    let spoolId: Int?
    let material: String?
    let residualWeightG: Double?
}

enum PrinterControlError: LocalizedError, Sendable {
    case invalidRequest(String)
    case rejected(String?)

    var errorDescription: String? {
        switch self {
        case .invalidRequest(let message): message
        case .rejected(let message): message ?? "The printer rejected the command."
        }
    }
}
