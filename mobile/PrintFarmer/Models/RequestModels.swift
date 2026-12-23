import Foundation

struct AcknowledgeBedClearRequest: Encodable, Sendable {
    let printerId: UUID
    let expectedPrinterConfigRevision: Int64?
}

struct AcknowledgeBedClearResponse: Decodable, Sendable {
    let message: String?
    let jobETag: String?
    let dispatchStateETag: String?
    let error: String?
    let detail: String?
}

// MARK: - Printer Request DTOs

struct UpdatePrinterRequest: Codable, Sendable {
    var name: String?
    var serverUrl: String?
    var notes: String?
    var manufacturerId: UUID?
    var modelId: UUID?
    var backend: PrinterBackend?
    var apiKey: String?
    var username: String?
    var password: String?
    var cameraStreamUrl: String?
    var cameraSnapshotUrl: String?
    var backendPort: Int?
    var frontendPort: Int?
    var isEnabled: Bool?
}

// MARK: - Job Request DTOs

struct CreatePrintJobRequest: Codable, Sendable {
    let name: String
    let priority: PrintJobPriority
    let gcodeFileId: UUID
    let hotendTemperature: Double?
    let bedTemperature: Double?
    let spoolId: Int?
    let requiredCapabilities: [String]?
    let autoAssign: Bool
    let preferredPrinterIds: [UUID]?
    let excludedPrinterIds: [UUID]?
}

struct UpdatePrintJobRequest: Codable, Sendable {
    let name: String
    let priority: PrintJobPriority
    let hotendTemperature: Double?
    let bedTemperature: Double?
    let spoolId: Int?
    let requiredCapabilities: [String]?
    let autoAssign: Bool
    let preferredPrinterIds: [UUID]?
    let excludedPrinterIds: [UUID]?
}

struct CreateLocationRequest: Codable, Sendable {
    let name: String
    let description: String?
}

struct UpdateLocationRequest: Codable, Sendable {
    let name: String?
    let description: String?
}

// MARK: - Notification Request DTOs

struct MarkMultipleReadRequest: Codable, Sendable {
    let notificationIds: [String]

    enum CodingKeys: String, CodingKey {
        case notificationIds = "NotificationIds"
    }
}

// MARK: - API Response Wrappers

struct PaginatedResponse<T: Codable & Sendable>: Codable, Sendable {
    let items: [T]
    let totalCount: Int
    let page: Int
    let pageSize: Int
    let totalPages: Int
}

struct APIError: Codable, Sendable {
    let title: String?
    let status: Int?
    let detail: String?
    let errors: [String: [String]]?
    // Backend CommandResult returns "message" instead of "detail"
    let message: String?
    /// ProblemDetails extension used by the operator feature gate (#725).
    /// Populated with values such as `"featureDisabled"` when a gated
    /// endpoint (e.g. `/api/attention`) short-circuits with 404. Clients
    /// use this to distinguish a genuinely missing resource from an
    /// intentionally disabled feature and switch to the appropriate
    /// fallback UI.
    let code: String?
    /// Machine-readable outcome code on a backend `CommandResult` body, e.g.
    /// `backend_control_rejected` when the printer refused a control and nothing was applied.
    var errorCode: String? = nil

    static let backendControlRejectedCode = "backend_control_rejected"

    /// The backend refused the control before applying anything; distinct from
    /// ownership conflicts and from `backend_control_partially_applied`.
    var isBackendControlRejection: Bool { errorCode == Self.backendControlRejectedCode }

    var displayMessage: String? {
        [detail, message, title]
            .compactMap { $0 }
            .first { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
    }
}
