import Foundation

// swiftlint:disable file_length
// MARK: - Enums

enum PrinterBackend: String, Codable, Sendable {
    case unknown = "Unknown"
    case moonraker = "Moonraker"
    case prusaLink = "PrusaLink"
    case sdcp = "SDCP"
    case octoPrint = "OctoPrint"
    case flashForge = "FlashForge"

    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        let str = (try? container.decode(String.self)) ?? ""
        self = Self(rawValue: str) ?? .unknown
    }
}

enum MotionType: String, Codable, Sendable {
    case cartesian = "Cartesian"
    case coreXY = "CoreXY"
    case delta = "Delta"
    case unknown = "Unknown"

    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        let str = (try? container.decode(String.self)) ?? ""
        self = Self(rawValue: str) ?? .unknown
    }
}

enum CameraAccessMode: String, Codable, Sendable {
    case unknown = "Unknown"
    case streamAndSnapshot = "StreamAndSnapshot"
    case snapshotOnly = "SnapshotOnly"
    case streamOnly = "StreamOnly"
    case unsupportedStream = "UnsupportedStream"

    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        let str = (try? container.decode(String.self)) ?? ""
        self = Self(rawValue: str) ?? .unknown
    }
}

enum CameraStreamFormat: String, Codable, Sendable {
    case unknown = "Unknown"
    case mjpeg = "Mjpeg"
    case webRtc = "WebRtc"
    case rtsp = "Rtsp"
    case unsupported = "Unsupported"

    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        let str = (try? container.decode(String.self)) ?? ""
        self = Self(rawValue: str) ?? .unknown
    }
}

enum CameraSnapshotStrategy: String, Codable, Sendable {
    case none = "None"
    case directUrl = "DirectUrl"
    case snapmakerU1MonitorJpeg = "SnapmakerU1MonitorJpeg"

    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        let str = (try? container.decode(String.self)) ?? ""
        self = Self(rawValue: str) ?? .none
    }
}

enum PrintJobStatus: String, Codable, Sendable {
    case queued = "Queued"
    case assigned = "Assigned"
    case starting = "Starting"
    case printing = "Printing"
    case paused = "Paused"
    case completed = "Completed"
    case failed = "Failed"
    case cancelled = "Cancelled"

    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        let str = (try? container.decode(String.self)) ?? ""
        self = Self(rawValue: str) ?? .queued
    }
}

enum PrintJobPriority: String, Codable, Sendable {
    case low = "Low"
    case normal = "Normal"
    case high = "High"
    case urgent = "Urgent"

    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        let str = (try? container.decode(String.self)) ?? ""
        self = Self(rawValue: str) ?? .normal
    }
}

enum AutoDispatchState: String, Codable, Sendable {
    case none = "None"
    case pendingReady = "PendingReady"
    case ready = "Ready"
    case dismissed = "Dismissed"

    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        let str = (try? container.decode(String.self)) ?? ""
        self = Self(rawValue: str) ?? .none
    }
}

enum NotificationType: String, Codable, Sendable {
    case jobStarted = "JobStarted"
    case jobCompleted = "JobCompleted"
    case jobFailed = "JobFailed"
    case jobPaused = "JobPaused"
    case jobResumed = "JobResumed"
    case queueAlert = "QueueAlert"
    case systemAlert = "SystemAlert"
    case bedClearRequired = "BedClearRequired"

    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        let rawValue = try container.decode(String.self)
        self = NotificationType(rawValue: rawValue) ?? .systemAlert
    }
}

enum NotificationFrequency: String, Codable, Sendable {
    case realTime = "RealTime"
    case hourly = "Hourly"
    case daily = "Daily"
    case weekly = "Weekly"
    case never = "Never"
}

// MARK: - Printer (decodes both CompletePrinterDto and PrinterDto from backend)

struct Printer: Codable, Identifiable, Sendable {
    let id: UUID
    let name: String
    let notes: String?

    // Catalog
    let manufacturerId: UUID?
    let manufacturerName: String?
    let modelId: UUID?
    let modelName: String?
    let motionType: MotionType?

    // Config (defaults provided for PrinterDto which omits some fields)
    let backend: PrinterBackend
    let apiKey: String?
    let originalServerUrl: String?
    let backendPort: Int
    let frontendPort: Int?
    let inMaintenance: Bool
    let isEnabled: Bool
    let rowVersion: String?
    let configurationRevision: Int64

