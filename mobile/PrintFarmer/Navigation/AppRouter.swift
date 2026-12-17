import Foundation
import SwiftUI

/// One farm-floor shell with independent stacks on iPhone and iPad.
@MainActor @Observable
final class AppRouter {
    static let selectedTabDefaultsKey = "app.selectedTab"

    struct FilamentSwapDeepLink: Equatable {
        let printerId: UUID
        let toolheadIndex: Int
        let jobId: UUID?
    }

    var selectedTab: AppTab {
        didSet {
            deferredRoute = nil
            tabSelectionRevision &+= 1
            userDefaults?.set(selectedTab.rawValue, forKey: Self.selectedTabDefaultsKey)
        }
    }
    private(set) var tabSelectionRevision = 0
    var printersPath = NavigationPath()
    var jobsPath = NavigationPath()
    var inventoryPath = NavigationPath()
    var notificationBadgeCount = 0
    var pendingReadyCount = 0
    var sidebarVisibility: NavigationSplitViewVisibility = .automatic
    var pendingNFCReadyPrinterId: UUID?
    var pendingSpoolHighlightId: Int?
    var pendingNeedsAttentionFilter = false
    var pendingFilamentSwap: FilamentSwapDeepLink?
    var pendingExternalScanRequestID: UUID?
    var isScanFlowDismissing = false
    var notificationRoutingError: String?
    private var tabSheets: Set<UUID> = []
    // The global Scan sheet covers every tab, but joining `tabSheets` would
    // also take the iPad shell out of its sidebar while scanning.
    private var presentedScanSheet: UUID?
    private var deferredRoute: (destination: DeepLinkDestination, capabilities: ResolvedSystemCapabilities, resetAllTabs: Bool)?
    var hasDeferredRoute: Bool { deferredRoute != nil }
    /// The Scan sheet still covers the tabs while it dismisses, and again when
    /// a queued retry presents it immediately after a result already routed.
    var isScanSheetCovering: Bool { presentedScanSheet != nil || isScanFlowDismissing }
    // History owns one barrier. A nested editor or an assignment awaiting
    // acknowledgement must release its own before History can auto-dismiss.
    var canDismissHistoryForRoute: Bool { hasDeferredRoute && tabSheets.count == 1 }
    private(set) var navigationEpoch = 0 {
        didSet {
            // Even a route parked behind a sheet supersedes a decelerating swipe.
            tabSelectionRevision &+= 1
            deferredRoute = nil
            pendingNFCReadyPrinterId = nil
            pendingSpoolHighlightId = nil
            pendingFilamentSwap = nil
        }
    }
    @ObservationIgnored private let userDefaults: UserDefaults?

    init(userDefaults: UserDefaults? = nil) {
        self.userDefaults = userDefaults
        selectedTab = Self.restoredTab(
            from: userDefaults?.string(forKey: Self.selectedTabDefaultsKey)
        )
    }

    static func restoredTab(from persistedRawValue: String?) -> AppTab {
        switch persistedRawValue {
        case "inventory", "scan": .filament
        case "jobs": .queue
        default: persistedRawValue.flatMap(AppTab.init(rawValue:)) ?? .farm
        }
    }

    func shouldUseSidebar(for width: UserInterfaceSizeClass?) -> Bool {
        width == .regular && tabSheets.isEmpty
    }

    func tabSheetPresented(_ id: UUID) {
        tabSheets.insert(id)
    }

    func tabSheetDismissed(_ id: UUID) {
        guard tabSheets.remove(id) != nil, tabSheets.isEmpty else { return }
        resumeDeferredRoute()
    }

    func scanSheetPresented(_ id: UUID) {
        presentedScanSheet = id
    }

    func scanSheetDismissed(_ id: UUID) {
        guard presentedScanSheet == id else { return }
        presentedScanSheet = nil
        if tabSheets.isEmpty { resumeDeferredRoute() }
    }

    /// A replaced shell can drop its Scan sheet without running `onDismiss`.
    func scanSheetHostAppeared(_ id: UUID) {
        guard let presentedScanSheet, presentedScanSheet != id else { return }
        scanSheetDismissed(presentedScanSheet)
    }

    func compactShellRemoved() {
        // Replacing the entire presentation host can skip its onDismiss.
        tabSheets.removeAll()
        resumeDeferredRoute()
    }

