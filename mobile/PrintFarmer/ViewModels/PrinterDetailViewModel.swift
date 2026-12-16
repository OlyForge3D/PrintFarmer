import Foundation
import SwiftUI
import os

@MainActor @Observable
final class PrinterDetailViewModel {
    typealias CallbackEnqueuer = @Sendable (
        @escaping @MainActor @Sendable () async -> Void
    ) -> Void

    var printer: Printer?
    var nativeWebURL: URL? {
        guard let address = printer?.frontendUrl?.trimmingCharacters(in: .whitespacesAndNewlines),
              let components = URLComponents(string: address),
              let scheme = components.scheme?.lowercased(),
              scheme == "http" || scheme == "https",
              components.host?.isEmpty == false,
              components.user == nil, components.password == nil else { return nil }
        return components.url
    }

    private var detailSource: DetailSource = .none
    private var cameraMetadataDeferred = false
    var statusDetail: PrinterStatusDetail?
    var currentJob: PrintJobStatusInfo?
    var snapshotData: Data?
    var isLoadingSnapshot = false
    var showLivestream = false
    var isLoading = false
    var errorMessage: String?
    /// Whether any sibling action (bind/set/clear/eject spool,
    /// pause/resume/cancel/stop/emergencyStop, mark-ready, maintenance log)
    /// currently has an in-flight, uncancellable network request. Derived
    /// from `activeActionTokens` (issue #2522, Hicks review finding — same-
    /// service/same-epoch operation overlap), not a bare settable flag:
    /// without a per-operation identity, two GENUINELY CONCURRENT actions
    /// sharing the same service and lifecycle epoch (e.g. Emergency Stop
    /// dispatched while an ordinary filament action is still in flight — no
    /// deactivate/reconfigure between them at all, so `ActionAuthority`'s
    /// epoch/service-identity pair alone is IDENTICAL for both) are
    /// indistinguishable to a shared boolean, so whichever finishes FIRST
    /// would incorrectly clear it while the other is still genuinely
    /// running. Busy stays `true` until every token any in-flight operation
    /// is holding has been released, matching a true reference count rather
    /// than "whichever operation happens to complete first says so."
    var isPerformingAction: Bool { !activeActionTokens.isEmpty }
    /// Tokens for operations currently holding a share of `isPerformingAction`.
    /// Each sibling action inserts its own via `beginBusyToken()` and
    /// removes ONLY that token via `endBusyToken(_:)` when it completes,
    /// regardless of whether its own result/refresh authority
    /// (`hasActionAuthority`) still holds — removing your own token can
    /// never affect a sibling operation's separate token.
    private var activeActionTokens: Set<UUID> = []
    private(set) var printControls = PrintControlState<PrinterRunActionKind>()
    var showConfirmation = false
    var pendingAction: DestructiveAction?
    /// Combined, user-facing error text (issue #2522, Hicks review finding:
    /// a single shared `actionError` string let two concurrent sibling
    /// actions — e.g. a failing Emergency Stop and a concurrently in-flight
    /// eject — silently clobber each other's message depending on
    /// completion order, discarding whichever one finished FIRST regardless
    /// of which mattered more). Backed by `operationErrorMessages`/
    /// `operationErrorOrder`, keyed by a STABLE per-method
    /// `OperationErrorSource` (not the random per-invocation busy token): a
    /// FRESH invocation of the SAME method still replaces its OWN prior
    /// stale error (matching the original "clear at start" intent), while a
    /// DIFFERENT concurrently in-flight method's error is never touched.
    /// Every currently-recorded message is combined for display, so none is
    /// ever silently lost regardless of which operation completes first.
    var actionError: String? {
        get {
            let messages = operationErrorOrder.compactMap { operationErrorMessages[$0] }
            return messages.isEmpty ? nil : messages.joined(separator: "\n\n")
        }
        set {
            if let newValue {
                setOperationError(newValue, source: .untracked)
            } else {
                // Dismissing the alert (`Button("OK") { viewModel.actionError
                // = nil }`) acknowledges every currently-displayed message
                // at once.
                operationErrorMessages.removeAll()
                operationErrorOrder.removeAll()
            }
        }
    }
    /// Identifies which sibling action produced a given `actionError`
    /// entry. One case per METHOD (not per random per-invocation token), so
    /// a fresh call to the SAME method still clears/replaces only its own
    /// prior message.
    private enum OperationErrorSource: Hashable {
        case bindToolheadSpool
        case prepareReadyConfirmation
        case markPrinterReady
        case loadSpoolById
        case loadPhysicalFilament
        case unloadPhysicalFilament
        case ejectFilament
        case clearActiveSpoolAssignment
        case setActiveSpool
        case logMaintenanceCompletion
        case toggleMaintenance
        case runAction(PrinterRunActionKind)
        /// Any caller that assigns `actionError = "..."` directly rather
        /// than through one of the named sources above (there are none
        /// left in this file after this change, but external/preview code
        /// could still do so through the property's public setter).
        case untracked
    }
    /// Issue #2522, Hicks review finding: these two must NOT be
    /// `@ObservationIgnored`. `actionError`'s computed getter reads them
    /// directly, and SwiftUI's `.alert(isPresented: .constant(viewModel
    /// .actionError != nil))` depends on Observation tracking that read.
    /// Several call sites — `prepareReadyConfirmation()`,
    /// `markPrinterReady()`'s early-return guard, and `toggleMaintenance()`
    /// — mutate ONLY these two properties on their error path (no
    /// `activeActionTokens`/busy-token change happens alongside them, which
    /// is what masked this on every OTHER sibling action's error path: that
    /// property IS tracked, so its own mutation incidentally forced the
    /// same view body to re-evaluate and pick up the new `actionError`
    /// value too). Marking these `@ObservationIgnored` (an earlier revision
    /// did, copying the pattern from the OTHER, genuinely-internal epoch
    /// counters in this file that are never read by a UI-facing computed
    /// property) meant those three paths' alerts could silently fail to
    /// redraw at all.
    private var operationErrorMessages: [OperationErrorSource: String] = [:]
    private var operationErrorOrder: [OperationErrorSource] = []

    /// Records (or replaces) the error message for one sibling action.
    private func setOperationError(_ message: String, source: OperationErrorSource) {
        if operationErrorMessages[source] == nil {
            operationErrorOrder.append(source)
        }
        operationErrorMessages[source] = message
    }

    /// Clears ONLY this source's own message, leaving every other
    /// concurrently-recorded error untouched.
    private func clearOperationError(source: OperationErrorSource) {
        operationErrorMessages.removeValue(forKey: source)
        operationErrorOrder.removeAll { $0 == source }
    }
    var isViewActive = true {
        didSet {
            #if DEBUG
            UITestSheetLifecycleProbe.set("printer-active", value: isViewActive ? 2 : 1)
            if !isViewActive { UITestSheetLifecycleProbe.increment("printer-deactivations") }
            #endif
            // Monotonic action-lifecycle epoch (issue #2522, Hicks review
            // finding 24): bumped on EVERY activation-state transition, not
            // only deactivation. A boolean-only `isViewActive` check has an
            // ABA gap — an in-flight, uncancellable mutation (e.g.
            // `bindToolheadSpool`) captures `isViewActive == true`, the view
            // deactivates then REACTIVATES before the mutation's network
            // await resolves, and a check against the CURRENT `isViewActive`
            // alone would see `true` again and wrongly conclude its
            // authority is still current — even though a full
            // deactivate/reactivate cycle (a materially different session)
            // occurred in between. `actionLifecycleEpoch` closes this: it is
            // captured alongside `isViewActive` at the START of such a
            // mutation and compared again afterward, and once bumped it
            // never returns to its old value, so the ABA sequence is always
            // detected regardless of what `isViewActive` reads at the
            // moment the check runs.
            //
            // This transition deliberately does NOT touch
            // `activeActionTokens` (an earlier revision force-cleared the
            // busy flag here, which is exactly the shared-flag hazard the
            // token set now replaces): a token genuinely in flight when the
            // view deactivates is released by ITS OWN eventual completion,
            // not by this transition, so `isPerformingAction` correctly
            // stays `true` for as long as that underlying network request
            // is genuinely still outstanding — including across a
            // REACTIVATION, rather than being reset early only to have a
            // later, unrelated operation's completion (mis)read as owning
            // whatever the flag was reset to.
            guard oldValue != isViewActive else { return }
            actionLifecycleEpoch &+= 1
            if oldValue && !isViewActive {
                if printer != nil || !assignedQueue.isEmpty { queueNeedsRefresh = true }
                assignedQueueRequestID = nil
                printControls = PrintControlState()
                invalidateCanonicalLoad()
                invalidateReadyFlow()
                tearDownSignalR()
                invalidateSnapshotLifecycle()
            }

        }
    }
    var activeAlerts: [PredictiveAlert] = []
    var failureDetectionStatus: FailureDetectionPrinterStatus?

    // MARK: - F7 Printer Detail v2 (issue #712)
    /// F6 toolhead/slot roster for this printer (`GET /api/printers/{id}/details`).
    var toolheads: [Toolhead] = []
    private(set) var hasHeatedBed: Bool?
    /// Next jobs explicitly assigned to this printer (current + queued), capped
    /// downstream to three for the operator queue section.
    var assignedQueue: [QueuedPrintJobResponse] = []
    private(set) var queueNeedsRefresh = false
    /// Cumulative odometer reading for the maintenance section.
    var printerStatistics: PrinterMaintenanceStatistics?
    /// Upcoming/overdue maintenance tasks scoped to this printer.
    var upcomingMaintenance: [UpcomingMaintenanceTask] = []
    /// Recent job history (newest first) for the history tail.
    var history: [PrinterHistoryJob] = []

    // Dispatch-to flow state.
    var dispatchTargetJob: QueuedPrintJobResponse?
    var dispatchCandidates: [DispatchCandidate] = []
    var isLoadingCandidates = false
    var isDispatching = false
    var dispatchError: String?
    /// Set after a successful maintenance log so the view can surface a
    /// transient confirmation without color-only signalling.
    var lastLoggedMaintenanceTaskId: UUID?

    private let logger = Logger(subsystem: "com.printfarmer.ios", category: "PrinterDetail")

    enum DestructiveAction: Identifiable {
        case cancelPrint
        case emergencyStop

        var id: String {
            switch self {
            case .cancelPrint: "cancel"
            case .emergencyStop: "emergencyStop"
            }
        }

        var title: String {
            switch self {
            case .cancelPrint: "Cancel Print"
            case .emergencyStop: "Emergency Stop"
            }
        }

        var message: String {
            switch self {
            case .cancelPrint: "This will cancel the current print job. This action cannot be undone."
            case .emergencyStop: "This will immediately stop all printer operations. Use only in emergencies."
            }
        }
    }

    var showSpoolPicker = false
    private var lastSetSpoolInfo: PrinterSpoolInfo?
    var nfcScanError: String?
    var nfcScannedData: ScannedSpoolData?
    var showScannedDataSheet = false
    var pendingNFCTagLink: ScannedNFCTag?
    var nfcTagLinkData: ScannedSpoolData?
    var showNFCReadyConfirmation = false
    private(set) var reviewedReadyStatus: AutoDispatchStatus?
    let readyFollowUp = ReadyDispatchFollowUp()
    private var readyBaseline: ReadyDispatchFollowUp.Baseline?
    private var readyRequestID: UUID?
    // Unlike the visit's request, this obligation survives deactivation. A
    // pass started during submission or observation cannot discharge it.
    private var readyRefreshID: UUID?
    var readyAwaitingQueue: Bool { readyRefreshID != nil }
    var isSubmittingReady: Bool {
        guard let readyRefreshID else { return false }
        return activeActionTokens.contains(readyRefreshID)
    }
    var readyNeedsRefresh: Bool { readyAwaitingQueue && readyRequestID == nil && !isSubmittingReady }
    var readyBlocksStart: Bool { readyRequestID != nil || readyAwaitingQueue }
    @ObservationIgnored private var assignedQueueRequestID: UUID?

    private var nfcScanner: (any SpoolScannerProtocol)?
    private var autoDispatchService: (any AutoDispatchServiceProtocol)?
    private var signalRService: (any SignalRServiceProtocol)?
    @ObservationIgnored private var signalRSubscriptions: [SignalRSubscription] = []
    @ObservationIgnored private var signalRServiceIdentity: ObjectIdentifier?
    @ObservationIgnored private var signalRAuthorityEpoch: UInt64 = 0
    /// Issue #2522, Hicks review finding 24 — see `isViewActive`'s `didSet`
    /// and `configure(printerService:)` for where this is bumped, and
    /// `bindToolheadSpool` for the authority check that consumes it.
    @ObservationIgnored private(set) var actionLifecycleEpoch: UInt64 = 0
    @ObservationIgnored private var lastObservedConnectionState: SignalRConnectionState?
    @ObservationIgnored private let callbackEnqueuer: CallbackEnqueuer
    @ObservationIgnored private var canonicalLifecycleEpoch: UInt64 = 0
    @ObservationIgnored private var canonicalLoadToken: UUID?
    @ObservationIgnored private var canonicalLoadTask: Task<Void, Never>?
    @ObservationIgnored private var canonicalLoadRequested = false
    @ObservationIgnored private var canonicalPassHasRecoveryDemand = false
    @ObservationIgnored private var canonicalPendingRecoveryDemand = false
    @ObservationIgnored private var liveSensorUpdateRevision: UInt64 = 0
    @ObservationIgnored private var thermalsDuringLoad = ThermalUpdates()
    @ObservationIgnored private var liveConnectivityRevision: UInt64 = 0
    /// Bumped only by SignalR updates that actually report `state`; a nil-state
    /// update must never let cached or older state override a REST read (#3507).
    @ObservationIgnored private var liveStateRevision: UInt64 = 0
    @ObservationIgnored private let canonicalLoadWaiters = CanonicalLoadWaiterRegistry()
    @ObservationIgnored private let canonicalTaskTracker = CanonicalLoadTaskTracker()
    private var predictiveService: (any PredictiveServiceProtocol)?
    private var failureDetectionService: (any FailureDetectionServiceProtocol)?
    @ObservationIgnored private var snapshotPollingTask: Task<Void, Never>?
    @ObservationIgnored private var snapshotPollingGeneration: UInt64 = 0
    @ObservationIgnored private var snapshotLifecycleEpoch: UInt64 = 0
    @ObservationIgnored private var snapshotRequestToken: UUID?
    @ObservationIgnored private let snapshotTaskTracker = CanonicalLoadTaskTracker()
    private var isSnapshotPollingAllowed = true
    private let snapshotPollInterval: Duration
    private let snapshotErrorBackoffBaseSeconds: Int
    private let snapshotErrorBackoffMaxSeconds: Int

    let printerId: UUID
    private var printerService: (any PrinterServiceProtocol)?
    private var spoolService: (any SpoolServiceProtocol)?
    private(set) var filamentCommandCapabilities: PrinterBackendCapabilities?
    private(set) var filamentCommandCapabilitiesError: String?
    private var filamentCapabilitiesRequestID: UUID?
    private var jobService: (any JobServiceProtocol)?
    private var maintenanceService: (any MaintenanceServiceProtocol)?
    /// Injectable clock so absolute-ETA formatting is deterministic in tests.
    private let nowProvider: @Sendable () -> Date