    // Live status (from SignalR cache)
    var isOnline: Bool
    var state: String?
    var progress: Double?
    var currentLayer: Int?
    var totalLayers: Int?
    var fanSpeedPercent: Double?
    var liveZOffsetMm: Double?
    /// Observed runtime speed/flow overrides in percent; nil is unknown, never 100.
    var speedFactorPercent: Double?
    var flowFactorPercent: Double?
    var sensors: [PrinterSensor]
    var jobName: String?
    var fileName: String?
    var thumbnailUrl: String?
    var currentJobThumbnailUrl: String?
    var cameraStreamUrl: String?
    var cameraSnapshotUrl: String?
    var cameraAccessMode: CameraAccessMode
    var cameraStreamFormat: CameraStreamFormat
    var cameraSnapshotStrategy: CameraSnapshotStrategy

    // Telemetry
    var x: Double?
    var y: Double?
    var z: Double?
    var hotendTemp: Double?
    var activeExtruderId: String? = nil
    var bedTemp: Double?
    var hotendTarget: Double?
    var bedTarget: Double?
    var homedAxes: String?

    // Metadata
    var spoolInfo: PrinterSpoolInfo?
    let backendUrl: String?
    let frontendUrl: String?
    let location: LocationSummary?

    // Feature flags
    let obicoEnabled: Bool

    // CodingKeys — all property names match backend camelCase keys
    private enum CodingKeys: String, CodingKey {
        case id, name, notes
        case manufacturerId, manufacturerName, modelId, modelName, motionType
        case backend, apiKey, originalServerUrl, backendPort, frontendPort
        case inMaintenance, isEnabled, rowVersion, configurationRevision
        case isOnline, state, progress, currentLayer, totalLayers, fanSpeedPercent, liveZOffsetMm, sensors
        case speedFactorPercent, flowFactorPercent
        case jobName, fileName, thumbnailUrl, currentJobThumbnailUrl
        case cameraStreamUrl, cameraSnapshotUrl
        case cameraAccessMode, cameraStreamFormat, cameraSnapshotStrategy
        case x, y, z, hotendTemp, bedTemp, hotendTarget, bedTarget, homedAxes, activeExtruderId
        case spoolInfo, backendUrl, frontendUrl, location
        case obicoEnabled
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(UUID.self, forKey: .id)
        name = try c.decode(String.self, forKey: .name)
        notes = try c.decodeIfPresent(String.self, forKey: .notes)

        manufacturerId = try c.decodeIfPresent(UUID.self, forKey: .manufacturerId)
        manufacturerName = try c.decodeIfPresent(String.self, forKey: .manufacturerName)
        modelId = try c.decodeIfPresent(UUID.self, forKey: .modelId)
        modelName = try c.decodeIfPresent(String.self, forKey: .modelName)
        motionType = try c.decodeIfPresent(MotionType.self, forKey: .motionType)

        backend = try c.decodeIfPresent(PrinterBackend.self, forKey: .backend) ?? .unknown
        apiKey = try c.decodeIfPresent(String.self, forKey: .apiKey)
        originalServerUrl = try c.decodeIfPresent(String.self, forKey: .originalServerUrl)
        backendPort = try c.decodeIfPresent(Int.self, forKey: .backendPort) ?? 80
        frontendPort = try c.decodeIfPresent(Int.self, forKey: .frontendPort)
        inMaintenance = try c.decodeIfPresent(Bool.self, forKey: .inMaintenance) ?? false
        isEnabled = try c.decodeIfPresent(Bool.self, forKey: .isEnabled) ?? true
        rowVersion = try c.decodeIfPresent(String.self, forKey: .rowVersion)
        configurationRevision = try c.decodeIfPresent(
            Int64.self,
            forKey: .configurationRevision
        ) ?? 0

