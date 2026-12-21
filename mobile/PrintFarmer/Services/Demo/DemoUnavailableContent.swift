import Foundation
import os
import UIKit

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
    case printersEmpty = "printers-empty"
    case printersRefreshFail = "printers-refresh-fail"
    case printersFail = "printers-fail"
    case printerDetailFail = "printer-detail-fail"
    case fleetAbsent = "fleet-absent"
    case fleetEmpty = "fleet-empty"

    /// The fleet the cold-offline shell's cached snapshot holds: nil for
    /// `fleet-absent` (nothing cached), none for `fleet-empty`, otherwise the
    /// demo fleet. Always the demo fleet outside DEBUG builds.
    static func cachedFleet(in arguments: [String]) -> [Printer]? {
        #if DEBUG
        let facets = facets(in: arguments)
        if facets.contains(.fleetAbsent) { return nil }
        return facets.contains(.fleetEmpty) ? [] : DemoData.printers
        #else
        DemoData.printers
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
        } else if facets.contains(.printersEmpty) {
            printerService = DemoPrinterService(printers: [])
        } else if facets.contains(.printersRefreshFail) {
            // The Farm loads live and empty; its refresh after the app returns
            // from the background fails.
            let backgrounded = BackgroundMark()
            printerService = DemoPrinterService(printers: []) {
                backgrounded.isSet ? DemoUnavailableContentError() : nil
            }
        } else if facets.contains(.printerDetailFail) {
            // The Farm is empty, so nothing is cached and a printer link's
            // detail shows its load error.
            printerService = DemoPrinterService(printers: [], detailError: DemoUnavailableContentError())
        }
        return self
    }
}

/// Becomes set once the app has entered the background.
private final class BackgroundMark: @unchecked Sendable {
    private let state = OSAllocatedUnfairLock(initialState: false)
    private var observer: NSObjectProtocol?

    init() {
        observer = NotificationCenter.default.addObserver(
            forName: UIApplication.didEnterBackgroundNotification, object: nil, queue: nil
        ) { [state] _ in state.withLock { $0 = true } }
    }

    var isSet: Bool { state.withLock { $0 } }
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