    var cameraRotation: Int = 0

    enum CameraPreviewMode: Equatable {
        case none
        case directSnapshot
        case snapshotPolling
        case mjpegStream
        case unsupported
    }

    init(
        printerId: UUID,
        snapshotPollInterval: Duration = .seconds(5),
        snapshotErrorBackoffBaseSeconds: Int = 5,
        snapshotErrorBackoffMaxSeconds: Int = 30,
        now: @escaping @Sendable () -> Date = { Date() },
        callbackEnqueuer: @escaping CallbackEnqueuer = { operation in
            Task { @MainActor in await operation() }
        }
    ) {
        self.printerId = printerId
        self.snapshotPollInterval = snapshotPollInterval
        self.snapshotErrorBackoffBaseSeconds = snapshotErrorBackoffBaseSeconds
        self.snapshotErrorBackoffMaxSeconds = snapshotErrorBackoffMaxSeconds
        self.nowProvider = now
        self.callbackEnqueuer = callbackEnqueuer
        self.cameraRotation = UserDefaults.standard.integer(forKey: "cameraRotation-\(printerId.uuidString)")
    }

    deinit {
        canonicalLoadTask?.cancel()
        snapshotPollingTask?.cancel()
        canonicalLoadWaiters.completeAll()
    }

    func configure(
        printerService: any PrinterServiceProtocol,
        spoolService: (any SpoolServiceProtocol)? = nil
    ) {
        if !Self.identical(self.printerService, printerService) {
            pendingNFCTagLink = nil
            nfcTagLinkData = nil
            printControls = PrintControlState()
            if pendingAction != nil {
                pendingAction = nil
                showConfirmation = false
            }
            clearOperationError(source: .runAction(.emergencyStop))
            invalidateCanonicalLoad()
            invalidateSnapshotLifecycle()
            invalidateReadyFlow()
            filamentCommandCapabilities = nil
            filamentCommandCapabilitiesError = nil
            filamentCapabilitiesRequestID = nil
            // Issue #2522, Hicks review finding 24: a service replacement is
            // its own kind of lifecycle transition for the sibling action
            // authority below — an in-flight action against the OLD service
            // must not treat this reconfigured session as still its own.
            // Busy-state tracking itself (`activeActionTokens`) is
            // deliberately untouched here — see `isViewActive`'s `didSet`.
            actionLifecycleEpoch &+= 1
        }

        self.printerService = printerService
        self.spoolService = spoolService
    }

    func loadFilamentCommandCapabilities() async {
        guard isViewActive, let printer, let service = printerService else { return }
        let requestID = UUID()
        filamentCapabilitiesRequestID = requestID
        filamentCommandCapabilities = nil
        filamentCommandCapabilitiesError = nil
        let lifecycleEpoch = actionLifecycleEpoch
        let serviceIdentity = Self.identity(service)

        do {
            let capabilities = try await service.getBackendCapabilities(printerId: printer.id)
            guard isViewActive, actionLifecycleEpoch == lifecycleEpoch,
                  filamentCapabilitiesRequestID == requestID,
                  Self.identity(printerService) == serviceIdentity,
                  self.printer?.id == printer.id else {
                return
            }
            filamentCommandCapabilities = capabilities
        } catch {
            guard isViewActive, actionLifecycleEpoch == lifecycleEpoch,
                  filamentCapabilitiesRequestID == requestID,
                  Self.identity(printerService) == serviceIdentity else {
                return
            }
            filamentCommandCapabilitiesError = error.localizedDescription
        }
    }

    func adoptFilamentCommandCapabilities(
        _ capabilities: PrinterBackendCapabilities?,
        error: String? = nil
    ) {
        filamentCapabilitiesRequestID = UUID()
        filamentCommandCapabilities = capabilities
        filamentCommandCapabilitiesError = error
    }

    /// Guided-swap toolhead bind (issue #2522, Hicks review findings 20 and
    /// 24, Bishop review finding 25 — see `ActionAuthority` above for the
    /// shared implementation every sibling `printerService` action uses).
    ///
    /// Dispatched from an unstructured `.sheet` completion closure in
    /// `PrinterDetailView`, not a `.task` the view's `onDisappear` can rely
    /// on cancelling promptly — `activeTasks.forEach { $0.cancel() }` is
    /// cooperative and this method has an uncancellable network await in
    /// the middle of it.
    func bindToolheadSpool(_ spool: SpoolmanSpool, at toolheadIndex: Int, onAccepted: () -> Void = {}) async {
        guard !isShowingCachedPrinter else { return }
        guard isViewActive else { return }
        guard let printerService else {
            setOperationError("Printer service not available.", source: .bindToolheadSpool)
            return
        }
        let authority = beginActionAuthority(for: printerService)
        clearOperationError(source: .bindToolheadSpool)
        defer { endBusyToken(authority.busyToken) }
        do {
            let result = try await printerService.bindToolheadSpool(
                printerId: printerId,
                toolheadIndex: toolheadIndex,
                request: ToolheadSpoolBindRequest(spoolId: spool.id),
                idempotencyKey: UUID().uuidString
            )
            guard hasActionAuthority(authority) else { return }
            guard result.success else {
                setOperationError(result.message ?? "Spool assignment failed.", source: .bindToolheadSpool)
                return
            }
            onAccepted()
            await loadPrinter()
        } catch {
            guard hasActionAuthority(authority) else { return }
            setOperationError(error.localizedDescription, source: .bindToolheadSpool)
        }
    }

    /// Injects the job and maintenance services used by the F7 operator
    /// sections (queue/dispatch, odometer, history). Optional so existing
    /// call sites and previews that only need printer control keep working.
    func configureOperatorServices(
        jobService: any JobServiceProtocol,
        maintenanceService: any MaintenanceServiceProtocol
    ) {
        let jobsChanged = !Self.identical(self.jobService, jobService)
        if jobsChanged { invalidateReadyFlow() }
        let changed = jobsChanged || !Self.identical(self.maintenanceService, maintenanceService)
        if changed {
            invalidateCanonicalLoad()
        }
        self.jobService = jobService
        self.maintenanceService = maintenanceService
    }

    func configureNFCScanner(_ scanner: any SpoolScannerProtocol) {
        self.nfcScanner = scanner
    }

    func configureAutoDispatch(_ service: any AutoDispatchServiceProtocol) {
        if !Self.identical(autoDispatchService, service) { invalidateReadyFlow() }
        self.autoDispatchService = service
    }

    func configurePredictive(_ service: any PredictiveServiceProtocol) {
        if !Self.identical(predictiveService, service) {
            invalidateCanonicalLoad()
        }
        self.predictiveService = service
    }

    func configureFailureDetection(_ service: any FailureDetectionServiceProtocol) {
        if !Self.identical(failureDetectionService, service) {
            invalidateCanonicalLoad()
        }
        self.failureDetectionService = service
    }

    func configureSignalR(_ service: any SignalRServiceProtocol) {
        let serviceIdentity = ObjectIdentifier(service as AnyObject)
        if signalRServiceIdentity == serviceIdentity, !signalRSubscriptions.isEmpty {
            return
        }
        invalidateCanonicalLoad()
        tearDownSignalR()
        self.signalRService = service
        signalRAuthorityEpoch &+= 1
        let authorityEpoch = signalRAuthorityEpoch
        signalRServiceIdentity = serviceIdentity
        let enqueue = callbackEnqueuer
        signalRSubscriptions.append(service.onPrinterUpdated { [weak self] update in
            enqueue { [weak self] in
                guard let self,
                      self.hasSignalRAuthority(
                        epoch: authorityEpoch,
                        serviceIdentity: serviceIdentity
                      ),
                      update.id == self.printerId else {
                    return
                }
                self.applyLiveUpdate(update)
            }
        })
        // `camerasupdated` (#3684): linked cameras changed for this printer,
        // so reload canonical detail, which refetches camera metadata.
        signalRSubscriptions.append(service.onCamerasUpdated { [weak self] event in
            enqueue { [weak self] in
                guard let self,
                      self.hasSignalRAuthority(
                        epoch: authorityEpoch,
                        serviceIdentity: serviceIdentity
                      ),
                      event.printerId == self.printerId else {
                    return
                }
                self.requestCanonicalLoad()
            }
        })
        let connectionRegistration = service.onConnectionStateChanged { [weak self] state in
            enqueue { [weak self] in
                guard let self,
                      self.hasSignalRAuthority(
                        epoch: authorityEpoch,
                        serviceIdentity: serviceIdentity
                      ) else {
                    return
                }
                let previous = self.lastObservedConnectionState
                self.lastObservedConnectionState = state
                guard previous == .reconnecting, state == .connected else {
                    return
                }
                self.requestCanonicalLoad(isRecovery: true)
            }
        }
        lastObservedConnectionState = connectionRegistration.initial
        signalRSubscriptions.append(connectionRegistration.subscription)
    }

    private func tearDownSignalR() {
        signalRAuthorityEpoch &+= 1
        for subscription in signalRSubscriptions { subscription.cancel() }
        signalRSubscriptions.removeAll(keepingCapacity: true)
        signalRService = nil
        signalRServiceIdentity = nil
        lastObservedConnectionState = nil
    }

    private func hasSignalRAuthority(
        epoch: UInt64,
        serviceIdentity: ObjectIdentifier
    ) -> Bool {
        isViewActive
            && signalRAuthorityEpoch == epoch
            && signalRServiceIdentity == serviceIdentity
    }

    private func applyLiveUpdate(_ update: PrinterStatusUpdate) {
        guard isViewActive else { return }
        if canonicalLoadTask != nil { thermalsDuringLoad.record(update) }
        let completeThermals = printer?.backend == .moonraker && update.sensors != nil
        if update.sensors != nil {
            liveSensorUpdateRevision &+= 1
        }
        liveConnectivityRevision &+= 1
        if update.state != nil {
            liveStateRevision &+= 1
        }
        if var p = printer {
            let jobChanged = update.jobName != nil && update.jobName != p.jobName
            let stateEnded = update.state.map {
                !["printing", "starting", "paused"].contains($0.lowercased())
            } ?? false
            let currentJobThumbnail = stateEnded
                ? nil
                : update.currentJobThumbnailUrl ?? (jobChanged ? nil : p.currentJobThumbnailUrl)
            let cameraMetadataNowReachable = cameraMetadataDeferred && !p.isOnline && update.isOnline
            p.isOnline = update.isOnline
            if let s = update.state { p.state = s }
            // Backend sends progress as 0-100; normalize to 0-1.0 for SwiftUI
            if let prog = update.progress { p.progress = prog / 100.0 }
            p.currentLayer = update.currentLayer
            p.totalLayers = update.totalLayers
            if let name = update.jobName { p.jobName = name }
            if let fn = update.fileName { p.fileName = fn }
            if let thumb = update.thumbnailUrl { p.thumbnailUrl = thumb }
            // SignalR may omit this field on same-job updates, but a job change
            // or end must never leave the previous job's image attached.
            p.currentJobThumbnailUrl = currentJobThumbnail
            if let cam = update.cameraStreamUrl { p.cameraStreamUrl = cam }
            if completeThermals {
                // Moonraker sensor events carry a complete thermal snapshot; null clears stale values.
                p.activeExtruderId = update.activeExtruderId
                p.hotendTemp = update.hotendTemp
                p.bedTemp = update.bedTemp
                p.hotendTarget = update.hotendTarget
                p.bedTarget = update.bedTarget
            } else {
                if let hotend = update.hotendTemp { p.hotendTemp = hotend }
                if let bed = update.bedTemp { p.bedTemp = bed }
                if let ht = update.hotendTarget { p.hotendTarget = ht }
                if let bt = update.bedTarget { p.bedTarget = bt }
            }
            p.fanSpeedPercent = update.fanSpeedPercent
            p.liveZOffsetMm = update.liveZOffsetMm
            p.speedFactorPercent = update.speedFactorPercent
            p.flowFactorPercent = update.flowFactorPercent
            if let sensors = update.sensors { p.sensors = sensors }
            if let x = update.x { p.x = x }
            if let y = update.y { p.y = y }
            if let z = update.z { p.z = z }
            if let homed = update.homedAxes { p.homedAxes = homed }
            if let spool = update.spoolInfo { p.spoolInfo = spool }
            printer = p

            // Auto-toggle livestream based on printer state
            if let state = p.state?.lowercased() {
                let isPrinterActive = ["printing", "starting", "paused"].contains(state)
                if isPrinterActive && p.cameraStreamUrl != nil && !showLivestream {
                    showLivestream = true
                } else if !isPrinterActive && showLivestream {
                    showLivestream = false
                }
            }
            startSnapshotPollingIfNeeded()
            if cameraMetadataNowReachable {
                // The canonical pass skipped camera metadata while offline (#3507).
                cameraMetadataDeferred = false
                requestCanonicalLoad()
            }
        }

        let previousStatusDetail = statusDetail
        let statusIsActiveJob = update.state.map {
            ["printing", "starting", "paused"].contains($0.lowercased())
        }
        let statusJobChanged = update.jobName != nil
            && update.jobName != previousStatusDetail?.jobName
        let canRetainRemainingTime = statusIsActiveJob == true
            && update.jobName != nil
            && update.jobName == previousStatusDetail?.jobName
        let currentJobThumbnail = statusIsActiveJob == false
            ? nil
            : update.currentJobThumbnailUrl
                ?? (statusJobChanged ? nil : previousStatusDetail?.currentJobThumbnailUrl)

        statusDetail = PrinterStatusDetail(
            id: update.id,
            isOnline: update.isOnline,
            state: update.state ?? previousStatusDetail?.state,
            progress: update.progress.map { $0 / 100.0 } ?? previousStatusDetail?.progress,
            currentLayer: update.currentLayer,
            totalLayers: update.totalLayers,
            fanSpeedPercent: update.fanSpeedPercent,
            liveZOffsetMm: update.liveZOffsetMm,
            speedFactorPercent: update.speedFactorPercent,
            flowFactorPercent: update.flowFactorPercent,
            sensors: update.sensors ?? previousStatusDetail?.sensors,
            jobName: update.jobName ?? previousStatusDetail?.jobName,
            thumbnailUrl: update.thumbnailUrl ?? previousStatusDetail?.thumbnailUrl,
            cameraStreamUrl: update.cameraStreamUrl ?? previousStatusDetail?.cameraStreamUrl,
            cameraSnapshotUrl: previousStatusDetail?.cameraSnapshotUrl,
            x: update.x ?? previousStatusDetail?.x,
            y: update.y ?? previousStatusDetail?.y,
            z: update.z ?? previousStatusDetail?.z,
            hotendTemp: completeThermals ? update.hotendTemp : update.hotendTemp ?? previousStatusDetail?.hotendTemp,
            bedTemp: completeThermals ? update.bedTemp : update.bedTemp ?? previousStatusDetail?.bedTemp,
            hotendTarget: completeThermals ? update.hotendTarget : update.hotendTarget ?? previousStatusDetail?.hotendTarget,
            bedTarget: completeThermals ? update.bedTarget : update.bedTarget ?? previousStatusDetail?.bedTarget,
            homedAxes: update.homedAxes ?? previousStatusDetail?.homedAxes,
            spoolInfo: update.spoolInfo ?? previousStatusDetail?.spoolInfo,
            mmuStatus: update.mmuStatus ?? previousStatusDetail?.mmuStatus,
            printTimeLeftSeconds: canRetainRemainingTime
                ? previousStatusDetail?.printTimeLeftSeconds
                : nil,
            currentJobThumbnailUrl: currentJobThumbnail
        )
    }