        isOnline = try c.decodeIfPresent(Bool.self, forKey: .isOnline) ?? false
        state = try c.decodeIfPresent(String.self, forKey: .state)
        // Backend contract: progress is 0–100 (percent). iOS internal scale is 0–1.0
        // (PrintProgressBar / SwiftUI ProgressView consumers). Clamp out-of-range backend
        // values to [0, 100] before normalizing so drift never produces UI > 100% or < 0%.
        // See PrinterProgressContractTests for the pin (issue #277).
        progress = try c.decodeIfPresent(Double.self, forKey: .progress)
            .map { min(max($0, 0), 100) / 100.0 }
        currentLayer = try c.decodeIfPresent(Int.self, forKey: .currentLayer)
        totalLayers = try c.decodeIfPresent(Int.self, forKey: .totalLayers)
        fanSpeedPercent = try c.decodeIfPresent(Double.self, forKey: .fanSpeedPercent)
        liveZOffsetMm = try c.decodeIfPresent(Double.self, forKey: .liveZOffsetMm)
        speedFactorPercent = try c.decodeIfPresent(Double.self, forKey: .speedFactorPercent)
        flowFactorPercent = try c.decodeIfPresent(Double.self, forKey: .flowFactorPercent)
        sensors = try c.decodeIfPresent([PrinterSensor].self, forKey: .sensors) ?? []
        jobName = try c.decodeIfPresent(String.self, forKey: .jobName)
        fileName = try c.decodeIfPresent(String.self, forKey: .fileName)
        thumbnailUrl = try c.decodeIfPresent(String.self, forKey: .thumbnailUrl)
        currentJobThumbnailUrl = try c.decodeIfPresent(String.self, forKey: .currentJobThumbnailUrl)
        cameraStreamUrl = try c.decodeIfPresent(String.self, forKey: .cameraStreamUrl)
        cameraSnapshotUrl = try c.decodeIfPresent(String.self, forKey: .cameraSnapshotUrl)
        cameraAccessMode = try c.decodeIfPresent(CameraAccessMode.self, forKey: .cameraAccessMode) ?? .unknown
        cameraStreamFormat = try c.decodeIfPresent(CameraStreamFormat.self, forKey: .cameraStreamFormat) ?? .unknown
        cameraSnapshotStrategy = try c.decodeIfPresent(CameraSnapshotStrategy.self, forKey: .cameraSnapshotStrategy) ?? .none

        x = try c.decodeIfPresent(Double.self, forKey: .x)
        y = try c.decodeIfPresent(Double.self, forKey: .y)
        z = try c.decodeIfPresent(Double.self, forKey: .z)
        hotendTemp = try c.decodeIfPresent(Double.self, forKey: .hotendTemp)
        activeExtruderId = try c.decodeIfPresent(String.self, forKey: .activeExtruderId)
        bedTemp = try c.decodeIfPresent(Double.self, forKey: .bedTemp)
        hotendTarget = try c.decodeIfPresent(Double.self, forKey: .hotendTarget)
        bedTarget = try c.decodeIfPresent(Double.self, forKey: .bedTarget)
        homedAxes = try c.decodeIfPresent(String.self, forKey: .homedAxes)

        spoolInfo = try c.decodeIfPresent(PrinterSpoolInfo.self, forKey: .spoolInfo)
        backendUrl = try c.decodeIfPresent(String.self, forKey: .backendUrl)
        frontendUrl = try c.decodeIfPresent(String.self, forKey: .frontendUrl)
        location = try c.decodeIfPresent(LocationSummary.self, forKey: .location)
        obicoEnabled = try c.decodeIfPresent(Bool.self, forKey: .obicoEnabled) ?? false
    }
}

// MARK: - Camera URL Contracts

struct PrinterCameraUrls: Codable, Identifiable, Sendable {
    let id: UUID
    let name: String
    let cameraStreamUrl: String?
    let cameraSnapshotUrl: String?
    let cameraAccessMode: CameraAccessMode
    let cameraStreamFormat: CameraStreamFormat
    let cameraSnapshotStrategy: CameraSnapshotStrategy

    private enum CodingKeys: String, CodingKey {
        case id, name
        case cameraStreamUrl, cameraSnapshotUrl
        case cameraAccessMode, cameraStreamFormat, cameraSnapshotStrategy
    }

    init(
        id: UUID,
        name: String,
        cameraStreamUrl: String?,
        cameraSnapshotUrl: String?,
        cameraAccessMode: CameraAccessMode = .unknown,
        cameraStreamFormat: CameraStreamFormat = .unknown,
        cameraSnapshotStrategy: CameraSnapshotStrategy = .none
    ) {
        self.id = id
        self.name = name
        self.cameraStreamUrl = cameraStreamUrl
        self.cameraSnapshotUrl = cameraSnapshotUrl
        self.cameraAccessMode = cameraAccessMode
        self.cameraStreamFormat = cameraStreamFormat
        self.cameraSnapshotStrategy = cameraSnapshotStrategy
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(UUID.self, forKey: .id)
        name = try c.decode(String.self, forKey: .name)
        cameraStreamUrl = try c.decodeIfPresent(String.self, forKey: .cameraStreamUrl)
        cameraSnapshotUrl = try c.decodeIfPresent(String.self, forKey: .cameraSnapshotUrl)
        cameraAccessMode = try c.decodeIfPresent(CameraAccessMode.self, forKey: .cameraAccessMode) ?? .unknown
        cameraStreamFormat = try c.decodeIfPresent(CameraStreamFormat.self, forKey: .cameraStreamFormat) ?? .unknown
        cameraSnapshotStrategy = try c.decodeIfPresent(CameraSnapshotStrategy.self, forKey: .cameraSnapshotStrategy) ?? .none
    }
}

