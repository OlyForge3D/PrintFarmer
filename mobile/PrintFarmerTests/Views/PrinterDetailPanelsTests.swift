import XCTest
import os
import SwiftUI
import KeychainSwift
@testable import PrintFarmer

/// Detail-host lifecycle, native panel reflow, and pure presentation mappings.
@MainActor
final class PrinterDetailPanelsTests: XCTestCase {

    private final class DetailHostingController<Content: View>: UIHostingController<Content> {
        private(set) var hasAppeared = false

        override func viewDidAppear(_ animated: Bool) {
            super.viewDidAppear(animated)
            hasAppeared = true
        }
    }

    /// #4162: on a short phone at accessibility sizes, accepted Emergency Stop
    /// feedback grows the bottom inset. Control must stay selected, and the
    /// Emergency Stop control and its feedback must remain on screen.
    func testEmergencyStopFeedbackKeepsControlSelectedOnShortAccessibilityPhones() async throws {
        executionTimeAllowance = 120
        for size in [CGSize(width: 320, height: 568), CGSize(width: 375, height: 667)] {
            for textSize in [DynamicTypeSize.accessibility3, .accessibility5] {
                let context = "\(Int(size.width))x\(Int(size.height)) \(textSize)"
                let fixture = try detailHostFixture()
                let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
                detail.configure(printerService: fixture.services.printerService)
                await detail.loadPrinter()
                let controller = DetailHostingController(rootView: try host(
                    PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry
                ).environment(\.dynamicTypeSize, textSize))
                let window = UIWindow(frame: CGRect(origin: .zero, size: size))
                window.rootViewController = controller
                window.isHidden = false
                controller.view.frame = window.bounds
                defer { window.isHidden = true; window.rootViewController = nil }

                func selectorButton(_ panel: PrinterDetailPanel) -> UIControl? {
                    views(UIControl.self, in: controller.view)
                        .first { $0.accessibilityIdentifier == "printer.detail.panel.select.\(panel.rawValue)" }
                }
                func controlSelected() -> Bool {
                    if let segmented = views(UISegmentedControl.self, in: controller.view).first {
                        return segmented.selectedSegmentIndex == 1
                    }
                    return selectorButton(.control)?.isSelected == true
                }
                func showsEmergencyStop() -> Bool {
                    VisibleText.collect(in: controller.view).contains(PrinterRunActionLabels.accessibilityLabel(for: .emergencyStop))
                }
                try await waitForHost("Detail selector at \(context)", in: controller.view) {
                    controller.hasAppeared && (selectorButton(.control) != nil
                        || !self.views(UISegmentedControl.self, in: controller.view).isEmpty)
                }
                if let segmented = views(UISegmentedControl.self, in: controller.view).first {
                    segmented.selectedSegmentIndex = 1
                    segmented.sendActions(for: .valueChanged)
                } else {
                    try XCTUnwrap(selectorButton(.control), context).sendActions(for: .touchUpInside)
                }
                try await waitForHost("Control with Emergency Stop at \(context)", in: controller.view) {
                    controlSelected() && showsEmergencyStop()
                }

                func emergencyStopFrame() -> CGRect? {
                    VisibleText.elements(in: controller.view).first {
                        $0.accessibilityLabel == PrinterRunActionLabels.accessibilityLabel(for: .emergencyStop)
                    }?.accessibilityFrame
                }
                let stopFrameBeforeFeedback = try XCTUnwrap(emergencyStopFrame(), context)

                detail.requestEmergencyStop()
                await detail.confirmAction()
                XCTAssertTrue(detail.printControls.feedback.contains { $0.kind == .emergencyStop && $0.accepted }, context)
                try await waitForHost("Emergency Stop feedback at \(context)", in: controller.view) {
                    VisibleText.collect(in: controller.view).contains { $0.contains("Emergency Stop request accepted") }
                }
                for _ in 0..<5 {
                    try await Task.sleep(for: .milliseconds(100))
                    controller.view.setNeedsLayout()
                    controller.view.layoutIfNeeded()
                }
                XCTAssertTrue(controlSelected(), "Emergency Stop feedback must not change the selected panel at \(context)")
                XCTAssertTrue(showsEmergencyStop(), "Emergency Stop must stay available after feedback at \(context)")
                let stopFrame = try XCTUnwrap(emergencyStopFrame(), context)
                XCTAssertEqual(stopFrame.height, stopFrameBeforeFeedback.height, accuracy: 1e-6,
                               "Feedback must not compress Emergency Stop at \(context)")
                let screen = window.bounds.insetBy(dx: -1e-6, dy: -1e-6)
                XCTAssertTrue(screen.contains(stopFrame), "Emergency Stop \(stopFrame) must stay on screen at \(context)")

                // The outcome leads the bounded feedback, so its first line must
                // be inside the feedback's visible viewport, not merely exposed.
                func allViews(_ view: UIView) -> [UIView] { [view] + view.subviews.flatMap(allViews) }
                let feedbackView = try XCTUnwrap(
                    allViews(controller.view).first {
                        $0.accessibilityIdentifier == "printer.detail.emergencyStop.feedback"
                    }, "Feedback viewport at \(context)"
                )
                let viewport = feedbackView.convert(feedbackView.bounds, to: window)
                let outcome = VisibleText.elements(in: controller.view).first {
                    $0.accessibilityLabel?.contains("Emergency Stop request accepted") == true
                }
                let outcomeFrame = try XCTUnwrap(outcome?.accessibilityFrame, "Feedback text at \(context)")
                let lineHeight = UIFont.preferredFont(
                    forTextStyle: .footnote,
                    compatibleWith: UITraitCollection(preferredContentSizeCategory: UIContentSizeCategory(textSize))
                ).lineHeight
                XCTAssertTrue(screen.contains(viewport), "Feedback \(viewport) must stay on screen at \(context)")
                XCTAssertGreaterThanOrEqual(viewport.minY, stopFrame.maxY - 1e-6, "Feedback must sit below Emergency Stop at \(context)")
                XCTAssertGreaterThanOrEqual(viewport.height, lineHeight, "Feedback must show its first line at \(context)")
                XCTAssertEqual(outcomeFrame.minY, viewport.minY, accuracy: 1,
                               "Feedback must start at the top of its viewport at \(context)")

                // Identity and the selected panel stay on screen (#4162 D4162-05).
                let selectedControl = try XCTUnwrap(selectorButton(.control) ?? views(UISegmentedControl.self, in: controller.view).first)
                func selectorGeometry() -> (frame: CGRect, viewport: CGRect) {
                    var viewport = window.bounds
                    var ancestor = selectedControl.superview
                    while let view = ancestor {
                        if let scroll = view as? UIScrollView {
                            viewport = viewport.intersection(scroll.convert(scroll.bounds, to: window))
                        }
                        ancestor = view.superview
                    }
                    return (selectedControl.convert(selectedControl.bounds, to: window), viewport)
                }
                // The header may still be animating to the selection; a steady clip times out.
                let revealDeadline = ContinuousClock.now + .seconds(5)
                while ContinuousClock.now < revealDeadline {
                    let (frame, viewport) = selectorGeometry()
                    if viewport.insetBy(dx: -1e-6, dy: -1e-6).contains(frame) { break }
                    try await Task.sleep(for: .milliseconds(50))
                    controller.view.setNeedsLayout()
                    controller.view.layoutIfNeeded()
                }
                let (selectedFrame, selectorViewport) = selectorGeometry()
                XCTAssertTrue(selectorViewport.insetBy(dx: -1e-6, dy: -1e-6).contains(selectedFrame),
                              "Selected Control \(selectedFrame) must be visible in \(selectorViewport) at \(context)")
                XCTAssertLessThanOrEqual(selectedFrame.maxY, stopFrame.minY + 1e-6,
                                         "Selected Control \(selectedFrame) must sit above Emergency Stop \(stopFrame) at \(context)")
                XCTAssertNotNil(detail.nativeWebURL, "The fixture must show the web link at \(context)")
                for label in ["‹ Farm", "Open in web"] {
                    let frame = try XCTUnwrap(VisibleText.elements(in: controller.view)
                        .first(where: { $0.accessibilityLabel == label })?.accessibilityFrame, "\(label) at \(context)")
                    XCTAssertLessThanOrEqual(frame.maxY, selectedFrame.minY + 1e-6,
                                             "\(label) \(frame) must sit above the selected Control \(selectedFrame) at \(context)")
                }
                // Short hosts scroll the identity with the selector (#4087).
                let identityLabel = "\(fixture.printer.name), printer detail"
                let identity = VisibleText.elements(in: controller.view).first { $0.accessibilityLabel == identityLabel }
                let identityFrame = try XCTUnwrap(identity?.accessibilityFrame, "Printer identity at \(context)")
                let headerScroll = sequence(first: selectedControl as UIView, next: \.superview)
                    .compactMap { $0 as? UIScrollView }.first
                let identityScrolls = headerScroll.map { scroll in
                    views(UILabel.self, in: scroll).contains { $0.text == fixture.printer.name }
                } ?? false
                XCTAssertTrue(
                    (screen.contains(identityFrame) && identityFrame.maxY <= selectedFrame.minY + 1e-6) || identityScrolls,
                    "Printer identity \(identityFrame) must be visible or scroll with the selector at \(context)"
                )
            }
        }
    }

    func testMovePositionReadoutHidesOnlyWhenNoPositionIsReported() {
        let show = PrinterInstrumentPanelControls.showsPositionReadout
        XCTAssertTrue(show(0, 0, 5, "xyz"))
        XCTAssertTrue(show(10, 20, 0.2, nil), "Backends without homing data still report coordinates")
        XCTAssertFalse(show(nil, nil, nil, nil), "No position reported")
        XCTAssertFalse(show(.nan, .infinity, nil, "xyz"), "Only non-finite values")
        XCTAssertTrue(show(0, 0, nil, "xyz"), "Partial position shows a placeholder for the missing axis")
        XCTAssertTrue(show(0, 0, 5, ""), "Unhomed axes show placeholders, not a hidden readout")
        XCTAssertTrue(show(0, 0, 5, "xy"))
    }

    func testMovePositionReadoutUsesDashForUnhomedOrUnknownAxes() {
        typealias Panel = PrinterInstrumentPanelControls
        XCTAssertEqual(Panel.readoutPlaceholder, "\u{2014}")
        XCTAssertEqual(Panel.readoutText(axis: "X", value: 120, homedAxes: "xyz"), "120.0")
        XCTAssertEqual(Panel.readoutText(axis: "Z", value: 5, homedAxes: "xy"), Panel.readoutPlaceholder)
        XCTAssertEqual(Panel.readoutText(axis: "Y", value: nil, homedAxes: "xyz"), Panel.readoutPlaceholder)
        XCTAssertEqual(Panel.readoutText(axis: "X", value: 0, homedAxes: ""), Panel.readoutPlaceholder)
    }

    func testMoveEmptyStateUsesAValidSFSymbol() {
        XCTAssertNotNil(UIImage(systemName: PrinterInstrumentPanelControls.moveEmptyStateSymbol))
    }

    func testFarmToolbarReturnsToFarmRootFromNonFarmOrigins() {
        let router = AppRouter()
        for origin in AppTab.allCases where origin != .farm {
            router.selectedTab = origin
            router.printersPath.append(AppDestination.printerDetail(id: UUID()))
            router.inventoryPath.append(AppDestination.printerDetail(id: UUID()))
            router.jobsPath.append(AppDestination.printerDetail(id: UUID()))
            router.pendingFilamentSwap = .init(printerId: UUID(), toolheadIndex: 0, jobId: nil)

            PrinterDetailView.returnToFarm(router: router)

            XCTAssertEqual(router.selectedTab, .farm, "Origin \(origin)")
            XCTAssertTrue(router.printersPath.isEmpty)
            XCTAssertTrue(router.inventoryPath.isEmpty)
            XCTAssertTrue(router.jobsPath.isEmpty)
            XCTAssertNil(router.pendingFilamentSwap)
        }
    }

    func testExplicitFarmWaitsForHistoryAndAssignmentAndCanBeSuperseded() {
        let router = AppRouter()
        let history = UUID()
        let assignment = UUID()
        router.selectedTab = .queue
        router.tabSheetPresented(history)
        router.tabSheetPresented(assignment)
        PrinterDetailView.returnToFarm(router: router)
        XCTAssertEqual(router.selectedTab, .queue)
        XCTAssertFalse(router.canDismissHistoryForRoute)
        router.tabSheetDismissed(assignment)
        XCTAssertTrue(router.canDismissHistoryForRoute)
        let printer = UUID()
        router.navigate(to: .printerReady(id: printer), capabilities: .defaults)
        XCTAssertNil(router.pendingNFCReadyPrinterId)
        router.tabSheetDismissed(history)
        XCTAssertEqual(router.selectedTab, .farm)
        XCTAssertEqual(router.pendingNFCReadyPrinterId, printer)
    }

    func testSafetyRefreshCadenceKeepsStatusFastAndDiscoveryBounded() {
        let start = ContinuousClock.now
        var cadence = PrinterDetailSafetyRefreshCadence(now: start)

        XCTAssertEqual(PrinterDetailSafetyRefreshCadence.statusInterval, .seconds(5))
        XCTAssertEqual(PrinterDetailSafetyRefreshCadence.discoveryInterval, .seconds(60))
        XCTAssertFalse(cadence.shouldRefreshDiscovery(at: start.advanced(by: .seconds(59))))
        XCTAssertTrue(cadence.shouldRefreshDiscovery(at: start.advanced(by: .seconds(60))))
        XCTAssertFalse(cadence.shouldRefreshDiscovery(at: start.advanced(by: .seconds(119))))
        XCTAssertTrue(cadence.shouldRefreshDiscovery(at: start.advanced(by: .seconds(120))))
    }

