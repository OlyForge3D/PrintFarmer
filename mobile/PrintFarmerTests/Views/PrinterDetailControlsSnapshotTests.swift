import XCTest
import SwiftUI
@testable import PrintFarmer

@MainActor
private struct PrinterDetailPanelReentryHarness: View {
    @State private var selection: PrinterDetailPanel = .control
    @State private var isDetailPresented = true
    let printer: Printer

    private var controlPage: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                ForEach(1...12, id: \.self) { row in
                    Text("Control page row \(row)")
                        .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
                }
            }
            .padding(16)
        }
    }

    var body: some View {
        VStack(spacing: 0) {
            ControlActionButton(
                title: isDetailPresented ? "Close detail" : "Reopen detail",
                identifier: "printer.detail.test.reentry",
                compact: true
            ) {
                isDetailPresented.toggle()
            }

            if isDetailPresented {
                PrinterDetailPanelsHost(
                    selection: $selection, controlsAvailable: true, printer: printer,
                    status: { Color.clear }, control: { controlPage },
                    filament: { Color.clear }, queue: { Color.clear }
                )
            }
        }
    }
}

/// Drives the panels host's own height so a test can collapse the pager
/// directly, independent of whichever inset shrinks it in production (#4162).
@MainActor
private final class PagerHeightProbe: ObservableObject {
    @Published var height: CGFloat = 400
    var selection: PrinterDetailPanel = .control
}

private struct PagerHeightHarness: View {
    @ObservedObject var probe: PagerHeightProbe
    @State private var selection: PrinterDetailPanel = .control
    let printer: Printer

    var body: some View {
        VStack(spacing: 0) {
            PrinterDetailPanelsHost(
                selection: $selection, controlsAvailable: true, printer: printer,
                status: { Text("Status body") }, control: { Text("Control body") },
                filament: { Text("Filament body") }, queue: { Text("Queue body") }
            )
            .frame(height: probe.height)
            Spacer(minLength: 0)
        }
        .onChange(of: selection, initial: true) { _, newValue in probe.selection = newValue }
    }
}

/// Mirrors `PrinterDetailView`'s shell around the panels host (#4162): the
/// Farm / Open in web header as a top safe-area inset (`detailHeader`) and, on
/// Control, the pinned Emergency Stop bar as a bottom inset (the
/// `safeAreaInset(edge: .bottom)` in `printerContent`), below a 20pt status-bar
/// inset as on 320x568 and 375x667 phones. Keep these in step with
/// `PrinterDetailView`. Toggling `isDetailPresented` re-enters the host with its
/// retained selection.
@MainActor
private final class PrinterDetailShellProbe: ObservableObject {
    @Published var isDetailPresented = true
    /// The production Emergency Stop bar's window frame while it is mounted.
    var emergencyStopBarFrame: CGRect?
    var webLinkFrame: CGRect?
}

@MainActor
private struct PrinterDetailShellHarness: View {
    @State var selection: PrinterDetailPanel
    let printer: Printer
    let showsWebLink: Bool
    @ObservedObject var probe: PrinterDetailShellProbe

    private var page: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                ForEach(1...12, id: \.self) { row in
                    Text("Detail page row \(row)")
                        .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
                }
            }
            .padding(16)
        }
    }

    private var detailHeader: some View {
        // Same controls, styles and spacing as `PrinterDetailView.detailHeader`.
        HStack(spacing: 12) {
            Button {} label: {
                Text("‹ Farm")
                    .font(.body.weight(.medium))
                    .foregroundStyle(Color.pfTextPrimary)
                    .fixedSize(horizontal: false, vertical: true)
                    .frame(minHeight: 44)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)

            Spacer(minLength: 0)

            if showsWebLink {
                Button {} label: {
                    PrinterDetailWebLinkLabel()
                }
                .buttonStyle(.plain)
                .accessibilityLabel("Open in web")
                .onGeometryChange(for: CGRect.self) { $0.frame(in: .global) } action: {
                    probe.webLinkFrame = $0
                }
            }
        }
        .padding(.horizontal, 16)
        .frame(minHeight: 48)
        .background(Color.pfBackground)
    }

    var body: some View {
        VStack(spacing: 0) {
            if probe.isDetailPresented {
                PrinterDetailPanelsHost(
                    selection: $selection, controlsAvailable: true, printer: printer,
                    status: { page }, control: { page }, filament: { page }, queue: { page }
                )
                .safeAreaInset(edge: .bottom, spacing: 0) {
                    if selection == .control {
                        // Same bar and outer padding as `emergencyStopActionBar(for:fillsWidth: true)`.
                        VStack(alignment: .center, spacing: 4) {
                            PrinterRunActionBar(
                                presentation: PrinterRunActionPresentation(descriptors: [.init(kind: .emergencyStop)]),
                                emergencyStopFillsAvailableWidth: true,
                                onSelect: { _ in }
                            )
                        }
                        .frame(maxWidth: .infinity, alignment: .center)
                        .padding(.horizontal)
                        .padding(.vertical, 6)
                        .onGeometryChange(for: CGRect.self) { $0.frame(in: .global) } action: {
                            probe.emergencyStopBarFrame = $0
                        }
                        .onDisappear { probe.emergencyStopBarFrame = nil }
                    }
                }
            } else {
                Color.clear
            }
        }
        .safeAreaInset(edge: .top, spacing: 0) { detailHeader }
        .safeAreaPadding(.top, 20)
    }
}

@MainActor
final class PrinterCardSnapshotTests: XCTestCase {
    func testCardSnapshotsAdaptToPhoneTabletAppearanceAndLargestType() throws {
        let printer = try TestData.decodePrinter()
        for width: CGFloat in [320, 390, 340] {
            for scheme in [ColorScheme.light, .dark] {
                for size in [DynamicTypeSize.large, .accessibility5] {
                    let card = PrinterCardView(
                        printer: printer, attentionCount: 3,
                        failureReason: "Obico detected a possible spaghetti failure. Review the print."
                    )
                    .environment(\.colorScheme, scheme)
                    .environment(\.dynamicTypeSize, size)
                    .frame(width: width)
                    .fixedSize(horizontal: false, vertical: true)
                    let host = UIHostingController(rootView: card)
                    host.safeAreaRegions = []
                    let fitting = host.sizeThatFits(in: CGSize(width: width, height: 2000))
                    XCTAssertGreaterThan(fitting.height, 60)
                    XCTAssertLessThan(fitting.height, 1800)
                    XCTAssertEqual(fitting.width, width, accuracy: 1)
                    host.view.frame = CGRect(origin: .zero, size: fitting)
                    host.view.backgroundColor = .clear
                    let window = UIWindow(frame: host.view.frame)
                    window.rootViewController = host
                    window.isHidden = false
                    host.view.layoutIfNeeded()
                    let renderer = UIGraphicsImageRenderer(size: fitting)
                    let image = renderer.image { _ in
                        host.view.drawHierarchy(in: host.view.bounds, afterScreenUpdates: true)
                    }
                    let attachment = XCTAttachment(image: image)
                    attachment.name = "review-only-production-PrinterCardView-mock-\(Int(width))-\(scheme)-\(size)-\(UIDevice.current.userInterfaceIdiom)"
                    attachment.lifetime = .keepAlways
                    add(attachment)
                    window.isHidden = true
                }
            }
        }
    }

    func testCombinedVoiceOverIncludesJobProgressETAAndFailureWithoutRemovedBadges() throws {
        let printer = try TestData.decodePrinter()
        let presentation = PrinterCardPresentation(
            printer: printer, isPendingReady: false, attentionCount: 2,
            failureReason: "Spaghetti detected", eta: .remaining(8100)
        )
        XCTAssertEqual(presentation.stateLabel, "Failure suspected")
        XCTAssertTrue(presentation.accessibilityLabel.contains("benchy.gcode"))
        XCTAssertTrue(presentation.accessibilityLabel.contains("46% complete"))
        XCTAssertTrue(presentation.accessibilityLabel.contains("2h 15m left"))
        XCTAssertTrue(presentation.accessibilityLabel.contains("Done"))
        XCTAssertTrue(presentation.accessibilityLabel.contains("2 attention items"))
        XCTAssertTrue(presentation.accessibilityLabel.contains("Failure suspected: Spaghetti detected"))
        XCTAssertFalse(presentation.accessibilityLabel.contains("homed"))
        XCTAssertFalse(presentation.accessibilityLabel.contains("coverage"))
    }

    func testUnknownPausedOfflineAndPendingReadyStatesStayHonest() throws {
        var printer = try TestData.decodePrinter()
        func presentation(_ seconds: Double?) -> PrinterCardPresentation {
            PrinterCardPresentation(printer: printer, isPendingReady: false,
                                    attentionCount: nil, failureReason: nil, eta: seconds.map(PrinterCardETA.remaining) ?? .unavailable)
        }
        XCTAssertEqual(presentation(nil).etaLabel, "ETA unavailable")
        XCTAssertEqual(presentation(.nan).etaLabel, "ETA unavailable")
        XCTAssertEqual(presentation(-1).etaLabel, "ETA unavailable")
        printer.state = "paused"
        XCTAssertEqual(presentation(60).etaLabel, "1m left · Paused")
        printer.isOnline = false
        XCTAssertEqual(presentation(60).stateLabel, "Offline")
        XCTAssertEqual(presentation(60).jobLabel, "Offline")
        XCTAssertFalse(presentation(60).isActiveJob)
        printer.isOnline = true
        printer.state = "idle"
        XCTAssertEqual(presentation(nil).jobLabel, "Ready to seed")
        let maintenanceJSON = TestJSON.printerMinimal
            .replacingOccurrences(of: "\"inMaintenance\": false", with: "\"inMaintenance\": true")
            .replacingOccurrences(of: "\"isOnline\": false", with: "\"isOnline\": true")
        let maintenance = PrinterCardPresentation(
            printer: try TestData.decodePrinter(from: maintenanceJSON), isPendingReady: false,
            attentionCount: nil, failureReason: nil, eta: .unavailable)
        XCTAssertEqual(maintenance.jobLabel, "In maintenance")
        printer.isOnline = false
        let offlineBed = PrinterCardPresentation(printer: printer, isPendingReady: true,
                                                attentionCount: 1, failureReason: nil, eta: .unavailable)
        XCTAssertEqual(offlineBed.stateLabel, "Offline")
        XCTAssertEqual(offlineBed.jobLabel, "Offline")
        XCTAssertFalse(offlineBed.accessibilityLabel.contains("Ready to harvest"))
        XCTAssertFalse(offlineBed.accessibilityLabel.contains("Bed clear"))
        printer.isOnline = true
        let bed = PrinterCardPresentation(printer: printer, isPendingReady: true,
                                         attentionCount: 1, failureReason: nil, eta: .unavailable)
        XCTAssertEqual(bed.stateLabel, "Bed clear?")
        XCTAssertEqual(bed.jobLabel, "Ready to harvest")
    }

    func testOnlineErrorWithoutJobContextNeverReadsReadyToSeed() throws {
        var printer = try TestData.decodePrinter()
        printer.isOnline = true
        printer.state = "error"
        printer.jobName = nil
        printer.fileName = nil
        for reason in [nil, "Spaghetti detected"] as [String?] {
            let card = PrinterCardPresentation(printer: printer, isPendingReady: false, attentionCount: nil,
                                               failureReason: reason, eta: .unavailable)
            XCTAssertEqual(card.jobLabel, "Error")
            XCTAssertFalse(card.accessibilityLabel.contains("Ready to seed"))
        }
    }

    func testMaintenanceUnknownAndCompletedStatePrecedence() throws {
        func card(state: String, inMaintenance: Bool) throws -> PrinterCardPresentation {
            let json = TestJSON.printerMinimal
                .replacingOccurrences(of: "\"inMaintenance\": false", with: "\"inMaintenance\": \(inMaintenance)")
                .replacingOccurrences(of: "\"isOnline\": false", with: "\"isOnline\": true")
            var printer = try TestData.decodePrinter(from: json)
            printer.state = state
            printer.jobName = "part.gcode"
            return PrinterCardPresentation(printer: printer, isPendingReady: false, attentionCount: nil,
                                           failureReason: nil, eta: .unavailable)
        }
        let errorMaintenance = try card(state: "error", inMaintenance: true)
        XCTAssertEqual(errorMaintenance.stateLabel, "Maintenance")
        XCTAssertEqual(errorMaintenance.jobLabel, "In maintenance")
        let pausedMaintenance = try card(state: "paused", inMaintenance: true)
        XCTAssertEqual(pausedMaintenance.stateLabel, "Maintenance")
        XCTAssertEqual(pausedMaintenance.jobLabel, "part.gcode")
        let unknown = try card(state: "calibrating", inMaintenance: false)
        XCTAssertEqual(unknown.stateLabel, "Calibrating")
        XCTAssertEqual(unknown.jobLabel, "Ready to seed")
        let completed = try card(state: "completed", inMaintenance: false)
        XCTAssertEqual(completed.stateLabel, "Completed")
        XCTAssertEqual(completed.jobLabel, "Ready to seed")
    }

    func testMissingTemperaturesReadAsNotReportedInVoiceOver() throws {
        var printer = try TestData.decodePrinter()
        printer.hotendTemp = nil
        printer.bedTemp = nil
        let label = PrinterCardPresentation(printer: printer, isPendingReady: false, attentionCount: nil,
                                            failureReason: nil, eta: .unavailable).accessibilityLabel
        XCTAssertTrue(label.contains("Nozzle not reported"))
        XCTAssertTrue(label.contains("Bed not reported"))
        XCTAssertFalse(label.contains("Nozzle unavailable"))
        XCTAssertFalse(label.contains("Bed unavailable"))
    }