    // MARK: - NFC Printer Tag Writing

    #if canImport(UIKit)
    func writeNFCPrinterTag() {
        guard !isShowingCachedPrinter else { return }
        guard isViewActive else { return }
        guard let printer else { return }
        guard let nfcService = nfcScanner as? NFCService else {
            nfcScanError = "NFC writing is not available on this device."
            return
        }
        Task {
            do {
                try await nfcService.writePrinterTag(printerId: printer.id, printerName: printer.name)
            } catch SpoolScanError.cancelled {
                // User cancelled — do nothing
            } catch {
                guard self.isViewActive else { return }
                self.nfcScanError = error.localizedDescription
            }
        }
    }
    #endif

    // MARK: - Mark Ready (NFC Deep Link)

    private func invalidateReadyFlow() {
        readyRequestID = nil
        dismissReadyConfirmation()
        readyFollowUp.reset()
    }

    func dismissReadyConfirmation() {
        readyBaseline = nil
        reviewedReadyStatus = nil
        showNFCReadyConfirmation = false
    }

    /// Only the same active visit may retry an unstaged intent. A server
    /// error is shown to the user and counts as handled.
    @discardableResult
    func prepareReadyConfirmation(isCurrent: () -> Bool = { true }) async -> Bool {
        guard !isShowingCachedPrinter else { return false }
        guard isViewActive, !Task.isCancelled, let autoDispatchService else { return false }
        guard !readyBlocksStart, reviewedReadyStatus == nil else { return true }
        let requestID = UUID()
        readyRequestID = requestID
        defer { if readyRequestID == requestID { readyRequestID = nil } }
        clearOperationError(source: .prepareReadyConfirmation)
        do {
            let status = try await autoDispatchService.getStatus(
                printerId: printerId
            )
            guard readyRequestID == requestID, !Task.isCancelled, !isShowingCachedPrinter, isCurrent() else { return false }
            guard status.printerId == printerId else { throw NetworkError.invalidResponse }
            // The dispatch status projects the occupying job ahead of any stored Ready state.
            if ["starting", "printing", "paused"].contains(status.state.lowercased()) {
                setOperationError(
                    "This printer has an active job. Wait until it ends before marking the printer ready.",
                    source: .prepareReadyConfirmation
                )
                return true
            }
            let baseline = try await ReadyDispatchFollowUp.baseline(for: status, using: jobService)
            guard readyRequestID == requestID, !Task.isCancelled, !isShowingCachedPrinter, isCurrent() else { return false }
            readyBaseline = baseline
            reviewedReadyStatus = status
            showNFCReadyConfirmation = true
        } catch {
            guard readyRequestID == requestID, !Task.isCancelled, isCurrent() else { return false }
            setOperationError(error.localizedDescription, source: .prepareReadyConfirmation)
        }
        return true
    }

    func markPrinterReady() async {
        guard !isShowingCachedPrinter, isViewActive, !Task.isCancelled, !readyBlocksStart else { return }
        guard let autoDispatchService, let reviewedReadyStatus, reviewedReadyStatus.printerId == printerId else {
            setOperationError("Refresh the auto-dispatch status before confirming.", source: .markPrinterReady)
            return
        }
        self.reviewedReadyStatus = nil
        let baseline = readyBaseline
        readyBaseline = nil
        guard !isDispatching, !isPerformingAction else {
            setOperationError("Wait for the current printer action to finish before confirming.", source: .markPrinterReady)
            return
        }
        let requestID = beginBusyToken()
        readyRequestID = requestID
        readyRefreshID = requestID
        assignedQueueRequestID = nil
        defer { if readyRequestID == requestID { readyRequestID = nil } }
        readyFollowUp.reset()
        clearOperationError(source: .markPrinterReady)
        let printerIdentity = Self.identity(printerService)
        let jobIdentity = Self.identity(jobService)
        let result: AutoDispatchReadyResult?
        do {
            defer { endBusyToken(requestID) }
            result = try await autoDispatchService.markReady(status: reviewedReadyStatus)
        } catch {
            if readyRequestID == requestID, !Task.isCancelled {
                setOperationError(error.localizedDescription, source: .markPrinterReady)
            }
            result = nil
        }
        guard let result, readyRequestID == requestID, !Task.isCancelled else {
            // A retained screen may have reappeared before the POST returned.
            // Refresh its reads without inheriting cancellation or replaying the command.
            if readyRefreshID == requestID, Self.identical(self.autoDispatchService, autoDispatchService),
               Self.identity(printerService) == printerIdentity, Self.identity(jobService) == jobIdentity {
                readyRequestID = nil
                requestCanonicalLoad(isRecovery: true)
            }
            return
        }
        if result.dispatchReconciliationPending {
            await readyFollowUp.observe(
                result, reviewed: reviewedReadyStatus, baseline: baseline, jobService: jobService
            )
            guard readyRequestID == requestID, !Task.isCancelled else { return }
        }
        readyRequestID = nil
        await loadPrinter()
    }

    // MARK: - Filament / Spool

    func loadFilament() {
        guard !isShowingCachedPrinter else { return }
        showSpoolPicker = true
    }

    func loadPhysicalFilament() async {
        guard !isShowingCachedPrinter else { return }
        clearOperationError(source: .loadPhysicalFilament)
        // Blocked commands are refused silently; the disabled button is the only signal (#3548).
        guard physicalFilamentCommandBlockedReason(for: .load) == nil,
              let printerService else { return }
        let authority = beginActionAuthority(for: printerService)
        defer { endBusyToken(authority.busyToken) }
        do {
            let result = try await printerService.loadFilament(printerId: printerId)
            guard hasActionAuthority(authority) else { return }
            guard result.success else {
                setOperationError(
                    result.message ?? "The printer did not accept the filament load command.",
                    source: .loadPhysicalFilament
                )
                return
            }
            await loadPrinter()
        } catch {
            guard hasActionAuthority(authority) else { return }
            setOperationError(error.localizedDescription, source: .loadPhysicalFilament)
        }
    }

    func unloadPhysicalFilament() async {
        guard !isShowingCachedPrinter else { return }
        clearOperationError(source: .unloadPhysicalFilament)
        // Blocked commands are refused silently; the disabled button is the only signal (#3548).
        guard physicalFilamentCommandBlockedReason(for: .unload) == nil,
              let printerService else { return }
        let authority = beginActionAuthority(for: printerService)
        defer { endBusyToken(authority.busyToken) }
        do {
            let result = try await printerService.unloadFilament(printerId: printerId)
            guard hasActionAuthority(authority) else { return }
            guard result.success else {
                setOperationError(
                    result.message ?? "The printer did not accept the filament unload command.",
                    source: .unloadPhysicalFilament
                )
                return
            }
            await loadPrinter()
        } catch {
            guard hasActionAuthority(authority) else { return }
            setOperationError(error.localizedDescription, source: .unloadPhysicalFilament)
        }
    }

    // MARK: - NFC Scan to Load

    func handleNFCScanToLoad() async -> Int? {
        guard !isShowingCachedPrinter, isViewActive else { return nil }
        guard let nfcScanner, nfcScanner.isAvailable else {
            nfcScanError = "NFC scanning is not available on this device."
            return nil
        }

        let epoch = actionLifecycleEpoch
        let result = await nfcScanner.scan()
        guard !Task.isCancelled, isViewActive, epoch == actionLifecycleEpoch else { return nil }
        switch result {
        case .printerId:
            nfcScanError = "This is a printer tag, not a filament spool."
        case .spoolId(let id):
            return id
        case .newSpoolData(let data):
            nfcScannedData = data
            showScannedDataSheet = true
        case .nfcTag(let tag):
            return await resolveNFCTagForLoad(tag)
        case .cancelled:
            break
        case .error(let error):
            nfcScanError = error.localizedDescription
        }
        return nil
    }

    private func resolveNFCTagForLoad(_ tag: ScannedNFCTag) async -> Int? {
        guard let spoolService else {
            nfcScanError = "Spool service not available"
            return nil
        }
        let epoch = actionLifecycleEpoch
        do {
            let response = try await spoolService.scanTag(
                uid: tag.uid,
                format: tag.openPrintTagPayload == nil ? nil : "openprinttag",
                payloadB64: tag.openPrintTagPayload?.base64EncodedString()
            )
            guard !Task.isCancelled, isViewActive, epoch == actionLifecycleEpoch else { return nil }
            if let spoolID = response.matchedSpoolId {
                return spoolID
            } else if let filament = response.filament {
                nfcScannedData = ScannedSpoolData(
                    material: filament.material,
                    colorHex: filament.colorHex,
                    vendor: filament.vendor,
                    weight: filament.weight,
                    diameter: filament.diameter,
                    temperature: filament.settingsExtruderTemp,
                    spoolmanId: nil,
                    filamentId: response.matchedFilamentId ?? filament.id
                )
                showScannedDataSheet = true
            } else if response.matchedFilamentId != nil {
                nfcScanError = "Spoolman matched this tag to a filament but returned no filament details."
            } else if let data = tag.openPrintTagPayload.flatMap(NFCTagParser.parseOpenPrintTag) {
                pendingNFCTagLink = tag
                nfcTagLinkData = data
            } else {
                switch tag.legacyContent {
                case .spoolId(let id):
                    return id
                case .newSpoolData(let data):
                    pendingNFCTagLink = tag
                    nfcTagLinkData = data
                case .printerId:
                    nfcScanError = "This is a printer tag, not a filament spool."
                case nil:
                    pendingNFCTagLink = tag
                    nfcTagLinkData = nil
                }
            }
        } catch {
            guard !Task.isCancelled, isViewActive, epoch == actionLifecycleEpoch else { return nil }
            nfcScanError = error.localizedDescription
        }
        return nil
    }

    func loadSpoolById(_ id: Int, onAccepted: () -> Void) async {
        guard isViewActive, !isShowingCachedPrinter else { return }
        guard let printerService else {
            setOperationError("Printer service not available.", source: .loadSpoolById)
            return
        }
        let authority = beginActionAuthority(for: printerService)
        clearOperationError(source: .loadSpoolById)
        defer { endBusyToken(authority.busyToken) }
        do {
            let rowVersion = try reviewedPrinterRowVersion()
            print("📡 loadSpoolById: printer=\(printerId) spool=\(id)")
            let result = try await printerService.setActiveSpool(
                printerId: printerId,
                spoolId: id,
                reviewedRowVersion: rowVersion
            )
            guard hasActionAuthority(authority) else { return }
            guard result.success else {
                setOperationError(result.message ?? "Spool assignment failed.", source: .loadSpoolById)
                return
            }
            onAccepted()
            print("✅ loadSpoolById: success")
            lastSetSpoolInfo = PrinterSpoolInfo(
                hasActiveSpool: true,
                activeSpoolId: id
            )
            await loadPrinter()
        } catch {
            guard hasActionAuthority(authority) else { return }
            print("❌ loadSpoolById failed: \(error)")
            setOperationError(error.localizedDescription, source: .loadSpoolById)
        }
    }

    /// Physical eject: clears the active-spool assignment, then physically
    /// unloads the filament — two SEPARATE network legs against
    /// `printerService`.
    ///
    /// Safety (Bishop review finding): once the FIRST leg
    /// (`setActiveSpool(spoolId: nil, ...)`) succeeds, the assignment is
    /// ALREADY cleared server-side. Gating the SECOND leg
    /// (`unloadFilament`) behind this call's RESULT/REFRESH authority — as
    /// an earlier revision did — could silently skip the physical unload
    /// if that authority was lost between the two legs (a deactivate/
    /// reactivate ABA cycle, or a service reconfigure, mid-flight),
    /// leaving a printer that is STILL PHYSICALLY LOADED with no assignment
    /// recorded for it — a materially worse, silent state than either leg
    /// failing outright. The physical unload therefore always dispatches
    /// against the CAPTURED `printerService` local (stable regardless of
    /// any later `configure(printerService:)` reassigning `self
    /// .printerService`), never gated by `hasActionAuthority`, and any
    /// failure of that leg is surfaced explicitly rather than swallowed —
    /// this call must never silently return once the assignment has
    /// already been cleared.
    func ejectFilament() async {
        guard !isShowingCachedPrinter else { return }
        guard isViewActive else { return }
        guard let printerService else { return }
        let authority = beginActionAuthority(for: printerService)
        let capturedEmergencyStopEpoch = emergencyStopEngagedEpoch
        clearOperationError(source: .ejectFilament)
        defer { endBusyToken(authority.busyToken) }
        do {
            _ = try await printerService.setActiveSpool(
                printerId: printerId,
                spoolId: nil,
                reviewedRowVersion: try reviewedPrinterRowVersion()
            )
            // Confirmed-cleared local override (issue #2522, Bishop review
            // finding — parity with `clearActiveSpoolAssignment()`'s own
            // Hicks review finding 14 fix). The assignment is ALREADY
            // cleared server-side the moment the call above succeeds, so
            // the local snapshot must be reconciled RIGHT HERE — before any
            // of the early returns below (Emergency Stop preemption, an
            // unload failure) and before `loadPrinter()`, which can itself
            // fail without touching `printer` at all. Without this, any of
            // those paths left the UI showing an assigned spool the server
            // no longer has recorded, exactly the same stale-resurrection
            // hazard finding 14 already fixed for the assignment-only
            // clear path.
            //
            // `lastSetSpoolInfo = nil` is UNCONDITIONAL — a later Bishop
            // review finding. It is this view model's own internal
            // optimistic-state cache, never written by a replacement
            // service and never reset by a refresh; a retired eject
            // clearing ONLY its own prior optimistic guess can never harm a
            // replacement session, because `effectiveSpoolInfo` always
            // prefers `printer?.spoolInfo` whenever THAT reports an active
            // spool. But leaving a STALE `lastSetSpoolInfo` behind is
            // actively harmful: if the replacement session's own refresh
            // later reports `hasActiveSpool: false`, `effectiveSpoolInfo`
            // falls through to `lastSetSpoolInfo ?? printer?.spoolInfo` and
            // would resurrect this retired eject's now-cleared spool.
            //
            // `printer.spoolInfo`'s mutation below stays GATED on
            // `hasActionAuthority` (a separate, earlier Hicks review
            // finding): if `configure(printerService:)` hot-swapped
            // mid-flight, a NEWER session may already have established its
            // OWN `printer.spoolInfo` truth (e.g. via its own
            // `loadPrinter()` or a live SignalR update) between this leg's
            // success and this point, and a retired eject targeting the OLD
            // service must not overwrite that — unlike `lastSetSpoolInfo`,
            // `printer` IS written by a replacement session, so clearing it
            // unconditionally here could genuinely clobber that session's
            // legitimate state. This is deliberately separate from the
            // physical unload leg below, which still dispatches
            // UNCONDITIONALLY regardless of authority (Bishop review
            // finding, separately): the physical operation must always
            // reach the printer once the assignment is already cleared, but
            // only the operation that still owns the current session may
            // touch the replacement-session-writable `printer` model.
            lastSetSpoolInfo = nil
            if hasActionAuthority(authority) {
                if var updatedPrinter = printer, updatedPrinter.spoolInfo?.hasActiveSpool == true {
                    updatedPrinter.spoolInfo = PrinterSpoolInfo(hasActiveSpool: false)
                    printer = updatedPrinter
                }
            }
            // Safety precedence (issue #2522, Vasquez review finding —
            // CRITICAL): Emergency Stop is an intentional safety override
            // and must be able to preempt this already-in-flight eject
            // BEFORE it sends the physical unload command — continuing to
            // command motor movement after an Emergency Stop has been
            // engaged is exactly the hazard that override exists to
            // prevent. This is deliberately a SEPARATE check from
            // `hasActionAuthority` below: ordinary lifecycle noise (view
            // deactivate/reactivate, a service reconfigure) must NOT skip
            // the physical unload (Bishop review finding — a real, distinct
            // hazard of its own), but Emergency Stop specifically must.
            guard !hasEmergencyStopEngagedSince(capturedEmergencyStopEpoch) else {
                setOperationError(
                    "Spool assignment cleared, but the physical unload was not sent because Emergency Stop was engaged.",
                    source: .ejectFilament
                )
                return
            }
            do {
                _ = try await printerService.unloadFilament(printerId: printerId)
            } catch {
                // The assignment clear above already succeeded. The
                // operator must know the printer may still be physically
                // loaded despite that, regardless of whether this call's
                // own result/refresh authority has since been lost.
                setOperationError(
                    "Spool assignment cleared, but the physical unload failed: \(error.localizedDescription)",
                    source: .ejectFilament
                )
                return
            }
            guard hasActionAuthority(authority) else { return }
            await loadPrinter()
        } catch {
            guard hasActionAuthority(authority) else { return }
            setOperationError(error.localizedDescription, source: .ejectFilament)
        }
    }

