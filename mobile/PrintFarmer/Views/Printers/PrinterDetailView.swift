import SwiftUI
import OSLog

@MainActor
struct PrinterDetailSafetyRefresh: View {
    @ObservedObject var owner: PrinterControlsViewModel
    let onRefresh: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            if let error = owner.safetyReadError {
                Text(error)
                    .font(.footnote)
                    .foregroundStyle(Color.pfError)
                    .accessibilityElement(children: .ignore)
                    .accessibilityLabel(error)
                    .accessibilityIdentifier("printer.detail.safety.error")
            }
            ControlActionButton(
                title: "Refresh safety checks",
                identifier: "printer.detail.safety.refresh",
                action: onRefresh
            )
            .disabled(owner.isRefreshingSafety || owner.isLoadingCapabilities)
        }
    }
}

struct PrinterDetailSafetyRefreshCadence {
    static let statusInterval: Duration = .seconds(5)
    static let discoveryInterval: Duration = .seconds(60)

    private var lastDiscoveryAt: ContinuousClock.Instant

    init(now: ContinuousClock.Instant = .now) {
        lastDiscoveryAt = now
    }

    mutating func shouldRefreshDiscovery(at now: ContinuousClock.Instant) -> Bool {
        guard now - lastDiscoveryAt >= Self.discoveryInterval else { return false }
        lastDiscoveryAt = now
        return true
    }
}

/// A picker closes on selection, before its assignment has completed. Keep
/// the tab's route barrier until the operator can see the response.
@MainActor @Observable
final class PrinterSpoolAssignment {
    enum Selection {
        case picker(SpoolmanSpool, toolhead: Int?)
        case nfc(Int)
        case scanNFC
    }

    private var barrier: UUID?
    private(set) var showsAcceptance = false
    private var awaitingError = false
    private enum ScanPresentation { case editor, error }
    private var scanPresentation: ScanPresentation?

    func submit(
        _ selection: Selection, model: PrinterDetailViewModel, router: AppRouter?
    ) -> Task<Void, Never> {
        if barrier != nil {
            model.actionError = "Wait for the current spool assignment to finish."
            return Task {}
        }
        let id = UUID()
        let epoch = model.actionLifecycleEpoch
        barrier = id
        router?.tabSheetPresented(id)
        return Task {
            guard barrier == id else { return }
            guard !Task.isCancelled, model.actionLifecycleEpoch == epoch else {
                release(router)
                return
            }
            var accepted = false
            switch selection {
            case .picker(let spool, .some(let toolhead)):
                await model.bindToolheadSpool(spool, at: toolhead) { accepted = true }
            case .picker(let spool, nil):
                await model.setActiveSpool(spool) { accepted = true }
            case .nfc(let id):
                await model.loadSpoolById(id) { accepted = true }
            case .scanNFC:
                let match = await model.handleNFCScanToLoad()
                guard barrier == id else { return }
                guard !Task.isCancelled, model.isViewActive, model.actionLifecycleEpoch == epoch else {
                    release(router)
                    return
                }
                guard let match else {
                    // Bridge the interval before the editor registers its own sheet.
                    if router != nil && model.nfcScanError != nil {
                        scanPresentation = .error
                    } else if router != nil && (model.pendingNFCTagLink != nil || model.showScannedDataSheet) {
                        scanPresentation = .editor
                    } else {
                        release(router)
                    }
                    return
                }
                await model.loadSpoolById(match) { accepted = true }
            }
            guard barrier == id else { return }
            guard !Task.isCancelled, model.isViewActive, model.actionLifecycleEpoch == epoch, let router else {
                release(router)
                return
            }
            awaitingError = model.actionError != nil
            showsAcceptance = accepted && router.hasDeferredRoute
            if !awaitingError && !showsAcceptance { release(router) }
        }
    }

    func scanEditorDismissed(_ router: AppRouter?) {
        if scanPresentation == .editor { release(router) }
    }

    func scanErrorAcknowledged(_ router: AppRouter?) {
        if scanPresentation == .error { release(router) }
    }

    func acknowledgeError(_ router: AppRouter?) {
        guard awaitingError else { return }
        awaitingError = false
        if !showsAcceptance { release(router) }
    }

    func acknowledge(_ router: AppRouter?) {
        if showsAcceptance && !awaitingError { release(router) }
    }

    func release(_ router: AppRouter?) {
        guard let barrier else { return }
        self.barrier = nil
        scanPresentation = nil
        showsAcceptance = false
        awaitingError = false
        router?.tabSheetDismissed(barrier)
    }
}

struct PrinterDetailView: View {
    private static let logger = Logger(subsystem: "com.printfarmer.ios", category: "PrinterDetail")
    @Environment(ServiceContainer.self) private var services
    @Environment(AppRouter.self) private var router
    @Environment(AuthViewModel.self) private var authViewModel
    @Environment(ServerRegistry.self) private var serverRegistry
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @Environment(\.horizontalSizeClass) private var sizeClass
    @Environment(\.scenePhase) private var scenePhase
    @Environment(\.shellTab) private var shellTab
    @Environment(\.compactSheetRouter) private var compactSheetRouter
    @Environment(\.isShellTabSelected) private var isShellTabSelected
    @State private var viewModel: PrinterDetailViewModel
    @State private var coverageViewModel: PrinterFilamentCoverageViewModel
    @State private var spoolLookup = PrinterDetailSpoolLookup()
    @State private var activeTasks: [Task<Void, Never>] = []
    @State private var readyVisit: (epoch: Int, generation: Int)?
    @State private var guidedSwapTarget: AppRouter.FilamentSwapDeepLink?
    @State private var pickedSpool: (selection: PrinterSpoolAssignment.Selection, generation: Int)?
    @State private var spoolAssignment: PrinterSpoolAssignment
    @State private var showsEjectConfirmation = false
    @State private var showsFilamentLoadConfirmation = false
    @State private var showsFilamentUnloadConfirmation = false
    @State private var printPreviewImage: UIImage?
    @State private var printPreviewPath: String?
    @State private var cameraSelectionForPath: String?
    @State private var previewRetry = 0
    @State private var directSnapshotLoadFailedFor: UUID?
    // Transient UI state only (issue #2522) — never persisted, resets to
    // `.status` whenever this view is (re)constructed for a printer/server,
    // matching `viewModel`/`coverageViewModel`'s own per-identity lifetime.
    @State private var selectedPanel: PrinterDetailPanel = .status
    @State private var emergencyStopFeedbackHeight: CGFloat = 0
    // The command owner outlives page visibility and access changes.
    @State private var controlsViewModel: PrinterControlsViewModel?
    @State private var controlsComposition: PrinterControlsComposition?
    @State private var cameraReloadToken = 0
    @State private var safetyObservationTask: Task<Void, Never>?
    @State private var safetyObservationPanel: PrinterDetailPanel?

    private let printerId: UUID

    private var filamentCoverageEnabled: Bool {
        services.capabilitiesService.resolved.filamentCoverageEnabled
    }

    private var guidedSwapEnabled: Bool {
        services.capabilitiesService.resolved.guidedSwapEnabled
    }

    private var activeSpoolLookupAuthority: PrinterDetailSpoolLookupAuthority? {
        guard selectedPanel == .filament,
              authViewModel.isAuthenticated,
              let userID = authViewModel.currentUser?.id,
              let printer = viewModel.printer else {
            return nil
        }
        var spoolIDs = Set(viewModel.toolheads.compactMap(\.currentSpoolId))
        if let spool = viewModel.effectiveSpoolInfo,
           spool.hasActiveSpool,
           let spoolID = spool.activeSpoolId {
            spoolIDs.insert(spoolID)
        }
        guard !spoolIDs.isEmpty else { return nil }
        return PrinterDetailSpoolLookupAuthority(
            serverID: serverRegistry.activeServerID,
            userID: userID,
            generation: services.activeServerGeneration,
            printerID: printer.id,
            spoolIDs: spoolIDs.sorted()
        )
    }

    private func emergencyStopActionBar(for printer: Printer, fillsWidth: Bool = false) -> some View {
        let presentation = runActionPresentation(for: printer)
        return VStack(alignment: fillsWidth ? .center : .trailing, spacing: 4) {
            PrinterRunActionBar(
                presentation: presentation.emergencyAction,
                emergencyStopFillsAvailableWidth: fillsWidth,
                onSelect: { kind in handleRunAction(kind) }
            )
            emergencyStopFeedback(viewModel.printControls.feedback.filter { $0.kind == .emergencyStop })
        }
        .frame(maxWidth: .infinity, alignment: fillsWidth ? .center : .trailing)
        .padding(.horizontal)
        .padding(.vertical, 6)
    }

    /// Leads with the outcome so it stays legible inside the bounded area;
    /// VoiceOver reads the full message.
    static func emergencyStopFeedbackSummary(_ response: PrintControlFeedback<PrinterRunActionKind>) -> String {
        response.accepted ? "Accepted. Check the printer to confirm." : response.message
    }

    /// The bottom inset shrinks the pager and header. Unbounded feedback at
    /// accessibility sizes left the pager no height, which removed Emergency
    /// Stop (#4162). At those sizes one line keeps the outcome legible and the
    /// selected panel on short phones; longer feedback scrolls.
    private var emergencyStopFeedbackMaximumHeight: CGFloat {
        guard dynamicTypeSize.isAccessibilitySize else { return 96 }
        let traits = UITraitCollection(preferredContentSizeCategory: UIContentSizeCategory(dynamicTypeSize))
        return ceil(UIFont.preferredFont(forTextStyle: .footnote, compatibleWith: traits).lineHeight)
    }

