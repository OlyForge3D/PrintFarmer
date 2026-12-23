import SwiftUI

// MARK: - Panel identity (issue #2522)

/// Stable identifier for the four printer-detail pages. Transient UI state
/// only — never persisted, never part of the routing/deep-link vocabulary.
/// Session identity remains registered server + printer UUID; this enum only
/// tracks which page is currently on screen.
enum PrinterDetailPanel: String, CaseIterable, Hashable, Sendable {
    case status
    case control
    case filament
    case queue

    var title: String {
        switch self {
        case .status: return "Status"
        case .control: return "Control"
        case .filament: return "Filament"
        case .queue: return "Queue"
        }
    }

    /// Reserved by epic #2518: `printer.detail.panel.status` / `.control`.
    var accessibilityIdentifier: String {
        "printer.detail.panel.\(rawValue)"
    }
}

// MARK: - Panels host (pure paging shell)

/// Paging shell for Status, Control, Filament and Queue.
///
/// Purely a layout shell: a labeled selector plus native horizontal paging
/// over the pages the caller supplies. The host owns NO models,
/// services, camera, sheets, or confirmations — those stay in
/// `PrinterDetailView` per the epic's "page selection sits above ownership"
/// contract. Both the selector tap and a horizontal swipe update the same
/// `selection` binding, so the two can never disagree.
struct PrinterDetailPanelsHost<Status: View, Control: View, Filament: View, Queue: View>: View {
    @Binding var selection: PrinterDetailPanel
    let controlsAvailable: Bool
    var printer: Printer? = nil
    @ViewBuilder let status: () -> Status
    @ViewBuilder let control: () -> Control
    @ViewBuilder let filament: () -> Filament
    @ViewBuilder let queue: () -> Queue
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var compactIdentityHeight: CGFloat = 0
    @State private var selectorRowHeight: CGFloat = 0
    @State private var pagerHeight: CGFloat = 0
    @State private var revealGeneration = 0

    /// Discoverability is independent of command authorization. The Controls
    /// page explains unavailable access instead of removing the destination.
    static func availablePanels(controlsAvailable: Bool) -> [PrinterDetailPanel] {
        PrinterDetailPanel.allCases
    }

    /// Retain the chosen destination through offline/preference transitions.
    static func resolvedSelection(
        current: PrinterDetailPanel,
        controlsAvailable: Bool
    ) -> PrinterDetailPanel {
        current
    }

    var body: some View {
        GeometryReader { geometry in
            let inset: CGFloat = PrinterDetailLayout.usesColumns(
                width: geometry.size.width, dynamicTypeSize: dynamicTypeSize
            ) ? 24 : 16
            HeaderPageLayout(minimumPageHeight: Self.minimumPageHeight) {
                ViewThatFits(in: .vertical) {
                    header(inset: inset)
                    scrollableHeader(
                        inset: inset,
                        height: max(0, geometry.size.height - Self.minimumPageHeight)
                    )
                }

                TabView(selection: pagerSelection) {
                    page(status(), panel: .status).tag(PrinterDetailPanel.status)
                    page(control(), panel: .control).tag(PrinterDetailPanel.control)
                    page(filament(), panel: .filament).tag(PrinterDetailPanel.filament)
                    page(queue(), panel: .queue).tag(PrinterDetailPanel.queue)
                }
                #if os(iOS)
                .tabViewStyle(.page(indexDisplayMode: .never))
                #endif
                .onGeometryChange(for: CGFloat.self) { $0.size.height } action: { pagerHeight = $0 }
            }
        }
        .onChange(of: controlsAvailable) { _, newValue in
            selection = Self.resolvedSelection(current: selection, controlsAvailable: newValue)
        }
    }

    static var minimumPageHeight: CGFloat { 100 }

    /// A collapsed page `TabView` falls back to its first page and writes that
    /// into `selection`. Emergency Stop exists only while Control is selected,
    /// so only a pager tall enough to swipe may change the selection (#4162).
    static func acceptsPagerSelection(pagerHeight: CGFloat) -> Bool {
        pagerHeight >= 44
    }

    private var pagerSelection: Binding<PrinterDetailPanel> {
        Binding {
            selection
        } set: { newValue in
            guard Self.acceptsPagerSelection(pagerHeight: pagerHeight) else { return }
            selection = newValue
        }
    }

    /// Gives the header its ideal height, capped so the page keeps
    /// `minimumPageHeight`, and gives the page all remaining height. A plain
    /// VStack would split spare height between a flexible header frame and the page.
    private struct HeaderPageLayout: Layout {
        let minimumPageHeight: CGFloat

        func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
            proposal.replacingUnspecifiedDimensions()
        }