    /// Assignment-only clear (issue #2522 / #2519 integration contract).
    ///
    /// Unlike `ejectFilament()`, this clears ONLY the active-spool
    /// assignment via `setActiveSpool(spoolId: nil, ...)` and deliberately
    /// never dispatches the physical `unloadFilament()` POST. #2519's
    /// `PrinterFilamentAction.Kind.clearAssignment` — visible copy "Clear
    /// spool assignment" — is assignment-only by contract; it must never
    /// alias the combined eject flow, which stays reachable separately
    /// (accurately labeled "Eject Filament") for the physical operation.
    func clearActiveSpoolAssignment() async {
        guard !isShowingCachedPrinter else { return }
        guard isViewActive else { return }
        guard let printerService else { return }
        let authority = beginActionAuthority(for: printerService)
        clearOperationError(source: .clearActiveSpoolAssignment)
        defer { endBusyToken(authority.busyToken) }
        do {
            _ = try await printerService.setActiveSpool(
                printerId: printerId,
                spoolId: nil,
                reviewedRowVersion: try reviewedPrinterRowVersion()
            )
            guard hasActionAuthority(authority) else { return }
            lastSetSpoolInfo = nil
            // Confirmed-cleared local override (issue #2522, Hicks review
            // finding 14): `loadPrinter()` below can itself fail (network
            // hiccup) without touching `printer` at all, leaving the
            // PRE-clear snapshot's `spoolInfo.hasActiveSpool == true` in
            // place. `effectiveSpoolInfo` prioritizes `printer?.spoolInfo`
            // over `lastSetSpoolInfo` whenever it reports an active spool,
            // so clearing only `lastSetSpoolInfo` above cannot by itself
            // prevent a failed refresh from resurrecting the very
            // assignment the server just confirmed cleared. Mutate the
            // retained snapshot directly so the clear survives a refresh
            // failure; a SUCCESSFUL `loadPrinter()` below still overwrites
            // this with the server's own current truth.
            if var updatedPrinter = printer, updatedPrinter.spoolInfo?.hasActiveSpool == true {
                updatedPrinter.spoolInfo = PrinterSpoolInfo(hasActiveSpool: false)
                printer = updatedPrinter
            }
            await loadPrinter()
        } catch {
            guard hasActionAuthority(authority) else { return }
            setOperationError(error.localizedDescription, source: .clearActiveSpoolAssignment)
        }
    }

    func setActiveSpool(_ spool: SpoolmanSpool, onAccepted: () -> Void = {}) async {
        guard !isShowingCachedPrinter else { return }
        guard isViewActive else { return }
        showSpoolPicker = false
        guard let printerService else {
            setOperationError("Printer service not available.", source: .setActiveSpool)
            return
        }
        let authority = beginActionAuthority(for: printerService)
        clearOperationError(source: .setActiveSpool)
        defer { endBusyToken(authority.busyToken) }
        do {
            let rowVersion = try reviewedPrinterRowVersion()
            print("📡 setActiveSpool: printer=\(printerId) spool=\(spool.id)")
            let result = try await printerService.setActiveSpool(
                printerId: printerId,
                spoolId: spool.id,
                reviewedRowVersion: rowVersion
            )
            guard hasActionAuthority(authority) else { return }
            guard result.success else {
                setOperationError(result.message ?? "Spool assignment failed.", source: .setActiveSpool)
                return
            }
            onAccepted()
            print("✅ setActiveSpool: success")
            lastSetSpoolInfo = PrinterSpoolInfo(
                hasActiveSpool: true,
                activeSpoolId: spool.id,
                spoolName: spool.name,
                material: spool.material,
                colorHex: spool.colorHex,
                filamentName: spool.filamentName,
                vendor: spool.vendor,
                remainingWeightG: spool.remainingWeightG,
                spoolInUse: true
            )
            await loadPrinter()
        } catch {
            guard hasActionAuthority(authority) else { return }
            print("❌ setActiveSpool failed: \(error)")
            setOperationError(error.localizedDescription, source: .setActiveSpool)
        }
    }

    /// True while the page shows the farm list's last-known printer and no
    /// canonical detail has arrived yet (#3507). Every mutating entry point
    /// fails closed while this holds; the first canonical `get` (`.partial`)
    /// is authoritative printer data and lifts the gate.
    var isShowingCachedPrinter: Bool { detailSource == .cached }

    /// A canonical refresh failed while only the cached printer is shown, so
    /// the page is stale and read-only until a retry succeeds (#3507).
    var isCachedRefreshFailed: Bool { isShowingCachedPrinter && errorMessage != nil }

    /// Seeds the page from the farm list's last-known printer so the detail
    /// renders immediately instead of blocking on the canonical load (#3507).
    /// Ignored once any printer — cached or canonical — is already shown.
    func seedCachedPrinter(_ cached: Printer) {
        guard printer == nil, detailSource == .none, cached.id == printerId else { return }
        printer = cached
        detailSource = .cached
    }

    /// Drops an unconfirmed seed (e.g. the active server changed or the
    /// detail task was cancelled before canonical data arrived).
    func clearCachedPrinter() {
        guard detailSource == .cached else { return }
        printer = nil
        detailSource = .none
    }

    func refreshAfterTabReturn() {
        guard canLoadPrinter else { return }
        // The global Queue may have changed while this detail was offscreen.
        // Only a successful queue read can reauthorize the retained Start row.
        assignedQueueRequestID = nil
        queueNeedsRefresh = true
        requestCanonicalLoad(isRecovery: true)
    }

    func loadPrinter() async {
        guard canLoadPrinter else {
            if isViewActive, printerService == nil {
                errorMessage = "Printer service not available"
            }
            return
        }
        let waiter = beginCanonicalLoad()
        await waiter.wait()
    }

    private func beginCanonicalLoad() -> CanonicalLoadWaiter {
        let enqueue = callbackEnqueuer
        let waiter = canonicalLoadWaiters.registerWaiter { [weak self] in
            enqueue { [weak self] in
                self?.canonicalWaiterCancelled()
            }
        }
        requestCanonicalLoad()
        return waiter
    }

    private var canLoadPrinter: Bool {
        isViewActive && printerService != nil
    }

    private func requestCanonicalLoad(isRecovery: Bool = false) {
        guard canLoadPrinter else { return }
        canonicalLoadRequested = true
        if isRecovery {
            canonicalPendingRecoveryDemand = true
        }
        guard canonicalLoadTask == nil else { return }

        let token = UUID()
        canonicalLoadToken = token
        canonicalLoadRequested = false
        canonicalPassHasRecoveryDemand = canonicalPendingRecoveryDemand
        canonicalPendingRecoveryDemand = false
        isLoading = true
        errorMessage = nil
        let authority = makeCanonicalAuthority(token: token)
        startCanonicalPass(authority: authority)
    }

    private func startCanonicalPass(authority: CanonicalAuthority) {
        guard isCanonicalLoadCurrent(authority),
              let printerService else {
            return
        }
        stopSnapshotPolling()
        guard let snapshotAuthority = beginSnapshotRequest(
            using: printerService,
            pollGeneration: nil,
            publishesLoading: false
        ) else {
            return
        }
        thermalsDuringLoad = ThermalUpdates()
        let input = CanonicalLoadInput(
            printerId: printerId,
            printerService: printerService,
            jobService: jobService,
            maintenanceService: maintenanceService,
            predictiveService: predictiveService,
            failureDetectionService: failureDetectionService,
            statusDetail: statusDetail,
            currentJob: currentJob,
            snapshotData: snapshotData,
            activeAlerts: activeAlerts,
            failureDetectionStatus: failureDetectionStatus,
            assignedQueue: assignedQueue,
            printerStatistics: printerStatistics,
            upcomingMaintenance: upcomingMaintenance,
            history: history,
            cameraRotation: cameraRotation,
            logger: logger
        )
        let progress: CanonicalProgressSink = { [weak self] update in
            await self?.applyCanonicalProgress(update, authority: authority)
        }
        let taskTracker = canonicalTaskTracker
        taskTracker.taskStarted()
        canonicalLoadTask = Task { [weak self, taskTracker, input] in
            defer { taskTracker.taskFinished() }
            let result = await Self.loadCanonicalPrinter(input: input, progress: progress)
            self?.completeCanonicalPass(
                result,
                authority: authority,
                snapshotAuthority: snapshotAuthority
            )
        }
    }

    private func completeCanonicalPass(
        _ result: CanonicalLoadResult,
        authority: CanonicalAuthority,
        snapshotAuthority: SnapshotRequestAuthority
    ) {
        guard isCanonicalLoadCurrent(authority) else { return }
        if canonicalLoadRequested {
            canonicalLoadRequested = false
            canonicalPassHasRecoveryDemand = canonicalPendingRecoveryDemand
            canonicalPendingRecoveryDemand = false
            // The restarted pass issues fresh REST reads, so live updates seen
            // during the superseded pass are older than its results. Re-baseline
            // the live revisions; token, epoch and service identities are
            // unchanged because isCanonicalLoadCurrent just held.
            startCanonicalPass(authority: makeCanonicalAuthority(token: authority.token))
            return
        }

        var needsCameraFollowUp = false
        switch result {
        case .success(let snapshot):
            var preserved = preservingLiveSensorUpdates(
                in: snapshot,
                since: authority.liveSensorUpdateRevision
            )
            preserved = preservingLiveConnectivity(
                in: preserved,
                since: authority
            )
            // A live update saw the printer come online after this pass chose
            // to skip camera metadata; fetch it in a follow-up pass (#3507).
            if preserved.cameraMetadataDeferred && preserved.printer.isOnline {
                preserved.cameraMetadataDeferred = false
                needsCameraFollowUp = true
            }
            publish(
                preserved,
                includesAuthoritativeSnapshot: isSnapshotRequestCurrent(snapshotAuthority)
            )
            if let refreshID = authority.readyRefreshID, refreshID == readyRefreshID,
               preserved.printer.id == printerId, preserved.queueRefreshed {
                readyRefreshID = nil
            }
        case .failure(let error):
            errorMessage = error.localizedDescription
        case .superseded:
            break
        }
        finishCanonicalLoad(authority: authority)
        if needsCameraFollowUp {
            requestCanonicalLoad()
        }
    }

    /// SignalR connectivity that arrived during the pass is newer than the
    /// pass's REST reads, so the published snapshot keeps it (#3507).
    private func preservingLiveConnectivity(
        in snapshot: CanonicalSnapshot,
        since authority: CanonicalAuthority
    ) -> CanonicalSnapshot {
        var snapshot = snapshot
        applyLiveConnectivity(to: &snapshot.printer, since: authority)
        return snapshot
    }

    /// Copies only fields SignalR reported after `authority` started: `isOnline`
    /// on any update, `state` only when an update carried one. Never copies
    /// state that came from the cached seed or an older snapshot.
    private func applyLiveConnectivity(to target: inout Printer, since authority: CanonicalAuthority) {
        guard let live = printer else { return }
        if liveConnectivityRevision != authority.liveConnectivityRevision {
            target.isOnline = live.isOnline
        }
        if liveStateRevision != authority.liveStateRevision {
            target.state = live.state
        }
    }

    private func preservingLiveSensorUpdates(
        in snapshot: CanonicalSnapshot,
        since revision: UInt64
    ) -> CanonicalSnapshot {
        guard liveSensorUpdateRevision != revision,
              let liveSensors = printer?.sensors ?? statusDetail?.sensors else {
            return snapshot
        }

        var snapshot = snapshot
        snapshot.printer.sensors = liveSensors
        if var liveStatusDetail = snapshot.statusDetail {
            liveStatusDetail.sensors = liveSensors
            snapshot.statusDetail = liveStatusDetail
        }
        return snapshot
    }