struct PrinterCameraUrl: Codable, Sendable {
    let streamUrl: String?
    let snapshotUrl: String?
    let accessMode: CameraAccessMode
    let streamFormat: CameraStreamFormat
    let snapshotStrategy: CameraSnapshotStrategy

    private enum CodingKeys: String, CodingKey {
        case streamUrl, snapshotUrl, accessMode, streamFormat, snapshotStrategy
    }

    init(
        streamUrl: String?,
        snapshotUrl: String?,
        accessMode: CameraAccessMode = .unknown,
        streamFormat: CameraStreamFormat = .unknown,
        snapshotStrategy: CameraSnapshotStrategy = .none
    ) {
        self.streamUrl = streamUrl
        self.snapshotUrl = snapshotUrl
        self.accessMode = accessMode
        self.streamFormat = streamFormat
        self.snapshotStrategy = snapshotStrategy
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        streamUrl = try c.decodeIfPresent(String.self, forKey: .streamUrl)
        snapshotUrl = try c.decodeIfPresent(String.self, forKey: .snapshotUrl)
        accessMode = try c.decodeIfPresent(CameraAccessMode.self, forKey: .accessMode) ?? .unknown
        streamFormat = try c.decodeIfPresent(CameraStreamFormat.self, forKey: .streamFormat) ?? .unknown
        snapshotStrategy = try c.decodeIfPresent(CameraSnapshotStrategy.self, forKey: .snapshotStrategy) ?? .none
    }
}

struct PrinterSpoolInfo: Codable, Sendable {
    let hasActiveSpool: Bool
    let activeSpoolId: Int?
    let spoolName: String?
    let material: String?
    let colorHex: String?
    let filamentName: String?
    let vendor: String?
    let remainingWeightG: Double?
    let spoolInUse: Bool?

    init(
        hasActiveSpool: Bool,
        activeSpoolId: Int? = nil,
        spoolName: String? = nil,
        material: String? = nil,
        colorHex: String? = nil,
        filamentName: String? = nil,
        vendor: String? = nil,
        remainingWeightG: Double? = nil,
        spoolInUse: Bool? = nil
    ) {
        self.hasActiveSpool = hasActiveSpool
        self.activeSpoolId = activeSpoolId
        self.spoolName = spoolName
        self.material = material
        self.colorHex = colorHex
        self.filamentName = filamentName
        self.vendor = vendor
        self.remainingWeightG = remainingWeightG
        self.spoolInUse = spoolInUse
    }

    private enum CodingKeys: String, CodingKey {
        case hasActiveSpool, activeSpoolId, spoolName, material
        case colorHex, filamentName, vendor, remainingWeightG, spoolInUse
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        hasActiveSpool = try c.decodeIfPresent(Bool.self, forKey: .hasActiveSpool) ?? false
        activeSpoolId = try c.decodeIfPresent(Int.self, forKey: .activeSpoolId)
        spoolName = try c.decodeIfPresent(String.self, forKey: .spoolName)
        material = try c.decodeIfPresent(String.self, forKey: .material)
        colorHex = try c.decodeIfPresent(String.self, forKey: .colorHex)
        filamentName = try c.decodeIfPresent(String.self, forKey: .filamentName)
        vendor = try c.decodeIfPresent(String.self, forKey: .vendor)
        remainingWeightG = try c.decodeIfPresent(Double.self, forKey: .remainingWeightG)
        spoolInUse = try c.decodeIfPresent(Bool.self, forKey: .spoolInUse)
    }
}

// MARK: - Printer Status Detail (matches PrinterStatusDto)