    @ViewBuilder
    private func emergencyStopFeedback(_ feedback: [PrintControlFeedback<PrinterRunActionKind>]) -> some View {
        if !feedback.isEmpty {
            ScrollView {
                VStack(alignment: .leading, spacing: 4) {
                    ForEach(feedback, id: \.kind) { response in
                        Label(
                            Self.emergencyStopFeedbackSummary(response),
                            systemImage: response.accepted ? "info.circle" : "exclamationmark.triangle"
                        )
                        .font(.footnote)
                        .foregroundStyle(response.accepted ? Color.pfTextPrimary : Color.pfError)
                        .fixedSize(horizontal: false, vertical: true)
                        .accessibilityElement(children: .ignore)
                        .accessibilityLabel(response.message)
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .onGeometryChange(for: CGFloat.self) { $0.size.height } action: { emergencyStopFeedbackHeight = $0 }
            }
            .scrollBounceBehavior(.basedOnSize)
            .scrollIndicators(.visible)
            .scrollIndicatorsFlash(trigger: feedback.map(\.message))
            .frame(height: min(emergencyStopFeedbackHeight, emergencyStopFeedbackMaximumHeight))
            .accessibilityIdentifier("printer.detail.emergencyStop.feedback")
            .onDisappear { emergencyStopFeedbackHeight = 0 }
        }
    }

    /// Pager neighbors stay mounted; camera work requires visible Status
    /// and an active application scene.
    private var isStatusPageForeground: Bool {
        PrinterDetailCameraLifecycleMapping.isForeground(
            scenePhase: scenePhase,
            selectedPanel: selectedPanel
        )
    }

    init(printerId: UUID) {
        self.init(viewModel: PrinterDetailViewModel(printerId: printerId))
    }

    init(viewModel: PrinterDetailViewModel, spoolAssignment: PrinterSpoolAssignment? = nil) {
        self.printerId = viewModel.printerId
        _spoolAssignment = State(initialValue: spoolAssignment ?? PrinterSpoolAssignment())
        _viewModel = State(initialValue: viewModel)
        _coverageViewModel = State(initialValue: PrinterFilamentCoverageViewModel(printerId: viewModel.printerId))
    }

    var body: some View {
        finalContent
    }

    private func selectSpool(_ selection: PrinterSpoolAssignment.Selection) {
        if compactSheetRouter != nil {
            pickedSpool = (selection, services.activeServerGeneration)
        } else {
            activeTasks.append(spoolAssignment.submit(selection, model: viewModel, router: nil))
        }
    }

    private func submitAfterDismissal() {
        guard let pickedSpool else { return }
        self.pickedSpool = nil
        guard pickedSpool.generation == services.activeServerGeneration else { return }
        if case .picker(_, .some) = pickedSpool.selection, !guidedSwapEnabled { return }
        activeTasks.append(spoolAssignment.submit(pickedSpool.selection, model: viewModel, router: compactSheetRouter))
    }

    private var finalContent: some View {
        lifecycleContent
            .tabFullScreenSheet(isPresented: $viewModel.showSpoolPicker, onDismiss: {
                guidedSwapTarget = nil
                submitAfterDismissal()
            }) {
                SpoolPickerView { spool in
                    selectSpool(.picker(spool, toolhead: guidedSwapTarget?.toolheadIndex))
                }
            }
            .alert("Spool Assignment", isPresented: .constant(spoolAssignment.showsAcceptance && viewModel.actionError == nil)) {
                Button("OK") { spoolAssignment.acknowledge(compactSheetRouter) }
            } message: {
                Text("Spool assignment accepted.")
            }
            .tabFullScreenSheet(isPresented: $viewModel.showScannedDataSheet, onDismiss: {
                spoolAssignment.scanEditorDismissed(compactSheetRouter)
            }) {
                if let data = viewModel.nfcScannedData {
                    AddSpoolView(scannedData: data)
                        .onDisappear {
                            let task = Task { await viewModel.loadPrinter() }
                            activeTasks.append(task)
                        }
                }
            }
            .tabSheet(item: $viewModel.pendingNFCTagLink, onDismiss: {
                spoolAssignment.scanEditorDismissed(compactSheetRouter)
                submitAfterDismissal()
            }) { tag in
                NFCTagLinkView(
                    uid: tag.uid,
                    scannedData: viewModel.nfcTagLinkData,
                    spoolService: services.spoolService
                ) { spool in
                    guard viewModel.pendingNFCTagLink?.id == tag.id else { return }
                    selectSpool(.nfc(spool.id))
                    viewModel.pendingNFCTagLink = nil
                    viewModel.nfcTagLinkData = nil
                }
            }
            .alert("Scan Error", isPresented: .constant(viewModel.nfcScanError != nil)) {
                Button("OK") { viewModel.nfcScanError = nil }
            } message: {
                if let error = viewModel.nfcScanError {
                    Text(error)
                }
            }
            .alert("Mark Printer Ready?", isPresented: $viewModel.showNFCReadyConfirmation) {
                Self.readyConfirmationActions(for: viewModel) { activeTasks.append($0) }
            } message: {
                Text(
                    "Clear the bed and confirm \(viewModel.reviewedReadyStatus?.nextJobName ?? "the reviewed next job")?"
                )
            }
    }

    @ViewBuilder
    static func readyConfirmationActions(
        for model: PrinterDetailViewModel, track: @escaping (Task<Void, Never>) -> Void
    ) -> some View {
        Button("Cancel", role: .cancel) {
            model.dismissReadyConfirmation()
        }
        Button("Mark Ready") {
            track(Task { await model.markPrinterReady() })
        }
    }

    private var lifecycleContent: some View {
        commandContent
            .task {
                // Queue can push this same printer without changing the Farm visit.
                if shellTab == .farm {
                    readyVisit = (router.navigationEpoch, services.activeServerGeneration)
                }
                await configureDetail()
            }
            .task(id: filamentCoverageEnabled) {
                await loadFilamentCoverage()
            }
            .task(id: activeSpoolLookupAuthority) {
                await loadActiveSpoolLookup(activeSpoolLookupAuthority)
            }
            .onDisappear {
                if readyVisit?.epoch == router.navigationEpoch, router.pendingNFCReadyPrinterId == printerId {
                    router.pendingNFCReadyPrinterId = nil
                }
                readyVisit = nil
                spoolLookup.invalidate()
                activeTasks.forEach { $0.cancel() }
                activeTasks.removeAll()
                spoolAssignment.release(compactSheetRouter)
                safetyObservationTask?.cancel()
                safetyObservationTask = nil
                safetyObservationPanel = nil
                viewModel.isViewActive = false
                viewModel.stopSnapshotPolling()
                coverageViewModel.tearDownSignalR()
            }
            .onChange(of: viewModel.currentJobThumbnailUrl) { _, path in
                if cameraSelectionForPath != path { cameraSelectionForPath = nil }
            }
            .onChange(of: viewModel.nfcScanError) { _, error in
                if error == nil { spoolAssignment.scanErrorAcknowledged(compactSheetRouter) }
            }
            .onChange(of: isShellTabSelected) { _, selected in
                handleTabSelection(selected)
            }
            .onChange(of: scenePhase) { _, newPhase in
                handleScenePhaseChange(newPhase)
                synchronizeSafetyObservation()
            }
            // Reacts to a page switch alone, independent of `scenePhase` (issue
            // #2522, Hicks review finding 19): leaving Status for another page
            // must stop camera polling immediately, not just the next
            // time the app backgrounds/foregrounds.
            .onChange(of: selectedPanel) { _, _ in
                viewModel.setSnapshotPollingAllowed(isStatusPageForeground)
                synchronizeSafetyObservation()
            }
            .onChange(of: guidedSwapEnabled) { _, isEnabled in
                guard !isEnabled, guidedSwapTarget != nil else { return }
                guidedSwapTarget = nil
                viewModel.showSpoolPicker = false
            }
    }

    private var commandContent: some View {
        navigationContent
            .refreshable {
                await PrinterDetailViewLifecycle.refresh(
                    viewModel: viewModel,
                    coverageViewModel: coverageViewModel,
                    refreshCoverage: filamentCoverageEnabled,
                    snapshotPollingAllowed: { isStatusPageForeground }
                )
                await viewModel.loadFilamentCommandCapabilities()
            }
            .alert(
                viewModel.pendingAction?.title ?? "Confirm",
                isPresented: $viewModel.showConfirmation,
                presenting: viewModel.pendingAction
            ) { _ in
                Button("Cancel", role: .cancel) {}
                Button("Confirm", role: .destructive) {
                    UIImpactFeedbackGenerator(style: .heavy).impactOccurred()
                    let task = Task { await viewModel.confirmAction() }
                    activeTasks.append(task)
                }
            } message: { action in
                Text(action.message)
            }
            .alert("Action Failed", isPresented: .constant(viewModel.actionError != nil)) {
                Button("OK") {
                    viewModel.actionError = nil
                    spoolAssignment.acknowledgeError(compactSheetRouter)
                }
            } message: {
                if let error = viewModel.actionError {
                    Text(error)
                }
            }
            .confirmationDialog(
                "Load filament?",
                isPresented: $showsFilamentLoadConfirmation,
                titleVisibility: .visible
            ) {
                Button("Load") { dispatchPhysicalFilamentCommand(load: true) }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("Requests a physical filament load. Confirm the assigned spool and printer before continuing.")
            }
            .confirmationDialog(
                "Unload filament?",
                isPresented: $showsFilamentUnloadConfirmation,
                titleVisibility: .visible
            ) {
                Button("Unload", role: .destructive) { dispatchPhysicalFilamentCommand(load: false) }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("Requests a physical filament unload. This does not clear the spool assignment.")
            }
            .alert("Start Failed", isPresented: .constant(viewModel.dispatchError != nil)) {
                Button("OK") { viewModel.dispatchError = nil }
            } message: {
                Text(viewModel.dispatchError ?? "")
            }
    }

    private var navigationContent: some View {
        pageContent
            // Stable, printer-scoped destination identifier so task-action routing
            // (#788) can assert it reached the exact printer and place a11y focus
            // there. Additive only — no behavior change.
            //
            // `.accessibilityElement(children: .contain)` (issue #2522): without
            // it, this identifier — set on a plain, non-rendering `VStack` —
            // bubbles down and OVERRIDES the explicit identifiers of multiple
            // distinct descendant elements (observed: the panel selector's own
            // `SegmentedControl` and the paging `TabView`'s internal
            // `CollectionView` both silently lost their own identifiers and
            // reported "printer.detail.root.<uuid>" instead once the
            // paged detail replaced the single old `ScrollView`).
            // `.contain` makes this VStack a genuine, opaque accessibility node
            // in its own right so its identifier stops leaking onto children
            // that already declare their own.
            .accessibilityElement(children: .contain)
            .accessibilityIdentifier("printer.detail.root.\(printerId.uuidString)")
            .navigationTitle("")
            .navigationBarBackButtonHidden()
            .toolbar(.hidden, for: .tabBar)
            .toolbar(.hidden, for: .navigationBar)
            .safeAreaInset(edge: .top, spacing: 0) {
                detailHeader
            }
    }

    /// One row at every text size: at accessibility sizes the web link is an
    /// icon, so the printer identity and panel selector keep their height on
    /// short phones (#4162).
    private var detailHeader: some View {
        HStack(spacing: 12) {
            Button {
                Self.returnToFarm(router: router)
            } label: {
                Text("‹ Farm")
                    .font(.body.weight(.medium))
                    .foregroundStyle(Color.pfTextPrimary)
                    .fixedSize(horizontal: false, vertical: true)
                    .frame(minHeight: 44)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .accessibilityIdentifier("printer.detail.farm")

            #if DEBUG
            if UITestSheetLifecycleProbe.isEnabled {
                Button("Diagnostic guided swap") {
                    router.pendingFilamentSwap = .init(
                        printerId: printerId, toolheadIndex: 0, jobId: nil
                    )
                    let task = Task { await consumePendingRouterIntents() }
                    activeTasks.append(task)
                }
                .accessibilityIdentifier("diagnostic.guided.swap")
            }
            #endif

            Spacer(minLength: 0)

            if let nativeWebURL = viewModel.nativeWebURL {
                Link(destination: nativeWebURL) {
                    Group {
                        if dynamicTypeSize.isAccessibilitySize {
                            Image(systemName: "arrow.up.right.square")
                                .font(.body.weight(.medium))
                                .frame(minWidth: 44, minHeight: 44)
                        } else {
                            Text("Open in web ↗")
                                .font(.subheadline.weight(.medium))
                                .fixedSize(horizontal: false, vertical: true)
                                .frame(minHeight: 44)
                        }
                    }
                    .foregroundStyle(Color.pfTextSecondary)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel("Open in web")
                .accessibilityIdentifier("printer.detail.web")
                .accessibilityHint("Opens the printer's native web interface.")
            }
        }
        .padding(.horizontal, 16)
        .frame(minHeight: 48)
        .background(Color.pfBackground)
    }

    private var pageContent: some View {
        VStack(spacing: 0) {
            // #789: shared stale banner — honest, read-only cached coverage.
            // Gated on `isStaleCacheReportable`, not `isShowingStaleCache`: the
            // latter is true from the instant the cache hydrates, which flashed
            // an "offline" banner on every healthy open of this screen.
            if filamentCoverageEnabled && coverageViewModel.isStaleCacheReportable {
                ConnectionStatusBar(
                    status: .offline,
                    lastConfirmedAt: coverageViewModel.cacheLastUpdatedAt,
                    hasCache: true
                )
            }
            if viewModel.isCachedRefreshFailed {
                PrinterDetailStaleRefreshBanner {
                    let task = Task { await viewModel.loadPrinter() }
                    activeTasks.append(task)
                }
            }
            Group {
                if let printer = viewModel.printer {
                    printerContent(printer)
                } else if let error = viewModel.errorMessage {
                    ContentUnavailableView {
                        Label("Error", systemImage: "exclamationmark.triangle")
                    } description: {
                        Text(error)
                    } actions: {
                        Button("Retry") {
                            let task = Task { await viewModel.loadPrinter() }
                            activeTasks.append(task)
                        }
                    }
                } else {
                    ProgressView("Loading printer…")
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                }
            }
        }
        // Replays parked deep-link intents whenever the printer becomes
        // confirmed: cached→canonical, or error→Retry success (#3528 B02/B06).
        .onChange(of: viewModel.printer != nil && !viewModel.isShowingCachedPrinter) { _, isConfirmed in
            guard isConfirmed else { return }
            let task = Task { await consumePendingRouterIntents() }
            activeTasks.append(task)
        }
    }

    private func handleTabSelection(_ selected: Bool) {
        guard viewModel.isViewActive else { return }
        if selected {
            viewModel.refreshAfterTabReturn()
            activeTasks.append(Task { await consumePendingRouterIntents() })
            return
        }
        showsFilamentLoadConfirmation = false
        showsFilamentUnloadConfirmation = false
        showsEjectConfirmation = false
        viewModel.showConfirmation = false
        // Only park a prompt that has not been confirmed. A submitted Ready
        // and its observation remain owned by this same detail.
        if viewModel.showNFCReadyConfirmation {
            viewModel.dismissReadyConfirmation()
            if readyVisit?.epoch == router.navigationEpoch,
               readyVisit?.generation == services.activeServerGeneration,
               router.pendingNFCReadyPrinterId == nil {
                router.pendingNFCReadyPrinterId = printerId
            }
        }
    }

    private func configureDetail() async {
        let generation = services.activeServerGeneration
        await services.awaitActiveServerSettled()
        guard !Task.isCancelled, services.activeServerGeneration == generation else {
            viewModel.clearCachedPrinter()
            return
        }
        // #3507: render the settled server's last-known printer immediately.
        if let cached = services.printerSummaryCache.printer(id: printerId, generation: generation) {
            viewModel.seedCachedPrinter(cached)
        }

        let composition = services.printerControlsComposition
        controlsComposition = composition
        viewModel.isViewActive = true
        viewModel.setSnapshotPollingAllowed(isStatusPageForeground)
        viewModel.configure(
            printerService: composition?.printerService ?? services.printerService,
            spoolService: services.spoolService
        )
        #if canImport(UIKit)
        if let nfc = services.nfcService {
            viewModel.configureNFCScanner(nfc)
        }
        #endif
        viewModel.configureSignalR(services.signalRService)
        viewModel.configurePredictive(services.predictiveService)
        viewModel.configureFailureDetection(services.failureDetectionService)
        viewModel.configureOperatorServices(
            jobService: services.jobService,
            maintenanceService: services.maintenanceService
        )
        viewModel.configureAutoDispatch(services.autoPrintService)
        await viewModel.loadPrinter()
        guard !Task.isCancelled, services.activeServerGeneration == generation else {
            viewModel.clearCachedPrinter()
            return
        }
        if let printer = viewModel.printer {
            await ensureControlsOwnerIfAvailable(for: printer)
        }
        await viewModel.loadOperatorSections()
        if let controlsViewModel {
            viewModel.adoptFilamentCommandCapabilities(
                controlsViewModel.capabilities,
                error: controlsViewModel.capabilityLoadError
            )
        } else {
            await viewModel.loadFilamentCommandCapabilities()
        }
        viewModel.setSnapshotPollingAllowed(isStatusPageForeground)
        await consumePendingRouterIntents()
    }

    /// Deep-link intents stay parked on the router until the printer is
    /// confirmed; the confirmation transition replays them (#3528 B02/B06).
    private func consumePendingRouterIntents() async {
        guard shellTab == .farm, !Task.isCancelled, viewModel.isViewActive,
              !viewModel.isShowingCachedPrinter, viewModel.printer != nil else { return }
        if let pendingId = router.pendingNFCReadyPrinterId, pendingId == viewModel.printerId {
            // An outgoing detail can finish its operator reads after another
            // notification for this printer has already parked a new intent.
            guard let visit = readyVisit else { return }
            func sameVisit() -> Bool {
                router.navigationEpoch == visit.epoch && services.activeServerGeneration == visit.generation
            }
            guard sameVisit(), router.selectedTab == .farm else { return }
            router.pendingNFCReadyPrinterId = nil
            let staged = await viewModel.prepareReadyConfirmation {
                sameVisit() && router.selectedTab == .farm
            }
            guard !Task.isCancelled, sameVisit(), viewModel.isViewActive else { return }
            if !staged, router.pendingNFCReadyPrinterId == nil {
                router.pendingNFCReadyPrinterId = pendingId
            }
        }
        if router.selectedTab == .farm, let target = router.pendingFilamentSwap, target.printerId == viewModel.printerId {
            router.pendingFilamentSwap = nil
            if guidedSwapEnabled {
                guidedSwapTarget = target
                viewModel.showSpoolPicker = true
            }
        }
    }

    private func loadFilamentCoverage() async {
        guard filamentCoverageEnabled else {
            coverageViewModel.disableForCapabilityGate()
            return
        }
        coverageViewModel.configure(coverageService: services.filamentCoverageService)
        coverageViewModel.configureSignalR(services.signalRService)
        coverageViewModel.configureCache(services.filamentCoverageReadCache)
        await coverageViewModel.hydrateFromCache()
        await coverageViewModel.load()
    }

    private func loadActiveSpoolLookup(_ authority: PrinterDetailSpoolLookupAuthority?) async {
        guard let authority else {
            spoolLookup.invalidate()
            return
        }
        await services.awaitActiveServerSettled()
        guard !Task.isCancelled,
              services.isActiveGeneration(authority.generation),
              activeSpoolLookupAuthority == authority else {
            return
        }
        let spoolService: any SpoolServiceProtocol = services.spoolService
        let authorityGeneration = authority.generation
        let isAuthorityCurrent: @MainActor () -> Bool = {
            activeSpoolLookupAuthority == authority
                && services.isActiveGeneration(authorityGeneration)
        }
        await spoolLookup.load(
            service: spoolService,
            authority: authority,
            isCurrent: isAuthorityCurrent
        )
    }

    private func handleScenePhaseChange(_ newPhase: ScenePhase) {
        switch newPhase {
        case .active:
            if viewModel.isViewActive {
                let task = Task {
                    await PrinterDetailViewLifecycle.willEnterForeground(
                        viewModel: viewModel,
                        coverageViewModel: coverageViewModel,
                        refreshCoverage: filamentCoverageEnabled,
                        snapshotPollingAllowed: selectedPanel == .status
                    )
                }
                activeTasks.append(task)
            }
        case .inactive, .background:
            viewModel.setSnapshotPollingAllowed(false)
        @unknown default:
            viewModel.setSnapshotPollingAllowed(false)
        }
    }

    // MARK: - Filament Section (issue #2522 — single #2519 PrinterFilamentSection,
    // replacing the old duplicate Filament Slots / Coverage / printer-spool blocks)

    private func filamentPresentation(_ printer: Printer) -> PrinterFilamentPresentation {
        let coverageState = PrinterDetailFilamentCoverageStateMapping.coverageState(
            featureEnabled: filamentCoverageEnabled,
            isFeatureDisabled: coverageViewModel.isFeatureDisabled,
            isPrinterNotFound: coverageViewModel.isPrinterNotFound,
            hasCoverage: coverageViewModel.coverage != nil,
            lastLoadError: coverageViewModel.lastLoadError
        )
        return PrinterFilamentPresentation(
            printer: printer,
            toolheads: viewModel.toolheads,
            spool: viewModel.effectiveSpoolInfo,
            coverage: coverageViewModel.coverage,
            coverageState: coverageState,
            // `PrinterDetailFilamentStaleMapping.isStale` — the RAW
            // `isShowingStaleCache` flag (Hicks review finding 16). While a
            // canonical refresh is still in flight the on-screen coverage is
            // UNCONFIRMED cached data; it must present as last-confirmed
            // with mutation actions disabled the whole time that flag is
            // set, not only once the refresh concludes. `isStaleCacheReportable`
            // (which additionally requires `hasConcludedCanonicalLoad`) stays
            // reserved for the connection-status banner above (line ~41),
            // which suppresses a premature "offline" flash — a different,
            // cosmetic concern from mutation-safety gating here.
            isStale: PrinterDetailFilamentStaleMapping.isStale(
                isShowingStaleCache: coverageViewModel.isShowingStaleCache
            ),
            supportedActions: PrinterDetailFilamentActionMapping.supportedActions(
                hasActiveSpool: viewModel.effectiveSpoolInfo?.hasActiveSpool ?? false
            )
        )
    }

    private func filamentActions(_ printer: Printer) -> [PrinterFilamentAction] {
        PrinterDetailFilamentActionMapping.actions(
            printerID: printer.id,
            hasActiveSpool: viewModel.effectiveSpoolInfo?.hasActiveSpool ?? false,
            isPerformingAction: viewModel.isPerformingAction || viewModel.isShowingCachedPrinter,
            nfcAvailable: services.nfcService?.isAvailable ?? false,
            isOnline: printer.isOnline,
            printerState: printer.state
        )
    }

    @MainActor
    private func handleFilamentAction(_ action: PrinterFilamentAction) {
        switch action.kind {
        case .set, .change:
            viewModel.loadFilament()
        case .clearAssignment:
            // Assignment-only (issue #2522 / #2519 integration contract):
            // NEVER alias to `ejectFilament()`, which also dispatches a
            // physical `unloadFilament()` POST. That combined operation
            // remains a distinct view-model operation.
            UIImpactFeedbackGenerator(style: .heavy).impactOccurred()
            let task = Task { await viewModel.clearActiveSpoolAssignment() }
            activeTasks.append(task)
        case .scanNFC:
            activeTasks.append(spoolAssignment.submit(.scanNFC, model: viewModel, router: compactSheetRouter))
        case .guidedSwap:
            // Not offered from this surface (see PrinterDetailFilamentActionMapping);
            // only reachable via the existing NFC deep link.
            break
        }
    }

    private func physicalFilamentCommandBlockedReason(load: Bool) -> String? {
        PrinterControlsAccess.sessionBlockedReason(
            authenticated: authViewModel.isAuthenticated,
            ready: !authViewModel.snapshotActivationPending,
            user: authViewModel.currentUser
        ) ?? viewModel.physicalFilamentCommandBlockedReason(for: load ? .load : .unload)
    }

    private func physicalFilamentControls() -> some View {
        let loadReason = physicalFilamentCommandBlockedReason(load: true)
        let unloadReason = physicalFilamentCommandBlockedReason(load: false)
        return VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text("Extruder")
                    .font(.caption.weight(.semibold))
                    .accessibilityAddTraits(.isHeader)
                    .accessibilityIdentifier("printer.detail.filament.extruder.heading")
                Spacer(minLength: 8)
            }
            // Stacks at accessibility sizes so neither label truncates.
            let buttonLayout = dynamicTypeSize.isAccessibilitySize
                ? AnyLayout(VStackLayout(spacing: 10))
                : AnyLayout(HStackLayout(spacing: 12))
            buttonLayout {
                Button {
                    showsFilamentLoadConfirmation = true
                } label: {
                    Label("Load", systemImage: "arrow.down.to.line.compact")
                        .frame(maxWidth: .infinity, minHeight: 44)
                }
                .buttonStyle(.borderedProminent)
                .disabled(loadReason != nil)
                .accessibilityLabel("Load filament")
                .accessibilityHint(loadReason ?? "Requests a physical filament load.")
                .accessibilityIdentifier("printer.detail.filament.load")

                Button {
                    showsFilamentUnloadConfirmation = true
                } label: {
                    Label("Unload", systemImage: "arrow.up.to.line.compact")
                        .frame(maxWidth: .infinity, minHeight: 44)
                }
                .buttonStyle(.bordered)
                .disabled(unloadReason != nil)
                .accessibilityLabel("Unload filament")
                .accessibilityHint(unloadReason ?? "Requests a physical filament unload without changing its assignment.")
                .accessibilityIdentifier("printer.detail.filament.unload")
            }
        }
        .padding(.top, 4)
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("printer.detail.filament.physicalControls")
    }

    @MainActor
    private func dispatchPhysicalFilamentCommand(load: Bool) {
        // Gated silently; the disabled button is the only signal (#3548).
        guard physicalFilamentCommandBlockedReason(load: load) == nil else { return }
        UIImpactFeedbackGenerator(style: load ? .medium : .heavy).impactOccurred()
        let task = Task {
            if load {
                await viewModel.loadPhysicalFilament()
            } else {
                await viewModel.unloadPhysicalFilament()
            }
        }
        activeTasks.append(task)
    }

    // MARK: - Main Content

    private func controlsAvailable(for printer: Printer) -> Bool {
        PrinterControlsAccess.isEntryVisible(
            for: printer,
            hasControlsOwner: controlsViewModel?.printer.id == printer.id
        )
    }

    /// An offline visit fetches setup capabilities only for Moonraker printers,
    /// which always build the owner for durable motion (#2678). Once built,
    /// retain the owner through tab, connectivity and preference transitions.
    @MainActor
    private func ensureControlsOwnerIfAvailable(for printer: Printer) async {
        guard !Task.isCancelled,
              let composition = controlsComposition,
              composition.identity == services.printerControlsComposition?.identity,
              PrinterDetailControlsOwnerMapping.shouldBuildOwner(
            existingOwnerPrinterID: controlsViewModel?.printer.id,
            printerID: printer.id,
            controlsAvailable: controlsAvailable(for: printer)
                || printer.backend == .moonraker,
            isPrinterConfirmed: !viewModel.isShowingCachedPrinter
        ) else { return }
        let vm = PrinterControlsViewModel(composition: composition, printer: printer)
        controlsViewModel = vm
        await vm.loadCapabilities()
        synchronizeSafetyObservation()
    }

    @MainActor
    private func synchronizeSafetyObservation() {
        guard scenePhase == .active,
              selectedPanel == .control || selectedPanel == .filament,
              let owner = controlsViewModel,
              !owner.isLoadingCapabilities else {
            safetyObservationTask?.cancel()
            safetyObservationTask = nil
            safetyObservationPanel = nil
            controlsViewModel?.suspendSafetyObservation()
            return
        }
        guard safetyObservationTask == nil || safetyObservationPanel != selectedPanel else { return }
        safetyObservationTask?.cancel()
        owner.suspendSafetyObservation()
        safetyObservationPanel = selectedPanel

        safetyObservationTask = Task {
            await owner.refreshSafetyEvidence()
            guard !Task.isCancelled else { return }
            synchronizeFilamentCommandCapabilities(from: owner)
            var cadence = PrinterDetailSafetyRefreshCadence()
            while !Task.isCancelled && owner.isActive {
                do {
                    try await Task.sleep(for: PrinterDetailSafetyRefreshCadence.statusInterval)
                } catch {
                    return
                }
                await owner.refreshSafetyEvidence(
                    refreshDiscovery: cadence.shouldRefreshDiscovery(at: .now)
                )
                guard !Task.isCancelled else { return }
                synchronizeFilamentCommandCapabilities(from: owner)
            }
        }
    }

    @MainActor
    private func synchronizeFilamentCommandCapabilities(from owner: PrinterControlsViewModel) {
        guard controlsViewModel === owner else { return }
        viewModel.adoptFilamentCommandCapabilities(
            owner.capabilities,
            error: owner.capabilityLoadError
        )
    }

    private func printerContent(_ printer: Printer) -> some View {
        PrinterDetailPanelsHost(
            selection: $selectedPanel,
            controlsAvailable: controlsAvailable(for: printer),
            printer: printer,
            status: { statusPage(printer) },
            control: { controlsPage(printer) },
            filament: { filamentPage(printer) },
            queue: {
                ScrollView { queueSection(printer).padding().padding(.bottom, 32) }
                    .background(Color.pfBackground)
            }
        )
        // Construction remains authorization-gated even though both pages exist.
        .task(id: printer.id) {
            await ensureControlsOwnerIfAvailable(for: printer)
        }
        .onChange(of: controlsComposition?.identity) { _, _ in
            let task = Task { await ensureControlsOwnerIfAvailable(for: printer) }
            activeTasks.append(task)
        }
        .onChange(of: viewModel.isShowingCachedPrinter) { _, isCached in
            guard !isCached else { return }
            let task = Task { await ensureControlsOwnerIfAvailable(for: printer) }
            activeTasks.append(task)
        }
        .onChange(of: controlsAvailable(for: printer)) { _, isAvailable in
            guard isAvailable else { return }
            let task = Task { await ensureControlsOwnerIfAvailable(for: printer) }
            activeTasks.append(task)
        }
        // Forwards every meaningful live snapshot to the owner regardless of
        // whether the Controls page is currently mounted, so pending
        // jog/preheat/home commands still resolve — and offline updates
        // still land — while Controls is offscreen.
        .onChange(of: PrinterControlsUpdateSignal(printer: printer)) { _, _ in
            controlsViewModel?.handlePrinterUpdate(printer)
        }
        .modifier(PrinterControlsAccessLifecycle(viewModel: controlsViewModel))
        .safeAreaInset(edge: .bottom, spacing: 0) {
            if selectedPanel == .control {
                emergencyStopActionBar(for: printer, fillsWidth: true)
            }
        }
    }

    @ViewBuilder
    private func readyNotice(onQueue: Bool = false) -> some View {
        let followUp = viewModel.readyFollowUp
        if viewModel.isSubmittingReady {
            Label("Submitting Ready request…", systemImage: "arrow.up.circle")
                .font(.subheadline)
                .fixedSize(horizontal: false, vertical: true)
        } else if viewModel.readyNeedsRefresh || (onQueue && viewModel.queueNeedsRefresh && !viewModel.readyBlocksStart) {
            HStack {
                if viewModel.isLoading {
                    Label("Refreshing printer and queue…", systemImage: "arrow.triangle.2.circlepath")
                        .fixedSize(horizontal: false, vertical: true)
                } else {
                    Label(
                        "Refresh the printer and queue before starting another job.",
                        systemImage: "exclamationmark.triangle.fill"
                    )
                    .fixedSize(horizontal: false, vertical: true)
                    Spacer(minLength: 0)
                    Button {
                        activeTasks.append(Task { await viewModel.loadPrinter() })
                    } label: {
                        Text("Retry")
                            .frame(minWidth: 44, minHeight: 44)
                            .contentShape(Rectangle())
                    }
                    .accessibilityLabel("Retry printer and queue refresh")
                }
            }
            .font(.subheadline)
        }
        if let message = followUp.pendingMessage ?? followUp.warning {
            HStack(alignment: .top) {
                Label {
                    Text(message)
                        .foregroundStyle(Color.pfTextPrimary)
                        .fixedSize(horizontal: false, vertical: true)
                } icon: {
                    Image(systemName: followUp.pendingMessage == nil
                          ? "exclamationmark.triangle.fill" : "clock.arrow.circlepath")
                        .foregroundStyle(Color.pfWarning)
                        .accessibilityHidden(true)
                }
                .font(.subheadline)
                .accessibilityElement(children: .combine)
                .accessibilityIdentifier("printer.detail.ready.notice")
                if followUp.warning != nil {
                    Spacer(minLength: 0)
                    Button {
                        if followUp.warning == message { followUp.reset() }
                    } label: {
                        Image(systemName: "xmark").frame(width: 44, height: 44)
                    }
                    .accessibilityLabel("Dismiss print update")
                }
            }
        }
    }

    private func statusPage(_ printer: Printer) -> some View {
        GeometryReader { geometry in
            let columns = PrinterDetailLayout.usesColumns(
                width: geometry.size.width, dynamicTypeSize: dynamicTypeSize
            )
            let compactCamera = sizeClass == .compact && geometry.size.width >= 375
                && dynamicTypeSize <= .large && cameraSelectionForPath != nil
                && cameraSelectionForPath == viewModel.currentJobThumbnailUrl
            ScrollView {
                VStack(alignment: .leading, spacing: 8) {
                    readyNotice()
                    cameraSection(
                        printer,
                        compactCamera: compactCamera,
                        maxMediaHeight: PrinterDetailCameraLayout.maximumHeight(containerHeight: geometry.size.height)
                    )
                    .frame(maxWidth: .infinity, alignment: .leading)
                    VStack(alignment: .leading, spacing: 8) {
                        let isLive = printer.isOnline && !viewModel.isShowingCachedPrinter
                        PrinterDetailTemperatureStrip(
                            hotend: .init(measured: printer.hotendTemp, target: printer.hotendTarget, isOnline: isLive),
                            bed: .init(measured: printer.bedTemp, target: printer.bedTarget, isOnline: isLive),
                            showsBed: viewModel.hasHeatedBed != false
                        )
                        currentJobBlock(printer)
                    }
                    .accessibilityElement(children: .contain)
                    .accessibilityIdentifier(
                        columns ? "printer.detail.columns" : "printer.detail.readingColumn"
                    )
                    .frame(maxWidth: .infinity, alignment: .leading)
                }
                .padding(.horizontal)
                .padding(.top, compactCamera ? 8 : nil)
                .padding(.bottom)
                .accessibilityElement(children: .contain)
                .accessibilityIdentifier("printer.detail.status.content")
            }
            .accessibilityIdentifier("printer.detail.status.scroll")
            .background(Color.pfBackground)
        }
    }

    private func filamentPage(_ printer: Printer) -> some View {
        let filamentSection = PrinterFilamentSection(
            presentation: filamentPresentation(printer),
            actions: filamentActions(printer),
            onAction: { handleFilamentAction($0) },
            showsAllActions: true,
            spoolDetailsByID: spoolLookup.spoolsByID,
            spoolLookupMessage: spoolLookup.statusMessage,
            isSpoolLookupPending: spoolLookup.isAwaitingResult
        )
        return ScrollView {
            VStack(alignment: .leading, spacing: 10) {
                filamentSection
                physicalFilamentControls()
                filamentSection.detailUnassignAction
            }
            .padding()
            .padding(.bottom, 32)
        }
        .background(Color.pfBackground)
    }

    /// Observe the persistent owner, never construct one inside a pager child.
    @ViewBuilder
    private func controlsPage(_ printer: Printer) -> some View {
        GeometryReader { geometry in
            ScrollView {
                VStack(alignment: .leading, spacing: 12) {
                    if !controlsAvailable(for: printer) {
                        PrinterDetailControlsUnavailable()
                    } else if let controlsViewModel {
                        PrinterInstrumentPanelControls(printer: printer, viewModel: controlsViewModel)
                        if controlsViewModel.safetyReadError != nil {
                            safetyRefresh(controlsViewModel)
                                .padding(12)
                                .background(Color.pfBackground, in: RoundedRectangle(cornerRadius: 8))
                        }
                    } else if controlsComposition == nil
                        || controlsComposition?.identity != services.printerControlsComposition?.identity {
                        reconnectToControl()
                    } else {
                        ProgressView("Loading controls...")
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal, PrinterDetailLayout.usesColumns(
                    width: geometry.size.width, dynamicTypeSize: dynamicTypeSize
                ) ? 24 : 16)
                .padding(.top, 16)
                // Keeps the last control above the Emergency Stop inset.
                .padding(.bottom, 22 + PrinterDetailLayout.emergencyStopClearance)
            }
            .background(Color.pfBackground)
        }
    }

    /// Short empty state when the server connection has not settled.
    private func reconnectToControl() -> some View {
        VStack(spacing: 12) {
            Text("Reconnect to control")
                .font(.subheadline.weight(.semibold))
            Button("Reconnect") {
                let task = Task { await configureDetail() }
                activeTasks.append(task)
            }
            .buttonStyle(.bordered)
            .frame(minHeight: 44)
            .accessibilityIdentifier("printer.detail.control.reconnect")
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 24)
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("printer.detail.control.reconnectState")
    }

    private func safetyRefresh(_ owner: PrinterControlsViewModel) -> some View {
        PrinterDetailSafetyRefresh(owner: owner) {
            let task = Task { await owner.refreshSafetyEvidence() }
            activeTasks.append(task)
        }
    }

    /// Eject clears assignment and requests physical unload; Unassign only
    /// clears inventory assignment.
    @ViewBuilder
    private func ejectFilamentUtility(_ printer: Printer) -> some View {
        if viewModel.effectiveSpoolInfo?.hasActiveSpool ?? false {
            PrinterDetailBorderedDestructiveButton(kind: .eject) {
                showsEjectConfirmation = true
            }
            .disabled(!viewModel.canEjectFilament)
            .accessibilityLabel("Eject filament: clears the spool assignment and physically unloads")
            .accessibilityHint(viewModel.canEjectFilament ? "" : "Available when the printer is online and idle.")
            .accessibilityIdentifier("printer.detail.filament.ejectFilament")
            .confirmationDialog("Eject filament?", isPresented: $showsEjectConfirmation, titleVisibility: .visible) {
                Button("Eject", role: .destructive) {
                    guard let task = viewModel.confirmEjectFilament() else { return }
                    UIImpactFeedbackGenerator(style: .heavy).impactOccurred()
                    activeTasks.append(task)
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("Clears the spool assignment and requests physical unload. Check the printer before confirming.")
            }
        }
    }

    // MARK: - Shared Run-Action Bar (issue #2522 / #2520)

    private func runActionPresentation(for printer: Printer) -> PrinterRunActionPresentation {
        PrinterDetailRunActionMapping.presentation(
            isOnline: printer.isOnline,
            isPrinting: viewModel.isPrinting,
            isPaused: viewModel.isPaused,
            isShowingCachedPrinter: viewModel.isShowingCachedPrinter,
            pendingKinds: viewModel.printControls.pendingKinds
        )
    }

    @MainActor
    private func handleRunAction(_ kind: PrinterRunActionKind) {
        switch kind {
        case .pause:
            UIImpactFeedbackGenerator(style: .medium).impactOccurred()
            let task = Task { await viewModel.pausePrinter() }
            activeTasks.append(task)
        case .resume:
            UIImpactFeedbackGenerator(style: .medium).impactOccurred()
            let task = Task { await viewModel.resumePrinter() }
            activeTasks.append(task)
        case .cancel:
            UIImpactFeedbackGenerator(style: .heavy).impactOccurred()
            viewModel.requestCancel()
        case .stop:
            UIImpactFeedbackGenerator(style: .heavy).impactOccurred()
            let task = Task { await viewModel.stopPrinter() }
            activeTasks.append(task)
        case .emergencyStop:
            viewModel.requestEmergencyStop()
        }
    }

    // MARK: - Current Job Block (progress · ETA · coverage · part)

    @ViewBuilder
    private func currentJobBlock(_ printer: Printer) -> some View {
        let jobName = printer.fileName ?? printer.jobName ?? viewModel.currentJob?.jobName
        VStack(alignment: .leading, spacing: 8) {
            if viewModel.showsCurrentJob {
                currentJobHeading(printer, jobName: jobName)

                // Progress (bar here, percent in the heading) shows only while
                // actively printing; an idle job shows neither.
                if viewModel.isActivelyPrinting, let progress = printer.progress, progress.isFinite {
                    PrintProgressBar(progress: min(max(progress, 0), 1), showLabel: false, height: 6)
                        .accessibilityIdentifier("printer.detail.job.progress")
                        .accessibilityHidden(true)
                }

                Group {
                    if dynamicTypeSize.isAccessibilitySize {
                        VStack(alignment: .leading, spacing: 8) {
                            if let remaining = viewModel.formattedTimeRemaining {
                                statusFact("Left", value: remaining, id: "remaining")
                            }
                            if let eta = viewModel.formattedEtaClock {
                                statusFact("Done at", value: eta, id: "eta")
                            }
                            layerFact(printer)
                        }
                    } else {
                        HStack(alignment: .top, spacing: 8) {
                            if let remaining = viewModel.formattedTimeRemaining {
                                statusFact("Left", value: remaining, id: "remaining")
                            }
                            if let eta = viewModel.formattedEtaClock {
                                statusFact("Done at", value: eta, id: "eta")
                            }
                            layerFact(printer)
                        }
                    }
                }
                .padding(.vertical, 2)
            } else {
                Text("No active print")
                    .font(.subheadline)
                    .foregroundStyle(Color.pfTextSecondary)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(12)
                    .background(Color.pfCard, in: RoundedRectangle(cornerRadius: 12))
                    .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(Color.pfBorder, lineWidth: 1))
                    .accessibilityIdentifier("printer.detail.job.empty")
            }
            PrinterRunActionBar(
                presentation: statusActions(for: printer),
                onSelect: { kind in handleRunAction(kind) }
            )
            PrintControlFeedbackView(feedback: viewModel.printControls.feedback)
        }
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("printer.detail.job")
    }

    private func currentJobHeading(_ printer: Printer, jobName: String?) -> some View {
        let progress = viewModel.isActivelyPrinting
            ? printer.progress.flatMap { $0.isFinite ? min(max($0, 0), 1) : nil }
            : nil
        let progressLabel = progress.map {
            "Print progress \(Int(($0 * 100).rounded())) percent"
        }

        let layout = dynamicTypeSize.isAccessibilitySize
            ? AnyLayout(VStackLayout(alignment: .leading, spacing: 4))
            : AnyLayout(HStackLayout(alignment: .firstTextBaseline, spacing: 12))

        return layout {
            if let progress, let progressLabel {
                Text("\(Int((progress * 100).rounded()))%")
                    .font(.system(.largeTitle, design: .rounded, weight: .bold))
                    .monospacedDigit()
                    .fixedSize(horizontal: false, vertical: true)
                    .accessibilityLabel(progressLabel)
            }
            Text(jobName ?? "Printing")
                .font(.headline)
                .fixedSize(horizontal: false, vertical: true)
                .accessibilityLabel(jobName.map { "Current print, \($0)" } ?? "Printing")
                .accessibilityIdentifier("printer.detail.job.name")
            if !dynamicTypeSize.isAccessibilitySize {
                Spacer(minLength: 0)
            }
        }
    }

    private func statusActions(for printer: Printer) -> PrinterRunActionPresentation {
        let allowed: Set<PrinterRunActionKind> = [.pause, .resume, .cancel]
        return PrinterRunActionPresentation(
            descriptors: runActionPresentation(for: printer).visibleDescriptors.filter {
                allowed.contains($0.kind)
            }
        )
    }

    /// Omitted when the printer reports no layer data, instead of a "--" cell.
    @ViewBuilder
    private func layerFact(_ printer: Printer) -> some View {
        let layer = viewModel.layerLabel(for: printer)
        if layer != PrinterDetailViewModel.missingValuePlaceholder {
            statusFact("Layer", value: layer, id: "layer")
        }
    }

    private func statusFact(_ title: String, value: String, id: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(title)
                .font(.body)
                .foregroundStyle(Color.pfTextSecondary)
            Text(value)
                .font(.body.weight(.semibold))
                .monospacedDigit()
                .fixedSize(horizontal: false, vertical: true)
                .accessibilityLabel(value)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .accessibilityElement(children: .combine)
        .accessibilityIdentifier("printer.detail.job.fact.\(id)")
    }

    // MARK: - Queue (server-ordered assigned jobs + reviewed-head start)

    private func queueSection(_ printer: Printer) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            readyNotice(onQueue: true)
            let active = viewModel.displayedQueueJobs.filter {
                ["starting", "printing", "paused"].contains($0.job.status.lowercased())
            }
            let assigned = viewModel.displayedQueueJobs.filter {
                $0.job.status.lowercased() == "assigned"
            }
            let queued = viewModel.nextQueuedJobs

            if active.isEmpty && assigned.isEmpty && queued.isEmpty {
                if !viewModel.readyAwaitingQueue && !viewModel.queueNeedsRefresh {
                    operatorEmptyState(icon: "tray", message: "No active or queued jobs for this printer")
                }
            } else {
                if let next = queued.first {
                    VStack(alignment: .leading, spacing: 10) {
                        Text("Up next")
                            .font(.headline)
                        queueRow(next, printer: printer)
                    }
                    .padding(14)
                    .background(Color.pfSuccess.opacity(0.1), in: RoundedRectangle(cornerRadius: 14))
                    .overlay(
                        RoundedRectangle(cornerRadius: 14)
                            .strokeBorder(Color.pfSuccess.opacity(0.3), lineWidth: 1)
                    )
                }
                let later = Array(queued.dropFirst())
                let following = active + assigned + later
                if !following.isEmpty {
                    queueSectionHeader("Then", count: following.count)
                    ForEach(following) { job in compactQueueRow(job) }
                }
            }
        }
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("printer.detail.queue")
    }

    private func queueSectionHeader(_ title: String, count: Int) -> some View {
        HStack {
            Text(title)
                .font(.subheadline.weight(.semibold))
                .foregroundStyle(Color.pfTextSecondary)
            Spacer()
            Text("\(count)")
                .font(.caption.monospacedDigit())
                .foregroundStyle(Color.pfTextTertiary)
        }
        .padding(.top, 4)
        .accessibilityElement(children: .combine)
    }

    private func compactQueueRow(_ job: QueuedPrintJobResponse) -> some View {
        let title = job.displayName
        return HStack(spacing: 10) {
            AuthenticatedJobThumbnail(
                path: job.gcodeFile?.thumbnailUrl ?? job.job.thumbnailUrl,
                apiClient: services.apiClient,
                size: 40,
                accessibilityLabel: "Thumbnail for \(title)",
                identifier: "printer.detail.queue.thumbnail.\(job.id)"
            )
            VStack(alignment: .leading, spacing: 3) {
                Text(title)
                    .font(.subheadline.weight(.medium))
                    .lineLimit(1)
                Text(job.job.printerName ?? job.job.status)
                    .font(.caption)
                    .foregroundStyle(Color.pfTextSecondary)
                    .lineLimit(1)
            }
            Spacer()
            if job.job.priority == .high || job.job.priority == .urgent {
                Text(job.job.priority == .urgent ? "Urgent" : "High")
                    .font(.caption2.weight(.semibold))
                    .foregroundStyle(job.job.priority == .urgent ? Color.pfError : Color.pfWarning)
            }
            if let duration = job.job.estimatedDuration {
                Text(duration.durationFormatted)
                    .font(.caption.monospacedDigit())
                    .foregroundStyle(Color.pfTextSecondary)
            }
        }
        .padding(.vertical, 6)
        .accessibilityElement(children: .combine)
        .accessibilityIdentifier("printer.detail.queue.row.\(job.id)")
    }

    private func queueRow(_ job: QueuedPrintJobResponse, printer: Printer) -> some View {
        let match = viewModel.matchState(for: job)
        let title = job.displayName
        return VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .top, spacing: 12) {
                AuthenticatedJobThumbnail(
                    path: job.gcodeFile?.thumbnailUrl ?? job.job.thumbnailUrl,
                    apiClient: services.apiClient,
                    size: 48,
                    accessibilityLabel: "Thumbnail for \(title)",
                    identifier: "printer.detail.queue.thumbnail.\(job.id)"
                )
                VStack(alignment: .leading, spacing: 5) {
                    Text(title)
                        .font(.headline)
                        .fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 6) {
                        Text(job.gcodeFile?.materialType ?? job.job.filamentName ?? "Material unavailable")
                            .font(.caption)
                            .foregroundStyle(Color.pfTextSecondary)
                        if let duration = job.job.estimatedDuration {
                            Text("· \(duration.durationFormatted)")
                                .font(.caption.monospacedDigit())
                                .foregroundStyle(Color.pfTextSecondary)
                        }
                    }
                }
                Spacer(minLength: 4)
                if job.job.priority == .high || job.job.priority == .urgent {
                    Text(job.job.priority == .urgent ? "Urgent" : "High")
                        .font(.caption2.weight(.semibold))
                        .foregroundStyle(job.job.priority == .urgent ? Color.pfError : Color.pfWarning)
                }
            }