    nonisolated private static func loadCanonicalPrinter(
        input: CanonicalLoadInput,
        progress: CanonicalProgressSink
    ) async -> CanonicalLoadResult {
        let loadedPrinter: Printer
        do {
            loadedPrinter = try await input.printerService.get(id: input.printerId)
        } catch {
            guard !Task.isCancelled else { return .superseded }
            return .failure(error)
        }
        guard !Task.isCancelled else { return .superseded }
        await progress(.printer(loadedPrinter))

        // #3507: an offline printer's camera endpoints only wait on backend
        // timeouts, so camera metadata is fetched up front only when online.
        let fetchesCameraEagerly = loadedPrinter.isOnline
        async let statusTask = fetchStatus(
            using: input.printerService,
            printerId: input.printerId,
            logger: input.logger,
            progress: progress
        )
        async let cameraTask = fetchCamera(
            using: input.printerService,
            printerId: input.printerId,
            logger: input.logger,
            enabled: fetchesCameraEagerly
        )
        async let currentJobTask = fetchCurrentJob(
            using: input.printerService,
            printerId: input.printerId,
            logger: input.logger,
            progress: progress
        )
        async let operatorTask = fetchOperatorSnapshot(
            printerId: input.printerId,
            printerService: input.printerService,
            jobService: input.jobService,
            maintenanceService: input.maintenanceService,
            logger: input.logger
        )
        let (statusResult, eagerCameraResult, jobResult, operatorSnapshot) = await (
            statusTask,
            cameraTask,
            currentJobTask,
            operatorTask
        )
        guard !Task.isCancelled else { return .superseded }

        var canonicalPrinter = loadedPrinter
        var loadedStatus = input.statusDetail
        if case .value(let detail) = statusResult {
            loadedStatus = detail
            canonicalPrinter = Self.applying(detail, to: canonicalPrinter)
        }
        var cameraResult = eagerCameraResult
        if !fetchesCameraEagerly && canonicalPrinter.isOnline {
            cameraResult = await fetchCamera(
                using: input.printerService,
                printerId: input.printerId,
                logger: input.logger,
                enabled: true
            )
            guard !Task.isCancelled else { return .superseded }
        }
        if case .value(let camera) = cameraResult {
            canonicalPrinter = Self.applying(camera, to: canonicalPrinter)
        }
        let cameraMetadataDeferred = !fetchesCameraEagerly && !canonicalPrinter.isOnline

        let previewMode = Self.cameraPreviewMode(for: canonicalPrinter)
        var loadedSnapshotData = input.snapshotData
        let shouldFetchSnapshot = canonicalPrinter.isOnline
            && (previewMode == .snapshotPolling
                || (previewMode == .directSnapshot && loadedSnapshotData == nil))
        if shouldFetchSnapshot {
            do {
                loadedSnapshotData = try await input.printerService.getSnapshot(id: input.printerId)
            } catch {
                guard !Task.isCancelled else { return .superseded }
                input.logger.warning("Failed to refresh snapshot: \(error.localizedDescription)")
            }
            guard !Task.isCancelled else { return .superseded }
        }

        var loadedFailureStatus = input.failureDetectionStatus
        var loadedAlerts = input.activeAlerts
        if canonicalPrinter.obicoEnabled && Self.isActivelyPrinting(canonicalPrinter) {
            async let failureTask = fetchFailureDetectionStatus(
                using: input.failureDetectionService,
                printerId: input.printerId,
                logger: input.logger
            )
            async let alertsTask = fetchActiveAlerts(
                using: input.predictiveService,
                printerId: input.printerId,
                logger: input.logger
            )
            let (failureResult, alertsResult) = await (failureTask, alertsTask)
            guard !Task.isCancelled else { return .superseded }
            if case .value(let status) = failureResult {
                loadedFailureStatus = status
            }
            if case .value(let alerts) = alertsResult {
                loadedAlerts = alerts
            }
        } else {
            loadedFailureStatus = nil
            loadedAlerts = []
        }

        return .success(
            CanonicalSnapshot(
                printer: canonicalPrinter,
                statusDetail: loadedStatus,
                currentJob: jobResult.value(or: input.currentJob),
                snapshotData: loadedSnapshotData,
                showLivestream: Self.isActivelyPrinting(canonicalPrinter)
                    && previewMode == .mjpegStream,
                activeAlerts: loadedAlerts,
                failureDetectionStatus: loadedFailureStatus,
                details: operatorSnapshot.details,
                assignedQueue: operatorSnapshot.assignedQueue ?? input.assignedQueue,
                queueRefreshed: operatorSnapshot.assignedQueue != nil,
                printerStatistics: operatorSnapshot.printerStatistics ?? input.printerStatistics,
                upcomingMaintenance: operatorSnapshot.upcomingMaintenance ?? input.upcomingMaintenance,
                history: operatorSnapshot.history ?? input.history,
                cameraRotation: input.cameraRotation,
                cameraMetadataDeferred: cameraMetadataDeferred
            )
        )
    }

    private func publish(
        _ snapshot: CanonicalSnapshot,
        includesAuthoritativeSnapshot: Bool
    ) {
        var merged = snapshot.printer
        thermalsDuringLoad.apply(to: &merged)
        printer = merged
        statusDetail = snapshot.statusDetail.map { thermalsDuringLoad.merging($0, backend: merged.backend) }
        currentJob = snapshot.currentJob
        if includesAuthoritativeSnapshot {
            snapshotData = snapshot.snapshotData
#if DEBUG
            if let snapshotData = snapshot.snapshotData {
                snapshotPublicationsForTesting.append(snapshotData)
            }
#endif
        }
        showLivestream = snapshot.showLivestream
        activeAlerts = snapshot.activeAlerts
        failureDetectionStatus = snapshot.failureDetectionStatus
        if let details = snapshot.details { applyPrinterDetails(details) }
        assignedQueue = snapshot.assignedQueue
        if snapshot.printer.id == printerId, snapshot.queueRefreshed { queueNeedsRefresh = false }
        printerStatistics = snapshot.printerStatistics
        upcomingMaintenance = snapshot.upcomingMaintenance
        history = snapshot.history
        cameraRotation = snapshot.cameraRotation
        cameraMetadataDeferred = snapshot.cameraMetadataDeferred
        detailSource = .canonical
        errorMessage = nil
        if includesAuthoritativeSnapshot {
            startSnapshotPollingIfNeeded()
        }
    }

    private func applyCanonicalProgress(
        _ update: CanonicalProgress,
        authority: CanonicalAuthority
    ) {
        // Partial results only fill the first render; refreshes of an
        // already-canonical page keep publishing atomically.
        guard isCanonicalLoadCurrent(authority) else { return }
        if case .printer(let loaded) = update, !loaded.isOnline {
            // Record the camera deferral as soon as the pass decides it, so a
            // live online transition mid-pass re-runs the load (#3507).
            cameraMetadataDeferred = true
        }
        guard detailSource != .canonical else { return }
        let liveSensorsChanged = liveSensorUpdateRevision != authority.liveSensorUpdateRevision
        switch update {
        case .printer(var loaded):
            if liveSensorsChanged, let liveSensors = printer?.sensors {
                loaded.sensors = liveSensors
            }
            applyLiveConnectivity(to: &loaded, since: authority)
            thermalsDuringLoad.apply(to: &loaded)
            printer = loaded
            detailSource = .partial
        case .status(var detail):
            guard detailSource == .partial, let current = printer else { return }
            if liveSensorsChanged {
                detail.sensors = current.sensors
            }
            detail = thermalsDuringLoad.merging(detail, backend: current.backend)
            var applied = Self.applying(detail, to: current)
            applyLiveConnectivity(to: &applied, since: authority)
            printer = applied
            statusDetail = detail
        case .currentJob(let job):
            guard detailSource == .partial else { return }
            currentJob = job
        }
    }

    private func finishCanonicalLoad(authority: CanonicalAuthority) {
        guard isCanonicalLoadCurrent(authority) else { return }
        canonicalLoadTask = nil
        canonicalLoadToken = nil
        canonicalLoadRequested = false
        canonicalPassHasRecoveryDemand = false
        canonicalPendingRecoveryDemand = false
        isLoading = false
        canonicalLoadWaiters.completeAll()
    }

    private func invalidateCanonicalLoad() {
        canonicalLifecycleEpoch &+= 1
        canonicalLoadTask?.cancel()
        canonicalLoadTask = nil
        canonicalLoadToken = nil
        canonicalLoadRequested = false
        canonicalPassHasRecoveryDemand = false
        canonicalPendingRecoveryDemand = false
        isLoading = false
        canonicalLoadWaiters.completeAll()
    }

    private func canonicalWaiterCancelled() {
        guard canonicalLoadWaiters.activeCount == 0,
              !canonicalPassHasRecoveryDemand,
              !canonicalPendingRecoveryDemand else {
            return
        }
        invalidateCanonicalLoad()
    }

    private func makeCanonicalAuthority(token: UUID) -> CanonicalAuthority {
        CanonicalAuthority(
            token: token,
            readyRefreshID: readyNeedsRefresh ? readyRefreshID : nil,
            lifecycleEpoch: canonicalLifecycleEpoch,
            liveSensorUpdateRevision: liveSensorUpdateRevision,
            liveConnectivityRevision: liveConnectivityRevision,
            liveStateRevision: liveStateRevision,
            printerServiceIdentity: Self.identity(printerService),
            jobServiceIdentity: Self.identity(jobService),
            maintenanceServiceIdentity: Self.identity(maintenanceService),
            predictiveServiceIdentity: Self.identity(predictiveService),
            failureDetectionServiceIdentity: Self.identity(failureDetectionService)
        )
    }

    private func isCanonicalLoadCurrent(_ authority: CanonicalAuthority) -> Bool {
        isViewActive
            && canonicalLoadToken == authority.token
            && canonicalLifecycleEpoch == authority.lifecycleEpoch
            && Self.identity(printerService) == authority.printerServiceIdentity
            && Self.identity(jobService) == authority.jobServiceIdentity
            && Self.identity(maintenanceService) == authority.maintenanceServiceIdentity
            && Self.identity(predictiveService) == authority.predictiveServiceIdentity
            && Self.identity(failureDetectionService) == authority.failureDetectionServiceIdentity
    }

    private static func identity<T>(_ value: T?) -> ObjectIdentifier? {
        value.map { ObjectIdentifier($0 as AnyObject) }
    }

    private static func identical<T>(_ lhs: T?, _ rhs: T?) -> Bool {
        identity(lhs) == identity(rhs)
    }

    // MARK: - Action authority (issue #2522, Hicks/Bishop review findings
    // 24/25, generalized to every sibling action, plus a subsequent Hicks
    // review finding: per-operation busy identity)
    //
    // Every action-dispatching method below shares THREE risks
    // `bindToolheadSpool` was hardened against, one at a time:
    //
    //   * ABA (finding 24): a boolean `isViewActive` check alone cannot
    //     distinguish "this call's original activation window is still
    //     current" from "the view deactivated and REACTIVATED — or
    //     `configure(printerService:)` ran again with an instance that
    //     happens to compare identical — before this call's uncancellable
    //     network await resolved". `actionLifecycleEpoch` (bumped on every
    //     activation-state transition and every service reconfiguration,
    //     and never returning to an old value) closes this for any caller
    //     that captures it before an await and compares it again after.
    //   * Operation-owned busy-state cleanup (finding 25): cleanup must run
    //     via `defer`, not a tail line a future added return path could
    //     bypass.
    //   * Per-operation busy identity (a later Hicks review round): epoch
    //     and service identity alone are IDENTICAL for two operations that
    //     are GENUINELY CONCURRENT against the same service with no
    //     lifecycle transition between them at all — e.g. Emergency Stop
    //     dispatched while an ordinary filament action is still in flight.
    //     A shared boolean busy flag cannot tell those two apart, so
    //     whichever finishes FIRST would incorrectly clear it while the
    //     other is still genuinely running. `activeActionTokens` (see
    //     `isPerformingAction` above) replaces the boolean with a
    //     reference count: each call gets its OWN token via
    //     `beginBusyToken()`, and releases ONLY that token via
    //     `endBusyToken(_:)` — UNCONDITIONALLY, regardless of
    //     `hasActionAuthority`, since removing your own entry from a set
    //     can never affect a sibling operation's separate entry.
    //
    // `ActionAuthority` and the functions below are the single, shared
    // implementation of that pattern so every sibling action states it
    // identically rather than re-deriving its own copy.
    private struct ActionAuthority {
        let busyToken: UUID
        let epoch: UInt64
        let serviceIdentity: ObjectIdentifier?
    }

    /// Begins tracking a new in-flight operation and captures the CURRENT
    /// action authority. Call once, before the first `await` a dispatching
    /// method performs; release the returned token via `endBusyToken(_:)`
    /// (typically in a `defer`) when the method exits, regardless of
    /// outcome.
    private func beginActionAuthority(for printerService: any PrinterServiceProtocol) -> ActionAuthority {
        ActionAuthority(
            busyToken: beginBusyToken(),
            epoch: actionLifecycleEpoch,
            serviceIdentity: Self.identity(printerService)
        )
    }

    /// Whether the CURRENT lifecycle state still matches a previously
    /// captured authority — i.e. whether the operation that captured it
    /// still owns the current session. This is RESULT/REFRESH authority
    /// only (whether `loadPrinter()`/`actionError` may still be applied);
    /// it does NOT gate busy-state cleanup — see `endBusyToken(_:)`.
    private func hasActionAuthority(_ authority: ActionAuthority) -> Bool {
        isViewActive
            && actionLifecycleEpoch == authority.epoch
            && Self.identity(printerService) == authority.serviceIdentity
    }

    /// Begins tracking one more in-flight operation for `isPerformingAction`
    /// purposes and returns the token this call must release when done.
    /// Every sibling action — including ones that dispatch through a
    /// service OTHER than `printerService` (`markPrinterReady`,
    /// `logMaintenanceCompletion`) — shares this SAME reference count, so
    /// an Emergency Stop and an unrelated mark-ready/maintenance-log call
    /// overlapping in flight are equally protected from clobbering each
    /// other's busy state.
    private func beginBusyToken() -> UUID {
        let token = UUID()
        activeActionTokens.insert(token)
        return token
    }

    /// Releases exactly one token. Safe to call unconditionally — removing
    /// your own token from the set can never affect a DIFFERENT token a
    /// sibling operation is still holding, so no authority check is needed
    /// here (contrast `hasActionAuthority`, which gates a different
    /// concern).
    private func endBusyToken(_ token: UUID) {
        activeActionTokens.remove(token)
    }

    // MARK: - Emergency Stop safety precedence (issue #2522, Vasquez review
    // finding — CRITICAL)
    //
    // Distinct from `actionLifecycleEpoch`: that one is about SESSION
    // identity (view lifecycle transitions / service reconfiguration) and
    // gates RESULT/REFRESH authority for a retired session, but must NOT by
    // itself prevent an already-in-flight multi-step physical mutation
    // (`ejectFilament`'s second, physical-unload leg) from completing —
    // Bishop's review separately established that silently skipping a
    // physical unload after its assignment-clear leg already succeeded is
    // its own real safety hazard. Emergency Stop is different: it is an
    // INTENTIONAL safety override that MUST be able to preempt any other
    // in-flight action's continuation to its next physical step, so it
    // gets its own, dedicated, monotonic signal rather than overloading
    // the general lifecycle epoch (which would conflate "ordinary
    // lifecycle noise" with "Emergency Stop was just engaged" and make the
    // two findings impossible to satisfy simultaneously with one epoch).
    @ObservationIgnored private var emergencyStopEngagedEpoch: UInt64 = 0

    /// Bumped the moment Emergency Stop is confirmed — synchronously,
    /// before its own network dispatch even starts — so any OTHER
    /// concurrently in-flight multi-step action can observe it as early as
    /// possible.
    private func engageEmergencyStopSafetyOverride() {
        emergencyStopEngagedEpoch &+= 1
    }

    /// Whether Emergency Stop has been engaged since a multi-step action
    /// captured `emergencyStopEngagedEpoch` at its own start. A multi-step
    /// action must check this before dispatching its NEXT physical step.
    private func hasEmergencyStopEngagedSince(_ capturedEpoch: UInt64) -> Bool {
        emergencyStopEngagedEpoch != capturedEpoch
    }

#if DEBUG
    /// Issue #2522, Vasquez review finding: exposes
    /// `engageEmergencyStopSafetyOverride()` for tests that need to
    /// simulate Emergency Stop firing at an EXACT point mid-flight (e.g.
    /// between `ejectFilament`'s two legs) without driving the full
    /// `requestEmergencyStop()`/`confirmAction()` round trip.
    func engageEmergencyStopSafetyOverrideForTesting() {
        engageEmergencyStopSafetyOverride()
    }

    func beginCanonicalLoadForTesting() -> CanonicalLoadWaiter? {
        guard canLoadPrinter else { return nil }
        return beginCanonicalLoad()
    }

    var canonicalWaiterCountForTesting: Int {
        canonicalLoadWaiters.activeCount
    }

    func waitForCanonicalWaiterCount(_ count: Int) async {
        await canonicalLoadWaiters.waitForActiveCount(count)
    }