    private func resumeDeferredRoute() {
        guard let deferredRoute else { return }
        if deferredRoute.resetAllTabs {
            returnToFarmRoot()
            return
        }
        // Start a fresh epoch even for a link into the already selected tab.
        navigate(to: deferredRoute.destination, capabilities: deferredRoute.capabilities)
    }

    func returnToFarmRoot() {
        guard tabSheets.isEmpty else {
            navigationEpoch &+= 1
            deferredRoute = (.farm, .defaults, true)
            return
        }
        invalidatePendingNavigation()
        selectedTab = .farm
    }

    func navigate(to destination: DeepLinkDestination, capabilities: ResolvedSystemCapabilities) {
        navigationEpoch &+= 1
        // A retained tab's sheet outlives a tab switch, and the Scan sheet
        // covers every tab. Wait for the actual dismissal before loading a
        // destination behind either. A scanner-owned result is already
        // dismissing it, and a Scan request belongs to the open scanner.
        let behindScan = presentedScanSheet != nil && !isScanFlowDismissing && destination != .scan
        guard tabSheets.isEmpty, !behindScan else {
            deferredRoute = (destination, capabilities, false)
            return
        }
        let capturedEpoch = navigationEpoch
        switch destination {
        case .scan:
            prepareExternalScan(capabilities: capabilities)
        case .farm:
            selectedTab = .farm
            printersPath = NavigationPath()
        case .attentionItem:
            selectedTab = .farm
            printersPath = NavigationPath()
            pendingNeedsAttentionFilter = true
        case .spoolDetail(let id):
            selectedTab = .filament
            inventoryPath = NavigationPath()
            pendingSpoolHighlightId = id
        case .printerDetail(let id), .printerReady(let id):
            selectedTab = .farm
            printersPath = NavigationPath()
            if destination == .printerReady(id: id) { pendingNFCReadyPrinterId = id }
            pushPrinter(id, epoch: capturedEpoch)
        case .filamentSwap(let printerId, let toolheadIndex, let jobId):
            selectedTab = .farm
            printersPath = NavigationPath()
            pendingFilamentSwap = capabilities.guidedSwapEnabled
                ? FilamentSwapDeepLink(printerId: printerId, toolheadIndex: toolheadIndex, jobId: jobId)
                : nil
            pushPrinter(printerId, epoch: capturedEpoch)
        }
    }

    private func pushPrinter(_ id: UUID, epoch: Int) {
        Task { @MainActor in
            try? await Task.sleep(for: .milliseconds(50))
            guard epoch == navigationEpoch else { return }
            printersPath.append(AppDestination.printerDetail(id: id))
        }
    }

    func invalidatePendingNavigation() {
        navigationEpoch &+= 1
        tabSheets.removeAll()
        presentedScanSheet = nil
        printersPath = NavigationPath()
        jobsPath = NavigationPath()
        inventoryPath = NavigationPath()
        isScanFlowDismissing = false
        pendingNeedsAttentionFilter = false
        notificationRoutingError = nil
    }

    func reconcileCapabilities(_ capabilities: ResolvedSystemCapabilities) {
        deferredRoute?.capabilities = capabilities
        if !capabilities.guidedSwapEnabled { pendingFilamentSwap = nil }
    }

    func isAtRoot(_ tab: AppTab) -> Bool {
        switch tab {
        case .farm: printersPath.isEmpty
        case .queue: jobsPath.isEmpty
        case .filament: inventoryPath.isEmpty
        }
    }

    func resetAdaptiveShellSession() {
        invalidatePendingNavigation()
        selectedTab = .farm
    }

    func routeToFilamentSwap(printerID: UUID) {
        navigationEpoch &+= 1
        selectedTab = .farm
        printersPath = NavigationPath()
        printersPath.append(AppDestination.printerDetail(id: printerID))
    }

    func routeToJobQueue(capabilities: ResolvedSystemCapabilities) {
        selectedTab = .queue
        jobsPath = NavigationPath()
    }

    func resetToRoot(tab: AppTab) {
        switch tab {
        case .farm: printersPath = NavigationPath()
        case .queue: jobsPath = NavigationPath()
        case .filament: inventoryPath = NavigationPath()
        }
    }
}