struct PrinterStatusDetail: Codable, Sendable {
    var activeExtruderId: String? = nil
    var safetyTelemetry: PrinterSafetyTelemetryDto?
    var currentJobThumbnailUrl: String?
    let id: UUID
    let isOnline: Bool
    let state: String?
    /// Internal 0–1 scale, normalized from the backend's 0–100 percentage in `PrinterService`.
    var progress: Double?
    let currentLayer: Int?
    let totalLayers: Int?
    let fanSpeedPercent: Double?
    let liveZOffsetMm: Double?
    /// Observed runtime overrides in percent. Nil (absent or null) is unknown, never 100;
    /// readback may exceed the 1–200 write bounds and is never clamped.
    var speedFactorPercent: Double? = nil
    var flowFactorPercent: Double? = nil
    /// Nil when an older server omits `sensors`.
    var sensors: [PrinterSensor]?
    let jobName: String?
    let thumbnailUrl: String?
    let cameraStreamUrl: String?
    let cameraSnapshotUrl: String?
    let x: Double?
    let y: Double?
    let z: Double?
    var hotendTemp: Double?
    var bedTemp: Double?
    var hotendTarget: Double?
    var bedTarget: Double?
    // Compact axis homing string from backend, e.g. "xyz", "xy", "" or nil. Mirrors `Printer.homedAxes`.
    let homedAxes: String?
    let spoolInfo: PrinterSpoolInfo?
    let mmuStatus: MmuStatus?
    /// Seconds until the active print finishes, as computed by the backend
    /// (`PrinterStatusDto.PrintTimeLeftSeconds`). Surfaced for the Printer
    /// Detail v2 current-job ETA (issue #712) so the app never recomputes it.
    let printTimeLeftSeconds: Double?

    init(
        id: UUID,
        isOnline: Bool,
        state: String?,
        progress: Double?,
        currentLayer: Int? = nil,
        totalLayers: Int? = nil,
        fanSpeedPercent: Double? = nil,
        liveZOffsetMm: Double? = nil,
        speedFactorPercent: Double? = nil,
        flowFactorPercent: Double? = nil,
        sensors: [PrinterSensor]? = nil,
        jobName: String?,
        thumbnailUrl: String?,
        cameraStreamUrl: String?,
        cameraSnapshotUrl: String?,
        x: Double?,
        y: Double?,
        z: Double?,
        hotendTemp: Double?,
        bedTemp: Double?,
        hotendTarget: Double?,
        bedTarget: Double?,
        homedAxes: String? = nil,
        spoolInfo: PrinterSpoolInfo?,
        mmuStatus: MmuStatus?,
        printTimeLeftSeconds: Double? = nil,
        currentJobThumbnailUrl: String? = nil,
        activeExtruderId: String? = nil
    ) {
        self.id = id
        self.activeExtruderId = activeExtruderId
        self.isOnline = isOnline
        self.state = state
        self.progress = progress
        self.currentLayer = currentLayer
        self.totalLayers = totalLayers
        self.fanSpeedPercent = fanSpeedPercent
        self.liveZOffsetMm = liveZOffsetMm
        self.speedFactorPercent = speedFactorPercent
        self.flowFactorPercent = flowFactorPercent
        self.sensors = sensors
        self.jobName = jobName
        self.thumbnailUrl = thumbnailUrl
        self.cameraStreamUrl = cameraStreamUrl
        self.cameraSnapshotUrl = cameraSnapshotUrl
        self.x = x
        self.y = y
        self.z = z
        self.hotendTemp = hotendTemp
        self.bedTemp = bedTemp
        self.hotendTarget = hotendTarget
        self.bedTarget = bedTarget
        self.homedAxes = homedAxes
        self.spoolInfo = spoolInfo
        self.mmuStatus = mmuStatus
        self.printTimeLeftSeconds = printTimeLeftSeconds
        self.currentJobThumbnailUrl = currentJobThumbnailUrl
    }
}

// MARK: - MMU Status (matches MmuStatusDto)

struct MmuStatus: Codable, Sendable {
    let enabled: Bool
    let isHomed: Bool
    let activeTool: Int
    let activeGate: Int
    let filamentState: String?
    let action: String?
    let numGates: Int
    let hasBypass: Bool
    let endlessSpool: Bool
    let clogDetection: Bool
    let gates: [MmuGate]
    let mmuType: String
    let bypassMaterial: String?
    let bypassColor: String?
    let bypassFilamentName: String?