    private(set) var snapshotPublicationsForTesting: [Data] = []

    func waitForSnapshotRequestsToBecomeIdle() async {
        await snapshotTaskTracker.waitForIdle()
    }

    func waitForCanonicalLoadToBecomeIdle() async {
        await canonicalTaskTracker.waitForIdle()
    }

    var hasPendingCanonicalLoadForTesting: Bool {
        canonicalLoadRequested
    }

    func waitForSupersededCanonicalLoads() async {
        await canonicalTaskTracker.waitForIdle()
    }
#endif

    nonisolated private static func fetchStatus(
        using service: any PrinterServiceProtocol,
        printerId: UUID,
        logger: Logger,
        progress: CanonicalProgressSink
    ) async -> CanonicalValue<PrinterStatusDetail> {
        do {
            let detail = try await service.getStatus(id: printerId)
            guard !Task.isCancelled else { return .unavailable }
            await progress(.status(detail))
            return .value(detail)
        } catch {
            logger.warning("Failed to load printer status: \(error.localizedDescription)")
            return .unavailable
        }
    }

    nonisolated private static func fetchCamera(
        using service: any PrinterServiceProtocol,
        printerId: UUID,
        logger: Logger,
        enabled: Bool
    ) async -> CanonicalValue<PrinterCameraUrl> {
        guard enabled else { return .unavailable }
        do {
            return .value(try await service.getCameraUrl(id: printerId))
        } catch {
            logger.warning("Failed to load camera URL metadata: \(error.localizedDescription)")
            return .unavailable
        }
    }

    nonisolated private static func fetchCurrentJob(
        using service: any PrinterServiceProtocol,
        printerId: UUID,
        logger: Logger,
        progress: CanonicalProgressSink
    ) async -> CanonicalValue<PrintJobStatusInfo?> {
        do {
            let job = try await service.getCurrentJob(id: printerId)
            guard !Task.isCancelled else { return .unavailable }
            await progress(.currentJob(job))
            return .value(job)
        } catch {
            logger.warning("Failed to load current job: \(error.localizedDescription)")
            return .unavailable
        }
    }

    nonisolated private static func fetchOperatorSnapshot(
        printerId: UUID,
        printerService: any PrinterServiceProtocol,
        jobService: (any JobServiceProtocol)?,
        maintenanceService: (any MaintenanceServiceProtocol)?,
        logger: Logger
    ) async -> OperatorSnapshot {
        async let detailsTask = fetchCanonicalDetails(
            using: printerService,
            printerId: printerId,
            logger: logger
        )
        async let queueTask = fetchCanonicalQueue(
            using: jobService,
            printerId: printerId,
            logger: logger
        )
        async let maintenanceTask = fetchCanonicalMaintenance(
            using: maintenanceService,
            printerId: printerId,
            logger: logger
        )
        async let historyTask = fetchCanonicalHistory(
            using: printerService,
            printerId: printerId,
            logger: logger
        )
        let (details, loadedQueue, loadedMaintenance, loadedHistory) = await (
            detailsTask,
            queueTask,
            maintenanceTask,
            historyTask
        )
        return OperatorSnapshot(
            details: details,
            assignedQueue: loadedQueue,
            printerStatistics: loadedMaintenance.statistics,
            upcomingMaintenance: loadedMaintenance.upcoming,
            history: loadedHistory
        )
    }

    nonisolated private static func fetchCanonicalDetails(
        using service: any PrinterServiceProtocol,
        printerId: UUID,
        logger: Logger
    ) async -> PrinterDetails? {
        do {
            return try await service.getDetails(id: printerId)
        } catch {
            logger.warning("Failed to load printer details: \(error.localizedDescription)")
            return nil
        }
    }

    nonisolated private static func fetchCanonicalQueue(
        using service: (any JobServiceProtocol)?,
        printerId: UUID,
        logger: Logger
    ) async -> [QueuedPrintJobResponse]? {
        guard let service else { return nil }
        do {
            return Self.filterAssignedQueue(
                try await service.listPrinterQueue(printerId: printerId),
                printerId: printerId
            )
        } catch {
            logger.warning("Failed to load assigned queue: \(error.localizedDescription)")
            return nil
        }
    }

    nonisolated private static func fetchCanonicalMaintenance(
        using service: (any MaintenanceServiceProtocol)?,
        printerId: UUID,
        logger: Logger
    ) async -> MaintenanceSnapshot {
        guard let service else { return MaintenanceSnapshot() }
        async let statisticsTask = fetchCanonicalStatistics(
            using: service,
            printerId: printerId,
            logger: logger
        )
        async let upcomingTask = fetchCanonicalUpcomingMaintenance(
            using: service,
            printerId: printerId,
            logger: logger
        )
        let (statistics, upcoming) = await (statisticsTask, upcomingTask)
        return MaintenanceSnapshot(statistics: statistics, upcoming: upcoming)
    }

    nonisolated private static func fetchCanonicalStatistics(
        using service: any MaintenanceServiceProtocol,
        printerId: UUID,
        logger: Logger
    ) async -> PrinterMaintenanceStatistics? {
        do {
            return try await service.getPrinterStatistics(printerId: printerId)
        } catch {
            logger.warning("Failed to load printer statistics: \(error.localizedDescription)")
            return nil
        }
    }

    nonisolated private static func fetchCanonicalUpcomingMaintenance(
        using service: any MaintenanceServiceProtocol,
        printerId: UUID,
        logger: Logger
    ) async -> [UpcomingMaintenanceTask]? {
        do {
            return try await service.getUpcoming(
                lookaheadDays: nil,
                includeOverdue: true,
                printerId: printerId
            )
        } catch {
            logger.warning("Failed to load upcoming maintenance: \(error.localizedDescription)")
            return nil
        }
    }

    nonisolated private static func fetchCanonicalHistory(
        using service: any PrinterServiceProtocol,
        printerId: UUID,
        logger: Logger
    ) async -> [PrinterHistoryJob]? {
        do {
            return Self.sortedHistory(try await service.getHistory(id: printerId, limit: nil).jobs)
        } catch {
            logger.warning("Failed to load printer history: \(error.localizedDescription)")
            return nil
        }
    }

    nonisolated private static func fetchFailureDetectionStatus(
        using service: (any FailureDetectionServiceProtocol)?,
        printerId: UUID,
        logger: Logger
    ) async -> CanonicalValue<FailureDetectionPrinterStatus?> {
        guard let service else { return .unavailable }
        do {
            let status = try await service.getStatus()
            return .value(status.printers.first { $0.printerId == printerId })
        } catch {
            logger.warning("Failed to load failure detection status: \(error.localizedDescription)")
            return .unavailable
        }
    }

    nonisolated private static func fetchActiveAlerts(
        using service: (any PredictiveServiceProtocol)?,
        printerId: UUID,
        logger: Logger
    ) async -> CanonicalValue<[PredictiveAlert]> {
        guard let service else { return .unavailable }
        do {
            return .value(try await service.getActiveAlerts(printerId: printerId))
        } catch {
            logger.warning("Failed to load active alerts: \(error.localizedDescription)")
            return .unavailable
        }
    }

    /// Only overlay fields SignalR supplied during this REST pass. Moonraker
    /// sensor snapshots can explicitly clear a field, even before the initial
    /// printer response identifies the backend; sparse events cannot.
    private struct ThermalUpdates {
        private struct Field {
            var value: Double?
            var clearedBySnapshot = false

            mutating func record(_ reported: Double?, snapshot: Bool) {
                if let reported {
                    value = reported
                    clearedBySnapshot = false
                } else if snapshot {
                    clearedBySnapshot = true
                }
            }

            func merging(_ rest: Double?, backend: PrinterBackend) -> Double? {
                backend == .moonraker && clearedBySnapshot ? nil : value ?? rest
            }
        }

        private var hotend = Field(), bed = Field(), hotendTarget = Field(), bedTarget = Field()

        mutating func record(_ update: PrinterStatusUpdate) {
            let snapshot = update.sensors != nil
            hotend.record(update.hotendTemp, snapshot: snapshot)
            bed.record(update.bedTemp, snapshot: snapshot)
            hotendTarget.record(update.hotendTarget, snapshot: snapshot)
            bedTarget.record(update.bedTarget, snapshot: snapshot)
        }

        func apply(to printer: inout Printer) {
            printer.hotendTemp = hotend.merging(printer.hotendTemp, backend: printer.backend)
            printer.bedTemp = bed.merging(printer.bedTemp, backend: printer.backend)
            printer.hotendTarget = hotendTarget.merging(printer.hotendTarget, backend: printer.backend)
            printer.bedTarget = bedTarget.merging(printer.bedTarget, backend: printer.backend)
        }

        func merging(_ rest: PrinterStatusDetail, backend: PrinterBackend) -> PrinterStatusDetail {
            var detail = rest
            detail.hotendTemp = hotend.merging(rest.hotendTemp, backend: backend)
            detail.bedTemp = bed.merging(rest.bedTemp, backend: backend)
            detail.hotendTarget = hotendTarget.merging(rest.hotendTarget, backend: backend)
            detail.bedTarget = bedTarget.merging(rest.bedTarget, backend: backend)
            return detail
        }
    }

    private struct CanonicalAuthority {
        let token: UUID
        let readyRefreshID: UUID?
        let lifecycleEpoch: UInt64
        let liveSensorUpdateRevision: UInt64
        let liveConnectivityRevision: UInt64
        let liveStateRevision: UInt64
        let printerServiceIdentity: ObjectIdentifier?
        let jobServiceIdentity: ObjectIdentifier?
        let maintenanceServiceIdentity: ObjectIdentifier?
        let predictiveServiceIdentity: ObjectIdentifier?
        let failureDetectionServiceIdentity: ObjectIdentifier?
    }

    private struct CanonicalSnapshot {
        var printer: Printer
        var statusDetail: PrinterStatusDetail?
        let currentJob: PrintJobStatusInfo?
        let snapshotData: Data?
        let showLivestream: Bool
        let activeAlerts: [PredictiveAlert]
        let failureDetectionStatus: FailureDetectionPrinterStatus?
        let details: PrinterDetails?
        let assignedQueue: [QueuedPrintJobResponse]
        let queueRefreshed: Bool
        let printerStatistics: PrinterMaintenanceStatistics?
        let upcomingMaintenance: [UpcomingMaintenanceTask]
        let history: [PrinterHistoryJob]
        let cameraRotation: Int
        var cameraMetadataDeferred: Bool
    }

    /// Partial canonical results published before the full pass completes
    /// so slow or offline backends never block the page (#3507).
    private enum CanonicalProgress: Sendable {
        case printer(Printer)
        case status(PrinterStatusDetail)
        case currentJob(PrintJobStatusInfo?)
    }

    private typealias CanonicalProgressSink = @Sendable (CanonicalProgress) async -> Void

    private enum DetailSource {
        case none
        case cached
        case partial
        case canonical
    }

    private struct CanonicalLoadInput: Sendable {
        let printerId: UUID
        let printerService: any PrinterServiceProtocol
        let jobService: (any JobServiceProtocol)?
        let maintenanceService: (any MaintenanceServiceProtocol)?
        let predictiveService: (any PredictiveServiceProtocol)?
        let failureDetectionService: (any FailureDetectionServiceProtocol)?
        let statusDetail: PrinterStatusDetail?
        let currentJob: PrintJobStatusInfo?
        let snapshotData: Data?
        let activeAlerts: [PredictiveAlert]
        let failureDetectionStatus: FailureDetectionPrinterStatus?
        let assignedQueue: [QueuedPrintJobResponse]
        let printerStatistics: PrinterMaintenanceStatistics?
        let upcomingMaintenance: [UpcomingMaintenanceTask]
        let history: [PrinterHistoryJob]
        let cameraRotation: Int
        let logger: Logger
    }

    private struct OperatorSnapshot {
        let details: PrinterDetails?
        let assignedQueue: [QueuedPrintJobResponse]?
        let printerStatistics: PrinterMaintenanceStatistics?
        let upcomingMaintenance: [UpcomingMaintenanceTask]?
        let history: [PrinterHistoryJob]?
    }

    private struct MaintenanceSnapshot {
        var statistics: PrinterMaintenanceStatistics?
        var upcoming: [UpcomingMaintenanceTask]?
    }

    private enum CanonicalValue<Value: Sendable>: Sendable {
        case value(Value)
        case unavailable

        func value(or fallback: Value) -> Value {
            if case .value(let value) = self {
                return value
            }
            return fallback
        }
    }

    private enum CanonicalLoadResult {
        case success(CanonicalSnapshot)
        case failure(Error)
        case superseded
    }

    private struct SnapshotRequestAuthority: Sendable {
        let token: UUID
        let lifecycleEpoch: UInt64
        let printerId: UUID
        let printerServiceIdentity: ObjectIdentifier?
        let pollGeneration: UInt64?
    }

    nonisolated private static func applying(_ detail: PrinterStatusDetail, to printer: Printer) -> Printer {
        var current = printer
        current.isOnline = detail.isOnline
        current.state = detail.state
        current.progress = detail.progress
        current.currentLayer = detail.currentLayer
        current.totalLayers = detail.totalLayers
        current.fanSpeedPercent = detail.fanSpeedPercent
        current.liveZOffsetMm = detail.liveZOffsetMm
        current.speedFactorPercent = detail.speedFactorPercent
        current.flowFactorPercent = detail.flowFactorPercent
        if let sensors = detail.sensors { current.sensors = sensors }
        current.jobName = detail.jobName
        current.thumbnailUrl = detail.thumbnailUrl
        current.currentJobThumbnailUrl = detail.currentJobThumbnailUrl
        current.cameraStreamUrl = detail.cameraStreamUrl
        current.cameraSnapshotUrl = detail.cameraSnapshotUrl
        current.x = detail.x
        current.y = detail.y
        current.z = detail.z
        current.hotendTemp = detail.hotendTemp
        current.activeExtruderId = detail.activeExtruderId
        current.bedTemp = detail.bedTemp
        current.hotendTarget = detail.hotendTarget
        current.bedTarget = detail.bedTarget
        if let homed = detail.homedAxes { current.homedAxes = homed }
        current.spoolInfo = detail.spoolInfo
        return current
    }

    nonisolated private static func applying(_ cameraUrl: PrinterCameraUrl, to printer: Printer) -> Printer {
        var current = printer
        current.cameraStreamUrl = cameraUrl.streamUrl
        current.cameraSnapshotUrl = cameraUrl.snapshotUrl
        current.cameraAccessMode = cameraUrl.accessMode
        current.cameraStreamFormat = cameraUrl.streamFormat
        current.cameraSnapshotStrategy = cameraUrl.snapshotStrategy
        return current
    }

    func loadFailureDetection() async {
        guard isViewActive else { return }
        if let failureDetectionService {
            do {
                let monitorStatus = try await failureDetectionService.getStatus()
                failureDetectionStatus = monitorStatus.printers.first { $0.printerId == printerId }
            } catch {
                logger.warning("Failed to load failure detection status: \(error.localizedDescription)")
            }
        }
        if let predictiveService {
            do {
                activeAlerts = try await predictiveService.getActiveAlerts(printerId: printerId)
            } catch {
                logger.warning("Failed to load active alerts: \(error.localizedDescription)")
            }
        }
    }