            HStack(spacing: 6) {
                Image(systemName: match.systemImage)
                    .font(.caption2)
                    .accessibilityHidden(true)
                Text(match.label)
                    .font(.caption)
            }
            .foregroundStyle(matchTint(match))
            .accessibilityElement(children: .combine)
            .accessibilityLabel(match.label)

            Button {
                let task = Task { await viewModel.startNextJob(job) }
                activeTasks.append(task)
            } label: {
                Label("Start next job", systemImage: "play.fill")
                    .font(.subheadline)
                    .frame(maxWidth: .infinity, minHeight: 44)
            }
            .buttonStyle(.borderedProminent)
            .tint(Color.pfSuccess)
            .disabled(!printer.isOnline || !viewModel.isIdle
                      || viewModel.isDispatching || viewModel.isPerformingAction
                      || viewModel.readyBlocksStart || viewModel.queueNeedsRefresh
                      || viewModel.isShowingCachedPrinter
                      || job.job.rowVersion?.isEmpty != false)
            .disabled(!(authViewModel.currentUser?.permissions.contains("queue:start") == true
                        || authViewModel.currentUser?.roles.contains("farm_admin") == true))
            .accessibilityIdentifier("printer.detail.queue.dispatch.\(job.id)")
            .accessibilityLabel("Start \(title) on this printer")
        }
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("printer.detail.queue.row.\(job.id)")
    }

    static func returnToFarm(router: AppRouter) {
        router.returnToFarmRoot()
    }

    private func matchTint(_ state: PrinterDetailViewModel.QueueMatchState) -> Color {
        switch state {
        case .match: Color.green
        case .mismatch: Color.pfError
        case .unknown: Color.pfTextSecondary
        }
    }

    // MARK: - Shared operator helpers

    private func operatorEmptyState(icon: String, message: String) -> some View {
        HStack(spacing: 8) {
            Image(systemName: icon)
                .font(.subheadline)
                .foregroundStyle(Color.pfTextTertiary)
                .accessibilityHidden(true)
            Text(message)
                .font(.subheadline)
                .foregroundStyle(Color.pfTextSecondary)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 0)
        }
        .padding()
        .operatorCard()
    }

    // MARK: - Camera Snapshot

    private struct PreviewRequest: Equatable {
        let path: String?
        let retry: Int
    }

    private func cameraSection(_ printer: Printer, compactCamera: Bool, maxMediaHeight: CGFloat) -> some View {
        let hasCamera = hasUsableCamera(for: printer)
        let previewPath = viewModel.currentJobThumbnailUrl
        let previewImage = printPreviewPath == previewPath ? printPreviewImage : nil
        let previewPending = previewPath != nil && printPreviewPath != previewPath
        let offersPreview = previewPending || previewImage != nil
        let showsPreview = offersPreview && (!hasCamera || cameraSelectionForPath != previewPath)
        let inlineSwitch = compactCamera && hasCamera && offersPreview && !showsPreview
        let mediaSwitch = Button {
            cameraSelectionForPath = showsPreview ? previewPath : nil
        } label: {
            Label(showsPreview ? "Show camera" : "Show model",
                  systemImage: showsPreview ? "video" : "cube")
                .font(.subheadline.weight(.semibold))
                .frame(maxWidth: inlineSwitch ? nil : .infinity, minHeight: 44)
                .contentShape(Rectangle())
        }
        .foregroundStyle(Color.pfTextPrimary)
        .accessibilityIdentifier("printer.detail.media.switch")
        return VStack(spacing: 0) {
            HStack(spacing: 8) {
                Text(showsPreview ? "Print preview" : "Camera")
                    .font(.subheadline.weight(.semibold))
                    .foregroundStyle(Color.pfTextPrimary)
                    .fixedSize(horizontal: false, vertical: true)
                    .accessibilityAddTraits(.isHeader)
                    .accessibilityIdentifier("printer.detail.camera.title")

                Spacer(minLength: 0)

                if inlineSwitch {
                    mediaSwitch
                }

                if !hasCamera, !showsPreview {
                    // Collapsed: no empty media card when there is nothing to show.
                    Text("No camera available")
                        .font(.footnote)
                        .foregroundStyle(Color.pfTextSecondary)
                        .fixedSize(horizontal: false, vertical: true)
                        .padding(.trailing, 8)
                        .accessibilityIdentifier("printer.detail.camera.unavailable")
                }

                if !showsPreview, viewModel.cameraPreviewMode != .unsupported,
                   viewModel.snapshotData != nil || printer.cameraSnapshotUrl != nil
                    || viewModel.cameraPreviewMode == .snapshotPolling
                    || (viewModel.showLivestream && viewModel.canShowLivestream) {
                    Button {
                        viewModel.rotateCameraView()
                    } label: {
                        Image(systemName: "rotate.right")
                            .font(.subheadline.weight(.semibold))
                            .frame(width: 44, height: 44)
                            .contentShape(Rectangle())
                    }
                    .accessibilityLabel("Rotate camera view")
                    .accessibilityIdentifier("printer.detail.camera.rotate")

                    // Same header in every mode: live refresh reconnects the stream.
                    let refreshesStream = viewModel.showLivestream && viewModel.canShowLivestream
                        && viewModel.cameraPreviewMode != .snapshotPolling
                    Button {
                        if refreshesStream {
                            cameraReloadToken += 1
                        } else {
                            let task = Task { _ = await viewModel.refreshSnapshot() }
                            activeTasks.append(task)
                        }
                    } label: {
                        Image(systemName: "arrow.clockwise")
                            .font(.subheadline.weight(.semibold))
                            .frame(width: 44, height: 44)
                            .contentShape(Rectangle())
                    }
                    .disabled(!refreshesStream && viewModel.isLoadingSnapshot)
                    .accessibilityLabel(refreshesStream ? "Reconnect camera stream" : "Refresh camera snapshot")
                    .accessibilityIdentifier("printer.detail.camera.refresh")
                }
            }
            .frame(minHeight: 44)
            .padding(.leading, 12)
            .padding(.trailing, 4)
            .accessibilityElement(children: .contain)
            .accessibilityIdentifier("printer.detail.camera.header")

            if showsPreview {
                if let previewImage {
                    Image(uiImage: previewImage)
                        .resizable()
                        .scaledToFit()
                        .frame(maxWidth: PrinterDetailCameraLayout.maximumWidth(
                            aspect: PrinterDetailCameraLayout.aspectRatio(imageSize: previewImage.size, rotation: 0),
                            maxHeight: maxMediaHeight
                        ))
                        .frame(maxWidth: .infinity)
                        .background(PrinterDetailCameraLayout.surfaceColor(of: previewImage).map(Color.init(uiColor:)) ?? .pfCard)
                        .accessibilityLabel("Current print preview")
                        .accessibilityIdentifier("printer.detail.camera.media")
                } else {
                    ProgressView("Loading print preview")
                        .padding()
                }
            } else if hasCamera {
                cameraPreview(printer, maxMediaHeight: maxMediaHeight)
                    .frame(maxWidth: .infinity)
                    .accessibilityElement(children: .contain)
                    .accessibilityIdentifier("printer.detail.camera.media")
                    .overlay(alignment: .bottomTrailing) { cameraModeToggle() }
            }
            if hasCamera, offersPreview {
                if !inlineSwitch {
                    mediaSwitch
                }
            } else if previewPath != nil, !offersPreview {
                Button {
                    cameraSelectionForPath = nil
                    previewRetry += 1
                } label: {
                    Label("Retry model preview", systemImage: "arrow.clockwise")
                        .font(.subheadline.weight(.semibold))
                        .frame(maxWidth: .infinity, minHeight: 44)
                        .contentShape(Rectangle())
                }
                .foregroundStyle(Color.pfTextPrimary)
                .accessibilityIdentifier("printer.detail.media.retry")
            }
        }
        .clipShape(RoundedRectangle(cornerRadius: 12))
        .background(Color.pfCard, in: RoundedRectangle(cornerRadius: 12))
        .overlay(
            RoundedRectangle(cornerRadius: 12)
                .strokeBorder(Color.pfBorder, lineWidth: 1)
        )
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("printer.detail.hero")
        .task(id: PreviewRequest(path: previewPath, retry: previewRetry)) {
            await loadPrintPreview(printer: printer, path: previewPath)
        }
        .onDisappear {
            printPreviewImage = nil
            printPreviewPath = nil
        }
    }

    /// Live/snapshot switch sits on the media so the header stays identical in every mode.
    @ViewBuilder
    private func cameraModeToggle() -> some View {
        if viewModel.canShowLivestream {
            Button {
                withAnimation { viewModel.showLivestream.toggle() }
            } label: {
                Image(systemName: viewModel.showLivestream ? "photo" : "video.fill")
                    .font(.subheadline.weight(.semibold))
                    .frame(width: 44, height: 44)
                    .background(.ultraThinMaterial, in: Circle())
                    .contentShape(Circle())
            }
            .padding(8)
            .accessibilityLabel(viewModel.showLivestream ? "Switch to snapshot" : "Switch to livestream")
            .accessibilityIdentifier("printer.detail.camera.livetoggle")
        }
    }

    private func hasUsableCamera(for printer: Printer) -> Bool {
        if viewModel.snapshotData != nil { return true }
        switch viewModel.cameraPreviewMode {
        case .mjpegStream:
            // A stream-only camera stays mounted in snapshot mode so the
            // live/snapshot toggle on the media remains reachable.
            let streamReachable = (viewModel.showLivestream || viewModel.canShowLivestream)
                && resolvedCameraURL(printer.cameraStreamUrl) != nil
            return streamReachable || CameraURLResolver.isSnapshotReference(printer.cameraSnapshotUrl)
        case .snapshotPolling, .directSnapshot:
            return viewModel.cameraPreviewMode == .snapshotPolling
                ? printer.isOnline
                : CameraURLResolver.isSnapshotReference(printer.cameraSnapshotUrl)
        case .unsupported, .none:
            return false
        }
    }

    /// Camera routes are server-relative proxy paths; resolve them against the active server.
    private func resolvedCameraURL(_ value: String?) -> URL? {
        CameraURLResolver.resolve(value, baseURL: serverRegistry.activeServer?.baseURL)
    }

    @MainActor
    private func loadPrintPreview(printer: Printer, path: String?) async {
        printPreviewImage = nil
        printPreviewPath = nil
        guard let path else { return }
        do {
            let data = try await services.printerService.getCurrentJobThumbnail(id: printer.id, path: path)
            guard !Task.isCancelled,
                  viewModel.printer?.id == printer.id,
                  viewModel.currentJobThumbnailUrl == path else { return }
            printPreviewImage = UIImage(data: data)
            printPreviewPath = path
            if printPreviewImage == nil { Self.logger.notice("Current-job preview is not a decodable image") }
        } catch {
            guard !Task.isCancelled, viewModel.currentJobThumbnailUrl == path else { return }
            printPreviewPath = path
            Self.logger.notice("Current-job preview unavailable")
        }
    }

    @ViewBuilder
    private func cameraPreview(_ printer: Printer, maxMediaHeight: CGFloat) -> some View {
        switch viewModel.cameraPreviewMode {
        case .mjpegStream:
            #if canImport(UIKit)
            // `isStatusPageForeground` (issue #2522, Hicks review finding
            // 19): native `TabView` paging keeps this page mounted
            // alongside Controls for swipe animation, so without this gate
            // the live `MJPEGStreamContainer` (a `UIViewRepresentable`
            // backed by a persistent WKWebView connection) would keep
            // streaming off-screen. Falling through to the snapshot/
            // placeholder branches when not foreground tears the stream
            // down without touching `viewModel.showLivestream` or
            // `cameraRotation`, so returning to Status resumes the SAME
            // camera state the user left, not a reset one.
            if viewModel.showLivestream,
               isStatusPageForeground,
               let streamUrl = resolvedCameraURL(printer.cameraStreamUrl) {
                MJPEGStreamContainer(
                    url: streamUrl,
                    rotation: viewModel.cameraRotation,
                    maxHeight: maxMediaHeight,
                    credentials: { [apiClient = services.apiClient] in
                        await apiClient?.currentCameraCredentials()
                    }
                )
                .id(cameraReloadToken)
            } else if printer.cameraAccessMode == .streamOnly,
                      viewModel.canShowLivestream,
                      !viewModel.showLivestream {
                streamOnlySnapshotPreview(printer: printer, maxMediaHeight: maxMediaHeight)
            } else if let data = viewModel.snapshotData {
                snapshotImage(from: data, maxHeight: maxMediaHeight)
            } else if CameraURLResolver.isSnapshotReference(printer.cameraSnapshotUrl) {
                authenticatedSnapshotImage(printerId: printer.id)
            } else {
                noCameraPlaceholder()
            }
            #else
            if printer.cameraAccessMode == .streamOnly,
               viewModel.canShowLivestream,
               !viewModel.showLivestream {
                streamOnlySnapshotPreview(printer: printer, maxMediaHeight: maxMediaHeight)
            } else if let data = viewModel.snapshotData {
                snapshotImage(from: data, maxHeight: maxMediaHeight)
            } else if CameraURLResolver.isSnapshotReference(printer.cameraSnapshotUrl) {
                authenticatedSnapshotImage(printerId: printer.id)
            } else {
                noCameraPlaceholder()
            }
            #endif
        case .snapshotPolling:
            if let data = viewModel.snapshotData {
                snapshotImage(from: data, maxHeight: maxMediaHeight)
            } else if viewModel.isLoadingSnapshot {
                loadingSnapshotPlaceholder()
            } else {
                snapshotUnavailable()
            }
        case .directSnapshot:
            if let data = viewModel.snapshotData {
                snapshotImage(from: data, maxHeight: maxMediaHeight)
            } else if CameraURLResolver.isSnapshotReference(printer.cameraSnapshotUrl) {
                authenticatedSnapshotImage(printerId: printer.id)
            } else {
                snapshotUnavailable()
            }
        case .unsupported:
            unsupportedCameraPlaceholder()
        case .none:
            noCameraPlaceholder()
        }
    }

    @ViewBuilder
    private func streamOnlySnapshotPreview(printer: Printer, maxMediaHeight: CGFloat) -> some View {
        if let data = viewModel.snapshotData {
            snapshotImage(from: data, maxHeight: maxMediaHeight)
                .overlay(alignment: .bottomLeading) { liveViewPausedBadge() }
        } else if CameraURLResolver.isSnapshotReference(printer.cameraSnapshotUrl) {
            authenticatedSnapshotImage(printerId: printer.id)
                .overlay(alignment: .bottomLeading) { liveViewPausedBadge() }
        } else {
            liveViewPausedPlaceholder()
        }
    }

    #if canImport(UIKit)
    private func snapshotImage(from data: Data, maxHeight: CGFloat) -> some View {
        Group {
            if let uiImage = UIImage(data: data) {
                let rotation = viewModel.cameraRotation
                let quarterTurn = PrinterDetailCameraLayout.isQuarterTurn(rotation)
                let aspect = PrinterDetailCameraLayout.aspectRatio(imageSize: uiImage.size, rotation: rotation)
                Color.clear
                    .aspectRatio(aspect, contentMode: .fit)
                    .frame(maxWidth: PrinterDetailCameraLayout.maximumWidth(aspect: aspect, maxHeight: maxHeight))
                    .overlay {
                        GeometryReader { geometry in
                            Image(uiImage: uiImage)
                                .resizable()
                                .scaledToFit()
                                .accessibilityLabel("Printer camera snapshot")
                                .frame(
                                    width: quarterTurn ? geometry.size.height : geometry.size.width,
                                    height: quarterTurn ? geometry.size.width : geometry.size.height
                                )
                                .rotationEffect(.degrees(Double(rotation)))
                                .frame(width: geometry.size.width, height: geometry.size.height)
                        }
                    }
                    .clipped()
                    .frame(maxWidth: .infinity)
                    .background(Color.pfCard)
            } else {
                snapshotUnavailable()
            }
        }
    }
    #else
    private func snapshotImage(from data: Data, maxHeight: CGFloat) -> some View {
        snapshotUnavailable()
    }
    #endif

    /// Loads the snapshot through the authenticated printer service; once it arrives,
    /// `viewModel.snapshotData` switches the preview to `snapshotImage(from:)`.
    @ViewBuilder
    private func authenticatedSnapshotImage(printerId: UUID) -> some View {
        Group {
            if directSnapshotLoadFailedFor == printerId, !viewModel.isLoadingSnapshot {
                snapshotUnavailable()
            } else {
                ProgressView()
                    .frame(height: 200)
                    .frame(maxWidth: .infinity)
            }
        }
        .task(id: printerId) {
            directSnapshotLoadFailedFor = nil
            let loaded = await viewModel.refreshSnapshot()
            guard !Task.isCancelled else { return }
            directSnapshotLoadFailedFor = loaded ? nil : printerId
        }
    }

    private func noCameraPlaceholder() -> some View {
        VStack(spacing: 8) {
            Image(systemName: "camera.fill")
                .font(.title)
                .foregroundStyle(Color.pfTextTertiary)
            Text("No camera available")
                .font(.subheadline)
                .foregroundStyle(Color.pfTextSecondary)
        }
        .frame(height: 120)
        .frame(maxWidth: .infinity)
    }

    private func liveViewPausedPlaceholder() -> some View {
        liveViewPausedLabel()
            .frame(height: 120)
            .frame(maxWidth: .infinity)
    }

    private func liveViewPausedBadge() -> some View {
        liveViewPausedLabel()
            .padding(.horizontal, 12)
            .padding(.vertical, 8)
            .background(.ultraThinMaterial, in: Capsule())
            .padding(8)
    }

    private func liveViewPausedLabel() -> some View {
        Text("Live view paused")
            .font(.subheadline)
            .foregroundStyle(Color.pfTextSecondary)
            .accessibilityIdentifier("printer.detail.camera.livepaused")
    }

    private func unsupportedCameraPlaceholder() -> some View {
        VStack(spacing: 8) {
            Image(systemName: "video.slash.fill")
                .font(.title)
                .foregroundStyle(Color.pfTextTertiary)
            Text("No live preview available")
                .font(.subheadline)
                .foregroundStyle(Color.pfTextSecondary)
        }
        .frame(height: 120)
        .frame(maxWidth: .infinity)
    }

    private func loadingSnapshotPlaceholder() -> some View {
        VStack(spacing: 8) {
            ProgressView()
            Text("Loading snapshot…")
                .font(.caption)
                .foregroundStyle(Color.pfTextSecondary)
        }
        .frame(height: 200)
        .frame(maxWidth: .infinity)
    }

    private func snapshotUnavailable() -> some View {
        VStack(spacing: 8) {
            Image(systemName: "photo.badge.exclamationmark")
                .font(.title)
                .foregroundStyle(Color.pfTextTertiary)
            Text("Snapshot unavailable")
                .font(.subheadline)
                .foregroundStyle(Color.pfTextSecondary)
        }
        .frame(height: 200)
        .frame(maxWidth: .infinity)
    }
}