    private enum CodingKeys: String, CodingKey {
        case enabled, isHomed, activeTool, activeGate, filamentState, action
        case numGates, hasBypass, endlessSpool, clogDetection, gates, mmuType
        case bypassMaterial, bypassColor, bypassFilamentName
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        enabled = try c.decodeIfPresent(Bool.self, forKey: .enabled) ?? false
        isHomed = try c.decodeIfPresent(Bool.self, forKey: .isHomed) ?? false
        activeTool = try c.decodeIfPresent(Int.self, forKey: .activeTool) ?? -1
        activeGate = try c.decodeIfPresent(Int.self, forKey: .activeGate) ?? -1
        filamentState = try c.decodeIfPresent(String.self, forKey: .filamentState)
        action = try c.decodeIfPresent(String.self, forKey: .action)
        numGates = try c.decodeIfPresent(Int.self, forKey: .numGates) ?? 0
        hasBypass = try c.decodeIfPresent(Bool.self, forKey: .hasBypass) ?? false
        endlessSpool = try c.decodeIfPresent(Bool.self, forKey: .endlessSpool) ?? false
        clogDetection = try c.decodeIfPresent(Bool.self, forKey: .clogDetection) ?? false
        gates = try c.decodeIfPresent([MmuGate].self, forKey: .gates) ?? []
        mmuType = try c.decodeIfPresent(String.self, forKey: .mmuType) ?? "Unknown"
        bypassMaterial = try c.decodeIfPresent(String.self, forKey: .bypassMaterial)
        bypassColor = try c.decodeIfPresent(String.self, forKey: .bypassColor)
        bypassFilamentName = try c.decodeIfPresent(String.self, forKey: .bypassFilamentName)
    }
}

struct MmuGate: Codable, Sendable {
    let index: Int
    let status: Int
    let material: String?
    let color: String?
    let filamentName: String?
    let spoolId: Int
    let name: String?

    private enum CodingKeys: String, CodingKey {
        case index, status, material, color, filamentName, spoolId, name
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        index = try c.decodeIfPresent(Int.self, forKey: .index) ?? 0
        status = try c.decodeIfPresent(Int.self, forKey: .status) ?? 0
        material = try c.decodeIfPresent(String.self, forKey: .material)
        color = try c.decodeIfPresent(String.self, forKey: .color)
        filamentName = try c.decodeIfPresent(String.self, forKey: .filamentName)
        spoolId = try c.decodeIfPresent(Int.self, forKey: .spoolId) ?? -1
        name = try c.decodeIfPresent(String.self, forKey: .name)
    }
}

// MARK: - Print Job Status Info (matches PrintJobStatusDto)

struct PrintJobStatusInfo: Codable, Sendable {
    let state: String?
    let progress: Double?
    let jobName: String?
    let thumbnailUrl: String?
    let error: String?
}

// MARK: - Command Result (matches backend CommandResult)

struct CommandResult: Codable, Sendable {
    let success: Bool
    let message: String?
    let warningCode: String?
    let printerName: String?

    init(success: Bool, message: String?, warningCode: String? = nil, printerName: String? = nil) {
        self.success = success
        self.message = message
        self.warningCode = warningCode
        self.printerName = printerName
    }
}

// MARK: - Print Job (matches JobQueuePrintJobDto)

struct PrintJob: Codable, Identifiable, Sendable {
    let id: UUID
    let rowVersion: String?
    let dispatchStateRowVersion: String?
    var jobKind: String? = nil
    var calibrationProjectId: UUID? = nil
    var pinnedPrinterConfigRevision: Int64? = nil
    let status: PrintJobStatus?
    let priority: PrintJobPriority
    let queuePosition: Int
    let gcodeFileId: UUID?
    let gcodeFileName: String
    let assignedPrinterId: UUID?
    let assignedPrinterName: String?
    let createdAt: Date?
    let updatedAt: Date?
    let actualStartTime: Date?
    let actualEndTime: Date?
    let estimatedPrintTime: String?
    let actualPrintTime: String?
    let estimatedFilamentUsage: Double?
    let actualFilamentUsage: Double?
    let estimatedCost: Decimal?
    let actualCost: Decimal?
    let failureReason: String?
    let requiredNozzleDiameter: Double?
    let requiredMaterialType: String?
    let spoolmanFilamentId: Int?
    let filamentName: String?
    let filamentVendor: String?
    let filamentColor: String?
    let copies: Int
    let completedCopies: Int
    let remainingCopies: Int
    let projectFileId: UUID?
    let thumbnailUrl: String?
    /// Non-nil once `POST /api/parts-inventory/harvest/{jobId}` has been
    /// applied for this job (Dispute C, #714). Additive/optional so the
    /// existing `DemoJobService.swift` memberwise-init call site — outside
    /// this dispute's mobile-only file scope — needs no changes. Must be
    /// `var`, not `let`: a `let` with an initial value is never decoded by
    /// Swift's synthesized `Decodable` (silently stays at its default
    /// regardless of the JSON payload).
    var harvestedAt: Date? = nil
    var dispatchResult: DispatchAttemptResult? = nil