    // MARK: - F7 Operator Sections (issue #712)

    /// Loads the operator-facing sections (toolhead slots, assigned queue,
    /// maintenance odometer, history) in parallel. Every load is independent
    /// and non-fatal: a failure clears only its own slice and is logged, so a
    /// single degraded endpoint never blanks the whole screen. Deterministic —
    /// all child loads are awaited before returning.
    func loadOperatorSections() async {
        guard isViewActive else { return }

        async let detailsResult = loadPrinterDetails()
        async let queueResult = loadAssignedQueue()
        async let statsResult = loadMaintenance()
        async let historyResult = loadHistory()

        _ = await (detailsResult, queueResult, statsResult, historyResult)
    }

    private func loadPrinterDetails() async {
        guard let printerService,
              let details = await Self.fetchCanonicalDetails(using: printerService, printerId: printerId, logger: logger),
              isViewActive, !Task.isCancelled else { return }
        applyPrinterDetails(details)
    }

    private func applyPrinterDetails(_ details: PrinterDetails) {
        toolheads = details.toolheads
        hasHeatedBed = details.capabilities?.hasHeatedBed
    }

    private func loadAssignedQueue() async {
        guard let jobService, readyRefreshID == nil else { return }
        let requestID = UUID()
        assignedQueueRequestID = requestID
        do {
            let all = try await jobService.listPrinterQueue(printerId: printerId)
            guard isViewActive, !Task.isCancelled, assignedQueueRequestID == requestID else { return }
            assignedQueue = Self.filterAssignedQueue(all, printerId: printerId)
        } catch {
            logger.warning("Failed to load assigned queue: \(error.localizedDescription)")
        }
    }

    private func loadMaintenance() async {
        guard let maintenanceService else { return }
        do {
            printerStatistics = try await maintenanceService.getPrinterStatistics(printerId: printerId)
        } catch {
            logger.warning("Failed to load printer statistics: \(error.localizedDescription)")
        }
        guard isViewActive else { return }
        do {
            upcomingMaintenance = try await maintenanceService.getUpcoming(
                lookaheadDays: nil,
                includeOverdue: true,
                printerId: printerId
            )
        } catch {
            logger.warning("Failed to load upcoming maintenance: \(error.localizedDescription)")
        }
    }

    private func loadHistory() async {
        guard let printerService else { return }
        do {
            let list = try await printerService.getHistory(id: printerId, limit: nil)
            guard isViewActive else { return }
            history = Self.sortedHistory(list.jobs)
        } catch {
            logger.warning("Failed to load printer history: \(error.localizedDescription)")
        }
    }

    /// Queue scope per triage: jobs explicitly assigned to *this* printer that
    /// are still active or waiting (not terminal), preserving server scope order.
    /// Pure/static so it is unit-testable without a live service.
    nonisolated static func filterAssignedQueue(
        _ all: [QueuedPrintJobResponse],
        printerId: UUID
    ) -> [QueuedPrintJobResponse] {
        let target = printerId.uuidString.lowercased()
        let terminal: Set<String> = ["completed", "failed", "cancelled", "canceled", "aborted"]
        return all
            .filter { response in
                let assigned = (response.job.assignedPrinterId ?? response.assignedPrinter?.id)?.lowercased()
                guard assigned == target else { return false }
                return !terminal.contains(response.job.status.lowercased())
            }
    }

    nonisolated static func sortedHistory(_ jobs: [PrinterHistoryJob]) -> [PrinterHistoryJob] {
        jobs.sorted { lhs, rhs in
            (lhs.endTime ?? lhs.startTime) > (rhs.endTime ?? rhs.startTime)
        }
    }

    // MARK: - Dispatch-to

    func startNextJob(_ reviewedJob: QueuedPrintJobResponse) async {
        guard !isShowingCachedPrinter else { return }
        guard !isDispatching, !isPerformingAction, !readyBlocksStart else {
            dispatchError = "Wait for the current printer action to finish before starting a job."
            return
        }
        guard !queueNeedsRefresh else {
            dispatchError = "Refresh the queue and review the new head before starting a job."
            return
        }
        guard isOnline else {
            dispatchError = "Reconnect this printer before starting the next job."
            return
        }
        guard isIdle else {
            dispatchError = "The printer must be idle before starting the next job."
            return
        }
        guard isViewActive, let jobService, let printerService else {
            dispatchError = "Reopen this printer after its server connection settles."
            return
        }
        guard let job = nextQueuedJobs.first else {
            dispatchError = "There is no waiting job assigned to this printer. Refresh the queue."
            return
        }
        guard job.id == reviewedJob.id, job.job.rowVersion == reviewedJob.job.rowVersion else {
            dispatchError = "The next job changed. Refresh the queue and review the new head before starting it."
            return
        }
        guard let id = job.job.jobUUID else {
            dispatchError = "The next job has an invalid identifier. Refresh the queue before starting it."
            return
        }
        guard let revision = job.job.rowVersion, !revision.isEmpty else {
            dispatchError = "The next job has no revision. Refresh the queue before starting it."
            return
        }
        let authority = beginActionAuthority(for: printerService)
        isDispatching = true
        readyFollowUp.reset()
        dispatchError = nil
        defer {
            isDispatching = false
            endBusyToken(authority.busyToken)
        }
        do {
            let result = try await jobService.dispatch(id: id, reviewedRowVersion: revision)
            guard hasActionAuthority(authority) else { return }
            switch result {
            case .accepted:
                break
            case .reconciliation(let response):
                dispatchError = response.dispatchResult?.errorDetail
                    ?? "Dispatch outcome is being reconciled. Do not dispatch again."
            case .rejected(let response):
                dispatchError = response.dispatchResult?.errorDetail ?? "The printer rejected the dispatch."
            }
            await loadPrinter()
        } catch {
            guard hasActionAuthority(authority) else { return }
            dispatchError = error.localizedDescription
        }
    }

    func beginDispatch(for job: QueuedPrintJobResponse) async {
        guard !isShowingCachedPrinter else { return }
        guard isViewActive, let jobService, let jobUUID = job.job.jobUUID else { return }
        dispatchTargetJob = job
        dispatchCandidates = []
        dispatchError = nil
        isLoadingCandidates = true
        do {
            let candidates = try await jobService.getCandidates(jobId: jobUUID)
            guard isViewActive else { return }
            dispatchCandidates = candidates.sorted { $0.score > $1.score }
        } catch {
            guard isViewActive else { return }
            dispatchError = error.localizedDescription
        }
        guard isViewActive else { return }
        isLoadingCandidates = false
    }

    func dispatch(_ job: QueuedPrintJobResponse, to targetPrinterId: UUID) async {
        guard !isShowingCachedPrinter else { return }
        guard isViewActive, let jobService, let jobUUID = job.job.jobUUID else { return }
        isDispatching = true
        dispatchError = nil
        do {
            try await jobService.dispatchTo(jobId: jobUUID, printerId: targetPrinterId)
            guard isViewActive else { return }
            dispatchTargetJob = nil
            dispatchCandidates = []
            await loadAssignedQueue()
        } catch {
            guard isViewActive else { return }
            dispatchError = error.localizedDescription
        }
        guard isViewActive else { return }
        isDispatching = false
    }

    func cancelDispatch() {
        dispatchTargetJob = nil
        dispatchCandidates = []
        dispatchError = nil
        isLoadingCandidates = false
    }

    // MARK: - Maintenance log completion

    func logMaintenanceCompletion(_ row: OdometerRow, performedBy: String) async {
        guard !isShowingCachedPrinter else { return }
        guard isViewActive, let maintenanceService else { return }
        let busyToken = beginBusyToken()
        clearOperationError(source: .logMaintenanceCompletion)
        defer { endBusyToken(busyToken) }
        let request = CreateMaintenanceLogRequest(
            printerId: printerId,
            performedBy: performedBy,
            taskId: row.taskId,
            taskName: row.title,
            componentName: row.component
        )
        do {
            _ = try await maintenanceService.createLog(request)
            guard isViewActive else { return }
            lastLoggedMaintenanceTaskId = row.taskId
            await loadMaintenance()
        } catch {
            guard isViewActive else { return }
            setOperationError(error.localizedDescription, source: .logMaintenanceCompletion)
        }
    }

    // MARK: - Actions

    func pausePrinter() async {
        await performAction(.pause) { try await $0.pause(id: self.printerId) }
    }

    func resumePrinter() async {
        await performAction(.resume) { try await $0.resume(id: self.printerId) }
    }

    func stopPrinter() async {
        await performAction(.stop) { try await $0.stop(id: self.printerId) }
    }

    func requestCancel() {
        guard !isShowingCachedPrinter else { return }
        pendingAction = .cancelPrint
        showConfirmation = true
    }

    // Emergency Stop stays available on the cached page: it is a fail-safe
    // that must never be blanket-disabled (epic #2518), unlike every other
    // mutation, which waits for canonical printer data (#3507).
    func requestEmergencyStop() {
        pendingAction = .emergencyStop
        showConfirmation = true
    }

    func confirmAction() async {
        guard isViewActive else { return }
        guard let action = pendingAction else { return }
        guard action == .emergencyStop || !isShowingCachedPrinter else { return }
        showConfirmation = false
        pendingAction = nil

        switch action {
        case .cancelPrint:
            await performAction(.cancel) { try await $0.cancel(id: self.printerId) }
            guard isViewActive else { return }
            #if os(iOS)
            UINotificationFeedbackGenerator().notificationOccurred(.warning)
            #endif
        case .emergencyStop:
            // Safety precedence (issue #2522, Vasquez review finding —
            // CRITICAL): engage the safety override BEFORE dispatching, so
            // any OTHER already-in-flight multi-step action (e.g.
            // `ejectFilament`) observes it as early as possible and does
            // not proceed to its next physical step.
            engageEmergencyStopSafetyOverride()
            await performAction(.emergencyStop) { try await $0.emergencyStop(id: self.printerId) }
            guard isViewActive else { return }
            #if os(iOS)
            UINotificationFeedbackGenerator().notificationOccurred(.error)
            #endif
        }
    }

    func toggleMaintenance() async {
        guard !isShowingCachedPrinter else { return }
        guard isViewActive else { return }
        guard let printerService, let printer else { return }
        do {
            let updated = try await printerService.setMaintenanceMode(
                id: printerId,
                inMaintenance: !printer.inMaintenance,
                reviewedRowVersion: try reviewedPrinterRowVersion()
            )
            guard isViewActive else { return }
            self.printer = updated
        } catch {
            guard isViewActive else { return }
            setOperationError(error.localizedDescription, source: .toggleMaintenance)
        }
    }

    private func reviewedPrinterRowVersion() throws -> String {
        guard let rowVersion = printer?.rowVersion, !rowVersion.isEmpty else {
            throw NetworkError.invalidResponse
        }
        return rowVersion
    }

    /// Why a physical filament command is blocked. Reasons gate the buttons and
    /// feed their VoiceOver hints only; none is rendered on screen (#3548).
    enum PhysicalFilamentBlock: Equatable {
        case unsupported
        case blocked(String)

        static let unsupportedMessage =
            "This printer backend does not report support for that filament command."

        var message: String {
            switch self {
            case .unsupported: Self.unsupportedMessage
            case let .blocked(reason): reason
            }
        }
    }

    func physicalFilamentCommandBlockedReason(for operation: PhysicalFilamentOperation) -> String? {
        physicalFilamentCommandBlock(for: operation)?.message
    }

    func physicalFilamentCommandBlock(for operation: PhysicalFilamentOperation) -> PhysicalFilamentBlock? {
        if let reason = physicalFilamentCommandStateBlockedReason(for: operation) { return .blocked(reason) }
        guard let capabilities = filamentCommandCapabilities else {
            if let filamentCommandCapabilitiesError {
                return .blocked("Printer support could not be confirmed: \(filamentCommandCapabilitiesError)")
            }
            return .blocked("Checking printer filament-command support.")
        }
        let isSupported = operation == .load
            ? capabilities.supportsFilamentLoad
            : capabilities.supportsFilamentUnload
        guard isSupported else { return .unsupported }
        return PhysicalFilamentCommandEligibility.blockedReason(
            for: operation,
            capabilities: capabilities
        ).map(PhysicalFilamentBlock.blocked)
    }

    private func physicalFilamentCommandStateBlockedReason(for operation: PhysicalFilamentOperation) -> String? {
        guard printerService != nil else { return "Printer service is not available." }
        guard !isShowingCachedPrinter else { return "Confirming printer status." }
        guard let printer else { return "Printer status is unavailable." }
        guard printer.isOnline else { return "Printer is offline." }
        let state = printer.state?.lowercased()
        guard state != "shutdown" else { return "Printer is shut down." }
        guard !["printing", "starting", "paused"].contains(state ?? "") else {
            return "Filament load and unload are disabled while a print is active."
        }
        guard !isPerformingAction else { return "Command in progress." }
        return nil
    }

    @discardableResult
    func refreshSnapshot() async -> Bool {
        guard let printerService,
              let request = beginSnapshotRequest(
                using: printerService,
                pollGeneration: nil,
                publishesLoading: true
              ) else {
            return false
        }
        let taskTracker = snapshotTaskTracker
        taskTracker.taskStarted()
        defer { taskTracker.taskFinished() }
        let result = await Self.fetchSnapshot(
            service: printerService,
            printerId: printerId
        )
        return completeSnapshotRequest(result, authority: request) ?? false
    }

    func startSnapshotPollingIfNeeded() {
        guard isViewActive, isSnapshotPollingAllowed, shouldPollSnapshot else {
            stopSnapshotPolling()
            return
        }
        guard snapshotPollingTask == nil else { return }
        snapshotPollingGeneration &+= 1
        let generation = snapshotPollingGeneration
        let pollInterval = snapshotPollInterval
        let backoffBase = snapshotErrorBackoffBaseSeconds
        let backoffMaximum = snapshotErrorBackoffMaxSeconds
        snapshotPollingTask = Task { [weak self] in
            var consecutiveFailures = 0
            while !Task.isCancelled {
                guard let service = self?.printerService,
                      let request = self?.beginSnapshotRequest(
                        using: service,
                        pollGeneration: generation,
                        publishesLoading: true
                      ),
                      let taskTracker = self?.snapshotTaskTracker else {
                    break
                }
                taskTracker.taskStarted()
                let result = await Self.fetchSnapshot(
                    service: service,
                    printerId: request.printerId
                )
                taskTracker.taskFinished()
                guard let succeeded = self?.completeSnapshotRequest(
                    result,
                    authority: request
                ) else {
                    break
                }
                consecutiveFailures = succeeded ? 0 : min(consecutiveFailures + 1, 6)
                let delay = succeeded
                    ? pollInterval
                    : Self.snapshotBackoffDuration(
                        afterFailures: consecutiveFailures,
                        baseSeconds: backoffBase,
                        maximumSeconds: backoffMaximum
                    )
                do {
                    try await Task.sleep(for: delay)
                } catch {
                    break
                }
            }
            self?.finishSnapshotPolling(generation: generation)
        }
    }

    func stopSnapshotPolling() {
        snapshotPollingGeneration &+= 1
        snapshotRequestToken = nil
        snapshotPollingTask?.cancel()
        snapshotPollingTask = nil
        isLoadingSnapshot = false
    }