    func testPendingReadyCardDoesNotPresentCompletedJobAsActiveProgress() throws {
        var printer = try TestData.decodePrinter()
        printer.state = "printing"
        printer.progress = 0.23
        printer.jobName = "clip_holder_x4.gcode"

        let presentation = PrinterCardPresentation(
            printer: printer,
            isPendingReady: true,
            attentionCount: 1,
            failureReason: nil,
            eta: .remaining(1_320)
        )

        XCTAssertEqual(presentation.stateLabel, "Bed clear?")
        XCTAssertFalse(presentation.canShowJobETA)
        XCTAssertFalse(presentation.showsJobProgress)
        XCTAssertFalse(presentation.accessibilityLabel.contains("% complete"))
        XCTAssertFalse(presentation.accessibilityLabel.contains("ETA unavailable"))
        XCTAssertEqual(presentation.jobLabel, "Ready to harvest")
    }

    func testFailureCardRetainsKnownJobProgressAndOnlyShowsServerReportedETA() throws {
        var printer = try TestData.decodePrinter()
        printer.state = "error"
        printer.progress = 0.22
        printer.jobName = "gear_set_v3.gcode"
        printer.fileName = "gear_set_v3.gcode"
        let failure = "The printer reported a failed job."

        let withETA = PrinterCardPresentation(
            printer: printer,
            isPendingReady: false,
            attentionCount: 1,
            failureReason: failure,
            eta: .remaining(9_660)
        )
        XCTAssertFalse(withETA.isActiveJob)
        XCTAssertTrue(withETA.showsJobProgress)
        XCTAssertTrue(withETA.canShowJobETA)
        XCTAssertEqual(withETA.stateLabel, "Failure suspected")
        XCTAssertEqual(withETA.jobLabel, "gear_set_v3.gcode")
        XCTAssertTrue(withETA.etaLabel.contains("2h 41m left"))
        XCTAssertTrue(withETA.etaLabel.contains("Done"))
        XCTAssertTrue(withETA.accessibilityLabel.contains("22% progress at failure"))

        let withoutETA = PrinterCardPresentation(
            printer: printer,
            isPendingReady: false,
            attentionCount: 1,
            failureReason: failure,
            eta: .unavailable
        )
        XCTAssertEqual(withoutETA.etaLabel, "ETA unavailable")
        XCTAssertTrue(withoutETA.accessibilityLabel.contains("ETA unavailable"))
    }

    func testLoadingETAIsNotPresentedAsUnavailable() throws {
        var printer = try TestData.decodePrinter()
        printer.state = "printing"
        printer.progress = 0.47
        printer.jobName = "clip_holder_x4.gcode"
        func card(_ eta: PrinterCardETA, pendingReady: Bool = false) -> PrinterCardPresentation {
            PrinterCardPresentation(printer: printer, isPendingReady: pendingReady, attentionCount: nil,
                                    failureReason: nil, eta: eta)
        }

        let loading = card(.loading)
        XCTAssertEqual(loading.etaLabel, "Loading ETA…")
        XCTAssertTrue(loading.accessibilityLabel.contains("47% complete, Loading ETA,"))
        XCTAssertFalse(loading.accessibilityLabel.contains("…"))
        XCTAssertFalse(loading.accessibilityLabel.contains("ETA unavailable"))

        XCTAssertEqual(card(.unavailable).etaLabel, "ETA unavailable")
        XCTAssertTrue(card(.unavailable).accessibilityLabel.contains("ETA unavailable"))
        XCTAssertEqual(card(.remaining(.infinity)).etaLabel, "ETA unavailable")
        XCTAssertTrue(card(.remaining(1_320)).accessibilityLabel.contains("22m left"))

        let harvest = card(.loading, pendingReady: true)
        XCTAssertFalse(harvest.canShowJobETA)
        XCTAssertFalse(harvest.accessibilityLabel.contains("ETA"))
    }

    private func printingRequest(service: MockPrinterService?) -> PrinterCardRequestID {
        PrinterCardRequestID(
            printerID: TestData.testUUID, path: nil,
            jobName: "benchy", state: "printing", isFailureSuspected: false,
            serviceID: service.map { ObjectIdentifier($0) }
        )
    }

    private nonisolated static func status(
        _ id: UUID, jobName: String = "benchy", secondsLeft: Double? = 120
    ) -> PrinterStatusDetail {
        PrinterStatusDetail(
            id: id, isOnline: true, state: "printing", progress: 0.5,
            jobName: jobName, thumbnailUrl: nil,
            cameraStreamUrl: nil, cameraSnapshotUrl: nil,
            x: nil, y: nil, z: nil, hotendTemp: nil, bedTemp: nil,
            hotendTarget: nil, bedTarget: nil, spoolInfo: nil, mmuStatus: nil,
            printTimeLeftSeconds: secondsLeft
        )
    }

    /// Loads until the first status response settles, then stops polling.
    private func settledETA(
        _ request: PrinterCardRequestID, service: MockPrinterService?
    ) async -> PrinterCardETA {
        let model = PrinterCardMediaModel()
        let load = Task { await model.load(request: request, service: service) }
        defer { load.cancel() }
        let deadline = Date().addingTimeInterval(2)
        while model.eta == .loading, Date() < deadline {
            try? await Task.sleep(for: .milliseconds(10))
        }
        return model.eta(for: request)
    }

    func testCardETAIsLoadingUntilItsFirstStatusResponse() async {
        let service = MockPrinterService()
        let barrier = AsyncBarrier()
        defer { barrier.close() }
        service.statusHandler = { id in
            await barrier.arriveAndWait()
            return PrinterCardSnapshotTests.status(id)
        }
        let request = printingRequest(service: service)
        let model = PrinterCardMediaModel()
        XCTAssertEqual(model.eta(for: request), .loading)

        let load = Task { await model.load(request: request, service: service) }
        defer { load.cancel() }
        await barrier.waitUntilArrived()
        XCTAssertEqual(model.eta(for: request), .loading)

        let published = expectation(description: "ETA published")
        withObservationTracking { _ = model.eta } onChange: { published.fulfill() }
        barrier.release()
        await fulfillment(of: [published], timeout: 2)
        XCTAssertEqual(model.eta(for: request), .remaining(120))
    }

    func testSettledCardETAIsUnavailableWhenStatusCannotSupplyOne() async {
        let missing = MockPrinterService()
        missing.statusHandler = { id in PrinterCardSnapshotTests.status(id, secondsLeft: nil) }
        let missingETA = await settledETA(printingRequest(service: missing), service: missing)
        XCTAssertEqual(missingETA, .unavailable)

        let otherJob = MockPrinterService()
        otherJob.statusHandler = { id in PrinterCardSnapshotTests.status(id, jobName: "replacement") }
        let mismatchETA = await settledETA(printingRequest(service: otherJob), service: otherJob)
        XCTAssertEqual(mismatchETA, .unavailable)

        let failing = MockPrinterService()
        failing.statusHandler = { _ in throw NetworkError.notFound }
        let failedETA = await settledETA(printingRequest(service: failing), service: failing)
        XCTAssertEqual(failedETA, .unavailable)

        let noServiceETA = await settledETA(printingRequest(service: nil), service: nil)
        XCTAssertEqual(noServiceETA, .unavailable)

        let idle = MockPrinterService()
        let idleRequest = PrinterCardRequestID(
            printerID: TestData.testUUID, path: nil, jobName: nil, state: "idle",
            isFailureSuspected: false, serviceID: ObjectIdentifier(idle)
        )
        let idleETA = await settledETA(idleRequest, service: idle)
        XCTAssertEqual(idleETA, .unavailable)
        XCTAssertTrue(idle.statusRequestedIDs.isEmpty)
    }

    func testSuspendedCardForgetsStaleETAAndRejectsLateResponses() async {
        let service = MockPrinterService()
        let request = printingRequest(service: service)
        let model = PrinterCardMediaModel()
        await seedRenderedETA(model: model, request: request, service: service)
        model.suspendETA()
        XCTAssertEqual(model.eta(for: request), .loading, "An off-screen card must not keep a stale ETA")

        let barrier = AsyncBarrier()
        defer { barrier.close() }
        service.statusHandler = { id in
            await barrier.arriveAndWait()
            return PrinterCardSnapshotTests.status(id, secondsLeft: 60)
        }
        let poll = Task { await model.load(request: request, service: service) }
        await barrier.waitUntilArrived()
        model.suspendETA()
        XCTAssertEqual(model.eta(for: request), .loading)

        barrier.release()
        await poll.value
        XCTAssertEqual(model.eta(for: request), .loading, "A response after suspension must not publish")
    }

    func testLateThumbnailFromOldRevisionCannotReplaceNewCard() async throws {
        let service = MockPrinterService()
        let barrier = AsyncBarrier()
        defer { barrier.close() }
        let image = UIGraphicsImageRenderer(size: CGSize(width: 2, height: 2)).image { context in
            UIColor.red.setFill()
            context.fill(CGRect(x: 0, y: 0, width: 2, height: 2))
        }
        let data = try XCTUnwrap(image.pngData())
        service.thumbnailHandler = { _, _ in await barrier.arriveAndWait(); return data }
        let model = PrinterCardMediaModel()
        let old = PrinterCardRequestID(printerID: TestData.testUUID, path: "/old",
                                       jobName: "old", state: "printing", isFailureSuspected: false,
                                       serviceID: ObjectIdentifier(service))
        let task = Task { await model.load(request: old, service: service) }
        await barrier.waitUntilArrived()
        let new = PrinterCardRequestID(printerID: TestData.testUUID, path: nil,
                                       jobName: nil, state: "idle", isFailureSuspected: false,
                                       serviceID: ObjectIdentifier(service))
        await model.load(request: new, service: service)
        barrier.release()
        await task.value
        XCTAssertEqual(model.request, new)
        XCTAssertNil(model.image)
        XCTAssertNil(model.printTimeLeftSeconds)
        model.cancel()
        XCTAssertEqual(model.request, new)
    }

    private func seedRenderedETA(
        model: PrinterCardMediaModel, request: PrinterCardRequestID, service: MockPrinterService
    ) async {
        let statusBarrier = AsyncBarrier()
        defer { statusBarrier.close() }
        service.statusHandler = { id in
            await statusBarrier.arriveAndWait()
            return PrinterStatusDetail(
                id: id, isOnline: true, state: request.state, progress: 0.5,
                jobName: request.jobName, thumbnailUrl: nil,
                cameraStreamUrl: nil, cameraSnapshotUrl: nil,
                x: nil, y: nil, z: nil, hotendTemp: nil, bedTemp: nil,
                hotendTarget: nil, bedTarget: nil, spoolInfo: nil, mmuStatus: nil,
                printTimeLeftSeconds: 120
            )
        }
        let load = Task { await model.load(request: request, service: service) }
        defer { load.cancel() }
        await statusBarrier.waitUntilArrived()
        let published = expectation(description: "Non-nil ETA published")
        withObservationTracking {
            _ = model.printTimeLeftSeconds
        } onChange: {
            published.fulfill()
        }
        statusBarrier.release()
        await fulfillment(of: [published], timeout: 2)
        load.cancel()
        await load.value
        XCTAssertEqual(model.printTimeLeftSeconds, 120)
    }

    func testDisappearanceCancellationDoesNotInvalidateRenderedCardMedia() async throws {
        let service = MockPrinterService()
        let image = UIGraphicsImageRenderer(size: CGSize(width: 2, height: 2)).image { context in
            UIColor.red.setFill()
            context.fill(CGRect(x: 0, y: 0, width: 2, height: 2))
        }
        let data = try XCTUnwrap(image.pngData())
        service.thumbnailHandler = { _, _ in data }
        let request = PrinterCardRequestID(
            printerID: TestData.testUUID, path: "/current",
            jobName: "benchy", state: "printing", isFailureSuspected: false,
            serviceID: ObjectIdentifier(service)
        )
        let model = PrinterCardMediaModel()
        await seedRenderedETA(model: model, request: request, service: service)
        let renderedImage = try XCTUnwrap(model.image)
        withObservationTracking {
            _ = model.request
            _ = model.image
            _ = model.printTimeLeftSeconds
        } onChange: {
            XCTFail("Disappearance cancellation must not invalidate a placed lazy row")
        }

        model.cancel()

        XCTAssertEqual(model.request, request)
        XCTAssertTrue(model.image === renderedImage)
        XCTAssertEqual(model.printTimeLeftSeconds, 120)
        XCTAssertEqual(model.printTimeLeftSeconds(for: request), 120)
    }