        func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
            guard subviews.count == 2 else { return }
            let headerLimit = max(0, bounds.height - minimumPageHeight)
            let headerHeight = min(
                headerLimit,
                subviews[0].sizeThatFits(ProposedViewSize(width: bounds.width, height: headerLimit)).height
            )
            subviews[0].place(
                at: bounds.origin, anchor: .topLeading,
                proposal: ProposedViewSize(width: bounds.width, height: headerHeight)
            )
            subviews[1].place(
                at: CGPoint(x: bounds.minX, y: bounds.minY + headerHeight), anchor: .topLeading,
                proposal: ProposedViewSize(width: bounds.width, height: bounds.height - headerHeight)
            )
        }
    }

    private func header(inset: CGFloat) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            if let printer {
                PrinterDetailIdentityHeader(printer: printer)
            }
            PrinterDetailPanelPicker(selection: $selection)
                .frame(maxWidth: .infinity)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, inset)
        .padding(.top, 12)
        .padding(.bottom, 12)
        .background(Color.pfBackground)
        .fixedSize(horizontal: false, vertical: true)
    }

    /// Keeps the compact identity pinned only while the selector viewport can
    /// still show its tallest row. Shorter hosts (e.g. landscape iPhone at AX5 with
    /// the Control E-Stop bar) scroll the identity with the selector instead, so
    /// the selected panel stays visible and the identity stays reachable.
    static func pinsCompactIdentity(
        headerHeight: CGFloat, identityHeight: CGFloat, selectorRowHeight: CGFloat
    ) -> Bool {
        identityHeight + selectorRowHeight + 6 <= headerHeight
    }

    private func scrollableHeader(inset: CGFloat, height: CGFloat) -> some View {
        let pinsIdentity = Self.pinsCompactIdentity(
            headerHeight: height,
            identityHeight: compactIdentityHeight,
            selectorRowHeight: selectorRowHeight
        )
        return ScrollViewReader { proxy in
            VStack(alignment: .leading, spacing: 0) {
                if pinsIdentity {
                    compactIdentity(inset: inset)
                }
                ScrollView(.vertical) {
                    VStack(alignment: .leading, spacing: 0) {
                        if !pinsIdentity {
                            compactIdentity(inset: inset)
                        }
                        PrinterDetailPanelPicker(selection: $selection) { selectorRowHeight = $0 }
                            .frame(maxWidth: .infinity)
                            .padding(.horizontal, inset)
                    }
                }
                .scrollIndicators(.hidden)
                .scrollBounceBehavior(.basedOnSize)
                .accessibilityIdentifier("printer.detail.panel.header.scroll")
                .onChange(of: selection, initial: true) { previous, selected in
                    // Land on the retained selection without animating on first layout.
                    // A superseded reveal leaves settling to the newest one, so a quick
                    // re-selection (even back to the same panel) never cuts it short.
                    revealGeneration += 1
                    let generation = revealGeneration
                    let latest = $revealGeneration
                    Self.scrollToSelection(
                        selected, animated: previous != selected && !reduceMotion, proxy: proxy
                    ) { latest.wrappedValue == generation }
                }
                .onChange(of: pinsIdentity) { _, _ in
                    Self.scrollToSelection(selection, proxy: proxy)
                }
                .onChange(of: selectorRowHeight) { _, _ in
                    Self.scrollToSelection(selection, proxy: proxy)
                }
                // A shrinking viewport can clip the revealed selection, e.g. when
                // Emergency Stop feedback grows the bottom inset (#4162). Growth
                // cannot clip it, so it keeps any position the user scrolled to.
                .onChange(of: height) { previous, current in
                    if current < previous {
                        Self.scrollToSelection(selection, proxy: proxy)
                    }
                }
            }
            .frame(height: height, alignment: .top)
            .background(Color.pfBackground)
        }
    }

    /// The segmented picker is one row, so its container is the target; the
    /// button layouts override that with the selected button when present.
    /// Runs after the current layout pass: on first appearance and when the
    /// identity moves into the scroll content, targets are not yet positioned.
    private static func scrollToSelection(
        _ selected: PrinterDetailPanel,
        animated: Bool = false,
        proxy: ScrollViewProxy,
        isLatestReveal: (() -> Bool)? = nil
    ) {
        func reveal(_ panel: PrinterDetailPanel) {
            proxy.scrollTo(PrinterDetailPanelPicker.scrollID, anchor: .bottom)
            proxy.scrollTo(panel, anchor: .bottom)
        }
        DispatchQueue.main.async {
            guard animated else {
                withTransaction(Transaction(animation: nil)) { reveal(selected) }
                return
            }
            // Selecting Control adds the Emergency Stop inset in the same update,
            // and on iOS 27.2 that resize drops the animated scroll (#4162). Settle
            // on the selection once the animation ends, without moving it again.
            withAnimation(.default, completionCriteria: .logicallyComplete) {
                reveal(selected)
            } completion: {
                guard isLatestReveal?() ?? true else { return }
                withTransaction(Transaction(animation: nil)) { reveal(selected) }
            }
        }
    }

    @ViewBuilder
    private func compactIdentity(inset: CGFloat) -> some View {
        if let printer {
            PrinterDetailIdentityHeader(printer: printer, compact: true)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal, inset)
                .onGeometryChange(for: CGFloat.self) { $0.size.height } action: {
                    compactIdentityHeight = $0
                }
        }
    }

    private struct PrinterDetailPanelPicker: View {
        @Binding var selection: PrinterDetailPanel
        /// Reports the tallest rendered selector row, whichever layout fits.
        var onRowHeight: (CGFloat) -> Void = { _ in }
        static var scrollID: String { "printer.detail.panel.selector" }
        @State private var buttonRowHeights: [PrinterDetailPanel: CGFloat] = [:]
        @ScaledMetric(relativeTo: .subheadline) private var fontSize: CGFloat = 13

        private var minimumWidth: CGFloat {
            let titleWidth = PrinterDetailPanel.allCases.flatMap { panel in
                [UIFont.Weight.regular, .semibold].map { weight in
                    (panel.title as NSString).size(withAttributes: [
                        .font: UIFont.systemFont(ofSize: fontSize, weight: weight)
                    ]).width
                }
            }.max() ?? 0
            return CGFloat(PrinterDetailPanel.allCases.count) * (ceil(titleWidth) + 16)
        }

        var body: some View {
            ViewThatFits(in: .horizontal) {
                NativePrinterDetailPanelPicker(
                    selection: $selection, minimumWidth: minimumWidth, fontSize: fontSize
                )
                .frame(minWidth: minimumWidth)
                .onGeometryChange(for: CGFloat.self) { $0.size.height } action: { onRowHeight($0) }

                selectorContainer(minWidth: minimumWidth / 2 + 3) {
                    HStack(spacing: 3) {
                        panelButton(.status)
                        panelButton(.control)
                    }
                    HStack(spacing: 3) {
                        panelButton(.filament)
                        panelButton(.queue)
                    }
                }

                // Narrow accessibility sizes can't fit two full titles in a row.
                selectorContainer {
                    panelButton(.status)
                    panelButton(.control)
                    panelButton(.filament)
                    panelButton(.queue)
                }
            }
            .id(Self.scrollID)
        }

        private func selectorContainer<Rows: View>(
            minWidth: CGFloat? = nil, @ViewBuilder rows: () -> Rows
        ) -> some View {
            VStack(spacing: 3, content: rows)
                .frame(minWidth: minWidth)
                .padding(3)
                .background(Color.pfBackgroundTertiary, in: RoundedRectangle(cornerRadius: 11))
                .accessibilityElement(children: .contain)
                .accessibilityIdentifier("printer.detail.panel.selector")
                .accessibilityLabel("Printer detail panel")
        }

        private func panelButton(_ panel: PrinterDetailPanel) -> some View {
            ControlActionButton(
                title: panel.title,
                identifier: "printer.detail.panel.select.\(panel.rawValue)",
                selected: selection == panel,
                compact: true, textSize: 13, segmented: true
            ) { selection = panel }
            .id(panel)
            .onGeometryChange(for: CGFloat.self) { $0.size.height } action: { height in
                // Report on every appearance too, so returning from the segmented
                // layout replaces its height even when the rows are unchanged.
                buttonRowHeights[panel] = height
                onRowHeight(buttonRowHeights.values.max() ?? height)
            }
        }
    }

    private struct NativePrinterDetailPanelPicker: UIViewRepresentable {
        @Binding var selection: PrinterDetailPanel
        let minimumWidth: CGFloat
        let fontSize: CGFloat

        func makeUIView(context: Context) -> UISegmentedControl {
            let control = UISegmentedControl(items: PrinterDetailPanel.allCases.map(\.title))
            control.addTarget(context.coordinator, action: #selector(Coordinator.selectPanel), for: .valueChanged)
            control.accessibilityIdentifier = "printer.detail.panel.selector"
            control.accessibilityLabel = "Printer detail panel"
            return control
        }

        func updateUIView(_ control: UISegmentedControl, context: Context) {
            context.coordinator.selection = $selection
            control.selectedSegmentIndex = PrinterDetailPanel.allCases.firstIndex(of: selection) ?? 0
            let normalFont = UIFont.systemFont(ofSize: fontSize)
            let selectedFont = UIFont.systemFont(ofSize: fontSize, weight: .semibold)
            control.setTitleTextAttributes([
                .font: normalFont
            ], for: .normal)
            control.setTitleTextAttributes([
                .font: selectedFont
            ], for: .selected)
        }

        func sizeThatFits(_ proposal: ProposedViewSize, uiView: UISegmentedControl, context: Context) -> CGSize? {
            let font = UIFont.systemFont(ofSize: fontSize)
            return CGSize(
                width: max(minimumWidth, proposal.width ?? minimumWidth),
                height: max(44, ceil(font.lineHeight) + 12)
            )
        }

        func makeCoordinator() -> Coordinator { Coordinator(selection: $selection) }

        @MainActor final class Coordinator: NSObject {
            var selection: Binding<PrinterDetailPanel>
            init(selection: Binding<PrinterDetailPanel>) { self.selection = selection }

            @objc func selectPanel(_ control: UISegmentedControl) {
                guard PrinterDetailPanel.allCases.indices.contains(control.selectedSegmentIndex) else {
                    assertionFailure("Printer detail panel selection must name a displayed segment")
                    return
                }
                selection.wrappedValue = PrinterDetailPanel.allCases[control.selectedSegmentIndex]
            }
        }
    }

    struct PrinterDetailIdentityHeader: View {
        let printer: Printer
        var compact = false
        @Environment(\.dynamicTypeSize) private var dynamicTypeSize

        private var status: String { Self.statusText(state: printer.state, isOnline: printer.isOnline) }
        private var compactStatus: String {
            printer.inMaintenance ? "\(status), Maintenance" : status
        }

        /// Ready, idle and operational all read "Idle", matching the printer list.
        static func statusText(state: String?, isOnline: Bool) -> String {
            guard isOnline else { return "Offline" }
            guard let state, !state.isEmpty else { return "Not reported" }
            switch state.lowercased() {
            case "ready", "idle", "operational": return "Idle"
            default: return state.capitalized
            }
        }

        private var statusColor: Color {
            guard printer.isOnline else { return .pfTextSecondary }
            switch printer.state?.lowercased() {
            case "printing", "idle", "ready": return .pfSuccess
            case "paused": return .pfWarning
            case "error": return .pfError
            default: return .pfTextSecondary
            }
        }

        var body: some View {
            let isStacked = dynamicTypeSize.isAccessibilitySize && !compact
            let layout = isStacked
                ? AnyLayout(VStackLayout(alignment: .leading, spacing: 8))
                : AnyLayout(HStackLayout(alignment: .center, spacing: 12))
            layout {
                VStack(alignment: .leading, spacing: 4) {
                    if compact {
                        DynamicTypeText(
                            text: printer.name,
                            weight: .semibold,
                            textColor: UIColor(Color.pfTextPrimary),
                            textStyle: .subheadline,
                            numberOfLines: 1,
                            lineBreakMode: .byTruncatingMiddle
                        )
                        .accessibilityAddTraits(.isHeader)
                        .accessibilityLabel("\(printer.name), printer detail")
                        .accessibilityIdentifier("printer.detail.destination.\(printer.id.uuidString.lowercased())")
                    } else {
                        Text(printer.name)
                            .font(.subheadline.weight(.semibold))
                            .foregroundStyle(Color.pfTextPrimary)
                            .fixedSize(horizontal: false, vertical: true)
                            .accessibilityAddTraits(.isHeader)
                            .accessibilityLabel("\(printer.name), printer detail")
                            .accessibilityIdentifier("printer.detail.destination.\(printer.id.uuidString.lowercased())")
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                if compact {
                    HStack(spacing: 6) {
                        Circle().fill(statusColor).frame(width: 6, height: 6)
                            .accessibilityHidden(true)
                        Text(compactStatus)
                            .font(.body.weight(.semibold))
                            .foregroundStyle(Color.pfTextPrimary)
                            .lineLimit(1)
                            .truncationMode(.tail)
                    }
                    .accessibilityLabel(compactStatus)
                } else {
                    VStack(alignment: isStacked ? .leading : .trailing, spacing: 6) {
                        HStack(spacing: 6) {
                            Circle().fill(statusColor).frame(width: 6, height: 6)
                                .accessibilityHidden(true)
                            Text(status)
                                .font(.body.weight(.semibold))
                                .foregroundStyle(Color.pfTextPrimary)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                        if printer.inMaintenance {
                            Text("Maintenance")
                                .font(.body)
                                .foregroundStyle(Color.pfTextPrimary)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }
                }
            }
            .accessibilityElement(children: .contain)
            .accessibilityIdentifier("printer.detail.identity")
        }
    }

    /// Wraps one page's content with its stable accessibility identifier and
    /// excludes it from VoiceOver traversal while it is not the active page —
    /// `TabView` can keep an adjacent page mounted for swipe animation, so
    /// exclusion has to be explicit rather than relied on from removal.
    private func page<Content: View>(_ content: Content, panel: PrinterDetailPanel) -> some View {
        content
            .accessibilityElement(children: .contain)
            .accessibilityIdentifier(panel.accessibilityIdentifier)
            .accessibilityLabel("\(panel.title) page")
            .accessibilityHidden(selection != panel)
    }
}

// MARK: - Run-action presentation mapping (issue #2522)

/// Pure mapping from `PrinterDetailViewModel` state to the shared
/// `PrinterRunActionPresentation` (issue #2520's bar). Extracted as a
/// standalone, host-agnostic function so the exact binding table from epic
/// #2518 — which kinds are visible in which state, and that Emergency Stop
/// is never blanket-disabled by another pending action — is unit-testable
/// without hosting a view or a live view model.
enum PrinterDetailRunActionMapping {
    /// A pending command blocks only its own repeat tap. Cached printers
    /// remain read-only except for Emergency Stop. Only Stop and Emergency
    /// Stop additionally require online status.
    static func presentation(
        isOnline: Bool,
        isPrinting: Bool,
        isPaused: Bool,
        isShowingCachedPrinter: Bool,
        pendingKinds: Set<PrinterRunActionKind> = []
    ) -> PrinterRunActionPresentation {
        var descriptors: [PrinterRunActionDescriptor] = []
        if isPrinting {
            descriptors.append(.init(
                kind: .pause, isEnabled: !isShowingCachedPrinter, isPending: pendingKinds.contains(.pause)
            ))
        }
        if isPaused {
            descriptors.append(.init(
                kind: .resume, isEnabled: !isShowingCachedPrinter, isPending: pendingKinds.contains(.resume)
            ))
        }
        if isPrinting || isPaused {
            descriptors.append(.init(
                kind: .cancel, isEnabled: !isShowingCachedPrinter, isPending: pendingKinds.contains(.cancel)
            ))
            if isOnline {
                descriptors.append(.init(
                    kind: .stop, isEnabled: !isShowingCachedPrinter, isPending: pendingKinds.contains(.stop)
                ))
            }
        }
        descriptors.append(.init(
            kind: .emergencyStop,
            isEnabled: isOnline,
            isPending: pendingKinds.contains(.emergencyStop),
            unavailableReason: isOnline ? nil : "Printer is offline. Use the physical safety switch if needed."
        ))
        return PrinterRunActionPresentation(descriptors: descriptors)
    }
}

// MARK: - Filament action mapping (issue #2522)

/// Pure mapping from printer-detail filament state to the printer-level
/// `PrinterFilamentAction`s offered by #2519's `PrinterFilamentSection`.
/// Extracted so the "which native flows are offered, and when are they
/// disabled" rules are unit-testable without a live view model.
///
/// Only genuinely supported native flows are ever produced: `set`/`change`
/// (both route to the existing spool-picker sheet), `clearAssignment`
/// (routes to the assignment-only clear) and `scanNFC`. `guidedSwap` is
/// intentionally never offered here — today it is reachable only via the
/// existing NFC deep-link (`AppRouter.pendingFilamentSwap`), not from an
/// in-page button, and inventing a button for it here would be exactly the
/// "unsupported slot mutation target" the epic forbids.
enum PrinterDetailFilamentActionMapping {
    static func supportedActions(hasActiveSpool: Bool) -> Set<PrinterFilamentAction.Kind> {
        var kinds: Set<PrinterFilamentAction.Kind> = hasActiveSpool ? [.change, .clearAssignment] : [.set]
        kinds.insert(.scanNFC)
        return kinds
    }

    static func actions(
        printerID: UUID,
        hasActiveSpool: Bool,
        isPerformingAction: Bool,
        nfcAvailable: Bool,
        isOnline: Bool = true,
        printerState: String? = "ready"
    ) -> [PrinterFilamentAction] {
        let target = PrinterFilamentAction.Target.printer(printerID)
        let state = printerState?.lowercased()
        let safetyReason: String?
        if !isOnline {
            safetyReason = "Printer is offline."
        } else if isPerformingAction {
            safetyReason = "Command in progress."
        } else if ["printing", "paused"].contains(state ?? "") {
            safetyReason = nil
        } else if state == "starting" {
            safetyReason = "Printer state is unknown or transitioning."
        } else if !["idle", "ready", "standby", "complete", "completed", "cancelled"]
            .contains(state ?? "") {
            safetyReason = "Printer state is unknown or transitioning."
        } else {
            safetyReason = nil
        }
        var actions: [PrinterFilamentAction] = []
        if hasActiveSpool {
            actions.append(PrinterFilamentAction(kind: .change, target: target, disabledReason: safetyReason))
            actions.append(PrinterFilamentAction(
                kind: .clearAssignment, target: target, disabledReason: safetyReason
            ))
        } else {
            // `.set` must be disabled while another action is in progress
            // just like `.change`/`.clearAssignment` — it dispatches the
            // same single-flight `printerService.setActiveSpool` path via
            // the spool-picker sheet, so it is not safe to fire it
            // mid-flight either (Vasquez review finding 8).
            actions.append(PrinterFilamentAction(kind: .set, target: target, disabledReason: safetyReason))
        }
        // NFC availability and printer safety are independent gates.
        let scanNFCDisabledReason = !nfcAvailable
            ? "NFC scanning is not available on this device."
            : safetyReason
        actions.append(PrinterFilamentAction(
            kind: .scanNFC,
            target: target,
            disabledReason: scanNFCDisabledReason
        ))
        return actions
    }
}

// MARK: - Filament coverage state mapping (issue #2522)

/// Pure mapping from `PrinterFilamentCoverageViewModel`'s published fields to
/// `PrinterFilamentPresentation.CoverageState`. Extracted so the precedence
/// (capability gate > load error > feature-disabled > not-found > success >
/// loading) is unit-testable without a live, SignalR-wired view model.
///
/// `lastLoadError` takes precedence over EVERY other ViewModel-sourced flag,
/// not just `hasCoverage` (Hicks review findings 9 and 12). In the real
/// `PrinterFilamentCoverageViewModel`, `commitSuccess`, `commitFeatureDisabled`
/// and `commitNotFound` all clear the other two flags/`lastLoadError` on
/// commit, but `commitError` clears NONE of `isFeatureDisabled`/
/// `isPrinterNotFound` — it only sets `lastLoadError`. So whenever
/// `lastLoadError` is non-nil, it always reflects the single MOST RECENT
/// commit's outcome; `isFeatureDisabled`/`isPrinterNotFound` being still
/// `true` alongside it is leftover sticky state from an OLDER commit that a
/// later network failure did not (and structurally cannot) clear. Only
/// `featureEnabled` — the live external capability gate, not part of the
/// ViewModel's commit history — outranks a load error: that one genuinely
/// describes the current moment, not a stale commit.
///
/// Concretely: a printer whose feature was disabled and is later found to
/// have failed a refresh (disabled → network failure) must report
/// `.failed`, not `.disabled`; a printer that was not-found and later fails
/// a refresh (not-found → network failure) must also report `.failed`, not
/// `.unavailable`. Reporting the stale flag instead would tell the operator
/// the feature is off, or the printer doesn't exist, when the true, most
/// recent fact is simply "the last refresh attempt failed."
///
/// Retained `hasCoverage` alongside a load error is the remaining case this
/// precedence protects: reporting `.available` there would present stale,
/// unconfirmed data as current with every filament action left enabled.
/// Reporting `.failed` instead makes `PrinterFilamentPresentation` mark the
/// printer stale (its `isStale` computation treats any
/// non-`.available`/non-`.disabled` state with retained `coverage` as
/// stale), which renders the "Last confirmed" wording and empties
/// `supportedActions`.
enum PrinterDetailFilamentCoverageStateMapping {
    static func coverageState(
        featureEnabled: Bool,
        isFeatureDisabled: Bool,
        isPrinterNotFound: Bool,
        hasCoverage: Bool,
        lastLoadError: String?
    ) -> PrinterFilamentPresentation.CoverageState {
        guard featureEnabled else { return .disabled }
        if let lastLoadError { return .failed(lastLoadError) }
        if isFeatureDisabled { return .disabled }
        if isPrinterNotFound { return .unavailable }
        if hasCoverage { return .available }
        return .loading
    }
}

// MARK: - Controls owner mapping (issue #2522, Hicks review finding 15)

/// Pure decision for whether the persistent Controls owner
/// (`PrinterControlsViewModel`, hoisted above the pager in
/// `PrinterDetailView` per finding 10) should be built or replaced.
///
/// Construction is gated on `controlsAvailable` so an Overview-only visit to a
/// printer whose controls are hidden never dispatches a capability request
/// nobody can reach. The exception is Moonraker: `PrinterDetailView` passes
/// `true` for every Moonraker printer, so an offline Moonraker visit still
/// builds the owner and fetches capabilities. Once an owner exists
/// for the CURRENT printer, this always says "no" again even if
/// `controlsAvailable` is (still or again) `true` — an owner already built
/// must be retained across a later transition back to unavailable (for
/// example, offline) and forward again once more; this function
/// only ever authorizes a fresh build, never a teardown.
enum PrinterDetailControlsOwnerMapping {
    /// - Parameter isPrinterConfirmed: False while the page shows the farm
    ///   list's unconfirmed cached printer (#3507). The owner is never built
    ///   from that instance, because a same-ID canonical printer would then
    ///   be rejected below and leave the owner pinned to cached data.
    static func shouldBuildOwner(
        existingOwnerPrinterID: UUID?,
        printerID: UUID,
        controlsAvailable: Bool,
        isPrinterConfirmed: Bool = true
    ) -> Bool {
        guard isPrinterConfirmed, controlsAvailable else { return false }
        return existingOwnerPrinterID != printerID
    }
}

// MARK: - Filament staleness mapping (issue #2522, Hicks review finding 16
// — reverses the interim fix from Bishop review finding 6)

/// Whether #2519's `PrinterFilamentPresentation` should treat filament data
/// as stale (last-confirmed wording, no enabled mutation actions).
///
/// This is the RAW `PrinterFilamentCoverageViewModel.isShowingStaleCache`
/// flag, deliberately NOT ANDed with `hasConcludedCanonicalLoad`. An earlier
/// revision of this mapping required `hasConcludedCanonicalLoad` too (Bishop
/// review finding 6), reasoning that raw `isShowingStaleCache` would
/// wrongly disable every action during ordinary warm-cache hydration. That
/// traded one bug for a worse one (Hicks review finding 16): while a
/// canonical refresh is still in flight, the on-screen coverage is
/// UNCONFIRMED cached data, and mapping it to `.available` with enabled
/// mutation actions before the refresh concludes lets an operator act on
/// stale data as if it were current — a real safety issue, not merely a
/// premature-banner cosmetic one.
///
/// `isStaleCacheReportable` (`isShowingStaleCache && hasConcludedCanonicalLoad`)
/// stays reserved for the connection-status BANNER only (wired directly in
/// `PrinterDetailView`, unaffected by this mapping), whose job genuinely is
/// different: suppressing a premature "offline" flash on an entirely
/// healthy cold open, not gating mutation safety.
enum PrinterDetailFilamentStaleMapping {
    static func isStale(isShowingStaleCache: Bool) -> Bool {
        isShowingStaleCache
    }
}

// MARK: - Camera lifecycle mapping (issue #2522, Hicks review finding 19)

/// Pure mirror of `PrinterDetailView.isStatusPageForeground`, extracted so
/// the exact gate deciding whether camera snapshot polling/the MJPEG live
/// stream may run is unit-testable without hosting a view.
///
/// Native `TabView` paging keeps the Overview page's `cameraSection` mounted
/// alongside Controls for swipe animation, so `scenePhase == .active` alone
/// (the pre-#2522 single-page screen's only gate) is no longer sufficient:
/// leaving Overview for Controls must stop the camera exactly the same way
/// backgrounding the app already did, so both conditions are required.
enum PrinterDetailCameraLifecycleMapping {
    static func isForeground(
        scenePhase: ScenePhase,
        selectedPanel: PrinterDetailPanel
    ) -> Bool {
        scenePhase == .active && selectedPanel == .status
    }
}

/// Use the actual detail width, not the device family: an iPad split can be
/// narrower than a phone in landscape. Accessibility text uses one column.
enum PrinterDetailLayout {
    /// Bottom space that keeps scrolled content clear of the Emergency Stop bar.
    static let emergencyStopClearance: CGFloat = 80

    static func usesColumns(width: CGFloat, dynamicTypeSize: DynamicTypeSize) -> Bool {
        width >= 760 && !dynamicTypeSize.isAccessibilitySize
    }
}

/// Camera media fills the card width; a quarter-turn swaps the image's aspect ratio.
enum PrinterDetailCameraLayout {
    static func isQuarterTurn(_ rotation: Int) -> Bool {
        ((rotation % 360) + 360) % 180 == 90
    }

    static func aspectRatio(imageSize: CGSize, rotation: Int) -> CGFloat? {
        guard imageSize.width > 0, imageSize.height > 0 else { return nil }
        return isQuarterTurn(rotation)
            ? imageSize.height / imageSize.width
            : imageSize.width / imageSize.height
    }

    /// Livestreams do not report their frame size; assume 16:9 before rotation.
    static let streamImageSize = CGSize(width: 16, height: 9)

    /// Media may use at most this share of the visible page height, so a
    /// portrait (or quarter-turned) image never pushes the job off screen.
    static let maximumHeightFraction: CGFloat = 0.6
    static let minimumMaximumHeight: CGFloat = 180

    static func maximumHeight(containerHeight: CGFloat) -> CGFloat {
        guard containerHeight.isFinite, containerHeight > 0 else { return .infinity }
        return max(containerHeight * maximumHeightFraction, minimumMaximumHeight)
    }

    /// Aspect-fit inside `width` x `maxHeight`: full width unless that would
    /// exceed the height cap, in which case the media narrows and centres.
    static func fittedSize(aspect: CGFloat, width: CGFloat, maxHeight: CGFloat) -> CGSize {
        guard aspect > 0, width > 0 else { return .zero }
        let height = width / aspect
        guard height > maxHeight else { return CGSize(width: width, height: height) }
        return CGSize(width: maxHeight * aspect, height: maxHeight)
    }

    /// Width limit that keeps aspect-fit media within `maxHeight`.
    static func maximumWidth(aspect: CGFloat?, maxHeight: CGFloat) -> CGFloat {
        guard let aspect, aspect > 0, maxHeight.isFinite else { return .infinity }
        return maxHeight * aspect
    }

    #if canImport(UIKit)
    /// The opaque top-left pixel of a slicer thumbnail, used as the print
    /// preview card's surface so the image never sits in a mismatched inner
    /// rectangle. Transparent or unreadable images return nil.
    static func surfaceColor(of image: UIImage) -> UIColor? {
        guard let cgImage = image.cgImage else { return nil }
        var pixel = [UInt8](repeating: 0, count: 4)
        let drawn: Bool = pixel.withUnsafeMutableBytes { buffer in
            guard let context = CGContext(
                data: buffer.baseAddress, width: 1, height: 1, bitsPerComponent: 8, bytesPerRow: 4,
                space: CGColorSpaceCreateDeviceRGB(),
                bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
            ) else { return false }
            context.interpolationQuality = .none
            // Draw so the image's top-left pixel lands in the 1x1 context.
            context.draw(cgImage, in: CGRect(
                x: 0, y: 1 - CGFloat(cgImage.height),
                width: CGFloat(cgImage.width), height: CGFloat(cgImage.height)
            ))
            return true
        }
        guard drawn, pixel[3] == 255 else { return nil }
        return UIColor(
            red: CGFloat(pixel[0]) / 255, green: CGFloat(pixel[1]) / 255,
            blue: CGFloat(pixel[2]) / 255, alpha: 1
        )
    }
    #endif
}

struct PrinterDetailTemperatureReading: Equatable {
    let measured: Double?
    let target: Double?
    let isOnline: Bool

    var hasMeasured: Bool { isOnline && (measured?.isFinite ?? false) }

    var measuredText: String {
        guard hasMeasured, let measured else { return PrinterDetailViewModel.missingValuePlaceholder }
        return measured.temperatureFormatted
    }

    /// VoiceOver form of `measuredText`; never reads the placeholder aloud.
    var spokenMeasuredText: String {
        hasMeasured ? measuredText : String(localized: "not reported")
    }

    var targetText: String {
        guard isOnline, let target, target.isFinite else {
            return String(localized: "Not reported")
        }
        return target == 0 ? String(localized: "Off") : target.temperatureFormatted
    }
}

struct PrinterDetailTemperatureStrip: View {
    let hotend: PrinterDetailTemperatureReading
    let bed: PrinterDetailTemperatureReading
    var showsBed = true
    var identifier = "printer.detail.temperatures"
    var essentialControls = false
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @ScaledMetric(relativeTo: .title2) private var essentialReadingSize: CGFloat = 24

    var body: some View {
        if essentialControls {
            essentialStrip
        } else {
            originalStrip
        }
    }

    private var originalStrip: some View {
        let layout = dynamicTypeSize.isAccessibilitySize
            ? AnyLayout(VStackLayout(alignment: .leading, spacing: 12))
            : AnyLayout(HStackLayout(alignment: .top, spacing: 12))
        return layout {
            reading(title: "Hotend", value: hotend)
            if showsBed { reading(title: "Bed", value: bed) }
        }
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier(identifier)
    }

    private var essentialStrip: some View {
        let layout = dynamicTypeSize.isAccessibilitySize
            ? AnyLayout(VStackLayout(alignment: .leading, spacing: 16))
            : AnyLayout(HStackLayout(alignment: .center, spacing: 0))
        return layout {
            essentialReading(title: "Hotend", symbol: "thermometer", value: hotend)
            if showsBed {
                if dynamicTypeSize.isAccessibilitySize {
                    Divider().padding(.horizontal, 18)
                } else {
                    Rectangle().fill(Color.pfBorder).frame(width: 1, height: 72)
                        .accessibilityHidden(true)
                }
                essentialReading(title: "Bed", symbol: "square.3.layers.3d", value: bed)
            }
        }
        .padding(.vertical, 16)
        .frame(minHeight: dynamicTypeSize.isAccessibilitySize ? nil : 108)
        .background(Color.pfBackground, in: RoundedRectangle(cornerRadius: 16))
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier(identifier)
    }

    /// Whether the heater glyph should render in its "on" color. A non-finite
    /// (NaN/Infinity) target is treated as unknown/off, matching
    /// `compactTemperature`'s "--" rendering for the same values, rather than
    /// incorrectly appearing to be heating.
    static func isHeatingGlyph(value: PrinterDetailTemperatureReading) -> Bool {
        value.isOnline && (value.target?.isFinite ?? false) && (value.target ?? 0) > 0
    }

    private func essentialReading(title: String, symbol: String, value: PrinterDetailTemperatureReading) -> some View {
        // Match the web UI: colorize the heater glyph itself when the
        // target is on, rather than a separate "Heater off"/"Target set"
        // caption string.
        let isHeating = Self.isHeatingGlyph(value: value)
        let glyphColor: Color = title == "Bed"
            ? (isHeating ? .blue : .blue.opacity(0.35))
            : (isHeating ? .red : .red.opacity(0.35))
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 4) {
                Image(systemName: symbol)
                    .foregroundStyle(glyphColor)
                Text(title)
                    .foregroundStyle(Color.pfTextSecondary)
            }
            .font(dynamicTypeSize.isAccessibilitySize ? .body : .footnote)
            .padding(.bottom, 5)
            (
                Text(compactTemperature(value.measured, isOnline: value.isOnline))
                    .font(dynamicTypeSize.isAccessibilitySize ? .title3 : .system(size: essentialReadingSize))
                + Text(" / " + compactTemperature(value.target, isOnline: value.isOnline))
                    .font(dynamicTypeSize.isAccessibilitySize ? .body : .footnote)
                    .foregroundColor(.pfTextSecondary)
            )
            .monospacedDigit()
            .lineLimit(dynamicTypeSize.isAccessibilitySize ? nil : 1)
            .minimumScaleFactor(dynamicTypeSize.isAccessibilitySize ? 1 : 0.6)
            .fixedSize(horizontal: false, vertical: true)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 18)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("\(title), measured \(value.spokenMeasuredText), target \(value.targetText)")
    }

    private func compactTemperature(_ value: Double?, isOnline: Bool) -> String {
        guard isOnline, let value, value.isFinite else { return PrinterDetailViewModel.missingValuePlaceholder }
        return "\(value.formatted(.number.precision(.fractionLength(0...1))))°"
    }

    private func reading(title: String, value: PrinterDetailTemperatureReading) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(title)
                .font(.subheadline.weight(.medium))
                .foregroundStyle(Color.pfTextSecondary)
            Text(value.measuredText)
                .font(.title3.monospacedDigit().weight(.semibold))
            Text("Target: \(value.targetText)")
                .font(.caption.monospacedDigit())
                .foregroundStyle(Color.pfTextSecondary)
        }
        .fixedSize(horizontal: false, vertical: true)
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(12)
        .background(Color.pfCard, in: RoundedRectangle(cornerRadius: 12))
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("\(title), measured \(value.spokenMeasuredText), target \(value.targetText)")
    }
}

/// Compact, read-only notice shown while the page still renders the farm
/// list's last-known printer and the canonical refresh failed (#3507). It
/// replaces nothing: the cached content stays on screen beneath it.
struct PrinterDetailStaleRefreshBanner: View {
    let onRetry: () -> Void

    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: "wifi.exclamationmark")
                .font(.caption)
                .accessibilityHidden(true)
            Text("Showing last known status")
                .font(.caption.weight(.semibold))
            Spacer(minLength: 8)
            Button("Retry", action: onRetry)
                .font(.caption.weight(.semibold))
                .buttonStyle(.borderless)
                .accessibilityIdentifier("printer-detail-stale-retry")
        }
        .foregroundStyle(Color.pfTextSecondary)
        .padding(.horizontal, 16)
        .padding(.vertical, 6)
        .frame(maxWidth: .infinity)
        .background(Color.pfWarningFill)
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("printer-detail-stale-refresh")
    }
}