    func testProductionDetailHostCreatesControlsWhenPendingCompositionSettles() async throws {
        executionTimeAllowance = 60
        let fixture = try detailHostFixture()
        try fixture.registry.setActive(id: fixture.second.id)
        await fixture.disconnect.waitUntilArrived()
        XCTAssertNil(fixture.services.printerControlsComposition)
        fixture.disconnect.release()
        await fixture.connect.waitUntilArrived()
        let generation = fixture.services.activeServerGeneration

        // A retained read model makes the child page mount before the parent's
        // settlement await finishes. The controls owner is NOT injected.
        let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
        detail.configure(printerService: fixture.services.printerService)
        await detail.loadPrinter()
        XCTAssertNotNil(detail.printer)
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry
        ))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        try await selectControls(in: controller)
        XCTAssertNil(heaterTarget(in: controller.view))
        XCTAssertTrue(capabilityRequests(fixture.api).isEmpty, "No owner can load capabilities before composition settles")
        XCTAssertNil(fixture.services.printerControlsComposition)

        fixture.connect.release()
        await fixture.services.awaitActiveServerSettled()
        XCTAssertEqual(fixture.services.activeServerGeneration, generation, "Settlement must not need a remount")
        try await waitForHost("The existing controls page must replace its connection fallback", in: controller.view) {
            self.heaterTarget(in: controller.view)?.isEnabled == true && self.capabilityRequests(fixture.api).count == 2
        }
        try await waitForHost("The selected Control page must start foreground safety discovery", in: controller.view) {
            self.capabilityRequests(fixture.api).count == 2
        }
        XCTAssertEqual(capabilityRequests(fixture.api).count, 2, "Owner load plus foreground safety discovery")
        XCTAssertEqual(capabilityRequests(fixture.api).first?.url?.host, fixture.second.baseURL.host)
        XCTAssertFalse(fixture.api.capturedRequests.contains { $0.url?.path.contains("control-operations") == true },
                       "Controls must not query the removed tracking API")
        XCTAssertTrue(detailRequests(fixture.api).allSatisfy { $0.httpMethod == "GET" })
        XCTAssertTrue(detailRequests(fixture.api).allSatisfy {
            $0.value(forHTTPHeaderField: "Authorization") == "Bearer detail-host-test-token"
        })
        XCTAssertTrue(detailRequests(fixture.api).allSatisfy { $0.url?.host == fixture.second.baseURL.host })
        XCTAssertFalse(fixture.api.capturedRequests.contains { $0.url?.path == Self.deviceTokensPath })

        let field = try XCTUnwrap(heaterTarget(in: controller.view))
        let selector = try XCTUnwrap(views(UISegmentedControl.self, in: controller.view).first)
        selector.selectedSegmentIndex = 0
        selector.sendActions(for: .valueChanged)
        await Task.yield()
        try await selectControls(in: controller)
        try await waitForHost("Returning to Control must refresh discovery on the retained owner", in: controller.view) {
            self.capabilityRequests(fixture.api).count == 3
        }
        XCTAssertTrue(heaterTarget(in: controller.view) === field, "Page changes must retain the single owner/editor")
        XCTAssertEqual(capabilityRequests(fixture.api).count, 3, "One new safety discovery on page return")

        try fixture.registry.setActive(id: fixture.first.id)
        XCTAssertNil(fixture.services.printerControlsComposition)
        try await waitForHost("A retained old-server editor must fail closed", in: controller.view) {
            self.heaterTarget(in: controller.view)?.isEnabled != true
        }
        XCTAssertEqual(capabilityRequests(fixture.api).count, 3, "Identity churn cannot rebind or replace this host's owner")
        XCTAssertTrue(detailRequests(fixture.api).allSatisfy { $0.httpMethod == "GET" })
        XCTAssertFalse(fixture.api.capturedRequests.contains { $0.url?.path == Self.deviceTokensPath })
    }

    func testProductionDetailHostInitialLoadCreatesOneControlsOwner() async throws {
        executionTimeAllowance = 60
        let fixture = try detailHostFixture()
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(printerId: fixture.printer.id), services: fixture.services, registry: fixture.registry
        ))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        try await selectControls(in: controller)
        try await waitForHost("Initial detail load must expose the native heater editor", in: controller.view) {
            self.heaterTarget(in: controller.view)?.isEnabled == true
        }
        try await waitForHost("The selected Control page must start foreground safety discovery", in: controller.view) {
            self.capabilityRequests(fixture.api).count == 2
        }
        XCTAssertEqual(capabilityRequests(fixture.api).count, 2, "Owner load plus foreground safety discovery")
        XCTAssertEqual(capabilityRequests(fixture.api).first?.url?.host, fixture.first.baseURL.host)
        XCTAssertFalse(fixture.api.capturedRequests.contains { $0.url?.path.contains("control-operations") == true },
                       "Controls must not query the removed tracking API")
        XCTAssertTrue(detailRequests(fixture.api).allSatisfy { $0.httpMethod == "GET" })
        XCTAssertTrue(detailRequests(fixture.api).allSatisfy {
            $0.value(forHTTPHeaderField: "Authorization") == "Bearer detail-host-test-token"
        })
        XCTAssertTrue(detailRequests(fixture.api).allSatisfy { $0.url?.host == fixture.first.baseURL.host })
        XCTAssertFalse(fixture.api.capturedRequests.contains { $0.url?.path == Self.deviceTokensPath })
    }

    /// An offline printer without motion support retains the Control page,
    /// without exposing jog commands or a lockout explanation (#3548).
    func testProductionOfflineControlPageRendersNoLockoutText() async throws {
        executionTimeAllowance = 60
        let fixture = try detailHostFixture(isOnline: false)
        let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
        detail.configure(printerService: fixture.services.printerService)
        await detail.loadPrinter()
        XCTAssertEqual(detail.printer?.isOnline, false)
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry
        ))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        try await selectControls(in: controller)
        try await waitForHost("The offline Control page must settle", in: controller.view) {
            self.capabilityRequests(fixture.api).count == 2
                && VisibleText.collect(in: controller.view).contains("Move")
        }
        for segment in ["move", "heat", "tune"] {
            XCTAssertNotNil(views(UIControl.self, in: controller.view).first {
                $0.accessibilityIdentifier == "printer.controls.segment.\(segment)"
            }, "The retained panel must render its \(segment) segment")
        }
        XCTAssertNil(views(UIControl.self, in: controller.view).first {
            $0.accessibilityIdentifier?.hasPrefix("printer.controls.jog.") == true
        }, "Unsupported motion must not expose jog commands")
        let text = VisibleText.collect(in: controller.view)
        VisibleText.assertNoLockoutText(text, "production-offline-control-page")
        for fragment in ["unavailable", "reconnect"] {
            XCTAssertFalse(text.contains { $0.localizedCaseInsensitiveContains(fragment) }, "\(fragment): \(text)")
        }
        XCTAssertTrue(detailRequests(fixture.api).allSatisfy { $0.httpMethod == "GET" })
    }

    // MARK: - #3528 H01: production cached-seed lifecycle

    /// The detail host seeds from the farm-list cache only after the active
    /// server settles; a seed keyed to the previous server never appears.
    func testProductionDetailHostNeverSeedsPreviousServerPrinterAcrossSwitch() async throws {
        executionTimeAllowance = 60
        let fixture = try detailHostFixture()
        await fixture.services.awaitActiveServerSettled()
        let previousGeneration = fixture.services.activeServerGeneration
        var ghost = fixture.printer
        ghost.state = "paused" // marker: canonical fixture is idle
        fixture.services.printerSummaryCache.replace(with: [ghost], generation: previousGeneration)

        try fixture.registry.setActive(id: fixture.second.id)
        await fixture.disconnect.waitUntilArrived()
        XCTAssertEqual(fixture.services.activeServerGeneration, previousGeneration,
                       "The detail task captures the pre-switch generation")

        let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry
        ))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        try await waitForHost("The detail host must mount", in: controller.view) { controller.hasAppeared }
        XCTAssertNil(detail.printer, "No seed may render before the active server settles")
        XCTAssertFalse(detail.isShowingCachedPrinter)

        fixture.disconnect.release()
        await fixture.connect.waitUntilArrived()
        XCTAssertNotEqual(fixture.services.activeServerGeneration, previousGeneration)
        XCTAssertNil(detail.printer, "Still unsettled: no seed")
        fixture.connect.release()
        await fixture.services.awaitActiveServerSettled()
        for _ in 0..<20 { await Task.yield() }
        controller.view.layoutIfNeeded()

        XCTAssertFalse(detail.isShowingCachedPrinter, "A superseded generation must not leave a seed")
        XCTAssertNotEqual(detail.printer?.state, ghost.state)
        XCTAssertFalse(detailRequests(fixture.api).contains { $0.url?.path == "/api/printers/\(fixture.printer.id)" },
                       "The superseded detail task must not load from the new server")
    }

    /// A detail task cancelled while the canonical load is in flight drops its
    /// unconfirmed seed instead of leaving the cached printer behind.
    func testProductionDetailHostCancellationDropsCachedSeed() async throws {
        executionTimeAllowance = 60
        let printerBarrier = AsyncBarrier()
        addTeardownBlock { printerBarrier.close() }
        let fixture = try detailHostFixture(printerBarrier: printerBarrier)
        await fixture.services.awaitActiveServerSettled()
        var cached = fixture.printer
        cached.state = "paused" // marker: canonical fixture is idle
        fixture.services.printerSummaryCache.replace(
            with: [cached], generation: fixture.services.activeServerGeneration
        )

        let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry
        ))
        let window = show(controller)
        await printerBarrier.waitUntilArrived()
        XCTAssertTrue(detail.isShowingCachedPrinter, "The settled server's cached printer renders immediately")
        XCTAssertEqual(detail.printer?.state, cached.state)

        window.isHidden = true
        window.rootViewController = nil
        printerBarrier.release()
        let deadline = ContinuousClock.now + .seconds(5)
        while detail.isShowingCachedPrinter, ContinuousClock.now < deadline {
            try await Task.sleep(for: .milliseconds(10))
        }
        XCTAssertFalse(detail.isShowingCachedPrinter, "Cancellation must not leave an unconfirmed seed")
        XCTAssertNotEqual(detail.printer?.state, cached.state)
    }

    /// The production controls owner is never built from the cached printer and
    /// is built exactly once when the canonical printer arrives.
    func testProductionDetailHostBuildsControlsOwnerOnceAfterCanonicalPrinter() async throws {
        executionTimeAllowance = 60
        let printerBarrier = AsyncBarrier()
        addTeardownBlock { printerBarrier.close() }
        let fixture = try detailHostFixture(printerBarrier: printerBarrier, hotendTarget: 222)
        await fixture.services.awaitActiveServerSettled()
        // The cached row differs from the canonical printer in a field the
        // owner renders (the hotend target placeholder), so an owner built
        // from the cached printer is observable.
        var cached = fixture.printer
        cached.hotendTarget = 111
        fixture.services.printerSummaryCache.replace(
            with: [cached], generation: fixture.services.activeServerGeneration
        )

        let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry
        ))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        await printerBarrier.waitUntilArrived()
        XCTAssertTrue(detail.isShowingCachedPrinter)
        try await selectControls(in: controller)
        XCTAssertTrue(detail.isShowingCachedPrinter, "The canonical load is still parked")
        XCTAssertTrue(capabilityRequests(fixture.api).isEmpty, "No controls owner may be built from cached data")
        XCTAssertNotEqual(heaterTarget(in: controller.view)?.isEnabled, true)

        printerBarrier.release()
        try await waitForHost("The canonical printer must build the controls owner", in: controller.view) {
            !detail.isShowingCachedPrinter
                && self.heaterTarget(in: controller.view)?.isEnabled == true
                && self.capabilityRequests(fixture.api).count == 2
        }
        await detail.waitForCanonicalLoadToBecomeIdle()
        for _ in 0..<20 { await Task.yield() }
        controller.view.layoutIfNeeded()
        XCTAssertEqual(capabilityRequests(fixture.api).count, 2,
                       "Exactly one owner load plus foreground safety discovery")
        XCTAssertEqual(heaterTarget(in: controller.view)?.placeholder, "222",
                       "The owner must be built from the canonical printer, not the cached row")
    }

    /// A deep link to a printer missing from the farm-list cache whose first
    /// load fails keeps its intent parked; a successful Retry replays it (B06).
    func testDeepLinkIntentReplaysAfterErrorRetrySucceeds() async throws {
        executionTimeAllowance = 60
        let failing = OSAllocatedUnfairLock(initialState: true)
        let fixture = try detailHostFixture(printerFailure: failing)
        await fixture.services.awaitActiveServerSettled()
        let router = AppRouter()
        router.pendingNFCReadyPrinterId = fixture.printer.id

        let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail), services: fixture.services,
            registry: fixture.registry, router: router
        ))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        // Let configureDetail run to completion (its last network work is the
        // operator sections) so its own tail replay cannot mask the Retry path.
        try await waitForHost("The uncached first load must fail and operator sections finish", in: controller.view) {
            let paths = fixture.api.capturedRequests.compactMap { $0.url?.path }
            return detail.printer == nil && detail.errorMessage != nil
                && paths.contains { $0.hasSuffix("/history") }
                && paths.contains { $0.hasPrefix("/api/job-queue-analytics/printer/") }
                && paths.contains { $0.hasPrefix("/api/maintenance/upcoming") }
                && paths.contains { $0.hasSuffix("/details") }
        }
        await detail.waitForCanonicalLoadToBecomeIdle()
        for _ in 0..<50 { await Task.yield() }
        XCTAssertEqual(router.pendingNFCReadyPrinterId, fixture.printer.id,
                       "A failed load must not consume the intent")

        failing.withLock { $0 = false }
        await detail.loadPrinter() // The error view's Retry action.
        try await waitForHost("Retry success must stage the ready confirmation", in: controller.view) {
            detail.printer != nil && detail.showNFCReadyConfirmation
        }
        await detail.waitForCanonicalLoadToBecomeIdle()
        for _ in 0..<50 { await Task.yield() }
        XCTAssertNil(router.pendingNFCReadyPrinterId, "A staged intent is consumed")
        XCTAssertEqual(detail.reviewedReadyStatus?.nextJobName, "Deep link bracket")
        let readyStatusRequests = fixture.api.capturedRequests.filter {
            $0.url?.path == "/api/auto-dispatch/\(fixture.printer.id)/status"
        }
        XCTAssertEqual(readyStatusRequests.count, 1,
                       "R3528-H02/B07: the ready confirmation is prepared exactly once")
    }

    func testDeferredReadyWaitsForActiveSpoolAcceptance() async throws {
        try await exerciseDeferredAssignment(toolhead: nil, accepted: true)
    }

    func testDeferredReadyWaitsForToolheadRejection() async throws {
        try await exerciseDeferredAssignment(toolhead: 2, accepted: false)
    }

    func testHistoryPrinterStaysMountedThroughAssignmentAcknowledgment() async throws {
        try await exerciseDeferredAssignment(toolhead: nil, accepted: true, inHistory: true)
    }

    func testHistoryNFCAssignmentRejectionWaitsForAcknowledgment() async throws {
        try await exerciseDeferredAssignment(toolhead: nil, accepted: false, inHistory: true, nfc: true)
    }

    func testHistoryNFCAssignmentAcceptanceWaitsForAcknowledgment() async throws {
        try await exerciseDeferredAssignment(toolhead: nil, accepted: true, inHistory: true, nfc: true)
    }

    func testFarmWaitsForFailedTagLookupAcknowledgment() async throws {
        try await exerciseDeferredAssignment(toolhead: nil, accepted: false, inHistory: true, nfc: true, lookupFails: true)
    }

    func testUnmatchedNFCTagDefersHistoryThroughLinkEditorAndAssignment() async {
        let fixture = MockNFCService()
        fixture.resultToReturn = .nfcTag(ScannedNFCTag(
            uid: "01020304", technology: .iso14443, openPrintTagPayload: nil, legacyContent: nil
        ))
        let model = PrinterDetailViewModel(printerId: UUID())
        model.isViewActive = true
        model.configure(printerService: MockPrinterService(), spoolService: MockSpoolService())
        model.configureNFCScanner(fixture)
        let router = AppRouter()
        router.tabSheetPresented(UUID())
        let assignment = PrinterSpoolAssignment()
        let scan = assignment.submit(.scanNFC, model: model, router: router)
        router.returnToFarmRoot()
        await scan.value
        XCTAssertEqual(model.pendingNFCTagLink?.uid, "01020304")
        XCTAssertFalse(router.canDismissHistoryForRoute)
        let editor = UUID()
        router.tabSheetPresented(editor)
        model.pendingNFCTagLink = nil
        assignment.scanEditorDismissed(router)
        XCTAssertFalse(router.canDismissHistoryForRoute)
        let write = assignment.submit(.nfc(2), model: model, router: router)
        router.tabSheetDismissed(editor)
        XCTAssertFalse(router.canDismissHistoryForRoute)
        await write.value
        XCTAssertNotNil(model.actionError, "No reviewed row version")
        XCTAssertFalse(router.canDismissHistoryForRoute)
        model.actionError = nil
        assignment.acknowledgeError(router)
        XCTAssertTrue(router.canDismissHistoryForRoute)
    }

    func testCancelledNFCScanReleasesHistoryWithoutSubmitting() async {
        let model = PrinterDetailViewModel(printerId: UUID())
        model.isViewActive = true
        let scanner = MockNFCService()
        model.configureNFCScanner(scanner)
        let router = AppRouter()
        router.tabSheetPresented(UUID())
        let assignment = PrinterSpoolAssignment()
        let task = assignment.submit(.scanNFC, model: model, router: router)
        router.navigate(to: .printerReady(id: UUID()), capabilities: .defaults)
        XCTAssertFalse(router.canDismissHistoryForRoute)
        await task.value
        XCTAssertEqual(scanner.scanCallCount, 1)
        XCTAssertTrue(router.canDismissHistoryForRoute)
        XCTAssertNil(model.actionError)
        XCTAssertNil(model.nfcScanError)
    }

    func testNFCSelectionCannotSubmitIntoReplacementPrinterSession() async {
        let model = PrinterDetailViewModel(printerId: UUID())
        model.isViewActive = true
        let router = AppRouter()
        let assignment = PrinterSpoolAssignment()
        let task = assignment.submit(.nfc(2), model: model, router: router)
        model.isViewActive = false
        model.isViewActive = true
        await task.value
        XCTAssertNil(model.actionError)
        XCTAssertFalse(assignment.showsAcceptance)
        XCTAssertTrue(router.shouldUseSidebar(for: .regular))
    }

    private func exerciseDeferredAssignment(
        toolhead: Int?, accepted: Bool, inHistory: Bool = false, nfc: Bool = false, lookupFails: Bool = false
    ) async throws {
        let fixture = try detailHostFixture(printerJSON: TestJSON.printerMinimal)
        await fixture.services.awaitActiveServerSettled()
        let printerID = fixture.printer.id
        let gate = AsyncBarrier()
        let resolution = AsyncBarrier()
        defer { gate.close(); resolution.close() }
        let scanPath = "/api/spoolman/tags/scan"
        let path = "/api/printers/\(printerID)/" + (toolhead.map { "toolheads/\($0)/spool" } ?? "active-spool")
        let existing = try XCTUnwrap(fixture.api.asyncRequestHandler)
        fixture.api.asyncRequestHandler = { request in
            if request.url?.path == scanPath {
                await resolution.arriveAndWait()
                if lookupFails { throw URLError(.notConnectedToInternet) }
                return (TestData.httpResponse(url: request.url, statusCode: 200), Data(#"{"matchedSpoolId":2}"#.utf8))
            }
            guard request.url?.path == path else { return try await existing(request) }
            await gate.arriveAndWait()
            let response = accepted ? #"{"success":true}"# : #"{"success":false,"message":"Spool is unavailable."}"#
            return (TestData.httpResponse(url: request.url, statusCode: 200), Data(response.utf8))
        }
        let router = AppRouter()
        let history = UUID()
        if inHistory {
            router.selectedTab = .queue
            router.tabSheetPresented(history)
        }
        let detail = PrinterDetailViewModel(printerId: printerID)
        let assignment = PrinterSpoolAssignment()
        let content = try host(
            PrinterDetailView(viewModel: detail, spoolAssignment: assignment),
            services: fixture.services, registry: fixture.registry, router: router
        )
        let controller = DetailHostingController(rootView: content
            .environment(\.shellTab, inHistory ? .queue : .farm)
            .environment(\.compactSheetRouter, router))
        let (window, restore) = try showRouteState(controller)
        defer { restore() }
        try await waitForHost("Loaded spool assignment target", in: controller.view) {
            detail.printer != nil && detail.filamentCommandCapabilities != nil
        }
        let destination = UUID()
        let task: Task<Void, Never>
        if nfc && (accepted || lookupFails) {
            let scanner = MockNFCService()
            scanner.resultToReturn = .nfcTag(ScannedNFCTag(
                uid: "01020304", technology: .iso14443, openPrintTagPayload: nil, legacyContent: nil
            ))
            detail.configureNFCScanner(scanner)
            task = assignment.submit(.scanNFC, model: detail, router: router)
            try await waitForHost("Resolving tag", in: controller.view) {
                fixture.api.capturedRequests.contains { $0.url?.path == scanPath }
            }
            if lookupFails {
                router.returnToFarmRoot()
            } else {
                router.navigate(to: .printerReady(id: destination), capabilities: .defaults)
            }
            XCTAssertFalse(router.canDismissHistoryForRoute)
            XCTAssertFalse(fixture.api.capturedRequests.contains { $0.url?.path == path })
            resolution.release()
            if lookupFails {
                await task.value
                try await waitForHost("Lookup failure shown", in: controller.view) {
                    controller.presentedViewController?.view.window != nil &&
                        controller.presentedViewController?.isBeingPresented == false
                }
                let error = try XCTUnwrap(controller.presentedViewController as? UIAlertController)
                guard error.view.window === window else { return XCTFail("Scan error is outside the capture window") }
                XCTAssertEqual(error.title, "Scan Error")
                XCTAssertNotNil(detail.nfcScanError)
                XCTAssertEqual(error.message, detail.nfcScanError)
                XCTAssertFalse(router.canDismissHistoryForRoute)
                XCTAssertFalse(fixture.api.capturedRequests.contains { $0.url?.path == path })
                attachRouteState(window, name: "NFC-lookup-error")
                detail.nfcScanError = nil
                try await waitForHost("Acknowledgement releases scan", in: controller.view) {
                    router.canDismissHistoryForRoute
                }
                router.tabSheetDismissed(history)
                XCTAssertEqual(router.selectedTab, .farm)
                return
            }
        } else {
            let picker = UUID()
            router.tabSheetPresented(picker)
            router.navigate(to: .printerReady(id: destination), capabilities: .defaults)
            let spool = try TestData.decodeSpoolmanSpool()
            task = assignment.submit(nfc ? .nfc(spool.id) : .picker(spool, toolhead: toolhead),
                                     model: detail, router: router)
            router.tabSheetDismissed(picker)
        }
        try await waitForHost("Selected spool submitted", in: controller.view) {
            fixture.api.capturedRequests.contains { $0.url?.path == path }
        }
        XCTAssertNil(router.pendingNFCReadyPrinterId)
        XCTAssertFalse(router.shouldUseSidebar(for: .regular))
        if inHistory { XCTAssertFalse(router.canDismissHistoryForRoute) }
        XCTAssertFalse(assignment.showsAcceptance)
        gate.release()
        await task.value
        try await waitForHost("Assignment feedback presented", in: controller.view) {
            controller.presentedViewController?.view.window != nil
                && controller.presentedViewController?.isBeingPresented == false
        }
        let alert = try XCTUnwrap(controller.presentedViewController as? UIAlertController)
        guard alert.view.window === window else { return XCTFail("Assignment alert is outside the capture window") }
        XCTAssertEqual(alert.title, accepted ? "Spool Assignment" : "Action Failed")
        XCTAssertEqual(alert.message, accepted ? "Spool assignment accepted." : "Spool is unavailable.")
        XCTAssertEqual(alert.actions.compactMap(\.title), ["OK"])
        XCTAssertNil(router.pendingNFCReadyPrinterId)
        XCTAssertTrue(router.hasDeferredRoute)
        XCTAssertFalse(router.shouldUseSidebar(for: .regular))
        if inHistory { XCTAssertFalse(router.canDismissHistoryForRoute) }
        if nfc {
            attachRouteState(window, name: accepted ? "NFC-assignment-accepted" : "NFC-assignment-rejected")
        } else if !inHistory {
            attachRouteState(window, name: accepted ? "Assignment-accepted" : "Assignment-rejected")
        }
        if accepted {
            assignment.acknowledge(router)
        } else {
            detail.actionError = nil
            assignment.acknowledgeError(router)
        }
        if inHistory {
            XCTAssertNil(router.pendingNFCReadyPrinterId)
            XCTAssertTrue(router.canDismissHistoryForRoute)
            router.tabSheetDismissed(history)
        }
        XCTAssertTrue(router.shouldUseSidebar(for: .regular))
        XCTAssertEqual(router.pendingNFCReadyPrinterId, destination)
        XCTAssertEqual(fixture.api.capturedRequests.filter { $0.url?.path == path }.map(\.httpMethod),
                       [toolhead == nil ? "POST" : "PUT"])
    }

    private struct JobReadProbe: ViewModifier {
        let model: JobDetailViewModel
        let loading: OSAllocatedUnfairLock<Bool>

        func body(content: Content) -> some View {
            content.onChange(of: model.isLoading) { _, value in loading.withLock { $0 = value } }
        }
    }

    func testReturningJobDisablesVisibleControlsUntilRefreshCompletes() async throws {
        for status in ["Printing", "Paused", "Starting", "Queued", "Assigned"] {
            let fixture = try detailHostFixture()
            await fixture.services.awaitActiveServerSettled()
            let json = TestJSON.printJob
                .replacingOccurrences(of: "\"Printing\"", with: "\"\(status)\"")
                .replacingOccurrences(of: "\"880e8400-e29b-41d4-a716-446655440003\"", with: "null")
            let retained = try TestData.decodePrintJob(from: json)
            let path = "/api/job-queue/\(retained.id)"
            let read = AsyncBarrier()
            defer { read.close() }
            let existing = try XCTUnwrap(fixture.api.asyncRequestHandler)
            fixture.api.asyncRequestHandler = { request in
                guard request.url?.path == path else { return try await existing(request) }
                await read.arriveAndWait()
                return (TestData.httpResponse(url: request.url, statusCode: 200), Data(json.utf8))
            }
            let model = JobDetailViewModel(jobId: retained.id)
            model.job = retained
            let content = JobDetailView(viewModel: model).environment(fixture.services)
            let disappeared = OSAllocatedUnfairLock(initialState: false)
            let loading = OSAllocatedUnfairLock(initialState: false)
            @MainActor func page(_ active: Bool) -> some View {
                content.environment(\.isShellTabSelected, active)
                    .modifier(JobReadProbe(model: model, loading: loading))
                    .onDisappear { disappeared.withLock { $0 = true } }
            }
            let controller = DetailHostingController(rootView: page(false))
            let (window, restore) = try showRouteState(controller)
            defer { restore() }
            try await waitForHost("Retained job mounted", in: controller.view) { controller.hasAppeared }
            controller.rootView = page(true)
            try await waitForHost("Return read started", in: controller.view) { loading.withLock { $0 } }
            let expected: [String]
            switch status {
            case "Starting": expected = ["Abort"]
            case "Queued": expected = ["Start Print", "Cancel"]
            case "Assigned": expected = ["Cancel"]
            default: expected = [status == "Paused" ? "Resume" : "Pause", "Abort"]
            }
            let jobActions = ["Start Print", "Cancel", "Pause", "Resume", "Abort"]
            @MainActor func controls() -> [NSObject] {
                VisibleText.elements(in: controller.view).filter {
                    $0.accessibilityTraits.contains(.button)
                        && jobActions.contains($0.accessibilityLabel ?? "")
                }
            }
            @MainActor func capture(_ state: String) async throws {
                let scroll = try XCTUnwrap(views(UIScrollView.self, in: controller.view).first)
                try await waitForHost("Job actions visible", in: controller.view) {
                    let bottom = max(-scroll.adjustedContentInset.top,
                                     scroll.contentSize.height + scroll.adjustedContentInset.bottom - scroll.bounds.height)
                    scroll.setContentOffset(CGPoint(x: 0, y: bottom), animated: false)
                    let buttons = controls()
                    return !buttons.isEmpty
                        && buttons.allSatisfy { !$0.accessibilityFrame.isEmpty && window.frame.contains($0.accessibilityFrame) }
                }
                attachRouteState(window, name: "Job-return-\(status)-\(state)")
                XCTAssertEqual(controls().compactMap { $0.accessibilityLabel }.sorted(),
                               expected.sorted(), "\(status) \(state)")
            }
            try await capture("loading")
            XCTAssertTrue(controls().allSatisfy { $0.accessibilityTraits.contains(.notEnabled) }, status)
            read.release()
            try await waitForHost("Current job actions restored", in: controller.view) {
                let buttons = controls()
                return !loading.withLock { $0 } && model.errorMessage == nil
                    && !buttons.isEmpty
                    && buttons.allSatisfy { !$0.accessibilityTraits.contains(.notEnabled) }
            }
            try await capture("loaded")
            let service = MockJobService()
            model.configure(jobService: service)
            model.job = retained
            let cancelled = AsyncBarrier()
            defer { cancelled.close() }
            service.getHandler = { _ in
                await cancelled.arriveAndWait()
                return retained
            }
            let refreshing = Task { await model.loadJob() }
            await cancelled.waitUntilArrived()
            try await waitForHost("Refresh rendered", in: controller.view) { loading.withLock { $0 } }
            refreshing.cancel()
            cancelled.release()
            await refreshing.value
            XCTAssertFalse(model.isLoading)
            try await waitForHost("Cancellation rendered", in: controller.view) { !loading.withLock { $0 } }
            try await capture("cancelled")
            XCTAssertTrue(controls().allSatisfy { $0.accessibilityTraits.contains(.notEnabled) }, status)
            if status == "Printing" || status == "Paused" {
                try await exerciseAcceptedControlRefreshes(model, job: retained, in: controller.view) { state, allowAbort in
                    if state == "pending" {
                        try await waitForHost("Pending action disabled", in: controller.view) {
                            controls().contains {
                                $0.accessibilityLabel != "Abort" && $0.accessibilityTraits.contains(.notEnabled)
                            }
                        }
                    }
                    try await capture(state)
                    for button in controls() {
                        XCTAssertEqual(button.accessibilityTraits.contains(.notEnabled),
                                       !state.hasSuffix("recovered") && !(allowAbort && button.accessibilityLabel == "Abort"),
                                       "\(status) \(state)")
                    }
                }
                // The accepted GET is still in flight when the real tab task
                // starts a newer return read on this same service and model.
                fixture.services.jobService = service
                model.configure(jobService: service)
                model.job = retained
                service.jobToReturn = retained
                service.getHandler = nil
                await model.loadJob()
                let followUp = AsyncBarrier()
                let returning = AsyncBarrier()
                defer { followUp.close(); returning.close() }
                service.getHandler = { _ in
                    await followUp.arriveAndWait()
                    return retained
                }
                let pending = Task {
                    if status == "Printing" { await model.pauseJob() } else { await model.resumeJob() }
                }
                await followUp.waitUntilArrived()
                // Both versions clear this flag in the deselected tab task.
                // Do not reselect until that task has run and no alert remains.
                model.showCancelConfirmation = true
                controller.rootView = page(false)
                try await waitForHost("Retained tab deselected", in: controller.view) {
                    !model.showCancelConfirmation && controller.presentedViewController == nil
                }
                XCTAssertTrue(model.isViewActive)
                XCTAssertTrue(model.isLoading)
                XCTAssertFalse(disappeared.withLock { $0 })
                XCTAssertEqual(model.printControls.feedback.map(\.accepted), [true])
                let started = OSAllocatedUnfairLock(initialState: false)
                service.getHandler = { _ in
                    started.withLock { $0 = true }
                    await returning.arriveAndWait()
                    return retained
                }
                controller.rootView = page(true)
                try await waitForHost("Newer return GET started", in: controller.view) { started.withLock { $0 } }
                XCTAssertFalse(disappeared.withLock { $0 })
                XCTAssertNil(controller.presentedViewController)
                followUp.release()
                await pending.value
                XCTAssertTrue(model.isLoading)
                XCTAssertEqual(model.printControls.feedback.map(\.accepted), [true])
                try await capture("return-supersedes")
                XCTAssertTrue(controls().allSatisfy { $0.accessibilityTraits.contains(.notEnabled) })
                service.actionErrorToThrow = NetworkError.notFound
                await model.abortJob()
                XCTAssertNil(service.abortCalledWith)
                returning.release()
                try await waitForHost("Return GET completed", in: controller.view) { !model.isLoading }
                await model.abortJob()
                XCTAssertEqual(service.abortCalledWith, retained.id)
            }
            XCTAssertTrue(fixture.api.capturedRequests.allSatisfy { $0.httpMethod == "GET" })
            XCTAssertEqual(fixture.api.capturedRequests.filter { $0.url?.path == path }.count, 1)
        }
    }

    private func exerciseAcceptedControlRefreshes(
        _ model: JobDetailViewModel, job: PrintJob, in view: UIView,
        capture: @MainActor (String, Bool) async throws -> Void
    ) async throws {
        let kind: JobPrintControlKind = job.status == .printing ? .pause : .resume
        for overlap in [true, false] {
            let service = MockJobService()
            model.configure(jobService: service)
            model.job = job
            service.jobToReturn = job
            await model.loadJob()
            let command = AsyncBarrier()
            let read = AsyncBarrier()
            defer { command.close(); read.close() }
            service.beforePause = { await command.arriveAndWait() }
            service.beforeResume = { await command.arriveAndWait() }
            let pending = Task {
                if kind == .pause { await model.pauseJob() } else { await model.resumeJob() }
            }
            await command.waitUntilArrived()
            XCTAssertTrue(model.canSend(.abort(job.id)), "Abort may overlap the in-flight \(kind)")
            var returning: Task<Void, Never>?
            if overlap {
                service.getHandler = { _ in
                    await read.arriveAndWait()
                    return job
                }
                returning = Task { await model.loadJob() }
                await read.waitUntilArrived()
                try await capture("pending", true)
            }
            let followUp = AsyncBarrier()
            defer { followUp.close() }
            service.getHandler = { _ in
                await followUp.arriveAndWait()
                throw NetworkError.serverError(500)
            }
            command.release()
            await followUp.waitUntilArrived()
            XCTAssertFalse(model.canSend(.abort(job.id)), "Abort waits for the accepted \(kind) read")
            followUp.release()
            await pending.value
            XCTAssertNotNil(model.errorMessage)
            XCTAssertEqual(model.printControls.feedback.map(\.accepted), [true])
            try await waitForHost("Accepted control and failed read visible", in: view) {
                VisibleText.collect(in: view).contains { $0.contains("Status may be out of date.") }
            }
            try await capture(overlap ? "overlap-failed" : "control-failed", false)
            service.pauseCalledWith = nil
            service.resumeCalledWith = nil
            service.actionErrorToThrow = NetworkError.notFound
            await model.pauseJob()
            await model.resumeJob()
            await model.abortJob()
            if overlap {
                read.release()
                await returning?.value
                XCTAssertNotNil(model.errorMessage, "A superseded read cannot restore authority")
                await model.pauseJob()
                await model.resumeJob()
                await model.abortJob()
            }
            XCTAssertNil(service.pauseCalledWith)
            XCTAssertNil(service.resumeCalledWith)
            XCTAssertNil(service.abortCalledWith, "A failed accepted-control read cannot confirm the Abort target")
            XCTAssertEqual(model.printControls.feedback.map(\.kind), [kind])
            XCTAssertEqual(model.printControls.feedback.map(\.accepted), [true])
            service.getHandler = nil
            await model.loadJob()
            try await waitForHost("Fresh status removed the stale warning", in: view) {
                model.errorMessage == nil && !VisibleText.collect(in: view).contains { $0.contains("Status may be out of date.") }
            }
            try await capture(overlap ? "recovered" : "control-recovered", true)
            XCTAssertTrue(model.canSend(.abort(job.id)))
            service.beforePause = nil
            service.beforeResume = nil
            service.actionErrorToThrow = nil
            service.getJobCalledWith = nil
            service.pauseCalledWith = nil
            service.resumeCalledWith = nil
            if kind == .pause {
                await model.pauseJob()
                XCTAssertEqual(service.pauseCalledWith, job.id)
            } else {
                await model.resumeJob()
                XCTAssertEqual(service.resumeCalledWith, job.id)
            }
            XCTAssertEqual(model.printControls.feedback.map(\.kind), [kind])
            XCTAssertEqual(model.printControls.feedback.map(\.accepted), [true])
            XCTAssertEqual(service.getJobCalledWith, job.id)
            XCTAssertNil(model.errorMessage)
            XCTAssertFalse(model.isLoading)
        }
    }

    func testAcceptedJobControlShowsFailedRefreshAlongsideRetainedJob() async throws {
        let fixture = try detailHostFixture()
        await fixture.services.awaitActiveServerSettled()
        let jobID = try TestData.decodePrintJob().id
        let path = "/api/job-queue/\(jobID)"
        let existing = try XCTUnwrap(fixture.api.asyncRequestHandler)
        let submitted = OSAllocatedUnfairLock(initialState: false)
        fixture.api.asyncRequestHandler = { request in
            switch request.url?.path {
            case "\(path)/abort-print":
                submitted.withLock { $0 = true }
                let result = """
                {"success":true,"status":"accepted","code":"accepted","jobId":"\(jobID)",
                 "warningCode":"start_in_progress","printerName":"Workshop"}
                """
                return (TestData.httpResponse(url: request.url, statusCode: 200), Data(result.utf8))
            case path:
                if submitted.withLock({ $0 }) {
                    return (TestData.httpResponse(url: request.url, statusCode: 500), Data())
                }
                return (TestData.httpResponse(url: request.url, statusCode: 200), Data(TestJSON.printJob.utf8))
            default:
                return try await existing(request)
            }
        }
        let model = JobDetailViewModel(jobId: jobID)
        let controller = DetailHostingController(rootView: JobDetailView(viewModel: model).environment(fixture.services))
        let (window, restore) = try showRouteState(controller)
        defer { restore() }
        try await waitForHost("Active job loaded", in: controller.view) { model.canAbort }
        await model.abortJob()
        try await waitForHost("Failed refresh is visible", in: controller.view) {
            VisibleText.collect(in: controller.view).contains { $0.contains("Status may be out of date.") }
        }
        XCTAssertTrue(model.canAbort)
        XCTAssertTrue(try XCTUnwrap(model.printControls.feedback.first).hasStartWarning)
        XCTAssertFalse(model.canSend(.abort(jobID)), "A failed refresh cannot confirm the job Abort would target")
        let abort = try XCTUnwrap(VisibleText.elements(in: controller.view).first {
            $0.accessibilityLabel == "Abort" && $0.accessibilityTraits.contains(.button)
        })
        XCTAssertTrue(abort.accessibilityTraits.contains(.notEnabled))
        attachRouteState(window, name: "Job-refresh-failed")

        await model.loadJob()
        XCTAssertNil(model.job)
        XCTAssertFalse(model.hasAnyAction)
        try await waitForHost("A later read error keeps the start warning without stale controls", in: controller.view) {
            let labels = VisibleText.collect(in: controller.view)
            return labels.contains { $0.contains("a print may still start") } && labels.contains("Retry")
        }
        attachRouteState(window, name: "Job-read-error-with-feedback")
        submitted.withLock { $0 = false }
        let retry = try XCTUnwrap(VisibleText.elements(in: controller.view).first {
            $0.accessibilityLabel == "Retry" && $0.accessibilityTraits.contains(.button)
        })
        XCTAssertTrue(retry.accessibilityActivate())
        try await waitForHost("Retry restores the authoritative job", in: controller.view) {
            model.canAbort && model.errorMessage == nil
        }
        XCTAssertEqual(fixture.api.capturedRequests.filter {
            $0.url?.path.hasPrefix(path) == true
        }.map(\.httpMethod), ["GET", "POST", "GET", "GET", "GET"])

        let service = MockJobService()
        service.jobToReturn = try TestData.decodePrintJob()
        model.configure(jobService: service)
        await model.loadJob()
        let barrier = AsyncBarrier()
        defer { barrier.close() }
        service.beforePause = { await barrier.arriveAndWait() }
        let pause = Task { await model.pauseJob() }
        await barrier.waitUntilArrived()
        service.errorToThrow = NetworkError.serverError(500)
        await model.loadJob()
        XCTAssertTrue(model.canAbort)
        service.actionErrorToThrow = NetworkError.serverError(502)
        barrier.release()
        await pause.value
        XCTAssertNil(model.job)
        XCTAssertFalse(model.hasAnyAction)
        try await waitForHost("Failed read retains the late rejection", in: controller.view) {
            VisibleText.collect(in: controller.view).contains { $0.contains("pause request was rejected") }
        }
        attachRouteState(window, name: "Job-read-error-late-rejection")
    }

    func testSpoolLinkWaitsForGlobalScanDismissalBeforeRevealingInventory() async throws {
        executionTimeAllowance = 60
        let host = try await mountScanHost()
        defer { host.restore() }
        let router = host.router
        let scanner = try await presentScan(host)

        router.navigate(to: .spoolDetail(id: 2), capabilities: .defaults)
        XCTAssertEqual(router.selectedTab, .farm, "The link must not switch tabs behind the scanner")
        XCTAssertTrue(router.hasDeferredRoute)
        // Outlast the expiry a highlight revealed behind the scanner would use.
        try await Task.sleep(for: .seconds(2.5))
        XCTAssertEqual(host.spoolReads().inventory, 0, "No inventory read may run behind the scanner")
        XCTAssertEqual(host.spoolReads().lookups, 0, "No spool lookup may run behind the scanner")
        XCTAssertTrue(host.controller.presentedViewController === scanner)
        attachRouteState(host.window, name: "Scan-spool-link-waiting")

        host.activate(try XCTUnwrap(host.button("Done", in: scanner.view)))
        try await waitForSpoolReveal(host)
        attachRouteState(host.window, name: "Scan-spool-link-revealed")
        try await assertSpoolHighlight(host, revealing: "spool 2", target: "eSUN PETG", card: "Prusament PLA")
        // Spool 2 is on the first inventory page, so revealing it needs no lookup.
        XCTAssertEqual(host.readCounts(), "inventory 1, lookups 0", "The link is revealed once and nothing else is read")
    }

    func testQueuedScanRetryKeepsSpoolLinkCoveredUntilItsDismissal() async throws {
        executionTimeAllowance = 60
        let scanner = MockScannerService()
        let host = try await mountScanHost(scanner: scanner)
        defer { host.restore() }
        let router = host.router
        let first = try await presentScan(host)

        // Done closes Scan without a scanner-owned result. A Scan request then
        // queues a retry behind the closing sheet, and a newer link waits too.
        host.activate(try XCTUnwrap(host.button("Done", in: first.view)))
        router.navigate(to: .scan, capabilities: .defaults)
        router.navigate(to: .spoolDetail(id: 2), capabilities: .defaults)
        XCTAssertTrue(router.isScanSheetCovering, "The first sheet is still closing")
        XCTAssertNotNil(router.pendingExternalScanRequestID, "The retry waits for the first sheet")
        XCTAssertTrue(router.hasDeferredRoute)
        try await waitForHost("Queued Scan is presented again", in: host.controller.view) {
            router.pendingExternalScanRequestID == nil && scanner.barcodeScanCallCount == 1
                && host.controller.presentedViewController.map { $0 !== first && host.button("Done", in: $0.view) != nil } ?? false
        }
        let retry = try XCTUnwrap(host.controller.presentedViewController)
        XCTAssertTrue(router.hasDeferredRoute, "The retry must keep the newer link waiting")
        try await Task.sleep(for: .seconds(2.5))
        XCTAssertEqual(host.spoolReads().inventory, 0, "No inventory read may run behind the retried scanner")
        XCTAssertEqual(host.spoolReads().lookups, 0, "No spool lookup may run behind the retried scanner")
        XCTAssertNil(router.pendingSpoolHighlightId)
        XCTAssertTrue(host.controller.presentedViewController === retry)
        attachRouteState(host.window, name: "Scan-retry-link-waiting")

        host.activate(try XCTUnwrap(host.button("Done", in: retry.view)))
        try await waitForSpoolReveal(host)
        attachRouteState(host.window, name: "Scan-retry-link-revealed")
        try await assertSpoolHighlight(host, revealing: "spool 2", target: "eSUN PETG", card: "Prusament PLA")
        // Spool 2 is on the first inventory page, so revealing it needs no lookup.
        XCTAssertEqual(host.readCounts(), "inventory 1, lookups 0", "The link is revealed once and nothing else is read")
    }

    func testScannerLookupCannotReplaceNewerSpoolLink() async throws {
        try await checkHeldScannerLookup(linkArrivesFirst: false)
    }

    func testNewerScanStillReplacesWaitingSpoolLink() async throws {
        try await checkHeldScannerLookup(linkArrivesFirst: true)
    }

    /// Scans spool 1 and holds its existence lookup while spool 2 is linked
    /// externally. Whichever the operator or link asked for last opens, once,
    /// after the sheet closes.
    private func checkHeldScannerLookup(linkArrivesFirst: Bool) async throws {
        executionTimeAllowance = 60
        let lookup = AsyncBarrier()
        defer { lookup.close() }
        let scanner = MockScannerService()
        scanner.barcodeScanResultToReturn = .barcode("printfarmer://spool/1")
        let host = try await mountScanHost(holdingLookups: lookup, scanner: scanner)
        defer { host.restore() }
        let router = host.router
        let sheet = try await presentScan(host)
        if linkArrivesFirst { router.navigate(to: .spoolDetail(id: 2), capabilities: .defaults) }

        try await waitForHost("Scanner is configured", in: sheet.view) {
            host.button("Scan", in: sheet.view).map { !$0.accessibilityTraits.contains(.notEnabled) } ?? false
        }
        host.activate(try XCTUnwrap(host.button("Scan", in: sheet.view)))
        try await waitForHost("Spool 1 lookup is in flight", in: host.controller.view) { host.spoolReads().lookups == 1 }
        if !linkArrivesFirst { router.navigate(to: .spoolDetail(id: 2), capabilities: .defaults) }
        XCTAssertTrue(router.hasDeferredRoute)
        XCTAssertEqual(router.selectedTab, .farm, "Nothing opens behind the scanner")
        XCTAssertEqual(host.spoolReads().inventory, 0, "No inventory read may run behind the scanner")
        attachRouteState(host.window, name: linkArrivesFirst ? "Scan-newer-scan-waiting" : "Scan-lookup-link-waiting")

        lookup.release()
        try await waitForSpoolReveal(host)
        attachRouteState(host.window, name: linkArrivesFirst ? "Scan-newer-scan-revealed" : "Scan-lookup-link-revealed")
        if linkArrivesFirst {
            try await assertSpoolHighlight(host, revealing: "scanned spool 1", target: "Prusament PLA", card: "eSUN PETG")
        } else {
            try await assertSpoolHighlight(host, revealing: "linked spool 2", target: "eSUN PETG", card: "Prusament PLA")
        }
        // Both spools are on the first inventory page; only the scanned code's existence is looked up.
        XCTAssertEqual(host.readCounts(), "inventory 1, lookups 1", "One destination is revealed once and nothing else is read")
    }

    /// The farm shell with every spool request classified and spool rows sampled
    /// from the rendered window.
    @MainActor
    private final class ScanHost {
        static let spoolsPath = "/api/spoolman/spools"
        let api: MockAPIClient
        let router: AppRouter
        let controller: UIViewController
        let window: UIWindow
        let restore: @MainActor () -> Void

        init(api: MockAPIClient, router: AppRouter, controller: UIViewController, window: UIWindow,
             restore: @escaping @MainActor () -> Void) {
            self.api = api
            self.router = router
            self.controller = controller
            self.window = window
            self.restore = restore
        }

        func button(_ label: String, in view: UIView) -> NSObject? {
            VisibleText.elements(in: view).first {
                $0.accessibilityLabel == label && $0.accessibilityTraits.contains(.button)
            }
        }

        func activate(_ element: NSObject) {
            if let control = element as? UIControl {
                control.sendActions(for: .touchUpInside)
            } else {
                XCTAssertTrue(element.accessibilityActivate())
            }
        }

        // Inventory pages 200, ID lookups 500; the iPad badge and probe count 1. Others fail.
        func spoolReads() -> (inventory: Int, lookups: Int) {
            var reads = (inventory: 0, lookups: 0)
            for request in api.capturedRequests where request.url?.path.hasPrefix(Self.spoolsPath) == true {
                let query = request.url?.query ?? ""
                switch (request.httpMethod ?? "", request.url?.path ?? "", query) {
                case ("GET", Self.spoolsPath, "limit=200&offset=0"): reads.inventory += 1
                case ("GET", Self.spoolsPath, "limit=1&offset=0"): break
                case ("GET", Self.spoolsPath, _) where query.hasPrefix("limit=500&offset=") && Int(query.dropFirst(17)) != nil:
                    reads.lookups += 1
                default: XCTFail("Unclassified spool request \(request.httpMethod ?? "") \(request)")
                }
            }
            return reads
        }

        // Both counts at once, so the final check names any extra read of either kind.
        func readCounts() -> String {
            let reads = spoolReads()
            return "inventory \(reads.inventory), lookups \(reads.lookups)"
        }

        // `target` row minus `card` row, 8 pt inside each edge of the visible list.
        func rowDeltas(target: String, card: String) -> [SIMD3<Int>]? {
            let elements = VisibleText.elements(in: controller.view)
            guard let screen = window.windowScene?.screen.coordinateSpace, let list = elements
                .compactMap({ $0 as? UICollectionView }).first(where: { $0.accessibilityIdentifier == "inventory.spoolList" })
                .map({ $0.convert($0.bounds, to: window) }) else { return nil }
            func rowY(_ name: String) -> CGFloat? {
                let row = elements.first { $0.accessibilityLabel?.hasPrefix(name + ",") == true }
                let visible = row.map { window.convert($0.accessibilityFrame, from: screen).intersection(list) }
                return visible.flatMap { $0.height >= 8 ? $0.midY : nil }
            }
            let format = UIGraphicsImageRendererFormat(for: UITraitCollection(displayScale: 1))
            var drawn = false
            let image = UIGraphicsImageRenderer(bounds: window.bounds, format: format).image { _ in
                drawn = window.drawHierarchy(in: window.bounds, afterScreenUpdates: true)
            }.cgImage
            func rgb(_ x: CGFloat, _ y: CGFloat) -> SIMD3<Int>? {
                guard drawn, window.bounds.contains(CGPoint(x: x, y: y)),
                      let pixel = image?.cropping(to: CGRect(x: Int(x), y: Int(y), width: 1, height: 1)),
                      let context = CGContext(data: nil, width: 1, height: 1, bitsPerComponent: 8, bytesPerRow: 4,
                                              space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)
                else { return nil }
                context.draw(pixel, in: CGRect(x: 0, y: 0, width: 1, height: 1))
                guard let bytes = context.data?.assumingMemoryBound(to: UInt8.self) else { return nil }
                return SIMD3(Int(bytes[0]), Int(bytes[1]), Int(bytes[2]))
            }
            guard let highlighted = rowY(target), let plain = rowY(card) else { return nil }
            var deltas: [SIMD3<Int>] = []
            for x in [list.minX + 8, list.maxX - 8] {
                guard let tint = rgb(x, highlighted), let base = rgb(x, plain) else { return nil }
                deltas.append(tint &- base)
            }
            return deltas
        }

        // pfAccent at 15% over the card lowers red and lets green lead.
        static func tinted(_ deltas: [SIMD3<Int>]?) -> Bool { deltas?.allSatisfy { $0.x <= -15 && $0.y - $0.x >= 12 } == true }
        static func cleared(_ deltas: [SIMD3<Int>]?) -> Bool {
            deltas?.allSatisfy { abs($0.x) <= 3 && abs($0.y) <= 3 && abs($0.z) <= 3 } == true
        }
    }

    private func mountScanHost(holdingLookups lookup: AsyncBarrier? = nil, scanner: MockScannerService? = nil) async throws -> ScanHost {
        let fixture = try detailHostFixture()
        await fixture.services.awaitActiveServerSettled()
        let spoolsPath = ScanHost.spoolsPath
        let existing = try XCTUnwrap(fixture.api.asyncRequestHandler)
        fixture.api.asyncRequestHandler = { request in
            guard request.url?.path == spoolsPath else { return try await existing(request) }
            if request.url?.query?.hasPrefix("limit=500&") == true { await lookup?.arriveAndWait() }
            return (TestData.httpResponse(url: request.url, statusCode: 200), Data(TestJSON.spoolmanPagedResult.utf8))
        }
        if let scanner { fixture.services.barcodeScannerService = scanner }
        let router = AppRouter()
        let auth = AuthViewModel(services: fixture.services)
        auth.isAuthenticated = true
        auth.currentUser = try TestData.decodeUser(from: TestJSON.userDTO)
        let controller = DetailHostingController(rootView: ContentView()
            .environment(fixture.services)
            .environment(fixture.registry)
            .environment(auth)
            .environment(router)
            .transaction { $0.disablesAnimations = true })
        let (window, restore) = try showRouteState(controller)
        let host = ScanHost(api: fixture.api, router: router, controller: controller, window: window, restore: restore)
        do {
            try await waitForHost("Farm shell mounted", in: controller.view) {
                controller.hasAppeared && host.button("Scan", in: controller.view) != nil
            }
        } catch {
            restore()
            throw error
        }
        return host
    }

    private func presentScan(_ host: ScanHost) async throws -> UIViewController {
        host.activate(try XCTUnwrap(host.button("Scan", in: host.controller.view)))
        try await waitForHost("Global Scan sheet presented", in: host.controller.view) {
            host.controller.presentedViewController.map { host.button("Done", in: $0.view) != nil } ?? false
        }
        return try XCTUnwrap(host.controller.presentedViewController)
    }

    /// The acquisition point both legs reach: Scan is gone, no route waits and inventory loaded.
    private func waitForSpoolReveal(_ host: ScanHost) async throws {
        let router = host.router
        try await waitForHost("Dismissal reveals the linked spool", in: host.controller.view) {
            host.controller.presentedViewController == nil && router.selectedTab == .filament
                && !router.hasDeferredRoute && router.pendingSpoolHighlightId == nil && host.spoolReads().inventory > 0
        }
    }

    // The highlight is set as the pending link clears, so a tint seen now was captured.
    private func assertSpoolHighlight(_ host: ScanHost, revealing name: String, target: String, card: String) async throws {
        try await waitForHost("Revealed \(name) is highlighted", in: host.controller.view) {
            ScanHost.tinted(host.rowDeltas(target: target, card: card))
        }
        try await waitForHost("The highlight expires", in: host.controller.view) {
            ScanHost.cleared(host.rowDeltas(target: target, card: card))
        }
    }

    private func showRouteState(_ controller: UIViewController) throws -> (UIWindow, @MainActor () -> Void) {
        let scene = try XCTUnwrap(UIApplication.shared.connectedScenes
            .compactMap { $0 as? UIWindowScene }
            .first { $0.activationState == .foregroundActive })
        let previousKey = scene.keyWindow
        let window = UIWindow(windowScene: scene)
        window.frame = CGRect(x: 0, y: 0, width: 393, height: 852)
        window.overrideUserInterfaceStyle = .light
        window.rootViewController = controller
        window.makeKeyAndVisible()
        window.layoutIfNeeded()
        return (window, {
            controller.dismiss(animated: false)
            window.isHidden = true
            window.rootViewController = nil
            window.windowScene = nil
            previousKey?.makeKey()
        })
    }

    private func attachRouteState(_ window: UIWindow, name: String) {
        guard window.isKeyWindow, window.windowScene?.activationState == .foregroundActive else {
            return XCTFail("Missing foreground key window for \(name)")
        }
        window.layoutIfNeeded()
        var rendered = false
        let image = UIGraphicsImageRenderer(bounds: window.bounds).image { _ in
            rendered = window.drawHierarchy(in: window.bounds, afterScreenUpdates: true)
        }
        XCTAssertTrue(rendered, "Incomplete window capture for \(name)")
        guard rendered else { return }
        let attachment = XCTAttachment(image: image)
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }

    func testDelayedReadyLinkWhileStarting() async throws {
        try await checkOccupiedReadyLink(.starting)
    }

    func testDelayedReadyLinkWhilePrinting() async throws {
        try await checkOccupiedReadyLink(.printing)
    }

    func testDelayedReadyLinkWhilePaused() async throws {
        try await checkOccupiedReadyLink(.paused)
    }

    private func checkOccupiedReadyLink(_ state: PrintJobStatus) async throws {
        let fixture = try detailHostFixture(printerState: state.rawValue.lowercased())
        await fixture.services.awaitActiveServerSettled()
        let printerID = fixture.printer.id
        let statusPath = "/api/auto-dispatch/\(printerID)/status"
        let occupied = AutoDispatchStatus(
            printerId: printerID, enabled: true, currentJobName: "Bracket", queueDepth: 0,
            state: state.rawValue, dispatchStateETag: "occupied"
        )
        let response = try JSONEncoder().encode(occupied)
        let existing = try XCTUnwrap(fixture.api.asyncRequestHandler)
        fixture.api.asyncRequestHandler = { request in
            if request.url?.path == statusPath, request.httpMethod == "GET" {
                return (TestData.httpResponse(url: request.url, statusCode: 200), response)
            }
            return try await existing(request)
        }
        let router = AppRouter()
        let url = try XCTUnwrap(URL(string: "printfarmer://printer/\(printerID)/ready"))
        router.navigate(to: try XCTUnwrap(DeepLinkHandler.parse(url: url)), capabilities: .defaults)
        XCTAssertEqual(router.pendingNFCReadyPrinterId, printerID)
        let detail = PrinterDetailViewModel(printerId: printerID)
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry, router: router
        ))
        let (window, restore) = try showRouteState(controller)
        defer { restore() }
        try await waitForHost("Ready response shown on printer detail", in: controller.view) {
            !router.printersPath.isEmpty && controller.presentedViewController?.view.window === window
                && controller.presentedViewController?.isBeingPresented == false
        }
        let alert = try XCTUnwrap(controller.presentedViewController as? UIAlertController)
        attachRouteState(window, name: "Ready-occupied-\(state.rawValue)")
        XCTAssertEqual(alert.title, "Action Failed")
        XCTAssertEqual(alert.message, "This printer has an active job. Wait until it ends before marking the printer ready.")
        XCTAssertEqual(alert.actions.compactMap(\.title), ["OK"])
        XCTAssertFalse(detail.showNFCReadyConfirmation)
        XCTAssertNil(detail.reviewedReadyStatus)
        XCTAssertNil(router.pendingNFCReadyPrinterId)
        XCTAssertEqual(router.selectedTab, .farm)
        XCTAssertEqual(detail.printer?.id, printerID)
        XCTAssertEqual(detail.printer?.state?.lowercased(), state.rawValue.lowercased())
        XCTAssertFalse(detail.readyBlocksStart)
        XCTAssertTrue(detail.printControls.pendingKinds.isEmpty)
        let requests = fixture.api.capturedRequests.filter { $0.url?.path.hasPrefix("/api/auto-dispatch/") == true }
        XCTAssertEqual(requests.map(\.url?.path), [statusPath])
        XCTAssertEqual(requests.map(\.httpMethod), ["GET"])
    }

    func testUnconfirmedReadyIsParkedWhileItsRetainedTabIsHidden() async throws {
        let fixture = try detailHostFixture()
        await fixture.services.awaitActiveServerSettled()
        let router = AppRouter()
        let printerID = fixture.printer.id
        router.pendingNFCReadyPrinterId = printerID
        let detail = PrinterDetailViewModel(printerId: printerID)
        let content = try host(
            PrinterDetailView(viewModel: detail), services: fixture.services,
            registry: fixture.registry, router: router
        )
        let controller = DetailHostingController(rootView: content.environment(\.isShellTabSelected, true))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        try await waitForHost("Ready confirmation staged", in: controller.view) {
            detail.showNFCReadyConfirmation
        }
        router.selectedTab = .queue
        controller.rootView = content.environment(\.isShellTabSelected, false)
        try await waitForHost("Hidden tab parked the intent", in: controller.view) {
            !detail.showNFCReadyConfirmation && router.pendingNFCReadyPrinterId == printerID
        }
        XCTAssertNil(detail.reviewedReadyStatus)
        XCTAssertTrue(detail.isViewActive)

        let queueDetail = PrinterDetailViewModel(printerId: printerID)
        let queueContent = try host(
            PrinterDetailView(viewModel: queueDetail), services: fixture.services,
            registry: fixture.registry, router: router
        )
        let queueController = DetailHostingController(rootView: queueContent.environment(\.shellTab, .queue))
        let queueWindow = show(queueController)
        defer { queueWindow.isHidden = true; queueWindow.rootViewController = nil }
        try await waitForHost("Queue opened the same printer", in: queueController.view) {
            queueDetail.printer != nil && queueDetail.filamentCommandCapabilities != nil
        }
        XCTAssertFalse(queueDetail.showNFCReadyConfirmation)
        queueWindow.isHidden = true
        queueWindow.rootViewController = nil
        try await waitForHost("Pop the Queue detail", in: queueController.view) { !queueDetail.isViewActive }
        XCTAssertEqual(router.pendingNFCReadyPrinterId, printerID)

        router.selectedTab = .farm
        controller.rootView = content.environment(\.isShellTabSelected, true)
        try await waitForHost("Visible printer rechecks the confirmation", in: controller.view) {
            detail.showNFCReadyConfirmation && router.pendingNFCReadyPrinterId == nil
        }
        let requests = fixture.api.capturedRequests.filter { $0.url?.path.hasPrefix("/api/auto-dispatch/") == true }
        XCTAssertEqual(requests.map(\.httpMethod), ["GET", "GET"])
    }

    /// #4119: a delayed Ready link must not ask the operator to clear the bed
    /// when the fresh auto-dispatch status reports an occupying job.
    func testDelayedReadyLinkForOccupiedPrinterShowsNoticeInsteadOfBedClearPrompt() async throws {
        executionTimeAllowance = 60
        for state in ["Starting", "Printing", "Paused"] {
            let fixture = try detailHostFixture(printerState: "printing", autoDispatchState: state)
            await fixture.services.awaitActiveServerSettled()
            let router = AppRouter()
            router.pendingNFCReadyPrinterId = fixture.printer.id
            let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
            let controller = DetailHostingController(rootView: try host(
                PrinterDetailView(viewModel: detail), services: fixture.services,
                registry: fixture.registry, router: router
            ))
            let window = show(controller)
            defer { window.isHidden = true; window.rootViewController = nil }
            try await waitForHost("\(state): present the active-job notice", in: controller.view) {
                detail.printer != nil && router.pendingNFCReadyPrinterId == nil
                    && controller.presentedViewController?.view.window != nil
                    && controller.presentedViewController?.isBeingPresented == false
            }
            await detail.waitForCanonicalLoadToBecomeIdle()
            for _ in 0..<50 { await Task.yield() }
            let alert = try XCTUnwrap(controller.presentedViewController as? UIAlertController, state)
            XCTAssertEqual(alert.title, "Action Failed", state)
            XCTAssertEqual(alert.message, PrinterDetailViewModel.readyOccupiedMessage, state)
            XCTAssertEqual(alert.actions.compactMap(\.title), ["OK"], state)
            XCTAssertFalse(detail.showNFCReadyConfirmation, state)
            XCTAssertNil(detail.reviewedReadyStatus, "\(state): no confirmable status is retained")
            XCTAssertFalse(detail.readyBlocksStart, state)
            XCTAssertNil(router.pendingNFCReadyPrinterId, "\(state): the intent is handled, not re-parked")
            let dispatchRequests = fixture.api.capturedRequests.filter {
                $0.url?.path.hasPrefix("/api/auto-dispatch/") == true
            }
            XCTAssertEqual(dispatchRequests.map(\.httpMethod), ["GET"], "\(state): one status read and no write")

            // Dismissing the notice must not resurrect the bed-clear prompt.
            detail.actionError = nil
            await detail.markPrinterReady()
            XCTAssertEqual(fixture.api.capturedRequests.filter {
                $0.url?.path.hasPrefix("/api/auto-dispatch/") == true && $0.httpMethod != "GET"
            }.count, 0, "\(state): no Ready command without a reviewed status")
        }
    }

    func testLeavingFailedVisitExpiresParkedReadyBeforeOrdinaryReturn() async throws {
        let failing = OSAllocatedUnfairLock(initialState: true)
        let fixture = try detailHostFixture(printerFailure: failing)
        await fixture.services.awaitActiveServerSettled()
        let router = AppRouter()
        router.pendingNFCReadyPrinterId = fixture.printer.id
        let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
        let first = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry, router: router
        ))
        let window = show(first)
        defer { window.isHidden = true; window.rootViewController = nil }
        try await waitForHost("Park Ready after the failed initial read", in: first.view) {
            detail.errorMessage != nil && !detail.isLoading
        }
        XCTAssertEqual(router.pendingNFCReadyPrinterId, fixture.printer.id)
        window.isHidden = true
        window.rootViewController = nil
        try await waitForHost("Leave the failed visit", in: first.view) { !detail.isViewActive }
        XCTAssertNil(router.pendingNFCReadyPrinterId)

        failing.withLock { $0 = false }
        let returning = PrinterDetailViewModel(printerId: fixture.printer.id)
        let second = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: returning), services: fixture.services, registry: fixture.registry, router: router
        ))
        let newWindow = show(second)
        defer { newWindow.isHidden = true; newWindow.rootViewController = nil }
        try await waitForHost("Complete an ordinary visit", in: second.view) {
            returning.printer != nil && returning.filamentCommandCapabilities != nil
        }
        XCTAssertFalse(returning.showNFCReadyConfirmation)
        XCTAssertFalse(fixture.api.capturedRequests.contains { $0.url?.path.hasPrefix("/api/auto-dispatch/") == true })
    }

    func testInvalidatedReadyPreparationCannotReplayOnOrdinaryVisit() async throws {
        let fixture = try detailHostFixture()
        await fixture.services.awaitActiveServerSettled()
        let printerID = fixture.printer.id
        let router = AppRouter()
        router.pendingNFCReadyPrinterId = printerID
        let jobID = UUID()
        let existing = try XCTUnwrap(fixture.api.asyncRequestHandler)
        let gate = AsyncBarrier()
        defer { gate.close() }
        fixture.api.asyncRequestHandler = { request in
            switch request.url?.path {
            case "/api/auto-dispatch/\(printerID)/status":
                let status = """
                {"printerId":"\(printerID)","printerName":"Studio","enabled":true,
                 "isReady":false,"queueDepth":1,"readyGateChecks":[],"state":"PendingReady",
                 "bedPreConfirmed":false,"nextJobId":"\(jobID)","nextJobETag":"before"}
                """
                return (TestData.httpResponse(url: request.url, statusCode: 200), Data(status.utf8))
            case "/api/job-queue/\(jobID)":
                await gate.arriveAndWait()
                return (TestData.httpResponse(url: request.url, statusCode: 403), Data())
            default:
                return try await existing(request)
            }
        }
        let detail = PrinterDetailViewModel(printerId: printerID)
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry, router: router
        ))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        try await waitForHost("The Ready baseline must be in flight", in: controller.view) {
            fixture.api.capturedRequests.contains { $0.url?.path == "/api/job-queue/\(jobID)" }
        }
        router.invalidatePendingNavigation()
        router.navigate(to: .printerDetail(id: printerID), capabilities: .defaults)
        gate.release()
        try await waitForHost("The invalidated preparation must finish", in: controller.view) {
            !detail.readyBlocksStart && !router.printersPath.isEmpty
        }
        XCTAssertNil(router.pendingNFCReadyPrinterId)
        XCTAssertNil(detail.reviewedReadyStatus)
        XCTAssertFalse(detail.showNFCReadyConfirmation)
        XCTAssertFalse(fixture.api.capturedRequests.contains { $0.url?.path.hasSuffix("/ready") == true })
    }

    func testOutgoingDetailCannotTakeNewReadyIntentForSamePrinter() async throws {
        let fixture = try detailHostFixture()
        await fixture.services.awaitActiveServerSettled()
        let printerID = fixture.printer.id
        let router = AppRouter()
        let existing = try XCTUnwrap(fixture.api.asyncRequestHandler)
        let historyReads = OSAllocatedUnfairLock(initialState: 0)
        let gate = AsyncBarrier()
        defer { gate.close() }
        fixture.api.asyncRequestHandler = { request in
            // The first history read belongs to the canonical snapshot; the
            // second holds the outgoing configuration before its tail replay.
            if request.url?.path.hasSuffix("/history") == true,
               historyReads.withLock({ $0 += 1; return $0 }) == 2 {
                await gate.arriveAndWait()
            }
            return try await existing(request)
        }
        let outgoing = PrinterDetailViewModel(printerId: printerID)
        let first = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: outgoing), services: fixture.services, registry: fixture.registry, router: router
        ))
        let oldWindow = show(first)
        defer { oldWindow.isHidden = true; oldWindow.rootViewController = nil }
        try await waitForHost("Outgoing operator read in flight", in: first.view) {
            historyReads.withLock { $0 } == 2 && outgoing.printer != nil
        }
        // Keep the outgoing view active to exercise the interval before
        // SwiftUI cancels its task and delivers onDisappear.
        router.navigate(to: .printerReady(id: printerID), capabilities: .defaults)
        gate.release()
        try await waitForHost("Outgoing configuration finished", in: first.view) {
            outgoing.filamentCommandCapabilities != nil && !router.printersPath.isEmpty
        }
        XCTAssertEqual(router.pendingNFCReadyPrinterId, printerID)
        XCTAssertFalse(outgoing.showNFCReadyConfirmation)
        oldWindow.isHidden = true
        oldWindow.rootViewController = nil

        let incoming = PrinterDetailViewModel(printerId: printerID)
        let second = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: incoming), services: fixture.services, registry: fixture.registry, router: router
        ))
        let window = show(second)
        defer { window.isHidden = true; window.rootViewController = nil }
        try await waitForHost("Only the replacement presents Ready", in: second.view) {
            incoming.showNFCReadyConfirmation && incoming.filamentCommandCapabilities != nil
        }
        XCTAssertNil(router.pendingNFCReadyPrinterId)
        let requests = fixture.api.capturedRequests.filter { $0.url?.path.hasPrefix("/api/auto-dispatch/") == true }
        XCTAssertEqual(requests.map(\.url?.path), ["/api/auto-dispatch/\(printerID)/status"])
        XCTAssertEqual(requests.map(\.httpMethod), ["GET"])
    }

    func testConfirmedReadyFollowsOnlySubmittedJobWithoutRepeatingReady() async throws {
        try await exerciseReadyFollowUp(.uploadFailure)
    }

    func testReadyRefreshExplainsBlockedStartAndRetriesReadsOnly() async throws {
        try await exerciseReadyFollowUp(.printerReadFailure)
    }

    func testReadyQueueReadFailureIsNotAnAuthoritativeEmptyQueue() async throws {
        try await exerciseReadyFollowUp(.emptyQueueReadFailure)
    }

    func testTabReturnRetriesFailedQueueWithoutClaimingEmptyOrStarting() async throws {
        try await exerciseReadyFollowUp(.emptyTabReturn)
        try await exerciseReadyFollowUp(.populatedTabReturn)
    }

    private enum ReadyScenario {
        case uploadFailure, printerReadFailure, emptyQueueReadFailure
        case emptyTabReturn, populatedTabReturn
    }

    private func exerciseReadyFollowUp(_ scenario: ReadyScenario) async throws {
        let completed = scenario != .uploadFailure
        let emptyQueue = scenario == .emptyQueueReadFailure || scenario == .emptyTabReturn
        let tabReturn = scenario == .emptyTabReturn || scenario == .populatedTabReturn
        let queueFailure = OSAllocatedUnfairLock(initialState: false)
        let printerFailure = OSAllocatedUnfairLock(initialState: false)
        let fixture = try detailHostFixture(printerFailure: printerFailure)
        await fixture.services.awaitActiveServerSettled()
        let printerID = fixture.printer.id
        let jobID = UUID()
        let readyPath = "/api/auto-dispatch/\(printerID)/ready"
        let queuePath = "/api/job-queue-analytics/printer/\(printerID)"
        let jobPath = "/api/job-queue/\(jobID)"
        let queuedID = UUID()
        let status = """
        {"printerId":"\(printerID)","printerName":"\(fixture.printer.name)","enabled":true,
         "isReady":false,"queueDepth":1,"readyGateChecks":[],"state":"PendingReady",
         "bedPreConfirmed":false,"dispatchStateETag":"dispatch-v1","nextJobId":"\(jobID)",
         "nextJobETag":"before","nextJobName":"Bracket"}
        """
        let existing = try XCTUnwrap(fixture.api.asyncRequestHandler)
        let submission = AsyncBarrier()
        let observation = AsyncBarrier()
        let refresh = AsyncBarrier()
        let submitted = OSAllocatedUnfairLock(initialState: false)
        let overlappingFailure = OSAllocatedUnfairLock(initialState: false)
        defer { submission.close(); observation.close(); refresh.close() }
        fixture.api.asyncRequestHandler = { request in
            switch request.url?.path {
            case "/api/printers/\(printerID)" where printerFailure.withLock({ $0 }):
                await refresh.arriveAndWait()
                return try await existing(request)
            case queuePath:
                if tabReturn && queueFailure.withLock({ $0 }) {
                    return (TestData.httpResponse(url: request.url, statusCode: 500), Data())
                }
                if emptyQueue {
                    if overlappingFailure.withLock({ $0 }) {
                        return (TestData.httpResponse(url: request.url, statusCode: 500), Data())
                    }
                    if queueFailure.withLock({ $0 }) {
                        await refresh.arriveAndWait()
                        return (TestData.httpResponse(url: request.url, statusCode: 500), Data())
                    }
                    return (TestData.httpResponse(url: request.url, statusCode: 200), Data("[]".utf8))
                }
                let rows = """
                [{"id":"\(queuedID)","name":"Phone stand","rowVersion":"AQIDBw==","status":"Queued",
                  "assignedPrinterId":"\(printerID)","priority":"Normal","queuePosition":2,
                  "createdAtUtc":"2025-07-17T09:00:00Z","copies":1,"remainingCopies":1,"completedCopies":0}]
                """
                return (TestData.httpResponse(url: request.url, statusCode: 200), Data(rows.utf8))
            case "/api/auto-dispatch/\(printerID)/status":
                return (TestData.httpResponse(url: request.url, statusCode: 200), Data(status.utf8))
            case readyPath:
                submitted.withLock { $0 = true }
                if completed { await submission.arriveAndWait() }
                let response = """
                {"status":\(status),"nextJob":{"id":"\(jobID)","name":"Bracket","jobKind":"Standard","jobETag":"before"},
                 "dispatchInitiated":true,"requiresFilamentOverride":false,"filamentOverrideApplied":false,
                 "filamentCheckChanged":false,"dispatchOutcome":null,"dispatchReconciliationPending":true}
                """
                return (TestData.httpResponse(url: request.url, statusCode: 202), Data(response.utf8))
            case jobPath:
                if !submitted.withLock({ $0 }) {
                    let before = """
                    {"id":"\(jobID)","assignedPrinterId":"\(printerID)","rowVersion":"before","status":"Assigned",
                     "priority":"Normal","queuePosition":1,"gcodeFileName":"bracket.gcode","copies":1,
                     "remainingCopies":1,"completedCopies":0}
                    """
                    return (TestData.httpResponse(url: request.url, statusCode: 200), Data(before.utf8))
                }
                await observation.arriveAndWait()
                if completed {
                    let response = """
                    {"id":"\(jobID)","assignedPrinterId":"\(printerID)","rowVersion":"after","status":"Completed",
                     "queuePosition":1,"priority":"Normal","gcodeFileName":"bracket.gcode","copies":1,
                     "remainingCopies":0,"completedCopies":1,"dispatchResult":{"attemptId":"\(UUID())",
                     "attemptNumber":1,"outcome":"Accepted","isRetryable":false,"requiresReconciliation":false,"jobRevision":"after"}}
                    """
                    return (TestData.httpResponse(url: request.url, statusCode: 200), Data(response.utf8))
                }
                let response = """
                {"id":"\(jobID)","assignedPrinterId":"\(printerID)","rowVersion":"after","status":"Assigned",
                 "queuePosition":1,"priority":"Normal","gcodeFileName":"bracket.gcode","copies":1,
                 "remainingCopies":1,"completedCopies":0,"dispatchResult":{"attemptId":"\(UUID())",
                 "attemptNumber":1,"outcome":"FailedBeforeStart","errorDetail":"Upload failed. Check the printer and queue.",
                 "isRetryable":true,"requiresReconciliation":false,"jobRevision":"after"}}
                """
                return (TestData.httpResponse(url: request.url, statusCode: 200), Data(response.utf8))
            default:
                return try await existing(request)
            }
        }

        let detail = PrinterDetailViewModel(printerId: printerID)
        let content = try host(
            PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry
        )
        let controller = DetailHostingController(rootView: content.environment(\.isShellTabSelected, true))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        window.frame = CGRect(x: 0, y: 0, width: 393, height: 852)
        controller.view.frame = window.bounds
        controller.overrideUserInterfaceStyle = .light
        func capture(_ state: String) async throws {
            // The native selection indicator continues animating after the
            // SwiftUI page and its accessible text have already changed.
            try await Task.sleep(for: .milliseconds(500))
            controller.view.layoutIfNeeded()
            let attachment = XCTAttachment(image: UIGraphicsImageRenderer(bounds: controller.view.bounds).image { _ in
                controller.view.drawHierarchy(in: controller.view.bounds, afterScreenUpdates: true)
            })
            attachment.name = "Ready-\(state)"
            attachment.lifetime = .keepAlways
            add(attachment)
        }
        var submissions: [Task<Void, Never>] = []
        defer { submissions.forEach { $0.cancel() } }
        func chooseReadyAction(_ title: String) async throws {
            let staged = await detail.prepareReadyConfirmation()
            XCTAssertTrue(staged)
            try await waitForHost("Present Mark Printer Ready?", in: controller.view) {
                controller.presentedViewController?.view.window != nil
                    && controller.presentedViewController?.isBeingPresented == false
            }
            let alert = try XCTUnwrap(controller.presentedViewController as? UIAlertController)
            XCTAssertEqual(alert.title, "Mark Printer Ready?")
            XCTAssertEqual(Set(alert.actions.compactMap(\.title)), ["Cancel", "Mark Ready"])
            // UIKit doesn't expose an activation API for UIAlertAction. Host the
            // same SwiftUI buttons and trigger them through their accessible labels.
            let buttons = UIHostingController(rootView: VStack {
                PrinterDetailView.readyConfirmationActions(for: detail) { submissions.append($0) }
            })
            let buttonWindow = show(buttons)
            defer { buttonWindow.isHidden = true; buttonWindow.rootViewController = nil }
            let action = try XCTUnwrap(VisibleText.elements(in: buttons.view).first {
                $0.accessibilityLabel == title && $0.accessibilityTraits.contains(.button)
            }, "Missing alert action: \(title)")
            XCTAssertTrue(action.accessibilityActivate())
            detail.showNFCReadyConfirmation = false
            try await waitForHost("Dismiss Ready alert", in: controller.view) {
                controller.presentedViewController == nil && !detail.showNFCReadyConfirmation
            }
        }
        let submitting = "Submitting Ready request…"
        let retryMessage = "Refresh the printer and queue before starting another job."
        func showPanel(_ panel: PrinterDetailPanel, notice: String?, startEnabled: Bool? = nil) async throws {
            let selector = try XCTUnwrap(views(UISegmentedControl.self, in: controller.view).first {
                $0.accessibilityIdentifier == "printer.detail.panel.selector"
            })
            let index = try XCTUnwrap(PrinterDetailPanel.allCases.firstIndex(of: panel))
            UIView.performWithoutAnimation {
                selector.selectedSegmentIndex = index
                selector.sendActions(for: .valueChanged)
                selector.layoutIfNeeded()
            }
            try await waitForHost("Render \(panel.title): \(notice ?? "no notice")", in: controller.view) {
                guard selector.selectedSegmentIndex == index else { return false }
                let elements = VisibleText.elements(in: controller.view)
                let labels = elements.compactMap(\.accessibilityLabel)
                if let notice, !labels.contains(notice) { return false }
                if labels.contains(submitting) != (notice == submitting) { return false }
                if labels.contains("Retry printer and queue refresh") != (notice == retryMessage) { return false }
                if notice == submitting, labels.contains(where: {
                    $0.hasPrefix("Print sent") || $0.hasPrefix("Refreshing printer") || $0 == retryMessage
                }) { return false }
                if notice == nil, labels.contains(where: {
                    $0.hasPrefix("Print sent") || $0.hasPrefix("Latest attempt")
                        || $0.hasPrefix("Refreshing printer") || $0.hasPrefix("Refresh the printer and queue")
                }) { return false }
                let start = elements.first {
                    $0.accessibilityLabel == "Start Phone stand on this printer" && $0.accessibilityTraits.contains(.button)
                }
                if panel == .queue, emptyQueue {
                    return start == nil && labels.contains("Queue page")
                        && labels.contains("No active or queued jobs for this printer") == (notice == nil)
                }
                if let startEnabled {
                    return start?.accessibilityTraits.contains(.notEnabled) == !startEnabled
                }
                return start == nil && labels.contains("Status page")
            }
        }
        try await waitForHost("Load printer detail", in: controller.view) {
            controller.hasAppeared && detail.printer != nil && detail.filamentCommandCapabilities != nil
                && (emptyQueue ? detail.nextQueuedJobs.isEmpty : detail.nextQueuedJobs.first?.job.jobUUID == queuedID)
        }
        func retryQueueRead() async throws {
            let retry = try XCTUnwrap(VisibleText.elements(in: controller.view).first {
                $0.accessibilityLabel == "Retry printer and queue refresh" && $0.accessibilityTraits.contains(.button)
            })
            let beforeRetry = fixture.api.capturedRequests.count
            printerFailure.withLock { $0 = false }
            queueFailure.withLock { $0 = false }
            XCTAssertTrue(retry.accessibilityActivate())
            try await waitForHost("Retry must read the queue again", in: controller.view) {
                fixture.api.capturedRequests.dropFirst(beforeRetry).contains {
                    $0.httpMethod == "GET" && $0.url?.path == queuePath
                }
            }
        }
        if tabReturn {
            try await showPanel(.queue, notice: nil, startEnabled: true)
            await detail.waitForCanonicalLoadToBecomeIdle()
            controller.rootView = content.environment(\.isShellTabSelected, false)
            try await showPanel(.queue, notice: nil, startEnabled: true)
            queueFailure.withLock { $0 = true }
            controller.rootView = content.environment(\.isShellTabSelected, true)
            try await showPanel(.queue, notice: retryMessage, startEnabled: false)
            try await capture(emptyQueue ? "return-unavailable" : "return-stale")
            try await retryQueueRead()
            try await showPanel(.queue, notice: nil, startEnabled: true)
            XCTAssertFalse(fixture.api.capturedRequests.contains { $0.httpMethod == "POST" })
            return
        }
        if !completed || emptyQueue {
            if !completed { try await capture("before") }
            try await showPanel(.queue, notice: nil, startEnabled: true)
            if !completed { try await capture("queue-before") }
            try await showPanel(.status, notice: nil)
        }
        try await chooseReadyAction("Cancel")
        XCTAssertTrue(submissions.isEmpty)
        XCTAssertNil(detail.reviewedReadyStatus)
        XCTAssertFalse(fixture.api.capturedRequests.contains { $0.url?.path == readyPath })
        try await chooseReadyAction("Mark Ready")
        XCTAssertEqual(submissions.count, 1)
        if completed {
            try await waitForHost("Hold the original Ready POST", in: controller.view) {
                submitted.withLock { $0 } && detail.isSubmittingReady
            }
            if emptyQueue {
                let beforeLoad = fixture.api.capturedRequests.count
                overlappingFailure.withLock { $0 = true }
                await detail.loadPrinter()
                overlappingFailure.withLock { $0 = false }
                XCTAssertTrue(fixture.api.capturedRequests.dropFirst(beforeLoad).contains {
                    $0.httpMethod == "GET" && $0.url?.path == queuePath
                })
                XCTAssertTrue(detail.isSubmittingReady)
                XCTAssertTrue(detail.readyBlocksStart)
                XCTAssertFalse(detail.readyNeedsRefresh)
            }
            try await showPanel(.status, notice: submitting)
            if !emptyQueue { try await capture("submitting") }
            try await showPanel(.queue, notice: submitting, startEnabled: false)
            try await capture(emptyQueue ? "queue-submitting-unavailable" : "queue-submitting")
            submission.release()
        }
        let pending = "Print sent to \(fixture.printer.name); waiting for the printer to confirm it started."
        try await waitForHost("The server handed off the start", in: controller.view) {
            detail.readyFollowUp.pendingMessage == pending
        }
        XCTAssertFalse(detail.isPerformingAction, "Read-only follow-up must not block printer controls")
        await detail.prepareReadyConfirmation()
        await detail.markPrinterReady()
        XCTAssertNil(detail.reviewedReadyStatus)
        try await waitForHost("Observe the submitted job", in: controller.view) {
            fixture.api.capturedRequests.filter { $0.url?.path == jobPath }.count == 3
        }
        if !completed {
            try await showPanel(.status, notice: pending)
            try await capture("pending")
        }
        try await showPanel(.queue, notice: pending, startEnabled: false)
        if !completed { try await capture("queue-pending") }
        printerFailure.withLock { $0 = scenario == .printerReadFailure }
        queueFailure.withLock { $0 = emptyQueue }
        observation.release()
        if completed {
            let updating = "Refreshing printer and queue…"
            try await showPanel(.queue, notice: updating, startEnabled: false)
            if !emptyQueue {
                try await capture("queue-refreshing")
                try await showPanel(.status, notice: updating)
                try await capture("refreshing")
            }
            refresh.release()
            await submissions.first?.value
            try await showPanel(.status, notice: retryMessage)
            if !emptyQueue { try await capture("retry") }
            try await showPanel(.queue, notice: retryMessage, startEnabled: false)
            try await capture(emptyQueue ? "queue-unavailable" : "queue-retry")
            try await retryQueueRead()
        }
        try await waitForHost("Finish post-Ready refresh", in: controller.view) { !detail.readyBlocksStart }
        XCTAssertNil(detail.readyFollowUp.pendingMessage)
        XCTAssertEqual(views(UISegmentedControl.self, in: controller.view).first?.selectedSegmentIndex,
                       PrinterDetailPanel.allCases.firstIndex(of: .queue))
        if !completed {
            let failure = "Latest attempt for Bracket: Upload failed. Check the printer and queue."
            try await showPanel(.queue, notice: failure, startEnabled: true)
            try await capture("queue-failure")
            try await showPanel(.status, notice: failure)
            try await capture("failure")
            let dismiss = try XCTUnwrap(VisibleText.elements(in: controller.view).first {
                $0.accessibilityLabel == "Dismiss print update" && $0.accessibilityTraits.contains(.button)
            })
            XCTAssertTrue(dismiss.accessibilityActivate())
        }
        try await showPanel(.status, notice: nil)
        try await showPanel(.queue, notice: nil, startEnabled: true)
        if emptyQueue { try await capture("queue-empty") }
        let ready = fixture.api.capturedRequests.filter { $0.url?.path == readyPath }
        XCTAssertEqual(ready.map(\.httpMethod), ["POST"])
        XCTAssertEqual(ready.first?.value(forHTTPHeaderField: "If-Match"), "\"dispatch-v1\"")
        let checks = fixture.api.capturedRequests.filter {
            $0.url?.path.hasPrefix("/api/job-queue/") == true || $0.url?.path == readyPath
        }
        XCTAssertEqual(checks.map(\.httpMethod), ["GET", "GET", "POST", "GET"])
        XCTAssertEqual(checks.map(\.url?.path), [jobPath, jobPath, readyPath, jobPath])
        XCTAssertEqual(fixture.api.capturedRequests.filter { $0.httpMethod == "POST" }.map(\.url?.path), [readyPath])
    }

    func testRuntimeReadbackResolvesAfterControlPageIsOffscreen() async throws {
        // Tune is only selectable while printing or paused (#3496).
        let fixture = try detailHostFixture(printerState: "printing")
        let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
        detail.configure(printerService: fixture.services.printerService)
        await detail.loadPrinter()
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry
        ))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        try await selectControls(in: controller)

        let button = { (identifier: String) in
            self.views(UIButton.self, in: controller.view).first { $0.accessibilityIdentifier == identifier }
        }
        let raiseNozzle = {
            // Tune is selected through the instrument panel's own segment row;
            // the pager may rebuild the Control page with Move selected.
            if button("printer.controls.runtime.z-offset.increase") == nil {
                button("printer.controls.segment.tune")?.sendActions(for: .touchUpInside)
            }
            return button("printer.controls.runtime.z-offset.increase")
        }
        try await waitForHost("Authenticated babystep must be enabled", in: controller.view) {
            raiseNozzle()?.isEnabled == true
        }
        try XCTUnwrap(raiseNozzle()).sendActions(for: .touchUpInside)
        try await waitForHost("Authenticated babystep must reach the registered printer API", in: controller.view) {
            fixture.api.capturedRequests.contains {
                $0.httpMethod == "POST" && $0.url?.path == "/api/printers/\(fixture.printer.id)/z-offset/adjust"
            }
        }

        let selector = try XCTUnwrap(views(UISegmentedControl.self, in: controller.view).first)
        selector.selectedSegmentIndex = 0
        selector.sendActions(for: .valueChanged)
        let signal = try XCTUnwrap(fixture.services.signalRService as? MockSignalRService)
        signal.simulatePrinterUpdate(PrinterStatusUpdate(
            id: fixture.printer.id,
            isOnline: true,
            state: "printing",
            progress: nil,
            fanSpeedPercent: nil,
            liveZOffsetMm: 0.005,
            jobName: nil,
            fileName: nil,
            thumbnailUrl: nil,
            cameraStreamUrl: nil,
            x: nil,
            y: nil,
            z: nil,
            hotendTemp: nil,
            bedTemp: nil,
            hotendTarget: nil,
            bedTarget: nil,
            homedAxes: nil,
            spoolInfo: nil,
            mmuStatus: nil
        ))
        try await waitForHost("SignalR readback must update the detail while Control is offscreen", in: controller.view) {
            detail.printer?.liveZOffsetMm == 0.005
        }

        selector.selectedSegmentIndex = 1
        selector.sendActions(for: .valueChanged)
        try await waitForHost("Offscreen owner must release the matching runtime command", in: controller.view) {
            raiseNozzle()?.isEnabled == true
        }
        XCTAssertTrue(
            fixture.api.capturedRequests.contains { $0.httpMethod == "POST" },
            "Only the authenticated mock API command is exercised; no physical printer is contacted."
        )
    }

    /// #3540: Tune is Speed, Flow and babystep only. Writable sensors, fans and
    /// heater targets never render there, even when the backend supports
    /// temperature control during a print.
    func testTuneWhilePrintingRendersOnlySpeedFlowAndBabystep() async throws {
        let tune = try await hostedTunePanel(runtimeFactors: true, heatDuringPrint: true)
        defer { tune.window.isHidden = true; tune.window.rootViewController = nil }
        let tuneControls = [
            "printer.controls.runtime.speed-factor.increase", "printer.controls.runtime.speed-factor.decrease",
            "printer.controls.runtime.flow-factor.increase", "printer.controls.runtime.flow-factor.decrease",
            "printer.controls.runtime.z-offset.increase", "printer.controls.runtime.z-offset.decrease"
        ]
        try await waitForHost("Tune must render Speed, Flow and babystep", in: tune.controller.view) {
            tuneControls.allSatisfy { tune.button($0) != nil }
        }
        for identifier in [
            "printer.controls.sensor.chamber.TargetTemperature.increase",
            "printer.controls.sensor.chamber.TargetTemperature.decrease",
            "printer.controls.sensor.aux-fan.FanSpeed.increase", "printer.controls.sensor.aux-fan.FanSpeed.decrease",
            "printer.controls.sensor.rpi-fan.TargetTemperature.increase",
            "printer.controls.runtime.fan.increase", "printer.controls.runtime.fan.decrease",
            "printer.controls.hotend.increase", "printer.controls.hotend.decrease",
            "printer.controls.bed.increase", "printer.controls.bed.decrease"
        ] {
            XCTAssertNil(tune.find(identifier), "\(identifier) must not render: Tune is Speed, Flow and babystep only")
        }
    }

    func testIdlePrinterShowsWritableSensorControlsUnderHeat() async throws {
        let panel = try await hostedTunePanel(printerState: "idle")
        defer { panel.window.isHidden = true; panel.window.rootViewController = nil }
        let sensorIncrease = "printer.controls.sensor.chamber.TargetTemperature.increase"
        try await waitForHost("Idle Control must mount its segment picker", in: panel.controller.view) {
            panel.find("printer.controls.segment.heat") != nil
        }
        XCTAssertEqual(panel.find("printer.controls.segment.tune")?.isEnabled, false, "Tune is print-only")
        try XCTUnwrap(panel.find("printer.controls.segment.heat")).sendActions(for: .touchUpInside)
        try await waitForHost("An idle printer's writable sensor must stay reachable on Heat", in: panel.controller.view) {
            panel.find(sensorIncrease)?.isEnabled == true
        }
        XCTAssertNotNil(panel.find("printer.controls.sensor.chamber.TargetTemperature.decrease"))
        try XCTUnwrap(panel.find(sensorIncrease)).sendActions(for: .touchUpInside)
        let sensorPath = "/api/printers/\(panel.printerId)/sensors/chamber"
        try await waitForHost("Heat's writable sensor must reach the registered sensor API", in: panel.controller.view) {
            panel.api.capturedRequests.contains { $0.httpMethod == "POST" && $0.url?.path == sensorPath }
        }
        let sensorPost = try XCTUnwrap(
            panel.api.capturedRequests.first { $0.httpMethod == "POST" && $0.url?.path == sensorPath }
        )
        XCTAssertEqual(sensorPost.value(forHTTPHeaderField: "Authorization"), "Bearer detail-host-test-token",
                       "Sensor writes must be authenticated")
        XCTAssertFalse(
            panel.api.capturedRequests.contains { $0.httpMethod == "POST" && $0.url?.path.hasSuffix("/fan") == true },
            "Heat's sensor control must never reach the part fan endpoint"
        )
    }

    func testTuneShowsSpeedAndFlowAboveBabystepAndPostsFactorAPI() async throws {
        let tune = try await hostedTunePanel(runtimeFactors: true, printerState: "printing")
        defer { tune.window.isHidden = true; tune.window.rootViewController = nil }
        let speedIncrease = "printer.controls.runtime.speed-factor.increase"
        try await waitForHost("Supported Speed must render enabled in Tune", in: tune.controller.view) {
            tune.button(speedIncrease)?.isEnabled == true
                && tune.button("printer.controls.runtime.flow-factor.decrease")?.isEnabled == true
        }
        let speed = try XCTUnwrap(tune.button(speedIncrease))
        let flow = try XCTUnwrap(tune.button("printer.controls.runtime.flow-factor.increase"))
        let babystep = try XCTUnwrap(tune.button("printer.controls.runtime.z-offset.increase"))
        let speedY = speed.convert(speed.bounds, to: nil).minY
        let flowY = flow.convert(flow.bounds, to: nil).minY
        let babystepY = babystep.convert(babystep.bounds, to: nil).minY
        XCTAssertLessThan(speedY, flowY, "Speed precedes Flow (mockup B)")
        XCTAssertLessThan(flowY, babystepY, "Speed and Flow sit above babystep (mockup B)")
        XCTAssertEqual(speed.accessibilityLabel, "Increase speed by 5 percent")
        XCTAssertGreaterThanOrEqual(speed.bounds.height, 44)

        speed.sendActions(for: .touchUpInside)
        let path = "/api/printers/\(tune.printerId)/speed-factor"
        try await waitForHost("Speed step must reach the shared factor API", in: tune.controller.view) {
            tune.api.capturedRequests.contains { $0.httpMethod == "POST" && $0.url?.path == path }
        }
        let request = try XCTUnwrap(tune.api.capturedRequests.first { $0.url?.path == path })
        let body = try XCTUnwrap(request.capturedHTTPBody())
        XCTAssertEqual(try JSONSerialization.jsonObject(with: body) as? [String: Double], ["percent": 105])
        XCTAssertFalse(tune.api.capturedRequests.contains { $0.url?.path.hasSuffix("/flow-factor") == true },
                       "A speed step never writes flow")
    }

    func testTuneSegmentIsDisabledAndUnreachableWhenNotPrinting() async throws {
        let tune = try await hostedTunePanel(runtimeFactors: true, printerState: "idle")
        defer { tune.window.isHidden = true; tune.window.rootViewController = nil }
        try await waitForHost("Tune segment must render disabled while idle", in: tune.controller.view) {
            tune.find("printer.controls.segment.tune")?.isEnabled == false
        }
        XCTAssertNil(tune.button("printer.controls.runtime.z-offset.increase"), "Babystep is unreachable while idle")
        for factor in RuntimeFactor.allCases {
            XCTAssertNil(tune.find("printer.controls.runtime.\(factor.rawValue)-factor.increase"))
        }
        XCTAssertFalse(tune.api.capturedRequests.contains { $0.url?.path.hasSuffix("-factor") == true })
    }

    func testTuneSupportedSpeedWithMissingTelemetryStaysVisibleDisabledAndShowsPlaceholder() async throws {
        try await assertMissingRuntimeFactorTelemetry(.speed)
    }

    func testTuneSupportedFlowWithMissingTelemetryStaysVisibleDisabledAndShowsPlaceholder() async throws {
        try await assertMissingRuntimeFactorTelemetry(.flow)
    }

    private func assertMissingRuntimeFactorTelemetry(_ missing: RuntimeFactor) async throws {
        let known: RuntimeFactor = missing == .speed ? .flow : .speed
        let values: (Double?, Double?) = missing == .speed ? (nil, 98) : (100, nil)
        let tune = try await hostedTunePanel(runtimeFactors: true, printerState: "printing", factorValues: values)
        defer { tune.window.isHidden = true; tune.window.rootViewController = nil }
        try await waitForHost("\(known.title) with known telemetry must render enabled", in: tune.controller.view) {
            tune.button("printer.controls.runtime.\(known.rawValue)-factor.increase")?.isEnabled == true
        }
        for direction in ["increase", "decrease"] {
            let button = try XCTUnwrap(
                tune.button("printer.controls.runtime.\(missing.rawValue)-factor.\(direction)"),
                "Supported \(missing.title) stays visible when telemetry is missing"
            )
            XCTAssertFalse(button.isEnabled, "\(missing.title) \(direction) is disabled without readback")
            XCTAssertEqual(button.accessibilityHint, "\(missing.title) readback is unknown; controls are disabled.")
        }
        // SwiftUI exposes no Text nodes to a unit-test host; the rendered value
        // row's "not reported" label and "--" text are asserted in
        // Issue3484MissingRuntimeFactorsUITests (with an element screenshot of the "--").
        XCTAssertEqual(PrinterInstrumentPanelControls.runtimeFactorText(nil), "--")
        XCTAssertEqual(
            PrinterInstrumentPanelControls.runtimeFactorAccessibilityLabel(missing, nil),
            "\(missing.title) not reported"
        )
        XCTAssertFalse(tune.api.capturedRequests.contains { $0.url?.path.hasSuffix("-factor") == true })
    }

    func testTuneHidesSpeedAndFlowWhenCapabilitiesAreAbsent() async throws {
        let tune = try await hostedTunePanel()
        defer { tune.window.isHidden = true; tune.window.rootViewController = nil }
        try await waitForHost("Babystep must still render", in: tune.controller.view) {
            tune.button("printer.controls.runtime.z-offset.increase")?.isEnabled == true
        }
        for identifier in [
            "printer.controls.runtime.speed-factor.increase", "printer.controls.runtime.speed-factor.decrease",
            "printer.controls.runtime.flow-factor.increase", "printer.controls.runtime.flow-factor.decrease"
        ] {
            XCTAssertNil(tune.button(identifier), "\(identifier) must be hidden on older servers")
        }
    }

    func testRuntimeFactorTextAndVoiceOverNeverClaimUnavailable() {
        XCTAssertEqual(PrinterInstrumentPanelControls.runtimeFactorText(nil), "--")
        XCTAssertEqual(PrinterInstrumentPanelControls.runtimeFactorText(.nan), "--")
        XCTAssertEqual(PrinterInstrumentPanelControls.runtimeFactorText(125), "125%")
        XCTAssertEqual(PrinterInstrumentPanelControls.runtimeFactorText(87.5), "87.5%")
        XCTAssertEqual(PrinterInstrumentPanelControls.runtimeFactorAccessibilityLabel(.speed, 125), "Speed 125 percent")
        XCTAssertEqual(PrinterInstrumentPanelControls.runtimeFactorAccessibilityLabel(.flow, 87.5), "Flow 87.5 percent")
        XCTAssertEqual(PrinterInstrumentPanelControls.runtimeFactorAccessibilityLabel(.flow, nil), "Flow not reported")
        XCTAssertEqual(PrinterInstrumentPanelControls.runtimeFactorAccessibilityLabel(.speed, nil), "Speed not reported")
        for text in [
            PrinterInstrumentPanelControls.runtimeFactorText(nil),
            PrinterInstrumentPanelControls.runtimeFactorAccessibilityLabel(.speed, nil)
        ] {
            XCTAssertFalse(text.localizedCaseInsensitiveContains("unavailable"))
        }
    }

    private struct HostedTunePanel {
        let controller: UIViewController
        let api: MockAPIClient
        let printerId: UUID
        let window: UIWindow
        let button: (String) -> UIButton?
        /// Lookup without tapping the Tune segment first.
        let find: (String) -> UIButton?
    }

    /// Hosts the detail Control tab on Tune with writable fans and a chamber heater,
    /// none of which Tune may render (#3540).
    /// Callers hide the returned window when done.
    private func hostedTunePanel(
        runtimeFactors: Bool = false,
        printerState: String = "printing",
        factorValues: (speed: Double?, flow: Double?) = (100, 98),
        heatDuringPrint: Bool = false
    ) async throws -> HostedTunePanel {
        let auxiliaryFan = PrinterSensor(
            id: "aux-fan", displayName: "Auxiliary fan", kind: .fan, fanRole: .auxiliary,
            readings: [SensorReading(quantity: .fanSpeed, value: .number(40), unit: .percent)],
            writable: [SensorWritable(quantity: .fanSpeed, min: 0, max: 100, step: 5, unit: .percent)]
        )
        let temperatureFan = PrinterSensor(
            id: "rpi-fan", displayName: "Rpi Fan", kind: .fan, fanRole: .auxiliary,
            readings: [SensorReading(quantity: .targetTemperature, value: .number(45), unit: .celsius)],
            writable: [SensorWritable(quantity: .targetTemperature, min: 0, max: 80, step: 1, unit: .celsius)]
        )
        let chamber = PrinterSensor(
            id: "chamber", displayName: "Chamber", kind: .chamber,
            readings: [SensorReading(quantity: .targetTemperature, value: .number(40), unit: .celsius)],
            writable: [SensorWritable(quantity: .targetTemperature, min: 0, max: 80, step: 1, unit: .celsius)]
        )
        let fixture = try detailHostFixture(
            writableSensors: [auxiliaryFan, temperatureFan, chamber], runtimeFactors: runtimeFactors,
            printerState: printerState, factorValues: factorValues, heatDuringPrint: heatDuringPrint
        )
        let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
        detail.configure(printerService: fixture.services.printerService)
        await detail.loadPrinter()
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail), services: fixture.services, registry: fixture.registry
        ))
        let window = show(controller)
        try await selectControls(in: controller)
        let find = { [weak self] (identifier: String) -> UIButton? in
            self?.views(UIButton.self, in: controller.view).first { $0.accessibilityIdentifier == identifier }
        }
        let button = { (identifier: String) -> UIButton? in
            if find(identifier) == nil {
                find("printer.controls.segment.tune")?.sendActions(for: .touchUpInside)
            }
            return find(identifier)
        }
        return HostedTunePanel(controller: controller, api: fixture.api, printerId: fixture.printer.id, window: window, button: button, find: { find($0) })
    }

    private static let deviceTokensPath = "/api/notifications/device-tokens"

    func testDelayedCapabilitiesStartAndRepeatSafetyWhileStayingOnControl() async throws {
        try await assertDelayedCapabilitiesStartSafety(on: 1)
    }

    func testDelayedCapabilitiesStartAndRepeatSafetyWhileStayingOnFilament() async throws {
        try await assertDelayedCapabilitiesStartSafety(on: 2)
    }

    private func assertDelayedCapabilitiesStartSafety(on panel: Int) async throws {
        let barrier = AsyncBarrier()
        defer { barrier.close() }
        let fixture = try detailHostFixture(verifiedMaterial: true, capabilityBarrier: barrier)
        let detail = PrinterDetailViewModel(printerId: fixture.printer.id)
        let controller = DetailHostingController(rootView: try host(
            PrinterDetailView(viewModel: detail),
            services: fixture.services, registry: fixture.registry
        ))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        try await selectControls(in: controller, timeout: .seconds(15))
        // The pager appears when the canonical load publishes the printer, before
        // that load necessarily sends its own printer status read. On a starved
        // host that read can land after an early baseline, so wait for the
        // canonical pass to finish first. `>= 1` rather than `== 1`: the barrier
        // holds every capability request, so no safety read can be sent in this
        // window and every printer status read here belongs to a canonical pass.
        try await waitForHost(
            "The canonical detail load must finish before the safety baseline", in: controller.view,
            timeout: .seconds(15)
        ) {
            !detail.isLoading && self.safetyStatusReads(fixture.api) >= 1
        }
        let statusReadsBeforeCapabilityLoad = safetyStatusReads(fixture.api)
        let selector = try XCTUnwrap(views(UISegmentedControl.self, in: controller.view).first)
        selector.selectedSegmentIndex = panel
        selector.sendActions(for: .valueChanged)
        try await waitForHost("Capability request must be held while the selected page is mounted", in: controller.view) {
            !self.capabilityRequests(fixture.api).isEmpty
        }
        XCTAssertEqual(
            safetyStatusReads(fixture.api),
            statusReadsBeforeCapabilityLoad,
            "Safety reads must wait for backend capabilities, regardless of whether the retry disclosure is open. "
                + "Status requests: \(fixture.api.capturedRequests.compactMap(\.url?.path).filter { $0.hasSuffix("/status") })"
        )
        let initialStatusReads = safetyStatusReads(fixture.api)
        barrier.release()
        // One read comes from loadCapabilities, one from the observation task,
        // and a third proves its five-second loop continues without navigation.
        try await waitForHost("Capability completion alone must start and repeat safety refresh", in: controller.view, timeout: .seconds(9)) {
            self.safetyStatusReads(fixture.api) >= initialStatusReads + 3
        }
        XCTAssertEqual(selector.selectedSegmentIndex, panel)
        XCTAssertFalse(fixture.api.capturedRequests.contains { $0.httpMethod != "GET" })
    }

    func testFilamentSafetyRefreshSurvivesStatusQueueAndControlTraversal() async throws {
        let fixture = try detailHostFixture(verifiedMaterial: true)
        let detail = PrinterDetailView(printerId: fixture.printer.id)
        let controller = DetailHostingController(rootView: try host(
            detail, services: fixture.services, registry: fixture.registry
        ))
        let window = show(controller)
        defer { window.isHidden = true; window.rootViewController = nil }
        try await selectControls(in: controller)
        let selector = try XCTUnwrap(views(UISegmentedControl.self, in: controller.view).first)
        for panels in [[0, 3, 2], [1, 2], [0, 2]] {
            for panel in panels {
                let statusReadsBeforePanel = safetyStatusReads(fixture.api)
                selector.selectedSegmentIndex = panel
                selector.sendActions(for: .valueChanged)
                try await waitForHost("The selected detail panel must settle at index \(panel)", in: controller.view) {
                    selector.selectedSegmentIndex == panel
                }
                await Task.yield()
                controller.view.layoutIfNeeded()
                if panel == 1 || panel == 2 {
                    try await waitForHost(
                        "Control and Filament must reacquire safety evidence after page traversal \(panels)",
                        in: controller.view
                    ) {
                        self.safetyStatusReads(fixture.api) > statusReadsBeforePanel
                    }
                }
            }
        }
        let requestsBeforeForeground = fixture.api.capturedRequests.count
        controller.rootView = try host(
            detail, services: fixture.services, registry: fixture.registry, scenePhase: .background
        )
        // Render the background phase before foregrounding; back-to-back root
        // updates can coalesce so the detail never observes the transition.
        controller.view.setNeedsLayout()
        controller.view.layoutIfNeeded()
        await Task.yield()
        controller.rootView = try host(
            detail, services: fixture.services, registry: fixture.registry, scenePhase: .active
        )
        // A restarted observer reads discovery first; the 5s status cadence
        // does not, so this cannot be satisfied by a cadence tick. Canonical
        // passes never read discovery but do read the same status endpoint,
        // once per `GET /api/printers/{id}`, so the observer's read is proven
        // only by a status read after discovery beyond those passes' reads.
        let printerPath = "/api/printers/\(fixture.printer.id)"
        try await waitForHost(
            "Foreground Filament must restart safety observation", in: controller.view, timeout: .seconds(15)
        ) {
            let requests = Array(fixture.api.capturedRequests.dropFirst(requestsBeforeForeground))
            guard let discovery = requests.firstIndex(where: {
                $0.url?.path.hasSuffix("/backend-capabilities") == true
            }) else { return false }
            let canonicalPasses = requests.filter { $0.httpMethod ?? "GET" == "GET" && $0.url?.path == printerPath }.count
            return Self.printerStatusReadCount(Array(requests[(discovery + 1)...])) > canonicalPasses
        }
        XCTAssertGreaterThanOrEqual(safetyStatusReads(fixture.api), 2)
        XCTAssertFalse(fixture.api.capturedRequests.contains { $0.httpMethod != "GET" })
    }

    func testStationarySafetyReadFailureShowsAndClearsRetryAffordance() async throws {
        let printer = try TestData.decodePrinter()
        let service = MockPrinterService()
        let statusBarrier = AsyncBarrier()
        service.capabilitiesToReturn = .allControlsFixture
        service.statusToReturn = VerifiedSafetyFixtures.status(id: printer.id)
        service.statusErrorToThrow = NSError(domain: "PrinterDetailPanelsTests", code: 503)
        service.beforeSafetyStatus = { await statusBarrier.arriveAndWait() }
        let owner = PrinterControlsViewModel(printerService: service, printer: printer)
        let controller = DetailHostingController(rootView: PrinterDetailSafetyRefresh(owner: owner) {
            Task { await owner.refreshSafetyEvidence() }
        })
        let window = show(controller)
        defer { statusBarrier.close(); window.isHidden = true; window.rootViewController = nil }

        func refreshButton() -> UIButton? {
            views(UIButton.self, in: controller.view).first {
                $0.accessibilityIdentifier == "printer.detail.safety.refresh"
            }
        }

        try await waitForHost("The safety retry action must render", in: controller.view) {
            refreshButton() != nil
        }
        try XCTUnwrap(refreshButton()).sendActions(for: .touchUpInside)
        await statusBarrier.waitUntilArrived()
        XCTAssertFalse(try XCTUnwrap(refreshButton()).isEnabled, "Retry must be disabled while a safety read is pending")
        statusBarrier.release()
        try await waitForHost("A stationary safety read failure must render its recovery message and enable retry", in: controller.view) {
            owner.safetyReadError != nil && refreshButton()?.isEnabled == true
        }
        XCTAssertTrue(
            owner.safetyReadError?.contains("Safety evidence could not be read") == true,
            "The recovery message must explain that the safety read failed"
        )

        service.statusErrorToThrow = nil
        service.beforeSafetyStatus = nil
        try XCTUnwrap(refreshButton()).sendActions(for: .touchUpInside)
        try await waitForHost("Successful refresh must clear the stationary error and re-enable retry", in: controller.view) {
            owner.safetyReadError == nil && owner.safetyStatus != nil && refreshButton()?.isEnabled == true
        }
    }
    private func detailHostFixture(
        printerJSON: String = TestJSON.printer,
        verifiedMaterial: Bool = false,
        capabilityBarrier: AsyncBarrier? = nil,
        printerBarrier: AsyncBarrier? = nil,
        writableSensors: [PrinterSensor] = [],
        runtimeFactors: Bool = false,
        printerState: String = "idle",
        factorValues: (speed: Double?, flow: Double?) = (100, 98),
        hotendTarget: Double? = nil,
        printerFailure: OSAllocatedUnfairLock<Bool>? = nil,
        heatDuringPrint: Bool = false,
        isOnline: Bool = true,
        autoDispatchState: String = "PendingReady"
    ) throws -> (
        services: ServiceContainer, registry: ServerRegistry, printer: Printer,
        first: RegisteredServer, second: RegisteredServer, api: MockAPIClient,
        disconnect: AsyncBarrier, connect: AsyncBarrier
    ) {
        let suite = "PrinterDetailHost-\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        let root = try XCTUnwrap(FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first)
            .appendingPathComponent(suite, isDirectory: true)
        addTeardownBlock {
            UserDefaults(suiteName: suite)?.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: root)
        }
        let registry = ServerRegistry(userDefaults: defaults, migrateLegacyServerURL: false)
        let first = try registry.add(displayName: "A", baseURL: URL(string: "https://detail-a.example.com")!)
        let second = try registry.add(displayName: "B", baseURL: URL(string: "https://detail-b.example.com")!)
        var printer = try TestData.decodePrinter(from: printerJSON)
        printer.state = printerState
        printer.isOnline = isOnline
        printer.fanSpeedPercent = 25
        printer.liveZOffsetMm = 0
        printer.sensors = writableSensors
        if let hotendTarget { printer.hotendTarget = hotendTarget }
        if runtimeFactors {
            printer.speedFactorPercent = factorValues.speed
            printer.flowFactorPercent = factorValues.flow
        }
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        let printerData = try encoder.encode(printer)
        var status = PrinterStatusDetail(
            id: printer.id,
            isOnline: isOnline,
            state: printerState,
            progress: nil,
            fanSpeedPercent: 25,
            liveZOffsetMm: 0,
            jobName: nil,
            thumbnailUrl: nil,
            cameraStreamUrl: nil,
            cameraSnapshotUrl: nil,
            x: printer.x,
            y: printer.y,
            z: printer.z,
            hotendTemp: printer.hotendTemp,
            bedTemp: printer.bedTemp,
            hotendTarget: printer.hotendTarget,
            bedTarget: printer.bedTarget,
            homedAxes: printer.homedAxes,
            spoolInfo: nil,
            mmuStatus: nil
        )
        status.safetyTelemetry = VerifiedSafetyFixtures.status(id: printer.id, state: printerState).safetyTelemetry
        status.sensors = writableSensors
        status.speedFactorPercent = printer.speedFactorPercent
        status.flowFactorPercent = printer.flowFactorPercent
        let statusData = try encoder.encode(status)
        let details = try encoder.encode(PrinterDetails.controlsLimitsFixture(for: printer))
        let printerPath = "/api/printers/\(printer.id)"
        let printerID = printer.id
        let capabilities = Data("""
        {"printerId":"\(printerID)","backend":"Moonraker",
         "supportsHotendTemperature":true,"supportsBedTemperature":true,
         "supportsFanControl":true,"supportsFanSpeedReadback":true,
         "supportsZOffsetAdjustment":true,"supportsZOffsetReadback":true,
         "supportsSpeedFactorControl":\(runtimeFactors),"supportsFlowFactorControl":\(runtimeFactors),
         "supportsSensorControl":\(!writableSensors.isEmpty),
         "supportsTemperatureControlDuringPrint":\(heatDuringPrint)}
        """.utf8)
        let api = MockAPIClient()
        api.asyncRequestHandler = { request in
            let path = request.url?.path ?? ""
            let data: Data
            if path == printerPath {
                await printerBarrier?.arriveAndWait()
                if printerFailure?.withLock({ $0 }) == true {
                    return (TestData.httpResponse(url: request.url, statusCode: 500), Data())
                }
                data = printerData
            } else if path.hasSuffix("/backend-capabilities") {
                await capabilityBarrier?.arriveAndWait()
                if verifiedMaterial {
                    let safety = String(decoding: try encoder.encode(VerifiedSafetyFixtures.discovery()), as: UTF8.self)
                    data = Data("""
                    {"printerId":"\(printerID)","backend":"Moonraker",
                     "supportsHotendTemperature":true,"supportsBedTemperature":true,
                     "supportsFilamentLoad":true,"supportsFilamentUnload":true,
                     "supportsFilamentChange":true,"verifiedSafety":\(safety)}
                    """.utf8)
                } else {
                    data = capabilities
                }
            } else if path.hasPrefix("/api/auto-dispatch/") {
                data = Data("""
                {"printerId":"\(printerID)","printerName":"Deep link printer","enabled":true,
                 "isReady":false,"queueDepth":1,"readyGateChecks":[],"state":"\(autoDispatchState)",
                 "bedPreConfirmed":false,"nextJobName":"Deep link bracket"}
                """.utf8)
            } else if path.hasSuffix("/status") {
                data = statusData
            } else if path.hasSuffix("/details") {
                data = details
            } else if request.httpMethod != "GET" {
                data = Data(#"{"success":true,"message":"Accepted"}"#.utf8)
            } else {
                return (TestData.httpResponse(url: request.url, statusCode: 404), Data())
            }
            return (TestData.httpResponse(url: request.url, statusCode: 200), data)
        }
        let disconnect = AsyncBarrier()
        let connect = AsyncBarrier()
        addTeardownBlock { disconnect.close(); connect.close() }
        let credentials = ServerCredentialsStore(keychain: KeychainSwift(keyPrefix: suite))
        // The real switch only reconnects SignalR for a registered authenticated
        // destination. This synthetic token never leaves the isolated mock session.
        credentials.save(ServerCredentials(accessToken: "detail-host-test-token", expiresAt: nil), serverId: second.id)
        credentials.save(ServerCredentials(accessToken: "detail-host-test-token", expiresAt: nil), serverId: first.id)
        addTeardownBlock { credentials.delete(serverId: second.id) }
        addTeardownBlock { credentials.delete(serverId: first.id) }
        let services = ServiceContainer(
            serverRegistry: registry,
            credentialsStore: credentials,
            userDefaultsBox: AuthServiceUserDefaultsBox(defaults),
            farmSnapshotRootURL: root,
            synchronizeOfflineQueueOnStartup: false,
            apiClientFactory: { url, generation, accessToken, authSessionToken, serverID in
                let identity = accessToken.flatMap { token in
                    serverID.map { AuthenticatedIdentity(
                        accessToken: token, serverID: $0, authSessionToken: authSessionToken
                    ) }
                }
                return APIClient(
                    baseURL: url, session: api.urlSession, serverGeneration: generation, authenticated: identity
                )
            },
            signalRServiceFactory: { url, _ in
                let signal = MockSignalRService()
                if url == first.baseURL { signal.disconnectHook = { await disconnect.arriveAndWait() } }
                if url == second.baseURL { signal.connectHook = { await connect.arriveAndWait() } }
                return signal
            }
        )
        return (services, registry, printer, first, second, api, disconnect, connect)
    }

    private func host(
        _ detail: PrinterDetailView, services: ServiceContainer, registry: ServerRegistry,
        scenePhase: ScenePhase = .active, router: AppRouter = AppRouter()
    ) throws -> some View {
        let auth = AuthViewModel(services: services)
        auth.isAuthenticated = true
        auth.currentUser = try TestData.decodeUser(
            from: TestJSON.userDTO.replacingOccurrences(of: "\"Admin\"", with: "\"farm_admin\"")
        )
        return detail
            .environment(services)
            .environment(registry)
            .environment(auth)
            .environment(router)
            .environment(\.scenePhase, scenePhase)
            .transaction { $0.disablesAnimations = true }
    }

    private func show<Content: View>(_ controller: UIHostingController<Content>) -> UIWindow {
        let window = UIWindow(frame: CGRect(x: 0, y: 0, width: 900, height: 1200))
        window.rootViewController = controller
        window.isHidden = false
        controller.view.frame = window.bounds
        controller.view.setNeedsLayout()
        controller.view.layoutIfNeeded()
        return window
    }

    private func views<T: UIView>(_ type: T.Type, in view: UIView) -> [T] {
        (view as? T).map { [$0] } ?? view.subviews.flatMap { views(type, in: $0) }
    }

    /// The heater editor lives on the instrument panel's Heat segment; select it
    /// whenever the segment row is mounted (a no-op on the connection fallback).
    private func heaterTarget(in view: UIView) -> UITextField? {
        let field = { self.views(UITextField.self, in: view).first { $0.accessibilityIdentifier == "printer.controls.hotend.target" } }
        if field() == nil,
           let heat = views(UIButton.self, in: view).first(where: { $0.accessibilityIdentifier == "printer.controls.segment.heat" }),
           heat.isEnabled {
            heat.sendActions(for: .touchUpInside)
            view.setNeedsLayout()
            view.layoutIfNeeded()
        }
        return field()
    }

    private func capabilityRequests(_ api: MockAPIClient) -> [URLRequest] {
        api.capturedRequests.filter { $0.url?.path.hasSuffix("/backend-capabilities") == true }
    }

    private func safetyStatusReads(_ api: MockAPIClient) -> Int {
        Self.printerStatusReadCount(api.capturedRequests)
    }

    /// Counts `GET /api/printers/{id}/status`, the endpoint safety evidence is
    /// read from. The canonical detail load reads it too, so this is a superset
    /// of safety reads; other `/status` endpoints (auto-dispatch, failure
    /// detection) are never counted.
    static func printerStatusReadCount(_ requests: [URLRequest]) -> Int {
        requests.filter { request in
            guard request.httpMethod ?? "GET" == "GET",
                  let parts = request.url?.path.split(separator: "/", omittingEmptySubsequences: false)
            else { return false }
            return parts.count == 5 && parts[0].isEmpty && parts[1] == "api" && parts[2] == "printers"
                && !parts[3].isEmpty && parts[4] == "status"
        }.count
    }

    func testSafetyStatusReadsCountOnlyPrinterStatus() throws {
        let paths = [
            "/api/printers/p1/status",
            "/api/auto-dispatch/p1/status",
            "/api/auto-dispatch/status",
            "/api/failure-detection/status",
            "/api/printers/p1/toolheads/0/status",
            "/api/printers//status",
            "/api/printers/p1/status/history",
        ]
        let requests = try paths.map { URLRequest(url: try XCTUnwrap(URL(string: "https://farm.test" + $0))) }
        XCTAssertEqual(Self.printerStatusReadCount(requests), 1)
        var post = URLRequest(url: try XCTUnwrap(URL(string: "https://farm.test/api/printers/p1/status")))
        post.httpMethod = "POST"
        XCTAssertEqual(Self.printerStatusReadCount([post]), 0)
    }

    private func detailRequests(_ api: MockAPIClient) -> [URLRequest] {
        api.capturedRequests.filter { $0.url?.path != Self.deviceTokensPath }
    }

    private func assertIncidentalRegistrationRequests(
        _ api: MockAPIClient, servers: [RegisteredServer], file: StaticString = #filePath, line: UInt = #line
    ) {
        for request in api.capturedRequests where request.url?.path == Self.deviceTokensPath {
            XCTAssertTrue(["POST", "DELETE"].contains(request.httpMethod ?? ""), file: file, line: line)
            XCTAssertTrue(servers.contains { $0.baseURL.host == request.url?.host }, file: file, line: line)
            XCTAssertEqual(request.value(forHTTPHeaderField: "Authorization"),
                           "Bearer detail-host-test-token",
                           file: file, line: line)
        }
    }

    private func selectControls<Content: View>(
        in controller: DetailHostingController<Content>,
        timeout: Duration = .seconds(5)
    ) async throws {
        try await waitForHost("The production detail pager must appear", in: controller.view, timeout: timeout) {
            controller.hasAppeared && !self.views(UISegmentedControl.self, in: controller.view).isEmpty
        }
        let selector = try XCTUnwrap(views(UISegmentedControl.self, in: controller.view).first)
        selector.selectedSegmentIndex = 1
        selector.sendActions(for: .valueChanged)
        controller.view.setNeedsLayout()
        controller.view.layoutIfNeeded()
        try await waitForHost("The Control page selection must settle", in: controller.view) {
            selector.selectedSegmentIndex == 1
        }
    }

    private func waitForHost(_ message: String, in view: UIView, timeout: Duration = .seconds(5), condition: () -> Bool) async throws {
        func layout(_ view: UIView) {
            view.setNeedsLayout()
            view.layoutIfNeeded()
            view.subviews.forEach(layout)
        }
        let deadline = ContinuousClock.now + timeout
        repeat {
            layout(view)
            if condition() { return }
            try await Task.sleep(for: .milliseconds(10))
        } while ContinuousClock.now < deadline
        _ = try XCTUnwrap(condition() ? true : nil, message)
    }

    func testDetailColumnsRequireUsableWidthAndNonAccessibilityText() {
        XCTAssertTrue(PrinterDetailLayout.usesColumns(width: 1024, dynamicTypeSize: .large))
        XCTAssertTrue(PrinterDetailLayout.usesColumns(width: 760, dynamicTypeSize: .xxxLarge))
        XCTAssertFalse(PrinterDetailLayout.usesColumns(width: 759, dynamicTypeSize: .large))
        XCTAssertFalse(PrinterDetailLayout.usesColumns(width: 375, dynamicTypeSize: .large))
        XCTAssertFalse(PrinterDetailLayout.usesColumns(width: 1366, dynamicTypeSize: .accessibility1))
        XCTAssertFalse(PrinterDetailLayout.usesColumns(width: 1366, dynamicTypeSize: .accessibility5))
    }

    func testTemperatureMeasurementNeverSubstitutesTarget() {
        let reading = PrinterDetailTemperatureReading(measured: 24, target: 200, isOnline: true)
        XCTAssertEqual(reading.measuredText, Double(24).temperatureFormatted)
        XCTAssertEqual(reading.targetText, Double(200).temperatureFormatted)
        let missing = PrinterDetailTemperatureReading(measured: nil, target: 200, isOnline: true)
        XCTAssertEqual(missing.measuredText, "--")
        XCTAssertEqual(missing.spokenMeasuredText, "not reported")
        XCTAssertEqual(missing.targetText, Double(200).temperatureFormatted)
    }

    func testHeaterStepperEditsOnlyKnownBoundedDraftTargets() {
        typealias Editor = PreheatSubgroup.HeaterTargetEditor
        XCTAssertEqual(Editor.steppedTarget(draft: "", current: 200, maximum: 260, delta: 5), 205)
        XCTAssertEqual(Editor.steppedTarget(draft: "258", current: 200, maximum: 260, delta: 5), 260)
        XCTAssertEqual(Editor.steppedTarget(draft: "2", current: 200, maximum: 260, delta: -5), 0)
        XCTAssertNil(Editor.steppedTarget(draft: "invalid", current: 200, maximum: 260, delta: 5))
        XCTAssertNil(Editor.steppedTarget(draft: "", current: nil, maximum: 260, delta: 5))
        XCTAssertEqual(Editor.steppedTarget(draft: "", current: 200, maximum: nil, delta: 5), 205)
        XCTAssertNil(Editor.steppedTarget(draft: "260", current: 200, maximum: 260, delta: 5))
        XCTAssertNil(Editor.steppedTarget(draft: "nan", current: 200, maximum: 260, delta: 5))
    }

    func testInstrumentPanelOffersOnlyCoarseJogDistancesAndFineBabysteps() {
        typealias Panel = PrinterInstrumentPanelControls
        XCTAssertEqual(Panel.jogSteps, [1, 10, 50])
        XCTAssertFalse(Panel.jogSteps.contains(0.1), "0.1 mm jogging belongs to babystep, not the jog pad")
        XCTAssertEqual(Panel.babystepOptions, [0.005, 0.01, 0.025, 0.05])
        XCTAssertEqual(Panel.babystepOptions.map(Panel.babystepOptionLabel), ["0.005", "0.01", "0.025", "0.05"])
        XCTAssertTrue(Panel.babystepOptions.allSatisfy { MaterialControlInput.babystepIncrements.contains($0) },
                      "Every babystep option must be accepted by the live Z-offset command")
    }

    func testInstrumentPanelLocksMoveAndHeatToTuneWhilePrinting() {
        typealias Panel = PrinterInstrumentPanelControls
        for state in ["printing", "Paused"] {
            XCTAssertTrue(Panel.isPrinting(state: state), state)
        }
        for state in [nil, "", "idle", "ready", "error", "offline", "STARTING"] as [String?] {
            XCTAssertFalse(Panel.isPrinting(state: state), String(describing: state))
        }
        XCTAssertFalse(Panel.isAvailable(.move, isPrinting: true))
        XCTAssertFalse(Panel.isAvailable(.heat, isPrinting: true))
        XCTAssertTrue(Panel.isAvailable(.tune, isPrinting: true))
        XCTAssertTrue(Panel.isAvailable(.move, isPrinting: false))
        XCTAssertTrue(Panel.isAvailable(.heat, isPrinting: false))
        XCTAssertFalse(Panel.isAvailable(.tune, isPrinting: false), "Tune is print-only (#3496)")
        XCTAssertEqual(Panel.resolvedSegment(.move, isPrinting: true), .tune)
        XCTAssertEqual(Panel.resolvedSegment(.heat, isPrinting: true), .tune)
        XCTAssertEqual(Panel.resolvedSegment(.heat, isPrinting: false), .heat)
        XCTAssertEqual(Panel.resolvedSegment(.tune, isPrinting: false), .move)
        XCTAssertEqual(Panel.unavailableHint(.tune), "Available while printing")
        XCTAssertEqual(Panel.Segment.allCases.map(\.title), ["Move", "Heat", "Tune"])
    }

    /// Entering Control mid-print or a print starting selects Tune; the print
    /// ending disables Tune and falls back to Move (#3496).
    func testInstrumentPanelSelectsTuneOnPrintStartAndFallsBackToMoveAfterwards() {
        typealias Panel = PrinterInstrumentPanelControls
        for selected in Panel.Segment.allCases {
            XCTAssertEqual(Panel.selection(afterPrintingChange: selected, isPrinting: true), .tune, "\(selected)")
        }
        XCTAssertEqual(Panel.selection(afterPrintingChange: .move, isPrinting: false), .move)
        XCTAssertEqual(Panel.selection(afterPrintingChange: .heat, isPrinting: false), .heat)
        let duringPrint = Panel.selection(afterPrintingChange: .heat, isPrinting: true)
        XCTAssertEqual(Panel.selection(afterPrintingChange: duringPrint, isPrinting: false), .move)
    }

    func testInstrumentPanelSharesPrintingStatesWithControlsViewModel() {
        for state in [nil, "", "idle", "printing", "Paused", "STARTING", "error"] as [String?] {
            XCTAssertEqual(
                PrinterInstrumentPanelControls.isPrinting(state: state),
                PrinterControlsViewModel.isRunningPrint(state: state),
                String(describing: state)
            )
            XCTAssertEqual(
                PrinterInstrumentPanelControls.isLocked(state: state),
                PrinterControlsViewModel.isPrintingOrPaused(state: state),
                String(describing: state)
            )
        }
    }

    func testStartingStateCannotSelectTuneOrExposeRuntimeControls() {
        typealias Panel = PrinterInstrumentPanelControls
        XCTAssertFalse(PrinterControlsViewModel.isRunningPrint(state: "starting"))
        XCTAssertFalse(PrinterControlsViewModel.isRunningPrint(state: "STARTING"))
        XCTAssertTrue(PrinterControlsViewModel.isRunningPrint(state: "printing"))
        XCTAssertTrue(PrinterControlsViewModel.isRunningPrint(state: "paused"))
        let printing = Panel.isPrinting(state: "starting")
        let locked = Panel.isLocked(state: "starting")
        XCTAssertFalse(printing)
        XCTAssertTrue(locked)
        XCTAssertFalse(Panel.isAvailable(.tune, isPrinting: printing, isLocked: locked))
        XCTAssertNotEqual(Panel.resolvedSegment(.tune, isPrinting: printing, isLocked: locked), .tune)
    }

    func testPositionReadoutSpeaksMillimeters() {
        typealias Panel = PrinterInstrumentPanelControls
        XCTAssertEqual(Panel.readoutAccessibilityLabel(axis: "X", value: 120, homedAxes: "xyz"), "X 120.0 millimeters")
        XCTAssertEqual(Panel.readoutAccessibilityLabel(axis: "Z", value: 10, homedAxes: "xyz"), "Z 10.00 millimeters")
        XCTAssertEqual(Panel.readoutAccessibilityLabel(axis: "Y", value: nil, homedAxes: "xyz"), "Y position not reported")
        XCTAssertEqual(Panel.readoutAccessibilityLabel(axis: "Z", value: 5, homedAxes: "xy"),
                       "Z position unavailable, axis not homed")
    }

    func testInstrumentPanelBabystepReadoutIsSignedAndHonestWhenMissing() {
        typealias Panel = PrinterInstrumentPanelControls
        XCTAssertEqual(Panel.babystepText(nil), "--")
        XCTAssertEqual(Panel.babystepText(.nan), "--")
        XCTAssertEqual(Panel.babystepAccessibilityLabel(nil), "Z offset not reported")
        XCTAssertEqual(Panel.babystepAccessibilityLabel(0.035), "Z offset +0.035 mm")
        XCTAssertEqual(Panel.babystepText(0.035), "+0.035 mm")
        XCTAssertEqual(Panel.babystepText(-0.05), "-0.050 mm")
        XCTAssertEqual(Panel.babystepText(0), "0.000 mm")
        XCTAssertNil(Panel.babystepNumberText(nil))
        XCTAssertEqual(Panel.babystepNumberText(0.035), "+0.035")
        XCTAssertEqual(Panel.babystepText(0.005), "+0.005 mm", "A single 0.005 mm step must be visible")
        XCTAssertEqual(Panel.readoutFractionDigits(axis: "Z"), 2)
        XCTAssertEqual(Panel.readoutFractionDigits(axis: "X"), 1)
        XCTAssertEqual(
            JogSubgroup.positionDisplay(axis: "Z", value: 10, homedAxes: "xyz", fractionDigits: 2).text,
            "10.00"
        )
    }

    func testOfflineTemperaturesDoNotPresentRetainedValuesAsLive() {
        let reading = PrinterDetailTemperatureReading(measured: 210, target: 220, isOnline: false)
        XCTAssertEqual(reading.measuredText, "--")
        XCTAssertEqual(reading.spokenMeasuredText, "not reported")
        XCTAssertEqual(reading.targetText, "Not reported")
    }

    func testMissingHardwareTelemetryIsNotZeroOrInferredHardwareAbsence() {
        let reading = PrinterDetailTemperatureReading(measured: nil, target: nil, isOnline: true)
        XCTAssertEqual(reading.measuredText, "--")
        XCTAssertEqual(reading.targetText, "Not reported")
        let heaterOff = PrinterDetailTemperatureReading(measured: 0, target: 0, isOnline: true)
        XCTAssertEqual(heaterOff.measuredText, Double(0).temperatureFormatted)
        XCTAssertEqual(heaterOff.spokenMeasuredText, Double(0).temperatureFormatted)
        XCTAssertEqual(heaterOff.targetText, "Off")
        let invalid = PrinterDetailTemperatureReading(measured: .nan, target: .infinity, isOnline: true)
        XCTAssertEqual(invalid.measuredText, "--")
        XCTAssertEqual(invalid.targetText, "Not reported")
    }

    func testHeaterGlyphIsHeatingOnlyWhenOnlineWithFinitePositiveTarget() {
        XCTAssertTrue(PrinterDetailTemperatureStrip.isHeatingGlyph(
            value: .init(measured: 200, target: 200, isOnline: true)
        ))
        XCTAssertFalse(PrinterDetailTemperatureStrip.isHeatingGlyph(
            value: .init(measured: 20, target: 0, isOnline: true)
        ), "A zero target means the heater is off")
        XCTAssertFalse(PrinterDetailTemperatureStrip.isHeatingGlyph(
            value: .init(measured: 200, target: 200, isOnline: false)
        ), "Offline readings must never render as heating")
        XCTAssertFalse(PrinterDetailTemperatureStrip.isHeatingGlyph(
            value: .init(measured: nil, target: nil, isOnline: true)
        ), "A missing target must never render as heating")
        XCTAssertFalse(PrinterDetailTemperatureStrip.isHeatingGlyph(
            value: .init(measured: .nan, target: .infinity, isOnline: true)
        ), "A non-finite target must render as off, not heating")
        XCTAssertFalse(PrinterDetailTemperatureStrip.isHeatingGlyph(
            value: .init(measured: .nan, target: .nan, isOnline: true)
        ), "A NaN target must render as off, not heating")
    }

    func testEmergencyAndRoutinePresentationsPartitionWithoutChangingGates() {
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: true, isPrinting: true, isPaused: false,
            isShowingCachedPrinter: false, pendingKinds: [.pause]
        )
        XCTAssertEqual(presentation.routineActions.visibleKinds, [.pause, .cancel, .stop])
        XCTAssertEqual(presentation.emergencyAction.visibleKinds, [.emergencyStop])
        XCTAssertEqual(
            presentation.routineActions.descriptor(for: .pause),
            presentation.descriptor(for: .pause)
        )
        XCTAssertTrue(presentation.emergencyAction.shouldFireCallback(for: .emergencyStop))
        XCTAssertFalse(presentation.routineActions.shouldFireCallback(for: .emergencyStop))
    }

    // MARK: - Panel availability / safe selection

    func testAvailablePanelsAlwaysIncludesControlsRegardlessOfAuthorization() {
        XCTAssertEqual(
            PrinterDetailPanelsHost<EmptyView, EmptyView, EmptyView, EmptyView>.availablePanels(controlsAvailable: true),
            [.status, .control, .filament, .queue]
        )
        XCTAssertEqual(
            PrinterDetailPanelsHost<EmptyView, EmptyView, EmptyView, EmptyView>.availablePanels(controlsAvailable: false),
            [.status, .control, .filament, .queue]
        )
    }

    func testResolvedSelectionKeepsControlsWhenStillAvailable() {
        let resolved = PrinterDetailPanelsHost<EmptyView, EmptyView, EmptyView, EmptyView>.resolvedSelection(
            current: .control,
            controlsAvailable: true
        )
        XCTAssertEqual(resolved, .control)
    }

    func testResolvedSelectionRetainsControlsWhenAccessRevoked() {
        let resolved = PrinterDetailPanelsHost<EmptyView, EmptyView, EmptyView, EmptyView>.resolvedSelection(
            current: .control,
            controlsAvailable: false
        )
        XCTAssertEqual(resolved, .control)
    }

    func testResolvedSelectionLeavesStatusUnaffectedByControlsAvailability() {
        XCTAssertEqual(
            PrinterDetailPanelsHost<EmptyView, EmptyView, EmptyView, EmptyView>.resolvedSelection(
                current: .status, controlsAvailable: true
            ),
            .status
        )
        XCTAssertEqual(
            PrinterDetailPanelsHost<EmptyView, EmptyView, EmptyView, EmptyView>.resolvedSelection(
                current: .status, controlsAvailable: false
            ),
            .status
        )
    }

    func testPanelAccessibilityIdentifiersMatchEpicReservation() {
        // Reserved by epic #2518: printer.detail.panel.selector / .status / .control.
        XCTAssertEqual(PrinterDetailPanel.status.accessibilityIdentifier, "printer.detail.panel.status")
        XCTAssertEqual(PrinterDetailPanel.control.accessibilityIdentifier, "printer.detail.panel.control")
        XCTAssertEqual(PrinterDetailPanel.filament.accessibilityIdentifier, "printer.detail.panel.filament")
        XCTAssertEqual(PrinterDetailPanel.queue.accessibilityIdentifier, "printer.detail.panel.queue")
    }

    // MARK: - Run-action presentation mapping

    func testRunActionMappingWhilePrintingShowsPauseCancelStopAndEmergency() {
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: true, isPrinting: true, isPaused: false, isShowingCachedPrinter: false
        )
        XCTAssertEqual(presentation.visibleKinds, [.pause, .cancel, .stop, .emergencyStop])
    }

    func testRunActionMappingWhilePausedShowsResumeCancelStopAndEmergency() {
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: true, isPrinting: false, isPaused: true, isShowingCachedPrinter: false
        )
        XCTAssertEqual(presentation.visibleKinds, [.resume, .cancel, .stop, .emergencyStop])
    }

    func testRunActionMappingWhileIdleOnlineShowsOnlyEmergencyStop() {
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: true, isPrinting: false, isPaused: false, isShowingCachedPrinter: false
        )
        XCTAssertEqual(presentation.visibleKinds, [.emergencyStop])
    }

    func testRunActionMappingExplainsUnavailableEmergencyStopWhenOffline() {
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: false, isPrinting: false, isPaused: false, isShowingCachedPrinter: false
        )
        XCTAssertTrue(presentation.visibleKinds.contains(.emergencyStop))
        XCTAssertFalse(presentation.shouldFireCallback(for: .emergencyStop))
        XCTAssertEqual(
            presentation.descriptor(for: .emergencyStop)?.unavailableReason,
            "Printer is offline. Use the physical safety switch if needed."
        )
    }

    func testRunActionMappingWhileOfflineAndPrintingKeepsPauseAndCancelButHidesStopAndEmergency() {
        // Hicks review finding 13: restores parity with the ORIGINAL
        // `primaryControlsRow` (header), which exposed Pause/Resume/Cancel
        // purely from print state and the pending guard, with NO online
        // check at all. Only the original `actionSection`'s Stop and
        // Emergency Stop lived behind `if printer.isOnline`. A blanket
        // `isOnline` gate over every descriptor (an earlier revision of
        // this mapping) was stricter than either original surface for
        // Pause/Resume/Cancel.
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: false, isPrinting: true, isPaused: false, isShowingCachedPrinter: false
        )
        XCTAssertEqual(presentation.visibleKinds, [.pause, .cancel, .emergencyStop])
        XCTAssertNil(presentation.descriptor(for: .stop))
        XCTAssertEqual(presentation.descriptor(for: .emergencyStop)?.isEnabled, false)
        XCTAssertTrue(presentation.shouldFireCallback(for: .pause))
        XCTAssertTrue(presentation.shouldFireCallback(for: .cancel))
        XCTAssertFalse(presentation.shouldFireCallback(for: .stop))
        XCTAssertFalse(presentation.shouldFireCallback(for: .emergencyStop))
    }

    func testRunActionMappingWhileOfflineAndPausedKeepsResumeAndCancelButHidesStopAndEmergency() {
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: false, isPrinting: false, isPaused: true, isShowingCachedPrinter: false
        )
        XCTAssertEqual(presentation.visibleKinds, [.resume, .cancel, .emergencyStop])
        XCTAssertNil(presentation.descriptor(for: .stop))
        XCTAssertEqual(presentation.descriptor(for: .emergencyStop)?.isEnabled, false)
    }

    func testRunActionMappingWhileOfflineAndPausedResumeAndCancelStillFireCallbacks() {
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: false, isPrinting: false, isPaused: true, isShowingCachedPrinter: false
        )
        XCTAssertTrue(presentation.shouldFireCallback(for: .resume))
        XCTAssertTrue(presentation.shouldFireCallback(for: .cancel))
        XCTAssertFalse(presentation.shouldFireCallback(for: .stop))
    }

    func testRunActionMappingDisablesPauseCancelStopWhileShowingCachedPrinter() {
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: true, isPrinting: true, isPaused: false, isShowingCachedPrinter: true
        )
        XCTAssertFalse(presentation.descriptor(for: .pause)?.isEnabled ?? true)
        XCTAssertFalse(presentation.descriptor(for: .cancel)?.isEnabled ?? true)
        XCTAssertFalse(presentation.descriptor(for: .stop)?.isEnabled ?? true)
    }

    func testRunActionMappingDoesNotDisableEmergencyStopOnCachedPrinter() {
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: true, isPrinting: true, isPaused: false, isShowingCachedPrinter: true
        )
        XCTAssertEqual(presentation.descriptor(for: .emergencyStop)?.isEnabled, true)
        XCTAssertTrue(presentation.shouldFireCallback(for: .emergencyStop))
    }

    // MARK: - isPending threading (issue #2522, Vasquez review finding)

    func testRunActionMappingMarksOnlyTheInFlightKindAsPending() {
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: true, isPrinting: true, isPaused: false, isShowingCachedPrinter: false,
            pendingKinds: [.pause]
        )
        XCTAssertEqual(presentation.descriptor(for: .pause)?.isPending, true)
        XCTAssertEqual(presentation.descriptor(for: .cancel)?.isPending, false)
        XCTAssertEqual(presentation.descriptor(for: .stop)?.isPending, false)
        XCTAssertEqual(presentation.descriptor(for: .emergencyStop)?.isPending, false)
        XCTAssertFalse(presentation.shouldFireCallback(for: .pause))
        XCTAssertTrue(presentation.shouldFireCallback(for: .cancel))
        XCTAssertTrue(presentation.shouldFireCallback(for: .stop))
        XCTAssertTrue(presentation.shouldFireCallback(for: .emergencyStop))
    }

    func testRunActionMappingAllowsStopDuringCancellationAndCancellationDuringStop() {
        for pending in [PrinterRunActionKind.cancel, .stop] {
            let presentation = PrinterDetailRunActionMapping.presentation(
                isOnline: true, isPrinting: false, isPaused: true, isShowingCachedPrinter: false,
                pendingKinds: [pending]
            )
            XCTAssertFalse(presentation.shouldFireCallback(for: pending))
            XCTAssertTrue(presentation.shouldFireCallback(for: pending == .cancel ? .stop : .cancel))
            XCTAssertTrue(presentation.shouldFireCallback(for: .resume))
        }
    }

    func testRunActionMappingMarksEmergencyStopPendingWhileItselfInFlightEvenThoughAlwaysEnabled() {
        // Epic #2518's "never blanket-disable Emergency Stop" acceptance
        // criterion is about `isEnabled`, not `isPending` — the button must
        // still announce its OWN in-flight state and reject re-entrant taps
        // while genuinely dispatched.
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: true, isPrinting: true, isPaused: false, isShowingCachedPrinter: false,
            pendingKinds: [.emergencyStop]
        )
        let emergencyStop = presentation.descriptor(for: .emergencyStop)
        XCTAssertEqual(emergencyStop?.isEnabled, true)
        XCTAssertEqual(emergencyStop?.isPending, true)
        XCTAssertFalse(
            presentation.shouldFireCallback(for: .emergencyStop),
            "A pending Emergency Stop must reject a re-entrant tap even though isEnabled stays true"
        )
    }

    func testRunActionMappingDefaultsToNoPendingKindsWhenOmitted() {
        // The `pendingKinds` parameter defaults to empty so every call site
        // written before this parameter existed keeps compiling with
        // unchanged behavior.
        let presentation = PrinterDetailRunActionMapping.presentation(
            isOnline: true, isPrinting: true, isPaused: false, isShowingCachedPrinter: false
        )
        XCTAssertEqual(presentation.descriptor(for: .pause)?.isPending, false)
        XCTAssertEqual(presentation.descriptor(for: .emergencyStop)?.isPending, false)
    }

    // MARK: - Filament action mapping

    func testFilamentSupportedActionsWithoutActiveSpoolOffersSetAndScanNFC() {
        let kinds = PrinterDetailFilamentActionMapping.supportedActions(hasActiveSpool: false)
        XCTAssertEqual(kinds, [.set, .scanNFC])
    }

    func testFilamentSupportedActionsWithActiveSpoolOffersChangeAndClear() {
        let kinds = PrinterDetailFilamentActionMapping.supportedActions(hasActiveSpool: true)
        XCTAssertEqual(kinds, [.change, .clearAssignment, .scanNFC])
    }

    func testFilamentActionsNeverIncludeGuidedSwapOrSlotTargets() {
        let printerID = UUID()
        let actions = PrinterDetailFilamentActionMapping.actions(
            printerID: printerID, hasActiveSpool: true, isPerformingAction: false, nfcAvailable: true
        )
        XCTAssertFalse(actions.contains { $0.kind == .guidedSwap })
        for action in actions {
            XCTAssertEqual(action.target, .printer(printerID))
        }
    }

    func testFilamentActionsWithoutActiveSpoolOffersSetNotChangeOrClear() {
        let actions = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(), hasActiveSpool: false, isPerformingAction: false, nfcAvailable: true
        )
        XCTAssertTrue(actions.contains { $0.kind == .set })
        XCTAssertFalse(actions.contains { $0.kind == .change })
        XCTAssertFalse(actions.contains { $0.kind == .clearAssignment })
    }

    func testFilamentActionsDisableChangeAndClearWhilePerformingAction() {
        let actions = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(), hasActiveSpool: true, isPerformingAction: true, nfcAvailable: true
        )
        let change = actions.first { $0.kind == .change }
        let clear = actions.first { $0.kind == .clearAssignment }
        XCTAssertNotNil(change?.disabledReason)
        XCTAssertNotNil(clear?.disabledReason)
    }

    func testFilamentActionsDisableSetWhilePerformingAction() {
        // Vasquez review finding 8: `.set` dispatches the same single-flight
        // `setActiveSpool` path as `.change`/`.clearAssignment` via the
        // spool-picker sheet, so it must be disabled while busy too, not
        // left tappable just because no spool is currently assigned.
        let actions = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(), hasActiveSpool: false, isPerformingAction: true, nfcAvailable: true
        )
        let set = actions.first { $0.kind == .set }
        XCTAssertNotNil(set?.disabledReason)
    }

    func testFilamentActionsEnableSetWhenNotPerformingAction() {
        let actions = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(), hasActiveSpool: false, isPerformingAction: false, nfcAvailable: true
        )
        let set = actions.first { $0.kind == .set }
        XCTAssertNil(set?.disabledReason)
    }

    func testFilamentActionsDisableScanNFCWhenUnavailable() {
        let actions = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(), hasActiveSpool: false, isPerformingAction: false, nfcAvailable: false
        )
        let scan = actions.first { $0.kind == .scanNFC }
        XCTAssertNotNil(scan?.disabledReason)
    }

    func testFilamentActionsDisableScanNFCWhilePerformingActionEvenWhenAvailable() {
        // Vasquez review finding 8: NFC availability and the single-flight
        // busy state are independent gates on the same action; a busy scan
        // must stay disabled even though NFC hardware is present.
        let actions = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(), hasActiveSpool: false, isPerformingAction: true, nfcAvailable: true
        )
        let scan = actions.first { $0.kind == .scanNFC }
        XCTAssertNotNil(scan?.disabledReason)
    }

    func testFilamentActionsEnableScanNFCWhenAvailable() {
        let actions = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(), hasActiveSpool: false, isPerformingAction: false, nfcAvailable: true
        )
        let scan = actions.first { $0.kind == .scanNFC }
        XCTAssertNil(scan?.disabledReason)
    }

    func testFilamentAssignmentActionsRemainAvailableWhilePrinting() {
        let actions = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(),
            hasActiveSpool: true,
            isPerformingAction: false,
            nfcAvailable: true,
            isOnline: true,
            printerState: "printing"
        )
        for kind in [PrinterFilamentAction.Kind.change, .clearAssignment, .scanNFC] {
            XCTAssertNil(actions.first { $0.kind == kind }?.disabledReason)
        }
    }

    func testFilamentAssignmentActionsRemainAvailableWhilePaused() {
        let actions = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(),
            hasActiveSpool: true,
            isPerformingAction: false,
            nfcAvailable: true,
            isOnline: true,
            printerState: "paused"
        )
        for kind in [PrinterFilamentAction.Kind.change, .clearAssignment, .scanNFC] {
            XCTAssertNil(actions.first { $0.kind == kind }?.disabledReason)
        }
    }

    func testFilamentAssignmentActionsStayDisabledForBusyPrintingPrinter() {
        let actions = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(),
            hasActiveSpool: true,
            isPerformingAction: true,
            nfcAvailable: true,
            isOnline: true,
            printerState: "printing"
        )
        for kind in [PrinterFilamentAction.Kind.change, .clearAssignment, .scanNFC] {
            XCTAssertEqual(
                actions.first { $0.kind == kind }?.disabledReason,
                "Command in progress."
            )
        }
    }

    func testFilamentAssignmentActionsFailClosedForOfflineOrUnknownPrinter() {
        let offline = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(),
            hasActiveSpool: true,
            isPerformingAction: false,
            nfcAvailable: true,
            isOnline: false,
            printerState: "ready"
        )
        XCTAssertEqual(
            offline.first { $0.kind == .clearAssignment }?.disabledReason,
            "Printer is offline."
        )
        XCTAssertEqual(
            offline.first { $0.kind == .scanNFC }?.disabledReason,
            "Printer is offline."
        )

        let unknown = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(),
            hasActiveSpool: true,
            isPerformingAction: false,
            nfcAvailable: true,
            isOnline: true,
            printerState: nil
        )
        XCTAssertEqual(
            unknown.first { $0.kind == .change }?.disabledReason,
            "Printer state is unknown or transitioning."
        )

        let transitioning = PrinterDetailFilamentActionMapping.actions(
            printerID: UUID(),
            hasActiveSpool: true,
            isPerformingAction: false,
            nfcAvailable: true,
            isOnline: true,
            printerState: "starting"
        )
        XCTAssertEqual(
            transitioning.first { $0.kind == .clearAssignment }?.disabledReason,
            "Printer state is unknown or transitioning."
        )
    }

    // MARK: - Coverage state mapping

    func testCoverageStateMappingDisabledWhenCapabilityOff() {
        let state = PrinterDetailFilamentCoverageStateMapping.coverageState(
            featureEnabled: false, isFeatureDisabled: false, isPrinterNotFound: false,
            hasCoverage: true, lastLoadError: nil
        )
        XCTAssertEqual(state, .disabled)
    }

    func testCoverageStateMappingDisabledWhenViewModelReportsFeatureDisabled() {
        let state = PrinterDetailFilamentCoverageStateMapping.coverageState(
            featureEnabled: true, isFeatureDisabled: true, isPrinterNotFound: false,
            hasCoverage: false, lastLoadError: nil
        )
        XCTAssertEqual(state, .disabled)
    }

    func testCoverageStateMappingUnavailableWhenPrinterNotFound() {
        let state = PrinterDetailFilamentCoverageStateMapping.coverageState(
            featureEnabled: true, isFeatureDisabled: false, isPrinterNotFound: true,
            hasCoverage: false, lastLoadError: nil
        )
        XCTAssertEqual(state, .unavailable)
    }

    func testCoverageStateMappingFailedWhenErrorAndNoCoverage() {
        let state = PrinterDetailFilamentCoverageStateMapping.coverageState(
            featureEnabled: true, isFeatureDisabled: false, isPrinterNotFound: false,
            hasCoverage: false, lastLoadError: "network down"
        )
        XCTAssertEqual(state, .failed("network down"))
    }

    func testCoverageStateMappingFailedWhenRetainedCoverageAndLatestRefreshErrored() {
        // Hicks review finding 9: in the real view model, `commitSuccess`
        // always clears `lastLoadError`, so `hasCoverage: true` with
        // `lastLoadError` non-nil can only mean a RETAINED snapshot from an
        // earlier success plus a LATER canonical refresh that failed via
        // `commitError` (which never clears `coverage`). That must report
        // `.failed`, not `.available` — presenting retained data as current
        // with every action enabled would be dishonest. `.failed` in turn
        // makes `PrinterFilamentPresentation` mark the printer stale
        // ("Last confirmed" wording, no enabled actions).
        let state = PrinterDetailFilamentCoverageStateMapping.coverageState(
            featureEnabled: true, isFeatureDisabled: false, isPrinterNotFound: false,
            hasCoverage: true, lastLoadError: "network down on refresh"
        )
        XCTAssertEqual(state, .failed("network down on refresh"))
    }

    func testCoverageStateMappingFailedWhenFeatureDisabledFlagStaleAfterLaterNetworkError() {
        // Hicks review finding 12: `commitError` clears neither
        // `isFeatureDisabled` nor `isPrinterNotFound`, so a sticky
        // `isFeatureDisabled` left over from an OLDER commit must not
        // override a LATER network failure. disabled -> network failure
        // must report `.failed`, not resurrect the stale `.disabled`.
        let state = PrinterDetailFilamentCoverageStateMapping.coverageState(
            featureEnabled: true, isFeatureDisabled: true, isPrinterNotFound: false,
            hasCoverage: false, lastLoadError: "network down after feature-disabled commit"
        )
        XCTAssertEqual(state, .failed("network down after feature-disabled commit"))
    }

    func testCoverageStateMappingFailedWhenNotFoundFlagStaleAfterLaterNetworkError() {
        // Hicks review finding 12: not-found -> network failure must report
        // `.failed`, not resurrect the stale `.unavailable`.
        let state = PrinterDetailFilamentCoverageStateMapping.coverageState(
            featureEnabled: true, isFeatureDisabled: false, isPrinterNotFound: true,
            hasCoverage: false, lastLoadError: "network down after not-found commit"
        )
        XCTAssertEqual(state, .failed("network down after not-found commit"))
    }

    func testCoverageStateMappingLoadingWhenNothingConcludedYet() {
        let state = PrinterDetailFilamentCoverageStateMapping.coverageState(
            featureEnabled: true, isFeatureDisabled: false, isPrinterNotFound: false,
            hasCoverage: false, lastLoadError: nil
        )
        XCTAssertEqual(state, .loading)
    }

    // MARK: - Controls owner mapping (Hicks review finding 15)

    func testControlsOwnerMappingSkipsBuildWhenControlsUnavailable() {
        // Avoid a new capability request when the printer's controls are
        // hidden (for example, offline or missing permission).
        XCTAssertFalse(PrinterDetailControlsOwnerMapping.shouldBuildOwner(
            existingOwnerPrinterID: nil, printerID: UUID(), controlsAvailable: false
        ))
    }

    func testControlsOwnerMappingBuildsWhenControlsAvailableAndNoExistingOwner() {
        let printerID = UUID()
        XCTAssertTrue(PrinterDetailControlsOwnerMapping.shouldBuildOwner(
            existingOwnerPrinterID: nil, printerID: printerID, controlsAvailable: true
        ))
    }

    func testControlsOwnerMappingRetainsExistingOwnerForSamePrinterEvenWhenAvailableAgain() {
        // An owner already built for this printer must survive a transition
        // back to unavailable (offline, or the safety toggle revoked) and
        // must not be rebuilt just because availability flips back to true.
        let printerID = UUID()
        XCTAssertFalse(PrinterDetailControlsOwnerMapping.shouldBuildOwner(
            existingOwnerPrinterID: printerID, printerID: printerID, controlsAvailable: true
        ))
    }

    func testControlsOwnerMappingReplacesOwnerWhenPrinterTargetChanges() {
        let oldID = UUID()
        let newID = UUID()
        XCTAssertTrue(PrinterDetailControlsOwnerMapping.shouldBuildOwner(
            existingOwnerPrinterID: oldID, printerID: newID, controlsAvailable: true
        ))
    }

    func testControlsOwnerMappingNeverBuildsFromUnconfirmedCachedPrinter() {
        // #3507 R3511-V01/H01: the cached farm-list printer must never seed
        // the owner; once confirmed, the same ID builds normally.
        let printerID = UUID()
        XCTAssertFalse(PrinterDetailControlsOwnerMapping.shouldBuildOwner(
            existingOwnerPrinterID: nil, printerID: printerID,
            controlsAvailable: true, isPrinterConfirmed: false
        ))
        XCTAssertTrue(PrinterDetailControlsOwnerMapping.shouldBuildOwner(
            existingOwnerPrinterID: nil, printerID: printerID,
            controlsAvailable: true, isPrinterConfirmed: true
        ))
    }

    // MARK: - Filament staleness mapping (Hicks review finding 16, reversing
    // the interim fix from Bishop review finding 6)

    func testFilamentStaleMappingTrueWhileShowingStaleCacheEvenBeforeCanonicalLoadConcludes() {
        // While a canonical refresh is still in flight, on-screen coverage
        // is UNCONFIRMED cached data. It must be treated as stale — last-
        // confirmed wording, no enabled mutation actions — for the whole
        // time the cache flag is set, not only once the refresh concludes.
        // An earlier revision ANDed this with `hasConcludedCanonicalLoad`
        // and asserted `false` here, which let mutation actions stay
        // enabled against data the current session had not yet confirmed.
        XCTAssertTrue(PrinterDetailFilamentStaleMapping.isStale(isShowingStaleCache: true))
    }

    func testFilamentStaleMappingFalseWhenNotShowingStaleCache() {
        XCTAssertFalse(PrinterDetailFilamentStaleMapping.isStale(isShowingStaleCache: false))
    }

    // MARK: - Camera lifecycle mapping (Hicks review finding 19)

    func testCameraMediaAspectRatioSwapsOnQuarterTurns() {
        let size = CGSize(width: 1600, height: 900)
        XCTAssertEqual(PrinterDetailCameraLayout.aspectRatio(imageSize: size, rotation: 0)!, 16.0 / 9.0, accuracy: 0.0001)
        XCTAssertEqual(PrinterDetailCameraLayout.aspectRatio(imageSize: size, rotation: 90)!, 9.0 / 16.0, accuracy: 0.0001)
        XCTAssertEqual(PrinterDetailCameraLayout.aspectRatio(imageSize: size, rotation: 180)!, 16.0 / 9.0, accuracy: 0.0001)
        XCTAssertEqual(PrinterDetailCameraLayout.aspectRatio(imageSize: size, rotation: 270)!, 9.0 / 16.0, accuracy: 0.0001)
        XCTAssertEqual(PrinterDetailCameraLayout.aspectRatio(imageSize: size, rotation: -90)!, 9.0 / 16.0, accuracy: 0.0001)
        XCTAssertNil(PrinterDetailCameraLayout.aspectRatio(imageSize: .zero, rotation: 0))
    }

    func testCameraMediaHeightIsClampedRelativeToTheContainer() {
        typealias Layout = PrinterDetailCameraLayout
        XCTAssertEqual(Layout.maximumHeight(containerHeight: 800), 480, accuracy: 0.001)
        XCTAssertEqual(Layout.maximumHeight(containerHeight: 200), Layout.minimumMaximumHeight)
        XCTAssertEqual(Layout.maximumHeight(containerHeight: 0), .infinity)
        XCTAssertEqual(Layout.maximumHeight(containerHeight: .nan), .infinity)

        // Landscape image on an iPhone-width card: full width, under the cap.
        let wide = Layout.fittedSize(aspect: 16.0 / 9.0, width: 360, maxHeight: 480)
        XCTAssertEqual(wide.width, 360, accuracy: 0.001)
        XCTAssertEqual(wide.height, 202.5, accuracy: 0.001)

        // 90-degree rotation on iPhone: portrait media is capped and narrows.
        let portrait = Layout.fittedSize(aspect: 9.0 / 16.0, width: 360, maxHeight: 480)
        XCTAssertEqual(portrait.height, 480, accuracy: 0.001)
        XCTAssertEqual(portrait.width, 270, accuracy: 0.001)

        // iPad landscape: a wide card would make 16:9 media taller than the cap.
        let iPadLandscape = Layout.fittedSize(aspect: 16.0 / 9.0, width: 1300, maxHeight: Layout.maximumHeight(containerHeight: 900))
        XCTAssertEqual(iPadLandscape.height, 540, accuracy: 0.001)
        XCTAssertEqual(iPadLandscape.width, 960, accuracy: 0.001)

        XCTAssertEqual(Layout.fittedSize(aspect: 0, width: 360, maxHeight: 480), .zero)
        XCTAssertEqual(Layout.maximumWidth(aspect: 9.0 / 16.0, maxHeight: 480), 270, accuracy: 0.001)
        XCTAssertEqual(Layout.maximumWidth(aspect: nil, maxHeight: 480), .infinity)
        XCTAssertEqual(Layout.maximumWidth(aspect: 1, maxHeight: .infinity), .infinity)
    }

    func testMjpegStreamAspectSwapsOnQuarterTurns() {
        XCTAssertEqual(MJPEGStreamContainer.aspectRatio(rotation: 0), 16.0 / 9.0, accuracy: 0.0001)
        XCTAssertEqual(MJPEGStreamContainer.aspectRatio(rotation: 90), 9.0 / 16.0, accuracy: 0.0001)
        XCTAssertEqual(MJPEGStreamContainer.aspectRatio(rotation: 180), 16.0 / 9.0, accuracy: 0.0001)
        XCTAssertEqual(MJPEGStreamContainer.aspectRatio(rotation: 270), 9.0 / 16.0, accuracy: 0.0001)
    }

    func testIdentityHeaderMapsReadyStatesToIdle() {
        typealias Header = PrinterDetailPanelsHost<EmptyView, EmptyView, EmptyView, EmptyView>.PrinterDetailIdentityHeader
        XCTAssertEqual(Header.statusText(state: "ready", isOnline: true), "Idle")
        XCTAssertEqual(Header.statusText(state: "Ready", isOnline: true), "Idle")
        XCTAssertEqual(Header.statusText(state: "idle", isOnline: true), "Idle")
        XCTAssertEqual(Header.statusText(state: "operational", isOnline: true), "Idle")
        XCTAssertEqual(Header.statusText(state: "printing", isOnline: true), "Printing")
        XCTAssertEqual(Header.statusText(state: "ready", isOnline: false), "Offline")
    }

    func testTunePendingStateFollowsTheTappedControl() {
        typealias Panel = PrinterInstrumentPanelControls
        let speedUp = ControlCommand.Kind.runtimeFactor(.speed, percent: 110)
        XCTAssertTrue(Panel.isRuntimeFactorPending(speedUp, factor: .speed, increase: true, current: 100))
        XCTAssertFalse(Panel.isRuntimeFactorPending(speedUp, factor: .speed, increase: false, current: 100))
        XCTAssertFalse(Panel.isRuntimeFactorPending(speedUp, factor: .flow, increase: true, current: 100))
        XCTAssertFalse(Panel.isRuntimeFactorPending(nil, factor: .speed, increase: true, current: 100))

        let raise = ControlCommand.Kind.transientZOffset(targetMm: 0.05, deltaMm: 0.05)
        XCTAssertTrue(Panel.isBabystepPending(raise, raise: true))
        XCTAssertFalse(Panel.isBabystepPending(raise, raise: false))
        XCTAssertFalse(Panel.isBabystepPending(speedUp, raise: true))

    }

    func testCameraForegroundTrueOnlyWhenSceneActiveAndStatusSelected() {
        XCTAssertTrue(PrinterDetailCameraLifecycleMapping.isForeground(
            scenePhase: .active, selectedPanel: .status
        ))
    }

    func testCameraNotForegroundWhenControlsSelectedEvenIfSceneActive() {
        // The exact regression this mapping fixes: native `TabView` paging
        // keeps Overview mounted alongside Controls for swipe animation, so
        // `scenePhase == .active` alone is not sufficient once Controls is
        // the page actually on screen.
        XCTAssertFalse(PrinterDetailCameraLifecycleMapping.isForeground(
            scenePhase: .active, selectedPanel: .control
        ))
        XCTAssertFalse(PrinterDetailCameraLifecycleMapping.isForeground(
            scenePhase: .active, selectedPanel: .filament
        ))
        XCTAssertFalse(PrinterDetailCameraLifecycleMapping.isForeground(
            scenePhase: .active, selectedPanel: .queue
        ))
    }

    func testCameraNotForegroundWhenSceneInactiveOrBackgroundedEvenOnStatusPage() {
        XCTAssertFalse(PrinterDetailCameraLifecycleMapping.isForeground(
            scenePhase: .inactive, selectedPanel: .status
        ))
        XCTAssertFalse(PrinterDetailCameraLifecycleMapping.isForeground(
            scenePhase: .background, selectedPanel: .status
        ))
    }


    // MARK: - #3514 round 3 helpers

    func testTransitionalStateLabelOnlyShowsWhileStarting() {
        XCTAssertEqual(PrinterInstrumentPanelControls.transitionalStateLabel(isPrinting: false, isLocked: true), "Starting…")
        XCTAssertNil(PrinterInstrumentPanelControls.transitionalStateLabel(isPrinting: true, isLocked: true))
        XCTAssertNil(PrinterInstrumentPanelControls.transitionalStateLabel(isPrinting: false, isLocked: false))
    }

    func testMjpegFrameSizeParsesOnlyPositiveFinitePairs() {
        XCTAssertEqual(MJPEGStreamView.frameSize(from: [NSNumber(value: 640), NSNumber(value: 480)]), CGSize(width: 640, height: 480))
        XCTAssertNil(MJPEGStreamView.frameSize(from: [NSNumber(value: 0), NSNumber(value: 480)]))
        XCTAssertNil(MJPEGStreamView.frameSize(from: [NSNumber(value: 640)]))
        XCTAssertNil(MJPEGStreamView.frameSize(from: "640x480"))
    }

    func testMjpegAspectUsesReportedFrameAndSwapsOnQuarterTurn() {
        let frame = CGSize(width: 640, height: 480)
        XCTAssertEqual(MJPEGStreamContainer.aspectRatio(rotation: 0, frameSize: frame), 640.0 / 480.0, accuracy: 0.001)
        XCTAssertEqual(MJPEGStreamContainer.aspectRatio(rotation: 90, frameSize: frame), 480.0 / 640.0, accuracy: 0.001)
        XCTAssertEqual(MJPEGStreamContainer.aspectRatio(rotation: 0), 16.0 / 9.0, accuracy: 0.001)
    }

    func testSurfaceColorReadsOpaqueCornerAndIgnoresTransparency() {
        func image(_ color: UIColor) -> UIImage {
            let format = UIGraphicsImageRendererFormat()
            format.scale = 1
            format.opaque = false
            return UIGraphicsImageRenderer(size: CGSize(width: 4, height: 4), format: format).image { context in
                color.setFill()
                context.fill(CGRect(x: 0, y: 0, width: 4, height: 4))
            }
        }
        let opaque = PrinterDetailCameraLayout.surfaceColor(of: image(UIColor(red: 1, green: 0, blue: 0, alpha: 1)))
        var red: CGFloat = 0, green: CGFloat = 0, blue: CGFloat = 0, alpha: CGFloat = 0
        XCTAssertNotNil(opaque)
        opaque?.getRed(&red, green: &green, blue: &blue, alpha: &alpha)
        XCTAssertEqual(red, 1, accuracy: 0.02)
        XCTAssertEqual(green, 0, accuracy: 0.02)
        XCTAssertEqual(alpha, 1, accuracy: 0.001)
        XCTAssertNil(PrinterDetailCameraLayout.surfaceColor(of: image(.clear)))
    }
}