    func testDisappearanceCancellationRejectsLateThumbnailAndETA() async throws {
        let service = MockPrinterService()
        let thumbnailBarrier = AsyncBarrier()
        let statusBarrier = AsyncBarrier()
        defer {
            thumbnailBarrier.close()
            statusBarrier.close()
        }
        let image = UIGraphicsImageRenderer(size: CGSize(width: 2, height: 2)).image { context in
            UIColor.green.setFill()
            context.fill(CGRect(x: 0, y: 0, width: 2, height: 2))
        }
        let data = try XCTUnwrap(image.pngData())
        service.thumbnailHandler = { _, _ in
            await thumbnailBarrier.arriveAndWait()
            return data
        }
        service.statusHandler = { id in
            await statusBarrier.arriveAndWait()
            return PrinterStatusDetail(
                id: id, isOnline: true, state: "printing", progress: 0.5,
                jobName: "benchy", thumbnailUrl: nil,
                cameraStreamUrl: nil, cameraSnapshotUrl: nil,
                x: nil, y: nil, z: nil, hotendTemp: nil, bedTemp: nil,
                hotendTarget: nil, bedTarget: nil, spoolInfo: nil, mmuStatus: nil,
                printTimeLeftSeconds: 120
            )
        }
        let request = PrinterCardRequestID(
            printerID: TestData.testUUID, path: "/current",
            jobName: "benchy", state: "printing", isFailureSuspected: false,
            serviceID: ObjectIdentifier(service)
        )
        let model = PrinterCardMediaModel()
        let load = Task { await model.load(request: request, service: service) }
        await thumbnailBarrier.waitUntilArrived()
        await statusBarrier.waitUntilArrived()

        model.cancel()
        thumbnailBarrier.release()
        statusBarrier.release()
        await load.value

        XCTAssertEqual(model.request, request)
        XCTAssertNil(model.image)
        XCTAssertNil(model.printTimeLeftSeconds)
    }

    func testNewLoadClearsCancelledMediaBeforeReplacementResponse() async throws {
        let service = MockPrinterService()
        let image = UIGraphicsImageRenderer(size: CGSize(width: 2, height: 2)).image { context in
            UIColor.green.setFill()
            context.fill(CGRect(x: 0, y: 0, width: 2, height: 2))
        }
        let data = try XCTUnwrap(image.pngData())
        service.thumbnailHandler = { _, _ in data }
        let model = PrinterCardMediaModel()
        let request = PrinterCardRequestID(
            printerID: TestData.testUUID, path: "/current",
            jobName: "benchy", state: "printing", isFailureSuspected: false,
            serviceID: ObjectIdentifier(service)
        )
        await seedRenderedETA(model: model, request: request, service: service)
        XCTAssertNotNil(model.image)
        XCTAssertEqual(model.printTimeLeftSeconds, 120)
        model.cancel()

        let thumbnailBarrier = AsyncBarrier()
        let statusBarrier = AsyncBarrier()
        defer {
            thumbnailBarrier.close()
            statusBarrier.close()
        }
        service.thumbnailHandler = { _, _ in
            await thumbnailBarrier.arriveAndWait()
            return data
        }
        service.statusHandler = { id in
            await statusBarrier.arriveAndWait()
            return PrinterStatusDetail(
                id: id, isOnline: true, state: "printing", progress: 0.5,
                jobName: "replacement", thumbnailUrl: nil,
                cameraStreamUrl: nil, cameraSnapshotUrl: nil,
                x: nil, y: nil, z: nil, hotendTemp: nil, bedTemp: nil,
                hotendTarget: nil, bedTarget: nil, spoolInfo: nil, mmuStatus: nil,
                printTimeLeftSeconds: 240
            )
        }
        let replacement = PrinterCardRequestID(
            printerID: request.printerID, path: "/replacement",
            jobName: "replacement", state: "printing", isFailureSuspected: false,
            serviceID: ObjectIdentifier(service)
        )
        let load = Task { await model.load(request: replacement, service: service) }
        defer { load.cancel() }
        await thumbnailBarrier.waitUntilArrived()
        await statusBarrier.waitUntilArrived()

        XCTAssertEqual(model.request, replacement)
        XCTAssertNil(model.image, "Old thumbnail must clear before replacement responds")
        XCTAssertNil(model.printTimeLeftSeconds, "Old ETA must clear before replacement responds")

        model.cancel()
        thumbnailBarrier.release()
        statusBarrier.release()
        await load.value

        XCTAssertEqual(model.request, replacement)
        XCTAssertNil(model.image)
        XCTAssertNil(model.printTimeLeftSeconds)
    }

    func testRetainedETAIsOnlyPresentedForCurrentRequest() async {
        let service = MockPrinterService()
        let request = PrinterCardRequestID(
            printerID: TestData.testUUID, path: nil,
            jobName: "benchy", state: "printing", isFailureSuspected: false,
            serviceID: ObjectIdentifier(service)
        )
        let model = PrinterCardMediaModel()
        await seedRenderedETA(model: model, request: request, service: service)
        model.cancel()
        XCTAssertEqual(model.printTimeLeftSeconds(for: request), 120)

        let changedJob = PrinterCardRequestID(
            printerID: request.printerID, path: nil,
            jobName: "replacement", state: request.state, isFailureSuspected: false,
            serviceID: request.serviceID
        )
        let changedService = PrinterCardRequestID(
            printerID: request.printerID, path: nil,
            jobName: request.jobName, state: request.state, isFailureSuspected: false,
            serviceID: nil
        )
        XCTAssertNil(model.printTimeLeftSeconds(for: changedJob))
        XCTAssertNil(model.printTimeLeftSeconds(for: changedService))
        XCTAssertEqual(model.printTimeLeftSeconds, 120, "Qualifying ETA must not mutate retained media")
    }

    func testAuthenticatedThumbnailIsDecodedAndDownsampledForCurrentRevision() async throws {
        let service = MockPrinterService()
        let image = UIGraphicsImageRenderer(size: CGSize(width: 600, height: 600)).image { context in
            UIColor.green.setFill()
            context.fill(CGRect(x: 0, y: 0, width: 600, height: 600))
        }
        let data = try XCTUnwrap(image.pngData())
        service.thumbnailHandler = { _, path in
            XCTAssertEqual(path, "/current-version")
            return data
        }
        let model = PrinterCardMediaModel()
        let request = PrinterCardRequestID(
            printerID: TestData.testUUID, path: "/current-version",
            jobName: "benchy", state: "printing", isFailureSuspected: false,
            serviceID: ObjectIdentifier(service)
        )
        await model.load(request: request, service: service)
        XCTAssertEqual(model.request, request)
        XCTAssertEqual(model.image?.size.width, 180)
        XCTAssertEqual(model.image?.size.height, 180)
    }

    func testThumbnailMissingInvalidAndTransportFailureLeaveNeutralPlaceholder() async throws {
        for error in [NetworkError.notFound, NetworkError.staleServerResponse] {
            let service = MockPrinterService()
            service.thumbnailHandler = { _, _ in throw error }
            let model = PrinterCardMediaModel()
            await model.load(request: .init(printerID: TestData.testUUID, path: "/thumbnail",
                                            jobName: "benchy", state: "printing", isFailureSuspected: false,
                                            serviceID: ObjectIdentifier(service)), service: service)
            XCTAssertNil(model.image)
        }
        let service = MockPrinterService()
        service.thumbnailHandler = { _, _ in Data("not an image".utf8) }
        let model = PrinterCardMediaModel()
        await model.load(request: .init(printerID: TestData.testUUID, path: "/thumbnail",
                                        jobName: "benchy", state: "printing", isFailureSuspected: false,
                                        serviceID: ObjectIdentifier(service)), service: service)
        XCTAssertNil(model.image)
    }
}

/// Legacy setup compatibility assertions, production instrument-panel contracts
/// and review-only captures.
@MainActor
final class PrinterDetailControlsSnapshotTests: XCTestCase {

    // UIKit/SwiftUI rasterization differs between iPhone and iPad test hosts,
    // even with the same layout and an explicit display-scale override.
    private var snapshotName: String? {
        UIDevice.current.userInterfaceIdiom == .pad ? "iPad" : nil
    }

    // Synthetic capability evidence for layout/lifecycle tests, not backend profiles.
    private static let layoutCaps = PrinterBackendCapabilities.allControlsFixture

    private func wireCapabilities(backend: String, operationFields: String) throws -> PrinterBackendCapabilities {
        let data = Data("""
        {
            "printerId": "550e8400-e29b-41d4-a716-446655440000",
            "printerName": "Contract fixture",
            "backend": "\(backend)",
            \(operationFields)
        }
        """.utf8)
        return PrinterBackendCapabilities(wire: try JSONDecoder().decode(PrinterBackendCapabilitiesWireDto.self, from: data))
    }

    // MARK: - Printer fixture (force state to idle so the section renders)

    /// Decodes the canonical printer JSON and overrides live-status fields so
    /// `PrinterControlsAccess.isEntryVisible(for:)` returns `true`.
    private func makePrinter(
        backend: PrinterBackend,
        name: String? = nil,
        isOnline: Bool = true,
        state: String? = "idle"
    ) throws -> Printer {
        // Substitute the backend in the JSON fixture; the `state`/`isOnline`
        // overrides are mutated post-decode because the live-status fields
        // are `var` on `Printer`.
        let backendString: String = {
            switch backend {
            case .moonraker: return "Moonraker"
            case .prusaLink: return "PrusaLink"
            case .octoPrint: return "OctoPrint"
            case .flashForge: return "FlashForge"
            case .sdcp: return "Sdcp"
            case .unknown: return "Unknown"
            }
        }()
        var json = TestJSON.printer.replacingOccurrences(
            of: "\"backend\": \"Moonraker\"",
            with: "\"backend\": \"\(backendString)\""
        )
        if let name {
            json = json.replacingOccurrences(
                of: "\"name\": \"Prusa MK4\"",
                with: "\"name\": \"\(name)\""
            )
        }
        var printer = try TestData.decodePrinter(from: json)
        printer.isOnline = isOnline
        printer.state = state
        return printer
    }

    private func makeService(caps: PrinterBackendCapabilities?) -> MockPrinterService {
        let svc = MockPrinterService()
        svc.capabilitiesToReturn = caps
        svc.detailsToReturn = try? .controlsLimitsFixture(for: TestData.decodePrinter())
        return svc
    }

    // MARK: - Embedded content and standalone ownership