    var name: String { gcodeFileName }

    var isMultiCopy: Bool {
        copies > 1
    }
}

enum DispatchAttemptOutcome: String, Codable, Sendable {
    case accepted = "Accepted"
    case rejected = "Rejected"
    case failedBeforeStart = "FailedBeforeStart"
    case unknown = "Unknown"
    case inProgress = "InProgress"
    case operatorRecovered = "OperatorRecovered"
}

struct DispatchAttemptResult: Codable, Sendable {
    let attemptId: UUID?
    let attemptNumber: Int?
    let outcome: DispatchAttemptOutcome
    let errorCode: String?
    let errorDetail: String?
    let isRetryable: Bool
    let requiresReconciliation: Bool
    let jobRevision: String?
    let dispatchStateRevision: String?
}

struct DispatchJobResponse: Codable, Sendable {
    let id: String
    let rowVersion: String?
    let status: String
    let dispatchResult: DispatchAttemptResult?
}

enum JobDispatchResult: Sendable {
    case accepted(DispatchJobResponse)
    case reconciliation(DispatchJobResponse)
    case rejected(DispatchJobResponse)
}

// MARK: - Queue Overview (matches QueueOverviewDto)

struct QueueOverview: Codable, Identifiable, Sendable {
    let printerId: UUID
    let printerName: String
    let printerModel: String
    let modelAliases: [String]?
    let isAvailable: Bool
    let queuedJobsCount: Int
    let currentJobId: UUID?
    let currentJobName: String?
    let estimatedCompletionTime: Date?
    let nozzleDiameter: Double?
    let supportedMaterials: [String]?

    var id: UUID { printerId }
}

// MARK: - Queued Print Job Response (matches QueuedPrintJobWithFileMetaDto from analytics)

struct QueuedPrintJobResponse: Codable, Identifiable, Sendable {
    let job: QueuedJobInfo
    let gcodeFile: QueueGcodeFileMeta?
    let assignedPrinter: QueuePrinterMeta?
    let estimatedStartTime: Date?
    let estimatedCompletionTime: Date?

    var id: String { job.id }

    var displayName: String {
        let name = gcodeFile?.name ?? job.name
        guard job.copies > 1 else { return name }
        return "\(name) ×\(job.copies)"
    }
}

struct QueuedJobInfo: Codable, Identifiable, Sendable {
    let id: String
    var rowVersion: String? = nil
    let name: String
    let fileName: String?
    let assignedPrinterId: String?
    let printerName: String?
    let printerModel: String?
    let status: String
    let priority: PrintJobPriority
    let queuePosition: Int
    let estimatedPrintTimeSeconds: Int?
    let actualStartTimeUtc: Date?
    let actualEndTimeUtc: Date?
    let actualPrintTimeSeconds: Int?
    let failureReason: String?
    let createdAtUtc: Date
    let updatedAtUtc: Date?
    let thumbnailUrl: String?
    let filamentName: String?
    let filamentColor: String?
    let copies: Int
    let completedCopies: Int
    let remainingCopies: Int
    /// Non-nil once the job has been harvested (Dispute C, #714). Additive/
    /// optional so `DemoJobService.swift`'s memberwise-init call site —
    /// outside this dispute's mobile-only file scope — needs no changes.
    /// Must be `var`, not `let`: a `let` with an initial value is never
    /// decoded by Swift's synthesized `Decodable` (silently stays at its
    /// default regardless of the JSON payload).
    var harvestedAt: Date? = nil
    var jobKind: String? = nil
    var calibrationProjectId: String? = nil
    /// Dispatcher-derived printer compatibility (#3280). Present only for
    /// unassigned queued jobs. Optional `var` so older servers and the
    /// memberwise-init call sites keep working; UI is owned by #3262.
    var compatibility: PrinterCompatibilitySummary? = nil

    var jobStatus: PrintJobStatus? {
        PrintJobStatus(rawValue: status)
    }

    var jobUUID: UUID? {
        UUID(uuidString: id)
    }

    var isMultiCopy: Bool {
        copies > 1
    }

    var estimatedDuration: TimeInterval? {
        guard let seconds = estimatedPrintTimeSeconds else { return nil }
        return TimeInterval(seconds)
    }
}