    func setSnapshotPollingAllowed(_ allowed: Bool) {
        isSnapshotPollingAllowed = allowed
        if allowed {
            startSnapshotPollingIfNeeded()
        } else {
            stopSnapshotPolling()
        }
    }

    private func finishSnapshotPolling(generation: UInt64) {
        if snapshotPollingGeneration == generation {
            snapshotPollingTask = nil
        }
    }

    private func invalidateSnapshotLifecycle() {
        snapshotLifecycleEpoch &+= 1
        stopSnapshotPolling()
    }

    private func beginSnapshotRequest(
        using service: any PrinterServiceProtocol,
        pollGeneration: UInt64?,
        publishesLoading: Bool
    ) -> SnapshotRequestAuthority? {
        guard isViewActive,
              Self.identity(printerService) == Self.identity(service) else {
            return nil
        }
        if let pollGeneration {
            guard snapshotPollingGeneration == pollGeneration,
                  snapshotPollingTask != nil,
                  shouldPollSnapshot else {
                return nil
            }
        }
        let token = UUID()
        snapshotRequestToken = token
        if publishesLoading {
            isLoadingSnapshot = true
        }
        return SnapshotRequestAuthority(
            token: token,
            lifecycleEpoch: snapshotLifecycleEpoch,
            printerId: printerId,
            printerServiceIdentity: Self.identity(service),
            pollGeneration: pollGeneration
        )
    }

    private func completeSnapshotRequest(
        _ result: Result<Data, Error>,
        authority: SnapshotRequestAuthority
    ) -> Bool? {
        guard isSnapshotRequestCurrent(authority), !Task.isCancelled else {
            return nil
        }
        isLoadingSnapshot = false
        switch result {
        case .success(let data):
            snapshotData = data
#if DEBUG
            snapshotPublicationsForTesting.append(data)
#endif
            return true
        case .failure(let error):
            logger.warning("Failed to refresh snapshot: \(error.localizedDescription)")
            return false
        }
    }

    private func isSnapshotRequestCurrent(
        _ authority: SnapshotRequestAuthority
    ) -> Bool {
        isViewActive
            && snapshotLifecycleEpoch == authority.lifecycleEpoch
            && snapshotRequestToken == authority.token
            && printerId == authority.printerId
            && Self.identity(printerService) == authority.printerServiceIdentity
            && authority.pollGeneration.map { snapshotPollingGeneration == $0 } != false
    }

    nonisolated private static func fetchSnapshot(
        service: any PrinterServiceProtocol,
        printerId: UUID
    ) async -> Result<Data, Error> {
        do {
            return .success(try await service.getSnapshot(id: printerId))
        } catch {
            return .failure(error)
        }
    }

    nonisolated private static func snapshotBackoffDuration(
        afterFailures failures: Int,
        baseSeconds: Int,
        maximumSeconds: Int
    ) -> Duration {
        let exponent = max(0, min(failures - 1, 4))
        let seconds = min(maximumSeconds, baseSeconds * (1 << exponent))
        return .seconds(seconds)
    }

    func rotateCameraView() {
        cameraRotation = (cameraRotation + 90) % 360
        UserDefaults.standard.set(cameraRotation, forKey: "cameraRotation-\(printerId.uuidString)")
    }

    // MARK: - Computed State

    /// Merges server-returned spoolInfo with local override from recent setActiveSpool
    var effectiveSpoolInfo: PrinterSpoolInfo? {
        if let serverInfo = printer?.spoolInfo, serverInfo.hasActiveSpool {
            return serverInfo
        }
        return lastSetSpoolInfo ?? printer?.spoolInfo
    }

    var isPrinting: Bool {
        printer?.state?.lowercased() == "printing"
    }

    var isPaused: Bool {
        printer?.state?.lowercased() == "paused"
    }

    var isActivelyPrinting: Bool {
        guard let state = printer?.state?.lowercased() else { return false }
        return ["printing", "starting", "paused"].contains(state)
    }

    /// Eject is gated silently: disabled unless online, idle and canonical (#3548).
    var canEjectFilament: Bool {
        printer?.isOnline == true && !isActivelyPrinting && !isPerformingAction && !isShowingCachedPrinter
    }

    /// Confirms Eject from the dialog. A state change while the dialog was
    /// open refuses silently, with no dispatch and no alert (#3548).
    @discardableResult
    func confirmEjectFilament() -> Task<Void, Never>? {
        guard canEjectFilament else { return nil }
        return Task { await ejectFilament() }
    }

    /// Moonraker keeps reporting the last file after a print ends, so a stale
    /// file name alone must not resurrect the current-job block. Transitional
    /// states such as `starting` are excluded: printing or paused only (#3496).
    var showsCurrentJob: Bool {
        PrinterControlsViewModel.isRunningPrint(state: printer?.state)
    }

    var canShowLivestream: Bool {
        isActivelyPrinting && cameraPreviewMode == .mjpegStream
    }

    var cameraPreviewMode: CameraPreviewMode {
        guard let printer else { return .none }
        return Self.cameraPreviewMode(for: printer)
    }

    nonisolated private static func cameraPreviewMode(for printer: Printer) -> CameraPreviewMode {
        switch printer.cameraAccessMode {
        case .snapshotOnly:
            if printer.cameraSnapshotStrategy == .snapmakerU1MonitorJpeg {
                return .snapshotPolling
            }
            if hasDirectSnapshot(printer) {
                return .directSnapshot
            }
            return .snapshotPolling
        case .streamOnly:
            if hasUsableMjpegStream(printer) { return .mjpegStream }
            return snapshotFallbackMode(for: printer) ?? .unsupported
        case .streamAndSnapshot:
            if hasUsableMjpegStream(printer) { return .mjpegStream }
            return snapshotFallbackMode(for: printer) ?? .unsupported
        case .unsupportedStream:
            return snapshotFallbackMode(for: printer) ?? .unsupported
        case .unknown:
            if hasUsableMjpegStream(printer) { return .mjpegStream }
            return snapshotFallbackMode(for: printer) ?? .none
        }
    }

    var shouldPollSnapshot: Bool {
        isOnline && cameraPreviewMode == .snapshotPolling
    }

    var isSnapshotPollingActive: Bool {
        snapshotPollingTask != nil
    }

    nonisolated private static func hasUsableMjpegStream(_ printer: Printer) -> Bool {
        guard printer.cameraStreamUrl != nil else { return false }
        return printer.cameraStreamFormat == .mjpeg || printer.cameraStreamFormat == .unknown
    }

    nonisolated private static func snapshotFallbackMode(for printer: Printer) -> CameraPreviewMode? {
        if printer.cameraSnapshotStrategy == .snapmakerU1MonitorJpeg {
            return .snapshotPolling
        }
        if hasDirectSnapshot(printer) {
            return .directSnapshot
        }
        return nil
    }

    nonisolated private static func hasDirectSnapshot(_ printer: Printer) -> Bool {
        guard let snapshotUrl = printer.cameraSnapshotUrl else { return false }
        return !snapshotUrl.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    nonisolated private static func isActivelyPrinting(_ printer: Printer) -> Bool {
        guard let state = printer.state?.lowercased() else { return false }
        return ["printing", "starting", "paused"].contains(state)
    }

    var isIdle: Bool {
        guard let state = printer?.state?.lowercased() else { return false }
        return ["ready", "idle", "operational"].contains(state)
    }

    var isOnline: Bool {
        printer?.isOnline ?? false
    }

    // MARK: - F7 Computed State (issue #712)

    /// Remaining print seconds surfaced additively from the backend
    /// `printTimeLeftSeconds`. Never recomputed on-device — nil unless the
    /// printer is actively printing and the backend supplied a positive value.
    var currentJobRemainingSeconds: Double? {
        guard isActivelyPrinting,
              let seconds = statusDetail?.printTimeLeftSeconds,
              seconds > 0 else { return nil }
        return seconds
    }

    /// Absolute estimated completion instant (now + remaining). Uses the
    /// injected clock so tests are deterministic.
    var currentJobEtaDate: Date? {
        guard let seconds = currentJobRemainingSeconds else { return nil }
        return nowProvider().addingTimeInterval(seconds)
    }

    /// Human "time remaining" string (e.g. "1h 12m"). Deterministic — depends
    /// only on the remaining seconds, not wall-clock time.
    var formattedTimeRemaining: String? {
        guard let seconds = currentJobRemainingSeconds else { return nil }
        return Self.remainingFormatter.string(from: seconds)
    }

    /// Absolute completion clock time (e.g. "3:45 PM").
    var formattedEtaClock: String? {
        #if DEBUG
        if UITestBootstrap.appStoreScreenshotDate != nil {
            return currentJobRemainingSeconds?.etaFormatted
        }
        #endif
        guard let eta = currentJobEtaDate else { return nil }
        return eta.formatted(date: .omitted, time: .shortened)
    }

    /// Visible placeholder for a value the printer has not reported.
    nonisolated static let missingValuePlaceholder = "--"

    /// Status-page "Layer" fact (issue #3240). Prefers the printer's own
    /// counters and falls back per field to the latest status detail. Shows
    /// `missingValuePlaceholder` unless both counters form a coherent `current/total`.
    func layerLabel(for printer: Printer) -> String {
        Self.layerLabel(
            current: printer.currentLayer ?? statusDetail?.currentLayer,
            total: printer.totalLayers ?? statusDetail?.totalLayers
        )
    }

    nonisolated static func layerLabel(current: Int?, total: Int?) -> String {
        guard let current, let total,
              current >= 0, total > 0, current <= total else {
            return missingValuePlaceholder
        }
        return "\(current)/\(total)"
    }

    /// Relative current-job media endpoint; never expose the printer's internal
    /// thumbnail URL to the client or load it without session authentication.
    var currentJobThumbnailUrl: String? {
        guard isPrinting || isPaused,
              let path = printer?.currentJobThumbnailUrl,
              !path.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return nil }
        return path
    }

    /// Only Queued is eligible for a new dispatch; Assigned is a committed handoff.
    var nextQueuedJobs: [QueuedPrintJobResponse] {
        assignedQueue.filter { $0.job.status.lowercased() == "queued" }
    }

    var displayedQueueJobs: [QueuedPrintJobResponse] {
        assignedQueue.filter {
            ["starting", "printing", "paused", "assigned", "queued"].contains($0.job.status.lowercased())
        }
    }

    /// Per-job compatibility verdict derived read-only from the loaded
    /// toolheads vs the job's required material/nozzle. No per-tool candidate
    /// DTO exists; this is advisory only and never blocks dispatch.
    enum QueueMatchState: String {
        case match
        case mismatch
        case unknown

        var label: String {
            switch self {
            case .match: "Loaded filament matches"
            case .mismatch: "Filament mismatch"
            case .unknown: "Match unknown"
            }
        }

        var systemImage: String {
            switch self {
            case .match: "checkmark.circle"
            case .mismatch: "exclamationmark.triangle"
            case .unknown: "questionmark.circle"
            }
        }
    }

    func matchState(for job: QueuedPrintJobResponse) -> QueueMatchState {
        let required = [job.gcodeFile?.materialType, job.job.filamentName]
            .compactMap { $0?.trimmingCharacters(in: .whitespacesAndNewlines) }
            .first { !$0.isEmpty }
        guard let required else { return .unknown }
        let loaded = toolheads.compactMap {
            $0.currentMaterial?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        }.filter { !$0.isEmpty }
        guard !loaded.isEmpty else { return .unknown }
        return loaded.contains(required.lowercased()) ? .match : .mismatch
    }

    /// Maintenance odometer rows: current hours vs the derived threshold, with
    /// due/overdue state announced as text.
    struct OdometerRow: Identifiable, Equatable {
        let id: String
        let title: String
        let component: String?
        let taskId: UUID?
        let currentHours: Double
        let thresholdHours: Double?
        let hoursUntilDue: Double?
        let isOverdue: Bool
        let isDueToday: Bool

        var isDue: Bool {
            isOverdue || isDueToday || (hoursUntilDue.map { $0 <= 0 } ?? false)
        }

        /// State announced without relying on color alone.
        var stateLabel: String {
            if isOverdue { return "Overdue" }
            if isDueToday { return "Due today" }
            if let hours = hoursUntilDue {
                if hours <= 0 { return "Due now" }
                return "In \(Int(hours.rounded())) h"
            }
            return "On schedule"
        }
    }

    var odometerRows: [OdometerRow] {
        let currentHours = printerStatistics?.totalPrintHours ?? 0
        return upcomingMaintenance
            .sorted { lhs, rhs in
                if lhs.isOverdue != rhs.isOverdue { return lhs.isOverdue }
                return (lhs.hoursUntilDue ?? .greatestFiniteMagnitude) < (rhs.hoursUntilDue ?? .greatestFiniteMagnitude)
            }
            .map { task in
                let threshold = task.hoursUntilDue.map { currentHours + $0 }
                return OdometerRow(
                    id: task.id,
                    title: task.taskName,
                    component: task.component,
                    taskId: task.taskId,
                    currentHours: currentHours,
                    thresholdHours: threshold,
                    hoursUntilDue: task.hoursUntilDue,
                    isOverdue: task.isOverdue,
                    isDueToday: task.isDueToday
                )
            }
    }

    /// Last five completed/terminal jobs for the history tail.
    var historyTail: [PrinterHistoryJob] {
        Array(history.prefix(5))
    }

    /// Deep link to the printer's native web UI (Mainsail/Fluidd/etc.), shown
    /// only when the backend URL is present and parseable.
    var mainsailUrl: URL? {
        guard let raw = printer?.backendUrl?.trimmingCharacters(in: .whitespacesAndNewlines),
              !raw.isEmpty,
              let url = URL(string: raw),
              url.scheme?.hasPrefix("http") == true else { return nil }
        return url
    }

    private static let remainingFormatter: DateComponentsFormatter = {
        let formatter = DateComponentsFormatter()
        formatter.allowedUnits = [.hour, .minute]
        formatter.unitsStyle = .abbreviated
        formatter.zeroFormattingBehavior = .dropLeading
        return formatter
    }()

    // MARK: - Private

    private func performAction(
        _ kind: PrinterRunActionKind,
        _ action: (any PrinterServiceProtocol) async throws -> CommandResult
    ) async {
        guard kind == .emergencyStop || !isShowingCachedPrinter else { return }
        guard isViewActive, let printerService,
              printControls.begin(kind, preservingFeedback: kind == .emergencyStop) else { return }
        let printerName = printer?.name
        let authority = beginActionAuthority(for: printerService)
        clearOperationError(source: .runAction(kind))
        defer { endBusyToken(authority.busyToken) }

        let result: Result<CommandResult, Error>
        do {
            result = .success(try await action(printerService))
        } catch {
            result = .failure(error)
        }
        guard hasActionAuthority(authority) else { return }
        let feedback = PrintControlFeedback(kind, printerName: printerName, result: result)
        if kind == .emergencyStop && !feedback.accepted {
            setOperationError(feedback.message, source: .runAction(kind))
        } else {
            printControls.record(feedback)
        }
        // Emergency Stop keeps its existing repeat-tap guard through the refresh.
        if kind != .emergencyStop { printControls.finish(kind) }
        if feedback.accepted { await loadPrinter() }
        if kind == .emergencyStop, hasActionAuthority(authority) { printControls.finish(kind) }
    }
}