    private func install(_ view: some View) -> (UIWindow, UIHostingController<AnyView>) {
        let controller = UIHostingController(rootView: AnyView(view))
        let window = UIWindow(frame: CGRect(x: 0, y: 0, width: 390, height: 844))
        window.windowScene = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }.first
        window.frame = CGRect(x: 0, y: 0, width: 390, height: 844)
        window.rootViewController = controller
        window.makeKeyAndVisible()
        controller.view.layoutIfNeeded()
        return (window, controller)
    }

    private func settle(_ controller: UIViewController) async throws {
        // Allow SwiftUI's scheduled body/onChange work to reach the hosted UIKit tree.
        try await Task.sleep(for: .milliseconds(100))
        controller.view.setNeedsLayout()
        controller.view.layoutIfNeeded()
    }

    private struct SettleTimeout: Error, CustomStringConvertible {
        let description: String
    }

    /// Settles until `condition` holds or `timeout` elapses. Button actions dispatch
    /// through `Task { await viewModel... }` and then a nested command task, so slower
    /// simulators can need more than one fixed settle before the service observes the
    /// call or the lease releases. A timeout records a failure and throws so the test
    /// stops instead of asserting against the previous command's state. Callers still
    /// assert the exact outcome afterward.
    private func settle(
        _ controller: UIViewController,
        _ description: String = "the expected asynchronous UI outcome",
        timeout: Duration = .seconds(10),
        file: StaticString = #filePath,
        line: UInt = #line,
        until condition: () -> Bool
    ) async throws {
        let deadline = ContinuousClock.now + timeout
        repeat {
            try await settle(controller)
            if condition() { return }
        } while ContinuousClock.now < deadline
        let message = "Timed out after \(timeout) waiting for \(description)"
        XCTFail(message, file: file, line: line)
        throw SettleTimeout(description: message)
    }

    // MARK: - Native control contracts

    private func nativeControls(in view: UIView) -> [UIControl] {
        (view as? UIControl).map { [$0] } ?? view.subviews.flatMap { nativeControls(in: $0) }
    }

    func test_essentialDirectionalButtons_sendCorrectAxesSignsAndExistingRates() async throws {
        let printer = try makePrinter(backend: .octoPrint)
        let service = makeService(caps: Self.layoutCaps)
        let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
        await model.loadCapabilities()
        let (window, controller) = install(PrinterMotionControls(viewModel: model))
        defer { window.isHidden = true }
        try await settle(controller)
        func button(_ id: String) throws -> UIControl {
            try XCTUnwrap(nativeControls(in: controller.view).first { $0.accessibilityIdentifier == id })
        }
        try button("printer.controls.jog.step.10").sendActions(for: .touchUpInside)
        try await settle(controller)
        for axis in ["X", "Y", "Z"] {
            for (direction, sign) in [("negative", -1.0), ("positive", 1.0)] {
                try button("printer.controls.jog.\(axis.lowercased()).\(direction)").sendActions(for: .touchUpInside)
                try await settle(controller) {
                    service.moveCalledWith?.axis == axis && service.moveCalledWith?.distanceMm == sign * 10
                }
                XCTAssertEqual(service.moveCalledWith?.axis, axis)
                XCTAssertEqual(service.moveCalledWith?.distanceMm, sign * 10)
                XCTAssertEqual(
                    service.moveCalledWith?.feedrateMmMin,
                    axis == "Z" ? PrinterControlsViewModel.zFeedrateMmMin : PrinterControlsViewModel.xyFeedrateMmMin
                )
                model.cancelPendingCommand()
                try await settle(controller) { !model.isExecuting }
            }
        }
    }

    func test_essentialSelectorRendersBothFullTitlesForEitherSelectionAtAccessibilitySizes() async throws {
        let printer = try makePrinter(backend: .moonraker)
        for width: CGFloat in [320, 390, 1068] {
            for textSize in [DynamicTypeSize.large, .accessibility3, .accessibility5] {
                for selection in PrinterDetailPanel.allCases {
                    let content = PrinterDetailPanelsHost(
                        selection: .constant(selection), controlsAvailable: true, printer: printer,
                        status: { Color.clear }, control: { Color.clear },
                        filament: { Color.clear }, queue: { Color.clear }
                    )
                    .environment(\.dynamicTypeSize, textSize)
                    .frame(width: width, height: 844)
                    let (window, controller) = install(content)
                    defer { window.isHidden = true }
                    window.frame.size = CGSize(width: width, height: 844)
                    controller.view.frame = window.bounds
                    try await settle(controller)
                    func titleLabels(in view: UIView) -> [UILabel] {
                        guard !view.isHidden, view.alpha > 0 else { return [] }
                        let own = (view as? UILabel).map { [$0] } ?? []
                        return own + view.subviews.flatMap { titleLabels(in: $0) }
                    }
                    let titles = Set(PrinterDetailPanel.allCases.map(\.title))
                    let labels = titleLabels(in: controller.view).filter { titles.contains($0.text ?? "") }
                    XCTAssertEqual(Set(labels.compactMap(\.text)), titles)
                    for label in labels {
                        let font = try XCTUnwrap(label.font)
                        let required = (try XCTUnwrap(label.text) as NSString).size(withAttributes: [.font: font])
                        XCTAssertGreaterThanOrEqual(label.bounds.width + 1, ceil(required.width), label.text ?? "")
                        XCTAssertGreaterThanOrEqual(label.bounds.height + 1, ceil(font.lineHeight), label.text ?? "")
                        // A wide-enough title can still be drawn past the window edge.
                        let frame = label.convert(label.bounds, to: window)
                        XCTAssertTrue(
                            window.bounds.insetBy(dx: -0.5, dy: -0.5).contains(frame),
                            "\(label.text ?? "") at \(frame) leaves the \(Int(width))pt window at \(textSize)"
                        )
                    }
                    for control in nativeControls(in: controller.view) {
                        XCTAssertGreaterThanOrEqual(control.bounds.height, 44)
                        XCTAssertGreaterThanOrEqual(control.bounds.width, 44)
                    }
                    let image = UIGraphicsImageRenderer(bounds: controller.view.bounds).image { _ in
                        XCTAssertTrue(controller.view.drawHierarchy(in: controller.view.bounds, afterScreenUpdates: true))
                    }
                    let attachment = XCTAttachment(image: image)
                    attachment.name = "review-only-production-PrinterDetailPanelsHost-empty-page-fixtures-\(Int(width))-\(textSize)-\(selection.rawValue)"
                    attachment.lifetime = .keepAlways
                    add(attachment)
                }
            }
        }
    }

    func test_essentialHomeGlyphs_keepAccessibleNamesAndDispatchDistinctOperations() async throws {
        for textSize in [DynamicTypeSize.large, .accessibility3] {
            let printer = try makePrinter(backend: .octoPrint)
            let service = makeService(caps: Self.layoutCaps)
            let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
            await model.loadCapabilities()
            let content = PrinterMotionControls(viewModel: model)
                .environment(\.dynamicTypeSize, textSize)
                .frame(width: 390).fixedSize(horizontal: false, vertical: true)
            let (window, controller) = install(content)
            defer { window.isHidden = true }
            window.frame.size = controller.sizeThatFits(in: CGSize(width: 390, height: 10000))
            controller.view.frame = window.bounds
            try await settle(controller)
            let homes = nativeControls(in: controller.view).compactMap { $0 as? UIButton }.filter {
                $0.accessibilityIdentifier?.hasPrefix("printer.controls.home.") == true
            }
            XCTAssertEqual(homes.count, 3)
            for (id, label) in [("all", "Home all axes"), ("xy", "Home XY"), ("z", "Home Z")] {
                let button = try XCTUnwrap(homes.first {
                    $0.accessibilityIdentifier == "printer.controls.home.\(id)"
                })
                // Glyph-only: no title, so the image stays centred (#3514 N09).
                XCTAssertNil(button.configuration?.title)
                XCTAssertNotNil(button.configuration?.image)
                XCTAssertEqual(button.accessibilityLabel, label)
                XCTAssertGreaterThanOrEqual(button.bounds.width, 44)
                XCTAssertGreaterThanOrEqual(button.bounds.height, 48)
                XCTAssertTrue(button.isEnabled)
                button.sendActions(for: .touchUpInside)
                try await settle(controller) {
                    switch id {
                    case "all": service.homeCalledWith != nil
                    case "xy": service.homeXYCalledWith != nil
                    default: service.homeZCalledWith != nil
                    }
                }
                switch id {
                case "all":
                    XCTAssertEqual(service.homeCalledWith?.axes, ["X", "Y", "Z"])
                    XCTAssertNil(service.homeXYCalledWith)
                    XCTAssertNil(service.homeZCalledWith)
                case "xy":
                    XCTAssertEqual(service.homeXYCalledWith, printer.id)
                    XCTAssertNil(service.homeZCalledWith)
                default:
                    XCTAssertEqual(service.homeZCalledWith, printer.id)
                }
                model.cancelPendingCommand()
                try await settle(controller) { !model.isExecuting }
            }
            XCTAssertNil(service.moveCalledWith, "Homing glyphs must never issue a jog")
        }
    }

    func test_essentialHomeGlyphs_preserveIndependentCapabilitiesWithoutRelativeMovement() async throws {
        let printer = try makePrinter(backend: .moonraker)
        let caps = PrinterBackendCapabilities(
            supportsMovement: false, supportsTemperatureControl: true,
            supportsBedTemperature: true, supportsFanControl: false,
            supportsHoming: true, supportedAxes: ["X", "Y", "Z"],
            supportsHomingXY: false, supportsHomingZ: true
        )
        let service = makeService(caps: caps)
        let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
        await model.loadCapabilities()
        let (window, controller) = install(PrinterMotionControls(viewModel: model))
        defer { window.isHidden = true }
        try await settle(controller)
        func button(_ id: String) throws -> UIControl {
            try XCTUnwrap(nativeControls(in: controller.view).first {
                $0.accessibilityIdentifier == "printer.controls.\(id)"
            })
        }
        XCTAssertTrue(try button("home.all").isEnabled)
        XCTAssertFalse(try button("home.xy").isEnabled)
        XCTAssertTrue(try button("home.z").isEnabled)
        for axis in ["x", "y", "z"] {
            for direction in ["negative", "positive"] {
                XCTAssertFalse(try button("jog.\(axis).\(direction)").isEnabled)
            }
        }
        XCTAssertNil(service.homeCalledWith)
        XCTAssertNil(service.homeXYCalledWith)
        XCTAssertNil(service.homeZCalledWith)
        XCTAssertNil(service.moveCalledWith)
    }

    func test_absoluteEditorAcceptsOptionalAxesWithoutVerifiedSafetyPreflight() async throws {
        let printer = try makePrinter(backend: .octoPrint)
        var caps = Self.layoutCaps
        caps.supportsAbsoluteMovement = true
        caps.verifiedSafety = VerifiedSafetyFixtures.discovery()
        let service = makeService(caps: caps)
        service.statusToReturn = VerifiedSafetyFixtures.status(id: printer.id)
        let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
        await model.loadCapabilities()
        let content = JogSubgroup.AbsolutePositionControls(viewModel: model)
            .frame(width: 390).fixedSize(horizontal: false, vertical: true)
        let (window, controller) = install(content)
        defer { window.isHidden = true }
        window.frame.size = controller.sizeThatFits(in: CGSize(width: 390, height: 10000))
        controller.view.frame = window.bounds
        try await settle(controller)
        let controls = nativeControls(in: controller.view)
        let fields = try ["x", "y", "z"].map { axis in
            try XCTUnwrap(controls.first {
                $0.accessibilityIdentifier == "printer.controls.absolute.\(axis)"
            } as? UITextField)
        }

        let move = try XCTUnwrap(controls.first { $0.accessibilityIdentifier == "printer.controls.absolute.move" })
        XCTAssertFalse(move.isEnabled)
        // With optional coordinates allowed, move is enabled when 1, 2, or 3 coordinates are supplied.
        fields[0].text = "10"
        fields[0].sendActions(for: .editingChanged)
        try await settle(controller)
        XCTAssertTrue(move.isEnabled)

        // When all fields are cleared, move is disabled.
        for field in fields {
            field.text = ""
            field.sendActions(for: .editingChanged)
        }
        try await settle(controller)
        XCTAssertFalse(move.isEnabled)
        move.sendActions(for: .touchUpInside)
        try await settle(controller)
        XCTAssertNil(service.moveToCalledWith)
        XCTAssertNil(model.lastError, "Missing coordinates are blocked in the editor before the owner")

        for index in fields.indices {
            fields[index].text = ["0", "-2.5", "10"][index]
            fields[index].sendActions(for: .editingChanged)
        }
        try await settle(controller)
        XCTAssertTrue(move.isEnabled)
        service.capabilitiesToReturn?.verifiedSafety?.operations.absoluteMovement.support = .unknown
        await model.refreshSafetyEvidence()
        try await settle(controller)
        XCTAssertTrue(move.isEnabled, "Unknown safety evidence does not override native absolute-move support")
        service.capabilitiesToReturn = caps
        await model.refreshSafetyEvidence()
        try await settle(controller)
        XCTAssertTrue(move.isEnabled)
        move.sendActions(for: .touchUpInside)
        try await settle(controller, "the absolute move request to reach the service") {
            service.moveToCalledWith != nil
        }
        XCTAssertEqual(service.moveToCalledWith?.x, 0)
        XCTAssertEqual(service.moveToCalledWith?.y, -2.5)
        XCTAssertEqual(service.moveToCalledWith?.z, 10)
        XCTAssertEqual(service.moveToCalledWith?.feedrateMmMin, 600)
    }

    func test_guardedCalibration_supportedFlowHasAccessibleActionsAndRetainedStages() async throws {
        let printer = try makePrinter(backend: .octoPrint)
        var caps = Self.layoutCaps
        caps.supportsAbsoluteMovement = true
        caps.supportsZOffset = true
        caps.supportsZOffsetFirmwareSave = true
        caps.verifiedSafety = VerifiedSafetyFixtures.discovery()
        let service = makeService(caps: caps)
        service.statusToReturn = VerifiedSafetyFixtures.status(id: printer.id)
        service.detailsToReturn = PrinterDetails(
            id: printer.id, name: printer.name, backend: printer.backend,
            rowVersion: "reviewed-native-flow", zOffsetMm: 0.12
        )
        let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
        await model.loadCapabilities()
        let (window, controller) = install(PrinterZOffsetCalibrationControls(viewModel: model))
        defer { window.isHidden = true; model.cancelCalibration() }

        func action(_ suffix: String) throws -> UIControl {
            let button = try XCTUnwrap(nativeControls(in: controller.view).first {
                $0.accessibilityIdentifier == "printer.controls.calibration-\(suffix)"
            })
            XCTAssertTrue(button.isEnabled, suffix)
            XCTAssertGreaterThanOrEqual(button.bounds.height, 44)
            XCTAssertFalse(button.accessibilityLabel?.isEmpty ?? true)
            return button
        }
        func capture(
            _ step: ZOffsetCalibrationStep,
            file: StaticString = #filePath,
            line: UInt = #line,
            alsoUntil extra: () -> Bool = { true }
        ) async throws {
            try await settle(
                controller, "calibration step \(step.rawValue) with no command or review in flight",
                file: file, line: line
            ) {
                model.calibrationStep == step && !model.isExecuting && !model.isReviewingCalibration && extra()
            }
            XCTAssertEqual(model.calibrationStep, step)
            let image = UIGraphicsImageRenderer(bounds: controller.view.bounds).image { _ in
                XCTAssertTrue(controller.view.drawHierarchy(in: controller.view.bounds, afterScreenUpdates: true))
            }
            let attachment = XCTAttachment(image: image)
            attachment.name = "review-only-legacy-PrinterZOffsetCalibrationControls-mock-\(snapshotName ?? "iPhone")-\(step.rawValue)"
            attachment.lifetime = .keepAlways
            add(attachment)
        }

        try await settle(controller)
        try action("start").sendActions(for: .touchUpInside)
        // beginCalibrationHome() requires the stored baseline that startCalibration reads.
        try await capture(.introduction) { model.calibrationOffset != nil }
        model.beginCalibrationHome()
        try await capture(.home)
        try action("home").sendActions(for: .touchUpInside)
        try await settle(controller, "the calibration home request to reach the service") {
            service.homeCalledWith != nil
        }
        XCTAssertNotNil(service.homeCalledWith)
        service.statusToReturn = VerifiedSafetyFixtures.status(id: printer.id)
        await model.refreshSafetyEvidence()
        try await capture(.position)
        try action("position").sendActions(for: .touchUpInside)
        try await settle(controller, "the calibration position request to reach the service") {
            service.moveToCalledWith?.x == 40
        }
        XCTAssertEqual(service.moveToCalledWith?.x, 40)
        service.statusToReturn = VerifiedSafetyFixtures.status(id: printer.id, position: .init(x: 40, y: 30, z: 10))
        await model.refreshSafetyEvidence()
        try await capture(.adjust)
        try action("closer").sendActions(for: .touchUpInside)
        try await settle(controller, "the closer adjustment to reach the service at Z 9.95") {
            service.moveToCalledWith?.z == 9.95
        }
        XCTAssertEqual(service.moveToCalledWith?.z, 9.95)
        service.statusToReturn = VerifiedSafetyFixtures.status(id: printer.id, position: .init(x: 40, y: 30, z: 9.95))
        await model.refreshSafetyEvidence()
        try await settle(controller, "the telemetry-confirmed adjustment to finish before review") {
            model.calibrationStep == .adjust && !model.isExecuting && !model.isReviewingCalibration
        }
        try action("review").sendActions(for: .touchUpInside)
        try await capture(.save)
        try action("save").sendActions(for: .touchUpInside)
        try await capture(.done)
        XCTAssertEqual(service.saveZOffsetCalledWith?.reviewedRowVersion, "reviewed-native-flow")
        XCTAssertEqual(service.saveZOffsetCalledWith?.offsetMm, 0.07)
    }

    func test_guardedCalibration_cancelRemovesInlineFlowWithoutSendingCommands() async throws {
        let printer = try makePrinter(backend: .moonraker)
        let service = makeService(caps: Self.layoutCaps)
        let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
        await model.loadCapabilities()
        let (window, controller) = install(PrinterZOffsetCalibrationControls(viewModel: model))
        defer { window.isHidden = true }
        await model.startCalibration()
        try await settle(controller)
        let cancel = try XCTUnwrap(nativeControls(in: controller.view).first {
            $0.accessibilityIdentifier == "printer.controls.calibration-cancel"
        })
        XCTAssertTrue(cancel.isEnabled)
        XCTAssertGreaterThanOrEqual(cancel.bounds.height, 44)
        cancel.sendActions(for: .touchUpInside)
        try await settle(controller)
        XCTAssertNil(model.calibrationStep)
        XCTAssertNil(service.homeCalledWith)
        XCTAssertNil(service.moveToCalledWith)
        XCTAssertNil(service.saveZOffsetCalledWith)
    }

    // MARK: - Reachable Control tab (no pixel comparisons)

    func test_instrumentPanel_backendProfilesGateNativeHeaterEditors() async throws {
        let profiles: [(PrinterBackend, String, String, Bool)] = [
            (.moonraker, "Moonraker", """
        "supportsRelativeMovement": false, "supportsAbsoluteMovement": false,
        "supportsHoming": true, "supportsHomingXY": true, "supportsHomingZ": true,
        "supportsHotendTemperature": true, "supportsBedTemperature": true,
        "supportsExtrusion": true, "supportsDisableMotors": true, "supportsZOffset": true,
        "supportsTemperatureControlDuringPrint": true, "supportsHeaterShutdown": true,
        "supportedAxes": ["x", "y", "z"]
        """, true),
            (.flashForge, "FlashForge", """
        "supportsZOffset": true, "supportsRelativeMovement": false,
        "supportsHoming": false, "supportsHotendTemperature": false,
        "supportsBedTemperature": false, "supportedAxes": []
        """, false),
            (.sdcp, "Sdcp", """
        "supportsZOffset": true, "supportsRelativeMovement": false,
        "supportsHoming": false, "supportsHotendTemperature": false,
        "supportedAxes": []
        """, false)
        ]
        for (backend, name, fields, supportsHeat) in profiles {
            let printer = try makePrinter(backend: backend)
            let caps = try wireCapabilities(backend: name, operationFields: fields)
            let service = makeService(caps: caps)
            let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
            await model.loadCapabilities()
            let (window, controller) = install(PrinterInstrumentPanelControls(printer: printer, viewModel: model))
            defer { window.isHidden = true; model.deactivate() }
            try await settle(controller)
            XCTAssertNil(nativeControls(in: controller.view).first {
                $0.accessibilityIdentifier == "printer.controls.jog.x.positive"
            }, "\(name) does not advertise relative movement")
            try panelControl("printer.controls.segment.heat", in: controller).sendActions(for: .touchUpInside)
            try await settle(controller)
            for heater in ["hotend", "bed"] {
                let field = try panelControl("printer.controls.\(heater).target", in: controller)
                XCTAssertEqual(field.isEnabled, supportsHeat, "\(name) \(heater)")
                XCTAssertTrue(field.accessibilityLabel?.contains("degrees Celsius") == true)
            }
            attachPanelReview(controller, scenario: "\(name)-idle-heat")
            XCTAssertNil(service.moveCalledWith)
            XCTAssertNil(service.homeCalledWith)
            XCTAssertEqual(service.setTemperaturesCallCount, 0, "Opening Heat must not send targets")
        }
    }

    func test_instrumentPanel_unknownAndUnsupportedMovementStatus_usesDistinctCopy_andCapturesAfterEvidence() async throws {
        for status in ["Unknown", "Unsupported"] {
            let printer = try makePrinter(backend: .prusaLink)
            let caps = try wireCapabilities(
                backend: "PrusaLink",
                operationFields: """
                "supportsRelativeMovement": false, "supportsAbsoluteMovement": false,
                "supportsHoming": false, "supportedAxes": [],
                "movementSupportStatus": "\(status)"
                """
            )
            let service = makeService(caps: caps)
            let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
            await model.loadCapabilities()
            let (window, controller) = install(PrinterInstrumentPanelControls(printer: printer, viewModel: model))
            defer { window.isHidden = true; model.deactivate() }
            try await settle(controller)

            XCTAssertFalse(caps.supportsMovement)
            let visibleText = VisibleText.collect(in: controller.view).joined(separator: "\n")
            let expected = status == "Unknown"
                ? "PrintFarmer could not confirm remote Home and jog support. Check the printer connection and credentials. Use the printer's physical controls while remote motion is unavailable."
                : "Remote Home and jog controls are not supported by this printer's API. Use the printer's physical controls."
            let other = status == "Unknown"
                ? "Remote Home and jog controls are not supported by this printer's API. Use the printer's physical controls."
                : "PrintFarmer could not confirm remote Home and jog support. Check the printer connection and credentials. Use the printer's physical controls while remote motion is unavailable."
            XCTAssertTrue(visibleText.contains(expected), "\(status) should render its specific motion-support explanation")
            XCTAssertFalse(visibleText.contains(other), "\(status) should not render the other motion-support explanation")
            attachPanelReview(controller, scenario: "R3845-01-after-\(status)")
        }
    }

    func test_instrumentPanel_loadingCapabilitiesCannotDispatchAndResolvesWithoutRemount() async throws {
        let printer = try makePrinter(backend: .octoPrint)
        let service = makeService(caps: Self.layoutCaps)
        let barrier = AsyncBarrier()
        service.beforeGetBackendCapabilities = { await barrier.arriveAndWait() }
        let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
        let load = Task { await model.loadCapabilities() }
        defer { barrier.close(); load.cancel(); model.deactivate() }
        await barrier.waitUntilArrived()
        let (window, controller) = install(PrinterInstrumentPanelControls(printer: printer, viewModel: model))
        defer { window.isHidden = true }
        try await settle(controller)
        XCTAssertNil(model.capabilities)
        XCTAssertTrue(model.isLoadingCapabilities)
        XCTAssertNil(nativeControls(in: controller.view).first {
            $0.accessibilityIdentifier == "printer.controls.jog.x.positive"
        }, "Unproven motion support must not expose jog actions")
        try panelControl("printer.controls.segment.heat", in: controller).sendActions(for: .touchUpInside)
        try await settle(controller)
        XCTAssertFalse(try panelControl("printer.controls.hotend.target", in: controller).isEnabled)
        XCTAssertFalse(try panelControl("printer.controls.bed.target", in: controller).isEnabled)
        XCTAssertEqual(service.setTemperaturesCallCount, 0)
        XCTAssertNil(service.moveCalledWith)

        barrier.release()
        await load.value
        try await settle(controller, "loaded heater editors") {
            nativeControls(in: controller.view).first {
                $0.accessibilityIdentifier == "printer.controls.hotend.target"
            }?.isEnabled == true
        }
        XCTAssertTrue(try panelControl("printer.controls.bed.target", in: controller).isEnabled)
        XCTAssertEqual(service.setTemperaturesCallCount, 0, "Capability resolution cannot replay a command")
    }

    /// #3540/#3545: active jobs gate Tune, and Tune is Speed, Flow and babystep
    /// only. Heater targets never render during a job, even when the backend
    /// advertises temperature control during a print.
    func test_instrumentPanel_activeJobsGateTuneAndOmitHeatersRegardlessOfCapability() async throws {
        for (state, canTune) in [("starting", false), ("printing", true), ("paused", true)] {
            for supportsHeat in [false, true] {
                let printer = try makePrinter(backend: .moonraker, state: state)
                var caps = Self.layoutCaps
                caps.supportsTemperatureControlDuringPrint = supportsHeat
                caps.supportsSpeedFactorControl = true
                caps.supportsFlowFactorControl = true
                let service = makeService(caps: caps)
                let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
                await model.loadCapabilities()
                let (window, controller) = install(PrinterInstrumentPanelControls(printer: printer, viewModel: model))
                defer { window.isHidden = true; model.deactivate() }
                try await settle(controller)
                for segment in ["move", "heat"] {
                    XCTAssertFalse(try panelControl("printer.controls.segment.\(segment)", in: controller).isEnabled, state)
                }
                let tune = try XCTUnwrap(try panelControl("printer.controls.segment.tune", in: controller) as? UIButton)
                XCTAssertEqual(tune.isEnabled, canTune, state)
                XCTAssertEqual(tune.isSelected, canTune, state)
                if canTune {
                    for identifier in [
                        "printer.controls.runtime.speed-factor.increase", "printer.controls.runtime.speed-factor.decrease",
                        "printer.controls.runtime.flow-factor.increase", "printer.controls.runtime.flow-factor.decrease",
                        "printer.controls.runtime.z-offset.increase", "printer.controls.runtime.z-offset.decrease"
                    ] {
                        let control = try panelControl(identifier, in: controller)
                        XCTAssertFalse(control.accessibilityLabel?.isEmpty ?? true, "\(state) \(identifier)")
                    }
                }
                let heaterControls = ["hotend", "bed"].flatMap { heater in
                    ["target", "decrease", "increase"].map { "printer.controls.\(heater).\($0)" }
                } + ["printer.controls.heat.set-targets"]
                for identifier in heaterControls {
                    XCTAssertNil(
                        nativeControls(in: controller.view).first { $0.accessibilityIdentifier == identifier },
                        "\(state) heat=\(supportsHeat): \(identifier) must not render during an active job"
                    )
                }
                XCTAssertEqual(service.setTemperaturesCallCount, 0)
                XCTAssertNil(service.moveCalledWith)
                attachPanelReview(controller, scenario: "\(state)-tune-synthetic-all-controls-heat-\(supportsHeat)")
            }
        }
    }

    func test_instrumentPanel_nativeMoveTargetsFitAndDispatchAcrossAdaptiveLayouts() async throws {
        for (width, typeSize) in [(CGFloat(320), DynamicTypeSize.large), (390, .accessibility3), (1024, .large)] {
            let printer = try makePrinter(backend: .moonraker)
            let service = makeService(caps: Self.layoutCaps)
            let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
            await model.loadCapabilities()
            let content = PrinterInstrumentPanelControls(printer: printer, viewModel: model)
                .environment(\.dynamicTypeSize, typeSize)
                .frame(width: width)
            let (window, controller) = install(content)
            defer { window.isHidden = true; model.deactivate() }
            window.frame.size = controller.sizeThatFits(in: CGSize(width: width, height: 10000))
            controller.view.frame = window.bounds
            try await settle(controller)
            let identifiers = [
                "printer.controls.segment.move", "printer.controls.segment.heat", "printer.controls.segment.tune",
                "printer.controls.jog.x.positive", "printer.controls.jog.y.negative", "printer.controls.jog.z.positive",
                "printer.controls.home.all"
            ]
            for identifier in identifiers {
                let control = try panelControl(identifier, in: controller)
                let frame = control.convert(control.bounds, to: controller.view)
                XCTAssertEqual(control.isEnabled, identifier != "printer.controls.segment.tune", identifier)
                // Native hit bounds avoid coordinate-conversion roundoff at fractional origins.
                XCTAssertGreaterThanOrEqual(control.bounds.height, 44, identifier)
                XCTAssertGreaterThanOrEqual(control.bounds.width, 44, identifier)
                XCTAssertGreaterThanOrEqual(frame.minX, -1, identifier)
                XCTAssertLessThanOrEqual(frame.maxX, width + 1, identifier)
                XCTAssertFalse(control.accessibilityLabel?.isEmpty ?? true, identifier)
            }
            let jog = try panelControl("printer.controls.jog.z.positive", in: controller)
            XCTAssertEqual(jog.accessibilityLabel, "Move Z positive")
            try panelControl("printer.controls.jog.step.10", in: controller).sendActions(for: .touchUpInside)
            try await settle(controller)
            XCTAssertNil(service.moveCalledWith, "Selecting a distance must not move the printer")
            try panelControl("printer.controls.jog.z.positive", in: controller).sendActions(for: .touchUpInside)
            try await settle(controller, "explicit 10 mm Z jog") { service.moveCalledWith != nil }
            XCTAssertEqual(service.moveCalledWith?.printerId, printer.id)
            XCTAssertEqual(service.moveCalledWith?.axis, "Z")
            XCTAssertEqual(service.moveCalledWith?.distanceMm, 10)
            XCTAssertEqual(service.moveCalledWith?.feedrateMmMin, PrinterControlsViewModel.zFeedrateMmMin)
            attachPanelReview(controller, scenario: "idle-move-\(Int(width))-\(typeSize)")
        }
    }

    /// #3548: gated controls are hidden or disabled with no explanatory text.
    /// Walks the rendered accessibility labels and values (what sighted users
    /// see) while printing, paused, with a command pending, and offline.
    func test_instrumentPanel_rendersNoLockoutTextInAnyBlockedState() async throws {
        let barrier = AsyncBarrier()
        addTeardownBlock { barrier.close() }
        for scenario in ["printing", "paused", "pending", "offline"] {
            let printer = try makePrinter(
                backend: .moonraker,
                isOnline: scenario != "offline",
                state: scenario == "paused" ? "paused" : "printing"
            )
            var caps = Self.layoutCaps
            caps.supportsSpeedFactorControl = true
            caps.supportsFlowFactorControl = true
            let service = makeService(caps: caps)
            let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
            await model.loadCapabilities()
            let (window, controller) = install(PrinterInstrumentPanelControls(printer: printer, viewModel: model))
            defer { window.isHidden = true; model.deactivate() }
            var command: Task<Void, Never>?
            if scenario == "pending" {
                service.beforeSetRuntimeFactor = { await barrier.arriveAndWait() }
                command = Task { await model.setRuntimeFactor(.speed, percent: 110) }
                await barrier.waitUntilArrived()
                XCTAssertTrue(model.isExecuting, "pending fixture must hold a command in flight")
            }
            try await settle(controller)
            let text = VisibleText.collect(in: controller.view)
            if scenario != "offline" {
                XCTAssertFalse(text.isEmpty, "\(scenario): walker must see the rendered panel")
            }
            VisibleText.assertNoLockoutText(text, scenario)
            attachPanelReview(controller, scenario: "\(scenario)-no-lockout-text")
            if let command {
                barrier.release()
                await command.value
            }
        }
    }

    func test_instrumentPanel_offlineUpdateRetainsSupportedMotionButDisablesCommands() async throws {
        let printer = try makePrinter(backend: .moonraker)
        let service = makeService(caps: Self.layoutCaps)
        let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
        await model.loadCapabilities()
        let (window, controller) = install(PrinterInstrumentPanelControls(printer: printer, viewModel: model))
        defer { window.isHidden = true; model.deactivate() }
        try await settle(controller)
        let jog = try panelControl("printer.controls.jog.x.positive", in: controller)
        let home = try panelControl("printer.controls.home.all", in: controller)
        XCTAssertTrue(jog.isEnabled)
        XCTAssertTrue(home.isEnabled)

        var offline = printer
        offline.isOnline = false
        model.handlePrinterUpdate(offline)
        try await settle(controller)
        XCTAssertTrue(try panelControl("printer.controls.jog.x.positive", in: controller) === jog)
        XCTAssertTrue(try panelControl("printer.controls.home.all", in: controller) === home)
        XCTAssertFalse(jog.isEnabled)
        XCTAssertFalse(home.isEnabled)
        let text = VisibleText.collect(in: controller.view)
        XCTAssertTrue(text.contains("Move X positive"), "The retained motion panel must still render")
        VisibleText.assertNoLockoutText(text, "retained-offline-motion")
        XCTAssertFalse(text.contains { $0.localizedCaseInsensitiveContains("unavailable") }, "\(text)")
        await model.jog(axis: "X", distanceMm: 1)
        await model.homeAll()
        XCTAssertNil(service.moveCalledWith, "Offline mutation must fail closed even outside the disabled button")
        XCTAssertNil(service.homeCalledWith)
    }

    /// The production Control-page host shows no offline banner (#3548).
    func test_offlineControlPage_rendersNoLockoutBanner() async throws {
        let (window, controller) = install(PrinterDetailControlsUnavailable())
        defer { window.isHidden = true }
        try await settle(controller)
        let text = VisibleText.collect(in: controller.view)
        VisibleText.assertNoLockoutText(text, "offline-control-page")
        XCTAssertFalse(text.contains { $0.localizedCaseInsensitiveContains("unavailable") }, "\(text)")
        XCTAssertFalse(text.contains { $0.localizedCaseInsensitiveContains("reconnect") }, "\(text)")
    }

    private func panelControl(
        _ identifier: String, in controller: UIViewController,
        file: StaticString = #filePath, line: UInt = #line
    ) throws -> UIControl {
        try XCTUnwrap(
            nativeControls(in: controller.view).first { $0.accessibilityIdentifier == identifier },
            identifier, file: file, line: line
        )
    }

    private func attachPanelReview(_ controller: UIViewController, scenario: String) {
        let image = UIGraphicsImageRenderer(bounds: controller.view.bounds).image { _ in
            controller.view.drawHierarchy(in: controller.view.bounds, afterScreenUpdates: true)
        }
        let attachment = XCTAttachment(image: image)
        let size = controller.view.bounds.size
        attachment.name = "review-only-production-PrinterInstrumentPanelControls-mock-\(scenario)-\(Int(size.width))x\(Int(size.height))-\(UIDevice.current.userInterfaceIdiom)"
        attachment.lifetime = .keepAlways
        add(attachment)
    }

    /// Bottom-anchored scrolling aligns the target edge with the viewport edge;
    /// pixel-rounded offsets can overshoot by a fraction of a point.
    private static func isFullyVisible(_ frame: CGRect, in viewport: CGRect) -> Bool {
        viewport.insetBy(dx: -1, dy: -1).contains(frame)
    }

    /// The selector's vertical scroll container, if the header had to scroll.
    private func enclosingScrollView(of view: UIView) -> UIScrollView? {
        var current = view.superview
        while let candidate = current {
            if let scroll = candidate as? UIScrollView, scroll.contentSize.height > 0,
               scroll.contentSize.width <= scroll.bounds.width + 1 {
                return scroll
            }
            current = candidate.superview
        }
        return nil
    }

    func test_accessibilitySelectorRevealsRetainedSelectionWithUsablePageViewport() async throws {
        let printer = try makePrinter(backend: .moonraker)
        let content = PrinterDetailPanelReentryHarness(printer: printer)
        .environment(\.dynamicTypeSize, .accessibility5)
        .frame(width: 320, height: 430)
        let (window, controller) = install(content)
        defer { window.isHidden = true }
        controller.safeAreaRegions = []
        window.frame.size = CGSize(width: 320, height: 430)
        controller.view.frame = window.bounds
        try await settle(controller)

        let toggle = try panelControl("printer.detail.test.reentry", in: controller)
        toggle.sendActions(for: .touchUpInside)
        try await settle(controller)
        XCTAssertFalse(
            nativeControls(in: controller.view).contains {
                $0.accessibilityIdentifier == "printer.detail.panel.select.control"
            },
            "The detail host must unmount before reentry"
        )
        try panelControl("printer.detail.test.reentry", in: controller)
            .sendActions(for: .touchUpInside)
        try await settle(controller)

        let control = try panelControl("printer.detail.panel.select.control", in: controller)
        XCTAssertTrue(control.isSelected, "The retained Controls selection must remain selected")
        let controlFrame = control.convert(control.bounds, to: window)
        XCTAssertTrue(window.bounds.contains(controlFrame), "The selected panel must be visible after reentry")

        func scrollViews(in view: UIView) -> [UIScrollView] {
            ((view as? UIScrollView).map { [$0] } ?? []) + view.subviews.flatMap { scrollViews(in: $0) }
        }
        let headerScroll = try XCTUnwrap(
            enclosingScrollView(of: control),
            "Accessibility-size overflow must use the scrollable header"
        )
        XCTAssertTrue(
            headerScroll.convert(headerScroll.bounds, to: window).contains(controlFrame),
            "The selected panel must scroll into the header viewport"
        )

        let pageScroll = try XCTUnwrap(
            scrollViews(in: controller.view)
                .filter { $0.contentSize.height > 0 && $0.contentSize.width <= $0.bounds.width + 1 }
                .max { $0.contentSize.height < $1.contentSize.height },
            "The active Controls page must remain vertically scrollable"
        )
        let pageViewport = pageScroll.convert(pageScroll.bounds, to: window).intersection(window.bounds)
        XCTAssertTrue(pageScroll.isScrollEnabled, "Overflowing page content must remain scrollable")
        XCTAssertGreaterThanOrEqual(pageViewport.height, 100, "The header must leave a usable page viewport")
        XCTAssertLessThanOrEqual(controlFrame.maxY, pageViewport.minY, "The header must not cover the selected control")
    }

    /// #4162: the printer detail shell (top Farm / web header, Control's pinned
    /// Emergency Stop) must keep every panel title inside its button and the
    /// window, reveal the selected panel on first entry and on re-entry, and
    /// leave a 100pt unobstructed page viewport on short phone hosts.
    func test_detailShellKeepsSelectorTitlesSelectionAndPageUsableAtLargeText() async throws {
        let printer = try makePrinter(backend: .moonraker, name: "North Farm Printer Station Distinct Unit 02")
        let titles = Set(PrinterDetailPanel.allCases.map(\.title))
        func scrollViews(in view: UIView) -> [UIScrollView] {
            ((view as? UIScrollView).map { [$0] } ?? []) + view.subviews.flatMap { scrollViews(in: $0) }
        }
        func labels(in view: UIView) -> [UILabel] {
            guard !view.isHidden, view.alpha > 0 else { return [] }
            return ((view as? UILabel).map { [$0] } ?? []) + view.subviews.flatMap { labels(in: $0) }
        }

        for size in [CGSize(width: 320, height: 568), CGSize(width: 375, height: 667)] {
            for textSize in [DynamicTypeSize.large, .accessibility3, .accessibility5] {
                for showsWebLink in [false, true] {
                    for selection in PrinterDetailPanel.allCases {
                        let host = "\(Int(size.width))x\(Int(size.height)) \(textSize) web=\(showsWebLink) \(selection.title)"
                        let probe = PrinterDetailShellProbe()
                        let content = PrinterDetailShellHarness(
                            selection: selection, printer: printer, showsWebLink: showsWebLink, probe: probe
                        )
                        .environment(\.dynamicTypeSize, textSize)
                        .frame(width: size.width, height: size.height)
                        let (window, controller) = install(content)
                        defer { window.isHidden = true }
                        controller.safeAreaRegions = []
                        window.frame.size = size
                        controller.view.frame = window.bounds
                        try await settle(controller)
                        try await settle(controller)

                        func assertLayout(_ phase: String) throws {
                            let context = "\(host) \(phase)"
                            let titleLabels = labels(in: controller.view).filter { titles.contains($0.text ?? "") }
                            XCTAssertEqual(Set(titleLabels.compactMap(\.text)), titles, context)
                            for label in titleLabels {
                                let font = try XCTUnwrap(label.font)
                                let required = (try XCTUnwrap(label.text) as NSString).size(withAttributes: [.font: font])
                                XCTAssertGreaterThanOrEqual(label.bounds.width + 1, ceil(required.width), "\(label.text ?? "") \(context)")
                                XCTAssertGreaterThanOrEqual(label.bounds.height + 1, ceil(font.lineHeight), "\(label.text ?? "") \(context)")
                                let frame = label.convert(label.bounds, to: window)
                                XCTAssertGreaterThanOrEqual(frame.minX, -0.5, "\(label.text ?? "") leaves the window at \(context)")
                                XCTAssertLessThanOrEqual(frame.maxX, size.width + 0.5, "\(label.text ?? "") leaves the window at \(context)")
                            }

                            if showsWebLink {
                                // The window sits at the screen origin, so global and window frames agree.
                                let frame = try XCTUnwrap(probe.webLinkFrame, "Open in web at \(context)")
                                XCTAssertTrue(
                                    window.bounds.insetBy(dx: -0.5, dy: -0.5).contains(frame),
                                    "Open in web \(frame) leaves the window at \(context)"
                                )
                                XCTAssertGreaterThanOrEqual(frame.height, 44, "Open in web at \(context)")
                            }

                            let selectorControls = nativeControls(in: controller.view)
                                .filter { ($0.accessibilityIdentifier ?? "").hasPrefix("printer.detail.panel.select") }
                            for control in selectorControls {
                                XCTAssertGreaterThanOrEqual(control.bounds.height, 44, context)
                                XCTAssertGreaterThanOrEqual(control.bounds.width, 44, context)
                            }

                            // The selected destination: its button, or the one-row native picker.
                            let selectedView: UIView = try selectorControls
                                .first { $0.accessibilityIdentifier == "printer.detail.panel.select.\(selection.rawValue)" }
                                ?? XCTUnwrap(
                                    nativeControls(in: controller.view).first { $0 is UISegmentedControl },
                                    "No panel selector at \(context)"
                                )
                            XCTAssertTrue(
                                (selectedView as? UISegmentedControl).map {
                                    $0.selectedSegmentIndex == PrinterDetailPanel.allCases.firstIndex(of: selection)
                                } ?? (selectedView as? UIControl)?.isSelected ?? false,
                                "The retained selection must stay selected at \(context)"
                            )
                            let selectedFrame = selectedView.convert(selectedView.bounds, to: window)
                            let headerScroll = enclosingScrollView(of: selectedView)
                            // Below the simulated status bar.
                            let screen = window.bounds.inset(by: UIEdgeInsets(top: 20, left: 0, bottom: 0, right: 0))
                            let selectorViewport = headerScroll.map {
                                $0.convert($0.bounds, to: window).intersection(screen)
                            } ?? screen
                            XCTAssertTrue(
                                Self.isFullyVisible(selectedFrame, in: selectorViewport),
                                "Selected panel \(selectedFrame) is not visible in \(selectorViewport) at \(context)"
                            )

                            let pageScroll = try XCTUnwrap(
                                scrollViews(in: controller.view)
                                    .filter { $0 !== headerScroll && !(headerScroll.map($0.isDescendant(of:)) ?? false) }
                                    .filter { $0.contentSize.height > 0 && $0.contentSize.width <= $0.bounds.width + 1 }
                                    .filter { $0.convert($0.bounds, to: window).intersects(window.bounds) }
                                    .max { $0.contentSize.height < $1.contentSize.height },
                                "No visible page scroll view at \(context)"
                            )
                            var usable = pageScroll.convert(pageScroll.bounds, to: window).intersection(window.bounds)
                            usable.origin.y += pageScroll.adjustedContentInset.top
                            usable.size.height -= pageScroll.adjustedContentInset.top + pageScroll.adjustedContentInset.bottom
                            // The window sits at the screen origin, so global and window frames agree.
                            let estop = probe.emergencyStopBarFrame
                            XCTAssertEqual(estop != nil, selection == .control, "Emergency Stop presence at \(context)")
                            if let estop {
                                XCTAssertGreaterThanOrEqual(estop.height, 44, "Emergency Stop bar at \(context)")
                                XCTAssertLessThanOrEqual(estop.maxY, size.height + 0.5, "Emergency Stop leaves the window at \(context)")
                                usable.size.height = min(usable.height, estop.minY - usable.minY)
                            }
                            XCTAssertGreaterThanOrEqual(
                                usable.minY + 0.5, selectedFrame.maxY,
                                "The page starts under the selected panel at \(context)"
                            )
                            // Compare at device-pixel precision: frame arithmetic can land a hair below
                            // an exact 100pt floor (e.g. 99.99999999999997) without losing a pixel.
                            let scale = window.screen.scale
                            XCTAssertGreaterThanOrEqual(
                                (usable.height * scale).rounded() / scale, 100,
                                "Unobstructed page viewport \(usable) at \(context)"
                            )
                            XCTAssertTrue(pageScroll.isScrollEnabled, "The page must remain scrollable at \(context)")
                        }

                        try assertLayout("first entry")
                        probe.isDetailPresented = false
                        try await settle(controller)
                        XCTAssertFalse(
                            nativeControls(in: controller.view).contains {
                                $0 is UISegmentedControl
                                    || ($0.accessibilityIdentifier ?? "").hasPrefix("printer.detail.panel.select")
                            },
                            "The detail host must unmount before re-entry at \(host)"
                        )
                        probe.isDetailPresented = true
                        try await settle(controller)
                        try await settle(controller)
                        try assertLayout("re-entry")
                    }
                }
            }
        }
    }

    /// #4162: returning to Control through the selector re-adds the Emergency
    /// Stop inset and animates the large-text header back to the selection. Once
    /// settled, the selected Control button must be fully inside the header.
    func test_returningToControlSettlesWithSelectedPanelVisible() async throws {
        let printer = try makePrinter(backend: .moonraker, name: "North Farm Printer Station Distinct Unit 02")
        for size in [CGSize(width: 320, height: 568), CGSize(width: 375, height: 667)] {
            for textSize in [DynamicTypeSize.accessibility3, .accessibility5] {
                for showsWebLink in [false, true] {
                    let probe = PrinterDetailShellProbe()
                    let content = PrinterDetailShellHarness(
                        selection: .control, printer: printer, showsWebLink: showsWebLink, probe: probe
                    )
                    .environment(\.dynamicTypeSize, textSize)
                    .frame(width: size.width, height: size.height)
                    let (window, controller) = install(content)
                    defer { window.isHidden = true }
                    controller.safeAreaRegions = []
                    window.frame.size = size
                    controller.view.frame = window.bounds
                    try await settle(controller)
                    try await settle(controller)

                    /// Scrolls the header like a user would, then taps the destination.
                    func choose(_ panel: PrinterDetailPanel) async throws {
                        let button = try panelControl("printer.detail.panel.select.\(panel.rawValue)", in: controller)
                        if let header = enclosingScrollView(of: button) {
                            header.scrollRectToVisible(button.convert(button.bounds, to: header), animated: false)
                            try await settle(controller)
                        }
                        button.sendActions(for: .touchUpInside)
                        try await settle(controller)
                        try await settle(controller)
                    }
                    func controlFrameAndViewport() throws -> (CGRect, CGRect) {
                        let control = try panelControl("printer.detail.panel.select.control", in: controller)
                        // Below the simulated status bar.
                        var viewport = window.bounds.inset(by: UIEdgeInsets(top: 20, left: 0, bottom: 0, right: 0))
                        if let header = enclosingScrollView(of: control) {
                            viewport = viewport.intersection(header.convert(header.bounds, to: window))
                        }
                        return (control.convert(control.bounds, to: window), viewport)
                    }

                    for away in [PrinterDetailPanel.status, .filament, .queue] {
                        let context = "\(Int(size.width))x\(Int(size.height)) \(textSize) web=\(showsWebLink) via \(away.title)"
                        try await choose(away)
                        XCTAssertNil(probe.emergencyStopBarFrame, "Emergency Stop must leave with Control at \(context)")
                        try await choose(.control)
                        XCTAssertNotNil(probe.emergencyStopBarFrame, "Emergency Stop must return with Control at \(context)")

                        XCTAssertTrue(
                            try panelControl("printer.detail.panel.select.control", in: controller).isSelected, context
                        )
                        // The selection scroll animates; wait it out (bounded), then
                        // assert the settled geometry. A steady-state clip times out.
                        try? await settle(controller, "Control revealed at \(context)") {
                            guard let (frame, viewport) = try? controlFrameAndViewport() else { return false }
                            return Self.containsIgnoringFloatingPointNoise(viewport, frame)
                        }
                        let (frame, viewport) = try controlFrameAndViewport()
                        XCTAssertTrue(
                            Self.containsIgnoringFloatingPointNoise(viewport, frame),
                            "Control \(frame) is not fully visible in \(viewport) at \(context)"
                        )
                    }

                }
            }
        }
    }

    /// Frame arithmetic leaves floating-point noise (125.33333333333333 vs
    /// 125.33333333333331). Tolerate only that, never a fraction of a pixel.
    private static func containsIgnoringFloatingPointNoise(_ outer: CGRect, _ inner: CGRect) -> Bool {
        let noise: CGFloat = 1e-6
        return inner.minX >= outer.minX - noise && inner.maxX <= outer.maxX + noise
            && inner.minY >= outer.minY - noise && inner.maxY <= outer.maxY + noise
    }

    /// The Emergency Stop inset only exists while Control is selected, so a
    /// pager that loses its height must not move the selection (#4162).
    func test_collapsedPagerKeepsTheRetainedSelection() async throws {
        let printer = try makePrinter(backend: .moonraker)
        for textSize in [DynamicTypeSize.large, .accessibility5] {
            for collapsed in [CGFloat(0), 1, 20, 60] {
                let context = "\(textSize) collapsed to \(collapsed)"
                let probe = PagerHeightProbe()
                let (window, controller) = install(
                    PagerHeightHarness(probe: probe, printer: printer).environment(\.dynamicTypeSize, textSize)
                )
                defer { window.isHidden = true }
                window.frame.size = CGSize(width: 320, height: 568)
                controller.view.frame = window.bounds
                try await settle(controller)
                XCTAssertEqual(probe.selection, .control, context)

                probe.height = collapsed
                for _ in 0..<4 { try await settle(controller) }
                XCTAssertEqual(probe.selection, .control, "The collapsed pager must keep Control at \(context)")

                probe.height = 400
                for _ in 0..<4 { try await settle(controller) }
                XCTAssertEqual(probe.selection, .control, "Restoring the pager must keep Control at \(context)")
                let selector = nativeControls(in: controller.view)
                if let segmented = selector.compactMap({ $0 as? UISegmentedControl }).first {
                    XCTAssertEqual(segmented.selectedSegmentIndex, 1, "The selector must still show Control at \(context)")
                } else {
                    XCTAssertTrue(
                        try panelControl("printer.detail.panel.select.control", in: controller).isSelected,
                        "The selector must still show Control at \(context)"
                    )
                }
                let body = VisibleText.elements(in: controller.view).first { $0.accessibilityLabel == "Control body" }
                let bodyFrame = try XCTUnwrap(body?.accessibilityFrame, "Control page at \(context)")
                XCTAssertTrue(
                    window.bounds.contains(CGPoint(x: bodyFrame.midX, y: bodyFrame.midY)),
                    "The pager must show the Control page at \(context): \(bodyFrame)"
                )
            }
        }
    }

    func test_visibilityComparisonToleratesOnlyFloatingPointNoise() {
        let outer = CGRect(x: 0, y: 125.33333333333331, width: 320, height: 102)
        XCTAssertTrue(Self.containsIgnoringFloatingPointNoise(
            outer, CGRect(x: 19, y: 125.33333333333333, width: 282, height: 61)
        ))
        XCTAssertTrue(Self.containsIgnoringFloatingPointNoise(
            CGRect(x: 0, y: 125.33333333333333, width: 320, height: 102),
            CGRect(x: 19, y: 125.33333333333331, width: 282, height: 61)
        ))
        XCTAssertTrue(Self.containsIgnoringFloatingPointNoise(outer, outer))
        for scale: CGFloat in [2, 3] {
            let halfPixel = 0.5 / scale
            for edge in [CGRectEdge.minXEdge, .maxXEdge, .minYEdge, .maxYEdge] {
                for overflow in [halfPixel, 1 / scale, 8.7] {
                    var inner = outer
                    switch edge {
                    case .minXEdge: inner.origin.x -= overflow; inner.size.width += overflow
                    case .maxXEdge: inner.size.width += overflow
                    case .minYEdge: inner.origin.y -= overflow; inner.size.height += overflow
                    case .maxYEdge: inner.size.height += overflow
                    }
                    XCTAssertFalse(
                        Self.containsIgnoringFloatingPointNoise(outer, inner),
                        "\(overflow)pt overflow on \(edge) at \(scale)x must fail"
                    )
                }
            }
        }
    }

    func test_shortAccessibilityHostKeepsPrinterIdentityAndSelectedPanelVisible() async throws {
        let printerName = "North Farm Printer Station Distinct Unit 02"
        let printer = try makePrinter(backend: .moonraker, name: printerName)
        XCTAssertEqual(printer.name, printerName)
        let page = ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                ForEach(1...12, id: \.self) { row in
                    Text("Printer detail page row \(row)")
                        .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
                }
            }
            .padding(16)
        }

        enum Contract { case pinnedIdentity, selectedVisible, degraded }
        // PrinterDetailView hides the navigation bar and insets the host by its
        // detailHeader (~64pt at AX5: "Farm" and the web icon share one row) and, on
        // Control, the E-Stop bar (~75pt) plus up to one line of its feedback
        // (~57pt). Landscape iPhone SE (375pt) therefore leaves ~184pt. With a 100pt page, the ~63pt compact identity and a ~63pt
        // selector row cannot both fit there, so the identity scrolls with the
        // selector. Below one row the page still keeps 100pt.
        let hosts: [(height: CGFloat, contract: Contract)] = [
            (280, .pinnedIdentity), (184, .selectedVisible), (150, .degraded)
        ]
        for (hostHeight, contract) in hosts {
            for width: CGFloat in [320, 667] {
                for selection in [PrinterDetailPanel.status, .control] {
                    let host = "\(Int(width))x\(Int(hostHeight)) \(selection.title)"
                    let content = PrinterDetailPanelsHost(
                        selection: .constant(selection), controlsAvailable: true, printer: printer,
                        status: { page }, control: { page }, filament: { page }, queue: { page }
                    )
                    .environment(\.dynamicTypeSize, .accessibility5)
                    .frame(width: width, height: hostHeight)
                    let (window, controller) = install(content)
                    defer { window.isHidden = true }
                    controller.safeAreaRegions = []
                    window.frame.size = CGSize(width: width, height: hostHeight)
                    controller.view.frame = window.bounds
                    // The pinning decision depends on measured heights from the first pass.
                    try await settle(controller)
                    try await settle(controller)

                    func scrollViews(in view: UIView) -> [UIScrollView] {
                        ((view as? UIScrollView).map { [$0] } ?? []) + view.subviews.flatMap { scrollViews(in: $0) }
                    }
                    func labels(in view: UIView) -> [UILabel] {
                        ((view as? UILabel).map { [$0] } ?? []) + view.subviews.flatMap { labels(in: $0) }
                    }
                    let nameLabel = try XCTUnwrap(
                        labels(in: controller.view).first { $0.text == printerName },
                        "The printer name must be backed by a rendered label at \(host)"
                    )
                    XCTAssertEqual(nameLabel.numberOfLines, 1)
                    XCTAssertEqual(nameLabel.lineBreakMode, .byTruncatingMiddle)
                    XCTAssertGreaterThan(nameLabel.bounds.width, 0)
                    XCTAssertLessThanOrEqual(nameLabel.bounds.width, width - 32 + 1)
                    XCTAssertTrue(
                        VisibleText.collect(in: controller.view).contains { $0.contains(printerName) },
                        "The full printer name must remain available to assistive technology at \(host)"
                    )

                    let selected = try panelControl(
                        "printer.detail.panel.select.\(selection.rawValue)", in: controller
                    )
                    let headerScroll = try XCTUnwrap(
                        enclosingScrollView(of: selected),
                        "The short accessibility-size host must scroll the selector at \(host)"
                    )
                    let headerFrame = headerScroll.convert(headerScroll.bounds, to: window)
                    let identityFrame = nameLabel.convert(nameLabel.bounds, to: window)
                    let selectedFrame = selected.convert(selected.bounds, to: window)
                    if !Self.isFullyVisible(selectedFrame, in: headerFrame) {
                        let image = UIGraphicsImageRenderer(bounds: controller.view.bounds).image { _ in
                            _ = controller.view.drawHierarchy(in: controller.view.bounds, afterScreenUpdates: true)
                        }
                        let attachment = XCTAttachment(image: image)
                        attachment.name = "qualify3685-short-\(host.replacingOccurrences(of: " ", with: "-"))"
                        attachment.lifetime = .keepAlways
                        add(attachment)
                    }

                    switch contract {
                    case .pinnedIdentity:
                        XCTAssertTrue(window.bounds.contains(identityFrame), "Identity must stay visible at \(host)")
                        XCTAssertLessThanOrEqual(
                            identityFrame.maxY, headerFrame.minY + 1,
                            "The pinned identity must remain above the selector viewport at \(host)"
                        )
                        XCTAssertTrue(
                            Self.isFullyVisible(selectedFrame, in: headerFrame),
                            "Selected button must be fully visible at \(host): \(selectedFrame) in \(headerFrame)"
                        )
                    case .selectedVisible:
                        XCTAssertTrue(nameLabel.isDescendant(of: headerScroll), "Identity must scroll with the selector at \(host)")
                        XCTAssertTrue(
                            Self.isFullyVisible(selectedFrame, in: headerFrame),
                            "Selected button must be fully visible at \(host): \(selectedFrame) in \(headerFrame)"
                        )
                    case .degraded:
                        XCTAssertTrue(nameLabel.isDescendant(of: headerScroll), "Identity must scroll with the selector at \(host)")
                        XCTAssertTrue(headerFrame.intersects(selectedFrame), "Selected button must be scrolled into view at \(host)")
                        XCTAssertGreaterThan(
                            headerScroll.contentSize.height, headerScroll.bounds.height,
                            "Clipped selector content must remain scrollable at \(host)"
                        )
                    }

                    // Every page shares this content; measure the page that is on screen.
                    let pageScroll = try XCTUnwrap(
                        scrollViews(in: controller.view)
                            .filter { !$0.isDescendant(of: headerScroll) && $0 !== headerScroll }
                            .filter { $0.contentSize.height > 0 && $0.contentSize.width <= $0.bounds.width + 1 }
                            .filter { $0.convert($0.bounds, to: window).intersects(window.bounds) }
                            .max { $0.contentSize.height < $1.contentSize.height },
                        "The active detail page must remain scrollable at \(host)"
                    )
                    let pageViewport = pageScroll.convert(pageScroll.bounds, to: window).intersection(window.bounds)
                    XCTAssertGreaterThanOrEqual(pageViewport.height, 100, "The page must keep its minimum viewport at \(host)")
                    XCTAssertTrue(pageScroll.isScrollEnabled, "Overflowing page content must remain scrollable at \(host)")
                }
            }
        }
    }

    func test_shortAccessibilityHostKeepsNativeSelectorVisible() async throws {
        let printerName = "North Farm Printer Station Distinct Unit 02"
        let printer = try makePrinter(backend: .moonraker, name: printerName)
        let page = ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                ForEach(1...12, id: \.self) { row in
                    Text("Printer detail page row \(row)")
                        .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
                }
            }
            .padding(16)
        }
        // Wide enough at AX5 for the one-row segmented picker, at the 184pt
        // landscape production minimum used by the button-layout fixture.
        let size = CGSize(width: 1000, height: 184)
        for selection in [PrinterDetailPanel.status, .queue] {
            let content = PrinterDetailPanelsHost(
                selection: .constant(selection), controlsAvailable: true, printer: printer,
                status: { page }, control: { page }, filament: { page }, queue: { page }
            )
            .environment(\.dynamicTypeSize, .accessibility5)
            .frame(width: size.width, height: size.height)
            let (window, controller) = install(content)
            defer { window.isHidden = true }
            controller.safeAreaRegions = []
            window.frame.size = size
            controller.view.frame = window.bounds
            try await settle(controller)
            try await settle(controller)

            func views<T: UIView>(_ type: T.Type, in view: UIView) -> [T] {
                ((view as? T).map { [$0] } ?? []) + view.subviews.flatMap { views(type, in: $0) }
            }
            let segmented = try XCTUnwrap(
                views(UISegmentedControl.self, in: controller.view).first,
                "AX5 at \(Int(size.width))pt must use the native segmented picker"
            )
            XCTAssertEqual(segmented.selectedSegmentIndex, PrinterDetailPanel.allCases.firstIndex(of: selection))
            let headerScroll = try XCTUnwrap(
                enclosingScrollView(of: segmented), "The short host must scroll the native selector"
            )
            let headerFrame = headerScroll.convert(headerScroll.bounds, to: window)
            let segmentedFrame = segmented.convert(segmented.bounds, to: window)
            XCTAssertTrue(
                Self.isFullyVisible(segmentedFrame, in: headerFrame),
                "The native selector must be fully visible for \(selection.title): \(segmentedFrame) in \(headerFrame)"
            )
            let nameLabel = try XCTUnwrap(views(UILabel.self, in: controller.view).first { $0.text == printerName })
            let identityFrame = nameLabel.convert(nameLabel.bounds, to: window)
            XCTAssertTrue(
                nameLabel.isDescendant(of: headerScroll) || identityFrame.maxY <= headerFrame.minY + 1,
                "The identity must be pinned above the selector or scroll with it"
            )
            XCTAssertTrue(
                VisibleText.collect(in: controller.view).contains { $0.contains(printerName) },
                "The full printer name must remain available to assistive technology"
            )
            let image = UIGraphicsImageRenderer(bounds: controller.view.bounds).image { _ in
                XCTAssertTrue(controller.view.drawHierarchy(in: controller.view.bounds, afterScreenUpdates: true))
            }
            let attachment = XCTAttachment(image: image)
            attachment.name = "qualify3685-native-\(Int(size.width))x\(Int(size.height))-accessibility5-\(selection.rawValue)"
            attachment.lifetime = .keepAlways
            add(attachment)

            // Every page shares this content; measure the page that is on screen.
            let pageScroll = try XCTUnwrap(
                views(UIScrollView.self, in: controller.view)
                    .filter { !$0.isDescendant(of: headerScroll) && $0 !== headerScroll }
                    .filter { $0.contentSize.height > 0 && $0.contentSize.width <= $0.bounds.width + 1 }
                    .filter { $0.convert($0.bounds, to: window).intersects(window.bounds) }
                    .max { $0.contentSize.height < $1.contentSize.height }
            )
            let pageViewport = pageScroll.convert(pageScroll.bounds, to: window).intersection(window.bounds)
            XCTAssertGreaterThanOrEqual(pageViewport.height, 100, "The page must keep its minimum viewport")
        }
    }

    func test_accessibilitySelectorAndPageFitAcrossCompactHosts() async throws {
        let printer = try makePrinter(backend: .moonraker)
        let hosts: [(CGFloat, CGFloat)] = [(320, 568), (375, 667), (390, 844)]
        for (width, height) in hosts {
            for textSize in [DynamicTypeSize.large, .accessibility3, .accessibility5] {
                let page = ScrollView {
                    VStack(alignment: .leading, spacing: 12) {
                        ForEach(1...12, id: \.self) { row in
                            Text("Status page row \(row)")
                                .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
                                .padding(.horizontal, 12)
                                .background(Color.pfBackgroundTertiary, in: RoundedRectangle(cornerRadius: 8))
                        }
                    }
                    .padding(16)
                }
                let content = PrinterDetailPanelsHost(
                    selection: .constant(.status), controlsAvailable: true, printer: printer,
                    status: { page }, control: { Color.clear },
                    filament: { Color.clear }, queue: { Color.clear }
                )
                .environment(\.dynamicTypeSize, textSize)
                .frame(width: width, height: height)
                let (window, controller) = install(content)
                defer { window.isHidden = true }
                controller.safeAreaRegions = []
                window.frame.size = CGSize(width: width, height: height)
                controller.view.frame = window.bounds
                try await settle(controller)
                func isVisible(_ view: UIView) -> Bool {
                    var current: UIView? = view
                    while let candidate = current {
                        if candidate.isHidden || candidate.alpha <= 0.01 { return false }
                        current = candidate.superview
                    }
                    return view.window === window && view.convert(view.bounds, to: window).intersects(window.bounds)
                }
                func scrollViews(in view: UIView) -> [UIScrollView] {
                    ((view as? UIScrollView).map { [$0] } ?? []) + view.subviews.flatMap { scrollViews(in: $0) }
                }
                let host = "\(Int(width))x\(Int(height)) \(textSize)"
                let selectorFrames = nativeControls(in: controller.view)
                    .filter { isVisible($0) && ($0.accessibilityIdentifier ?? "").hasPrefix("printer.detail.panel.select") }
                    .map { $0.convert($0.bounds, to: window) }
                XCTAssertFalse(selectorFrames.isEmpty, "No visible panel selector at \(host)")
                let selectorBottom = selectorFrames.map(\.maxY).max() ?? 0
                // The active page's vertical scroll view; the paging TabView scrolls horizontally.
                let pageScroll = scrollViews(in: controller.view)
                    .filter { isVisible($0) && $0.contentSize.height > 0 && $0.contentSize.width <= $0.bounds.width + 1 }
                    .max { $0.contentSize.height < $1.contentSize.height }
                let scroll = try XCTUnwrap(pageScroll, "No visible status page scroll view at \(host)")
                let viewport = scroll.convert(scroll.bounds, to: window).intersection(window.bounds)
                XCTAssertGreaterThanOrEqual(viewport.minY + 0.5, selectorBottom, "The page starts under the selector at \(host)")
                // Only the header's 12pt bottom padding and the stacked selector's 3pt
                // container padding may separate the selector buttons from the page.
                XCTAssertLessThanOrEqual(viewport.minY, selectorBottom + 15.5, "Empty band between selector and page at \(host)")
                // Matches the XCUI contract in PrinterDetailPanelsUITests (page.frame.height >= 100).
                XCTAssertGreaterThanOrEqual(viewport.height, 100, "The pinned header leaves less than a 100pt page viewport at \(host)")
                if scroll.contentSize.height > viewport.height + 1 {
                    XCTAssertTrue(scroll.isScrollEnabled, "Overflowing page content cannot scroll at \(host)")
                }
                let image = UIGraphicsImageRenderer(bounds: controller.view.bounds).image { _ in
                    XCTAssertTrue(controller.view.drawHierarchy(in: controller.view.bounds, afterScreenUpdates: true))
                }
                let attachment = XCTAttachment(image: image)
                attachment.name = "qualify3685-fullhost-\(Int(width))x\(Int(height))-\(textSize)-\(UIDevice.current.userInterfaceIdiom)"
                attachment.lifetime = .keepAlways
                add(attachment)
            }
        }
    }
}