// MARK: - Printer Compatibility Summary (matches PrinterCompatibilitySummaryDto, #3280)

/// Decode-only mirror. Every field is optional so a partial or older payload
/// never fails decoding of the surrounding queue row.
struct PrinterCompatibilitySummary: Codable, Sendable {
    let evaluatedPrinterCount: Int?
    let compatiblePrinterCount: Int?
    let readyPrinterCount: Int?
    let basis: PrinterCompatibilityBasis?
    let excludedBy: [PrinterCompatibilityExclusion]?
}

struct PrinterCompatibilityBasis: Codable, Sendable {
    let requiredMaterial: String?
    let requiredNozzleDiameter: Double?
    let requiresEnclosure: Bool?
    let requiresHardenedNozzle: Bool?
    let printerGroupId: String?
    let buildVolumeEnforced: Bool?
}

struct PrinterCompatibilityExclusion: Codable, Sendable {
    let constraint: String?
    let printerCount: Int?
}

struct QueuePrinterMeta: Codable, Sendable {
    let id: String
    let name: String
    let modelName: String
    let status: String
    let isOnline: Bool
}

struct QueueGcodeFileMeta: Codable, Sendable {
    let id: String
    let name: String
    let fileName: String
    let fileSizeBytes: Int?
    let materialType: String?
    let nozzleDiameter: Decimal?
    let estimatedPrintTimeSeconds: Int?
    let estimatedFilamentUsageGrams: Int?
    let thumbnailUrl: String?
}

// MARK: - Statistics Summary (matches StatisticsSummaryDto)

struct StatisticsSummary: Codable, Sendable {
    let totalJobs: Int
    let completedJobs: Int
    let failedJobs: Int
    let cancelledJobs: Int
    let successRate: Double
    let totalCost: Decimal
    let totalFilamentGrams: Double
    let totalPrintHours: Double

    private enum CodingKeys: String, CodingKey {
        case totalJobs, completedJobs, failedJobs, cancelledJobs
        case successRate, totalCost, totalFilamentGrams, totalPrintHours
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        totalJobs = try c.decodeIfPresent(Int.self, forKey: .totalJobs) ?? 0
        completedJobs = try c.decodeIfPresent(Int.self, forKey: .completedJobs) ?? 0
        failedJobs = try c.decodeIfPresent(Int.self, forKey: .failedJobs) ?? 0
        cancelledJobs = try c.decodeIfPresent(Int.self, forKey: .cancelledJobs) ?? 0
        successRate = try c.decodeIfPresent(Double.self, forKey: .successRate) ?? 0
        totalCost = try c.decodeIfPresent(Decimal.self, forKey: .totalCost) ?? 0
        totalFilamentGrams = try c.decodeIfPresent(Double.self, forKey: .totalFilamentGrams) ?? 0
        totalPrintHours = try c.decodeIfPresent(Double.self, forKey: .totalPrintHours) ?? 0
    }
}

// MARK: - App Notification (matches NotificationDto from backend)

struct AppNotification: Codable, Identifiable, Sendable {
    let id: String
    let userId: UUID
    let jobId: UUID?
    let type: NotificationType
    let subject: String
    let body: String
    let isRead: Bool
    let createdAt: Date
    let readAt: Date?
    let expiresAt: Date?
}

struct UnreadCountResponse: Codable, Sendable {
    let unreadCount: Int
}

// MARK: - Location

struct Location: Codable, Identifiable, Sendable {
    let id: UUID
    let name: String
    let description: String?
    let printerCount: Int
    let createdAt: Date
    let modifiedAt: Date
    let isActive: Bool
}

struct LocationSummary: Codable, Sendable {
    let id: UUID
    let name: String
    let description: String?
}

// MARK: - Auth (matches AuthenticationResult from backend)

struct LoginRequest: Codable, Sendable {
    let usernameOrEmail: String
    let password: String
    let rememberMe: Bool
}

struct AuthResponse: Codable, Sendable {
    let success: Bool
    let token: String?
    let expiresAt: Date?
    let user: UserDTO?
    let error: String?
}

struct UserDTO: Codable, Identifiable, Sendable {
    let id: UUID
    let username: String
    let email: String
    let firstName: String?
    let lastName: String?
    let isActive: Bool
    let emailConfirmed: Bool
    let lastLogin: Date?
    let createdAt: Date
    let roles: [String]
    let permissions: [String]
}