struct PrinterDetailBorderedDestructiveButton: View {
    enum Kind {
        case eject
        case cancel

        var title: String {
            switch self {
            case .eject: "Eject"
            case .cancel: "Cancel"
            }
        }

        var systemImage: String {
            switch self {
            case .eject: "eject.fill"
            case .cancel: "xmark.circle.fill"
            }
        }

        var minimumHeight: CGFloat? {
            switch self {
            case .eject: nil
            case .cancel: 44
            }
        }
    }

    let kind: Kind
    let action: () -> Void

    var body: some View {
        Button(role: .destructive, action: action) {
            Label(kind.title, systemImage: kind.systemImage)
                .frame(maxWidth: .infinity, minHeight: kind.minimumHeight)
        }
        .buttonStyle(.bordered)
        .tint(Color.pfError)
    }
}

@MainActor
enum PrinterDetailViewLifecycle {
    /// - Parameter snapshotPollingAllowed: a closure, not a precomputed
    ///   `Bool` (issue #2522, Hicks review finding 23). This is applied
    ///   AFTER `loadPrinter()`/`coverageViewModel.load()`'s awaits, which a
    ///   pull-to-refresh can leave in flight for a while; evaluating the
    ///   gate eagerly at the call site — as a plain `Bool` argument would —
    ///   captures whatever page/scene state was current when refresh
    ///   STARTED, not when it actually applies the result. If the operator
    ///   switches pages mid-refresh (Status → Control or back), that stale
    ///   snapshot would restart polling on a now-hidden Controls page, or
    ///   stop it on a now-visible Status page — the opposite of current
    ///   reality. A closure re-reads the caller's live state at the exact
    ///   moment it is invoked, below.
    static func refresh(
        viewModel: PrinterDetailViewModel,
        coverageViewModel: PrinterFilamentCoverageViewModel,
        refreshCoverage: Bool,
        snapshotPollingAllowed: @escaping () -> Bool
    ) async {
        await viewModel.loadPrinter()
        if refreshCoverage {
            await coverageViewModel.load()
        }
        viewModel.setSnapshotPollingAllowed(snapshotPollingAllowed())
    }

