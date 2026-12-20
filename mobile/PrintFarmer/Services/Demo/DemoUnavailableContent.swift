import Foundation

/// Empty and failed results the demo services can return so UI tests reach
/// every ContentUnavailableView state. UI tests pass a comma-separated list
/// after `--uitesting-unavailable-content`; demo mode never sets any.
enum DemoUnavailableContent: String, CaseIterable, Sendable {
    case jobsEmpty = "jobs-empty"
    case jobsFail = "jobs-fail"
    case jobDetailFail = "job-detail-fail"
    case notificationsEmpty = "notifications-empty"
    case notificationsFail = "notifications-fail"
    case spoolsEmpty = "spools-empty"
    case spoolsFail = "spools-fail"
    case materialsEmpty = "materials-empty"
    case materialsFail = "materials-fail"
    case filamentsEmpty = "filaments-empty"
    case printersFail = "printers-fail"
    case fleetAbsent = "fleet-absent"

    /// Whether UI tests asked the cold-offline shell for no cached fleet;
    /// always false outside DEBUG builds.
    static func absentFleet(in arguments: [String]) -> Bool {
        #if DEBUG
        facets(in: arguments).contains(.fleetAbsent)
        #else
        false
        #endif
    }
}

#if DEBUG
extension DemoUnavailableContent {
    static let launchArgument = "--uitesting-unavailable-content"

    static func facets(in arguments: [String]) -> Set<Self> {
        guard let index = arguments.firstIndex(of: launchArgument),
              arguments.indices.contains(index + 1) else { return [] }
        return Set(arguments[index + 1].split(separator: ",").compactMap { value in
            guard let facet = Self(rawValue: String(value)) else {
                assertionFailure("Unknown \(launchArgument) value: \(value)")
                return nil
            }
            return facet
        })
    }
}

extension ServiceContainer {
    /// Swaps in demo services that return the requested empty or failed
    /// results, and returns the same container.
    @discardableResult
    func installingUnavailableContent(_ facets: Set<DemoUnavailableContent>) -> ServiceContainer {
        guard !facets.isEmpty else { return self }
        jobService = DemoJobService(unavailableContent: facets)
        jobAnalyticsService = DemoJobAnalyticsService(unavailableContent: facets)
        notificationService = DemoNotificationService(unavailableContent: facets)
        spoolService = DemoSpoolService(unavailableContent: facets)
        if facets.contains(.printersFail) {
            printerService = DemoPrinterService(offlineError: DemoUnavailableContentError())
        }
        return self
    }
}
#endif

/// A server failure whose message wraps over several lines, so error states
/// are exercised with a realistic message rather than a one-line one.
struct DemoUnavailableContentError: LocalizedError, Sendable {
    var errorDescription: String? {
        "The server took too long to respond, so PrintFarmer couldn't load this data. "
            + "Check that the server is running and reachable from this device, then try again."
    }
}