/// Rendered text collected from the accessibility tree. Labels and values are
/// what appears on screen; hints are VoiceOver-only and intentionally skipped.
@MainActor
enum VisibleText {
    static let forbiddenFragments = [
        "Another printer operation", "Command pending", "Command in progress", "locked",
        "while printing", "while a print", "Printer is offline", "Controls are", "Unavailable while",
        "unavailable while", "Unavailable.", "permission is required", "Requires Queue.Start", "does not report support", "Confirming printer status",
        "Controls unavailable", "Reconnect to use", "must be online and idle"
    ]

    /// SwiftUI only publishes its accessibility tree once automation is enabled.
    private static let automationEnabled: Bool = {
        guard let handle = dlopen("/usr/lib/libAccessibility.dylib", RTLD_NOW),
              let symbol = dlsym(handle, "_AXSSetAutomationEnabled") else { return false }
        typealias SetEnabled = @convention(c) (Int32) -> Void
        unsafeBitCast(symbol, to: SetEnabled.self)(1)
        return true
    }()

    static func collect(in view: UIView) -> [String] {
        elements(in: view).flatMap { object in
            [object.accessibilityLabel, object.accessibilityValue].compactMap { $0 }.filter { !$0.isEmpty }
        }
    }

    static func elements(in view: UIView) -> [NSObject] {
        XCTAssertTrue(automationEnabled, "Accessibility automation must be enabled to read SwiftUI text")
        view.setNeedsLayout()
        view.layoutIfNeeded()
        var seen = Set<ObjectIdentifier>()
        var output: [NSObject] = []
        func visit(_ object: NSObject) {
            guard seen.insert(ObjectIdentifier(object)).inserted else { return }
            if let view = object as? UIView, view.isHidden || view.alpha == 0 { return }
            output.append(object)
            if let elements = object.accessibilityElements as? [NSObject] {
                elements.forEach(visit)
            } else {
                let count = object.accessibilityElementCount()
                if count != NSNotFound, count > 0 {
                    (0..<count).compactMap { object.accessibilityElement(at: $0) as? NSObject }.forEach(visit)
                }
            }
            (object as? UIView)?.subviews.forEach(visit)
        }
        visit(view)
        return output
    }

    static func assertNoLockoutText(
        _ text: [String], _ scenario: String,
        file: StaticString = #filePath, line: UInt = #line
    ) {
        for string in text {
            for fragment in forbiddenFragments where string.contains(fragment) {
                XCTFail("\(scenario): rendered lockout text \"\(string)\"", file: file, line: line)
            }
        }
    }
}