    static func willEnterForeground(
        viewModel: PrinterDetailViewModel,
        coverageViewModel: PrinterFilamentCoverageViewModel,
        refreshCoverage: Bool,
        snapshotPollingAllowed: Bool
    ) async {
        guard viewModel.isViewActive else { return }
        viewModel.setSnapshotPollingAllowed(snapshotPollingAllowed)
        if refreshCoverage {
            await coverageViewModel.load()
        }
    }
}

// MARK: - Operator card styling (issue #712)

private extension View {
    /// Shared card chrome for the operator-first sections so every block reads
    /// as a consistent, tappable surface.
    func operatorCard() -> some View {
        background(Color.pfCard, in: RoundedRectangle(cornerRadius: 12))
            .overlay(
                RoundedRectangle(cornerRadius: 12)
                    .strokeBorder(Color.pfBorder, lineWidth: 1)
            )
    }
}

/// Offline Control page: controls are hidden with no visible lockout banner
/// (#3548). VoiceOver keeps a short hint.
struct PrinterDetailControlsUnavailable: View {
    var body: some View {
        Color.clear
            .frame(maxWidth: .infinity, minHeight: 1, maxHeight: 1)
            .accessibilityElement()
            .accessibilityLabel("Controls")
            .accessibilityHint("Available when the printer is online.")
            .accessibilityIdentifier("printer.detail.control.unavailable")
    }
}
