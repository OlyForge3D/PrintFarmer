import XCTest
import UIKit
import CryptoKit
import notify

private struct ScreenshotPixelRect: Equatable {
    let x: Int
    let y: Int
    let width: Int
    let height: Int

    init(x: Int, y: Int, width: Int, height: Int) {
        self.x = x
        self.y = y
        self.width = width
        self.height = height
    }

    init?(points: CGRect, window: CGRect, imageWidth: Int, imageHeight: Int) {
        guard window.width > 0, window.height > 0, points.width > 0, points.height > 0 else {
            return nil
        }
        let scaleX = CGFloat(imageWidth) / window.width
        let scaleY = CGFloat(imageHeight) / window.height
        let minX = Int(floor((points.minX - window.minX) * scaleX))
        let minY = Int(floor((points.minY - window.minY) * scaleY))
        let maxX = Int(ceil((points.maxX - window.minX) * scaleX))
        let maxY = Int(ceil((points.maxY - window.minY) * scaleY))
        guard minX >= 0, minY >= 0, maxX <= imageWidth, maxY <= imageHeight else {
            return nil
        }
        x = minX
        y = minY
        width = maxX - minX
        height = maxY - minY
    }

    func contains(x pointX: Int, y pointY: Int) -> Bool {
        pointX >= x && pointX < x + width && pointY >= y && pointY < y + height
    }

    func isValid(in frame: ScreenshotPixelBuffer) -> Bool {
        x >= 0 && y >= 0 && width > 0 && height > 0
            && x + width <= frame.width && y + height <= frame.height
    }
}

private struct ScreenshotPixelBuffer {
    let width: Int
    let height: Int
    let rgba: [UInt8]

    init(width: Int, height: Int, rgba: [UInt8]) {
        self.width = width
        self.height = height
        self.rgba = rgba
    }

    init?(pngData: Data) {
        guard let image = UIImage(data: pngData), let cgImage = image.cgImage else { return nil }
        self.init(cgImage: cgImage)
    }

    init?(cgImage: CGImage) {
        width = cgImage.width
        height = cgImage.height
        var pixels = [UInt8](repeating: 0, count: width * height * 4)
        guard let context = CGContext(
            data: &pixels,
            width: width,
            height: height,
            bitsPerComponent: 8,
            bytesPerRow: width * 4,
            space: CGColorSpaceCreateDeviceRGB(),
            bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
        ) else {
            return nil
        }
        context.interpolationQuality = .none
        context.draw(cgImage, in: CGRect(x: 0, y: 0, width: width, height: height))
        rgba = pixels
    }

    func hasSamePixels(as other: Self, outside region: ScreenshotPixelRect) -> Bool {
        guard width == other.width, height == other.height,
              rgba.count == other.rgba.count,
              region.isValid(in: self), region.isValid(in: other) else {
            return false
        }
        for y in 0..<height {
            for x in 0..<width where !region.contains(x: x, y: y) {
                let offset = (y * width + x) * 4
                for channel in 0..<4 where rgba[offset + channel] != other.rgba[offset + channel] {
                    return false
                }
            }
        }
        return true
    }

    func hasDifferentPixels(from other: Self, inside region: ScreenshotPixelRect) -> Bool {
        guard width == other.width, height == other.height,
              rgba.count == other.rgba.count,
              region.isValid(in: self), region.isValid(in: other) else {
            return false
        }
        for y in region.y..<(region.y + region.height) {
            for x in region.x..<(region.x + region.width) {
                let offset = (y * width + x) * 4
                for channel in 0..<4 where rgba[offset + channel] != other.rgba[offset + channel] {
                    return true
                }
            }
        }
        return false
    }
}

@MainActor
final class SheetLifecycleInteractionUITests: ScreenshotCaptureUITestCase {
    nonisolated(unsafe) private var probeTokens: [String: Int32] = [:]
    private let printerID = "10000000-0001-0000-0000-000000000001"

    override var additionalLaunchArguments: [String] {
        super.additionalLaunchArguments + ["--uitesting-sheet-lifecycle"]
    }

    override func setUp() {
        for name in ["printer-active", "picker-active", "qr-callback", "auto-selected",
                     "printer-deactivations", "picker-deactivations", "qr-callback-active",
                     "request-count", "active-spool", "bound-spool", "bound-toolhead", "response-status",
                     "parts-load"] {
            var token: Int32 = NOTIFY_TOKEN_INVALID
            XCTAssertEqual(
                notify_register_check("com.olyforge3d.printfarmer.sheet-lifecycle.\(name)", &token),
                UInt32(NOTIFY_STATUS_OK)
            )
            probeTokens[name] = token
            XCTAssertEqual(notify_set_state(token, 0), UInt32(NOTIFY_STATUS_OK))
        }
        super.setUp()
    }

    override func tearDown() {
        for token in probeTokens.values { notify_cancel(token) }
        probeTokens.removeAll()
        super.tearDown()
    }

    func testManualSpoolSelectionCommitsRequestAndUpdatesPrinter() throws {
        continueAfterFailure = true
        try openPicker()
        recordStage("picker-presented")
        try tap(app.buttons["spoolPicker.material.PETG"])
        try tap(app.buttons["spoolPicker.spool.3"])
        assertCommitted(operation: "active-spool")
    }

    func testGuidedSwapCommitsToolheadBindAndUpdatesPrinter() throws {
        continueAfterFailure = true
        try openPrinter()
        recordStage("before-guided-swap")
        try tap(app.buttons["diagnostic.guided.swap"])
        try require(app.navigationBars["Select Material"])
        recordStage("guided-picker-presented")
        XCTAssertEqual(probe("picker-active"), 2)
        try tap(app.buttons["spoolPicker.material.PETG"])
        try tap(app.buttons["spoolPicker.spool.3"])
        assertCommitted(operation: "bound-spool")
        XCTAssertEqual(probe("bound-toolhead"), 1, "Encoded toolhead index must be zero plus one.")
    }

    func testQRScanAutoSelectCommitsRequestAndUpdatesPrinter() throws {
        continueAfterFailure = true
        try openPicker()
        try tap(app.buttons["Scan QR code"])
        try require(app.buttons["diagnostic.qr.spool"])
        recordStage("qr-presented")
        try tap(app.buttons["diagnostic.qr.spool"])
        assertCommitted(operation: "active-spool")
        XCTAssertEqual(probe("qr-callback"), 3, "The real QR onScan callback must receive spool ID 3.")
        XCTAssertEqual(probe("auto-selected"), 3, "QR lookup must reach the picker's real onAutoSelect closure.")
        XCTAssertEqual(probe("qr-callback-active"), 2, "The picker must remain active during the QR callback.")
    }

    func testCancellingQRAndPickerDoesNotChangePrinter() throws {
        try openPicker()
        try tap(app.buttons["Scan QR code"])
        try require(app.navigationBars["Scan QR Code"])
        try tap(app.buttons["qrScanner.cancel"])
        try require(app.navigationBars["Select Material"])
        XCTAssertEqual(probe("picker-active"), 2)
        XCTAssertEqual(probe("request-count"), 0)
        try tap(app.buttons["spoolPicker.navigation"])
        try require(app.descendants(matching: .any)["printer.detail.panel.filament"])
        XCTAssertEqual(probe("request-count"), 0)
        XCTAssertEqual(probe("printer-active"), 2)
        XCTAssertEqual(probe("printer-deactivations"), 0)
        XCTAssertEqual(probe("picker-deactivations"), 1)
    }

    func testSelectedPartCancelAndAdjustmentRefreshesInventory() throws {
        app.terminate()
        app.launchArguments.append("--uitesting-sheet-parts-fixture")
        app.launchForPrintFarmerUITest()
        try tap(shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8))
        try tap(app.buttons["inventory.actions"])
        try tap(app.buttons["filament.printedParts"])
        let row = app.buttons["partsInventory.row.BRKT-01"]
        try tap(row)
        try require(app.steppers["partScan.deltaStepper"])
        let initialLoads = probe("parts-load")
        XCTAssertGreaterThan(initialLoads, 0)
        try tap(app.navigationBars["Mounting Bracket"].buttons["Done"])
        try require(row)
        XCTAssertEqual(probe("parts-load"), initialLoads, "Closing without changes must not refresh inventory.")

        try tap(row)
        try tap(app.buttons["partScan.applyAdjustment"])
        try require(app.staticTexts["New balance: 3"])
        let token = probeTokens["parts-load"]!
        let refreshed = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in
            var value: UInt64 = 0
            return notify_get_state(token, &value) == NOTIFY_STATUS_OK && value > initialLoads
        }, object: nil)
        XCTAssertEqual(XCTWaiter.wait(for: [refreshed], timeout: 10), .completed,
                       "A successful adjustment must refresh the still-active inventory.")
        try tap(app.navigationBars["Mounting Bracket"].buttons["Done"])
        try require(row)
    }

    func testPartsInventoryDoneAtLargestText() throws {
        app.launchArguments.removeAll {
            $0 == "-UIPreferredContentSizeCategoryName" || $0 == "UICTContentSizeCategoryL"
        }
        relaunchAppForTest(additionalArguments: [
            "--uitesting-sheet-parts-fixture",
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL"
        ])
        try tap(shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8))
        try tap(app.buttons["inventory.actions"])
        try tap(app.buttons["filament.printedParts"])
        try tap(app.buttons["partsInventory.done"])
        try require(app.buttons["inventory.actions"])
    }

    func testBinHarvestSelectionCancelAndSubmission() throws {
        app.terminate()
        app.launchArguments.append("--uitesting-sheet-bin-fixture")
        app.launchForPrintFarmerUITest()
        try tap(app.buttons["diagnostic.bin.open"])
        try require(app.navigationBars["Bin Scanned"])

        for submit in [false, true] {
            try tap(app.buttons["binScan.harvestShortcut"])
            try require(app.navigationBars["Select Completed Job"])
            try tap(app.buttons.containing(.staticText, identifier: "benchy_calibration.gcode").firstMatch)
            let bin = app.textFields["harvest.binCode"]
            try require(bin)
            XCTAssertEqual(bin.value as? String, "BIN-A1")
            if submit {
                let button = app.buttons["harvest.submit"]
                let form = app.collectionViews["harvest.form"]
                for _ in 0..<4 where !button.isHittable { form.swipeUp() }
                try tap(button)
                try tap(app.buttons["harvest.done"])
            } else {
                try tap(app.navigationBars["Harvest Plate"].buttons["Cancel"])
            }
            try require(app.navigationBars["Bin Scanned"])
        }
    }

    private func openPicker() throws {
        try openPrinter()
        try tap(app.buttons.matching(
            NSPredicate(format: "identifier CONTAINS %@", "/printer/change")
        ).firstMatch)
        try require(app.navigationBars["Select Material"])
        XCTAssertEqual(probe("picker-active"), 2)
    }

    private func openPrinter() throws {
        try tap(app.buttons["farm-card-\(printerID)"])
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        try require(selector)
        try tap(selector.buttons["Filament"])
        try require(app.descendants(matching: .any)["printer.detail.panel.filament"])
        recordStage("printer-before-picker")
        XCTAssertEqual(probe("printer-active"), 2)
    }

    private func assertCommitted(operation: String) {
        let token = probeTokens["response-status"]!
        let accepted = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in
            var state: UInt64 = 0
            return notify_get_state(token, &state) == NOTIFY_STATUS_OK && state == 200
        }, object: nil)
        let result = XCTWaiter.wait(for: [accepted], timeout: 10)
        recordStage("after-selection")
        XCTAssertEqual(result, .completed, "The authenticated API fixture must accept the actual selection request.")
        XCTAssertEqual(probe("request-count"), 1, "One selection must issue exactly one request.")
        XCTAssertEqual(probe(operation), 3, "The request must name selected spool 3.")
        XCTAssertFalse(app.navigationBars["Select Material"].exists)
        XCTAssertFalse(app.navigationBars["Select Spool"].exists)
        XCTAssertFalse(app.navigationBars["Scan QR Code"].exists)
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        if selector.waitForExistence(timeout: 5), selector.buttons["Filament"].isHittable {
            selector.buttons["Filament"].tap()
        }
        XCTAssertTrue(app.staticTexts["eSun PETG"].waitForExistence(timeout: 5),
                      "Post-dismissal printer UI must show the spool returned by the updated API fixture.")
        recordStage("printer-after-dismissal")
        XCTAssertEqual(probe("printer-active"), 2)
        XCTAssertEqual(probe("printer-deactivations"), 0)
        XCTAssertEqual(probe("picker-deactivations"), 1)
    }

    private func require(_ element: XCUIElement) throws {
        guard element.waitForExistence(timeout: 10) else {
            XCTFail("Required lifecycle test element is missing: \(element)")
            throw NSError(domain: "SheetLifecycle", code: 1)
        }
    }

    private func tap(_ element: XCUIElement) throws {
        try require(element)
        XCTAssertTrue(element.isHittable)
        element.tap()
    }

    private func probe(_ name: String) -> UInt64 {
        var value: UInt64 = 0
        XCTAssertEqual(notify_get_state(probeTokens[name]!, &value), UInt32(NOTIFY_STATUS_OK))
        return value
    }

    private func recordStage(_ name: String) {
        let values = probeTokens.keys.sorted().map { "\($0)=\(probe($0))" }.joined(separator: "\n")
        let trace = XCTAttachment(string: "stage=\(name)\n\(values)")
        trace.name = "lifecycle-\(name)"
        trace.lifetime = .keepAlways
        add(trace)
        let screenshot = XCTAttachment(screenshot: app.screenshot())
        screenshot.name = "lifecycle-\(name)"
        screenshot.lifetime = .keepAlways
        add(screenshot)
    }
}

@MainActor
class ScreenshotCaptureUITestCase: QueueUITestBase {
    var capturesCatalog: Bool { false }
    var captureThemeMode = "dark"
    var captureContentSize = "UICTContentSizeCategoryL"
    /// XCTest invokes teardown outside the main-actor-isolated test body.
    nonisolated(unsafe) private(set) var catalogAuditFailures: [String] = []
    override var waitsForNavigationReadiness: Bool { true }
    override var additionalLaunchArguments: [String] {
        [
            "--uitesting-issue3259-visual-acceptance",
            "--uitesting-app-store-screenshots",
        ] + renderProfileArguments
    }

    var renderProfileArguments: [String] {
        [
            "-pf_theme_mode", captureThemeMode,
            "-UIPreferredContentSizeCategoryName", captureContentSize,
            "-AppleLanguages", "(en)",
            "-AppleLocale", "en_US",
        ]
    }

    func captureScreens() throws {
        XCUIDevice.shared.orientation = .portrait
        let card = app.buttons["farm-card-10000000-0001-0000-0000-000000000001"]
        XCTAssertTrue(card.waitForExistence(timeout: 10))
        let eta = XCTNSPredicateExpectation(
            predicate: NSPredicate(format: "label CONTAINS %@", "38m left"),
            object: card
        )
        XCTAssertEqual(XCTWaiter.wait(for: [eta], timeout: 10), .completed)
        for label in ["Ready to seed", "Ready to harvest"] {
            let stateCard = app.descendants(matching: .any)
                .matching(NSPredicate(format: "label CONTAINS %@", label)).firstMatch
            XCTAssertTrue(
                stateCard.waitForExistence(timeout: 5) && stateCard.isHittable,
                "The Farm store image must show the \(label) card state."
            )
        }

        try capture("01-farm")

        card.tap()
        let status = app.descendants(matching: .any)["printer.detail.panel.status"]
        XCTAssertTrue(status.waitForExistence(timeout: 10))
        XCTAssertTrue(app.descendants(matching: .any)["printer.detail.hero"].exists)
        XCTAssertTrue(app.staticTexts.matching(NSPredicate(
            format: "label == %@", "Print progress 64 percent"
        )).firstMatch.waitForExistence(timeout: 8))
        // The fixture reports no layer data, so the Layer fact is omitted rather than shown as "--" (#3496).
        let facts = app.descendants(matching: .any)
        XCTAssertTrue(facts.matching(NSPredicate(
            format: "label BEGINSWITH %@ AND label CONTAINS %@", "Left", "38m"
        )).firstMatch.waitForExistence(timeout: 8))
        XCTAssertTrue(facts.matching(NSPredicate(format: "label BEGINSWITH %@", "Done at")).firstMatch.exists)
        XCTAssertFalse(facts.matching(NSPredicate(format: "label BEGINSWITH %@", "Layer")).firstMatch.exists)
        XCTAssertFalse(facts.matching(NSPredicate(
            format: "label == %@ OR label ENDSWITH %@", "--", ", --"
        )).firstMatch.exists)
        XCTAssertFalse(facts.matching(NSPredicate(format: "label CONTAINS[c] %@", "Unavailable")).firstMatch.exists)
        try capture("02-printer-status")

        // The redesigned Control tab opens on Tune while printing (#3496, #3540).
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Control"].tap()
        XCTAssertTrue(app.descendants(matching: .any)["printer.detail.panel.control"].waitForExistence(timeout: 8))
        let tune = app.buttons["printer.controls.segment.tune"]
        XCTAssertTrue(tune.waitForExistence(timeout: 8))
        XCTAssertTrue(tune.isSelected, "Control opens on Tune while printing.")
        XCTAssertTrue(app.otherElements["printer.controls.runtime"].waitForExistence(timeout: 8))
        try capture("06-printer-control")
        selector.buttons["Status"].tap()
        XCTAssertTrue(status.waitForExistence(timeout: 8))
        app.buttons["printer.detail.farm"].tap()

        let queue = shellDestinationButton(tabIdentifier: "tab.queue", timeout: 8)
        XCTAssertTrue(queue.exists)
        queue.tap()
        for section in ["printing", "queued"] {
            let heading = app.descendants(matching: .any)["jobList.section.\(section)"]
            XCTAssertTrue(heading.waitForExistence(timeout: 10))
            XCTAssertTrue(heading.isHittable, "Both queue bands must be visible in the store image.")
        }
        if UIDevice.current.userInterfaceIdiom == .pad {
            let retry = app.buttons["job.retry.30000000-0003-0000-0000-000000000009"]
            XCTAssertTrue(retry.waitForExistence(timeout: 10))
            XCTAssertTrue(retry.isEnabled)
        }
        try capture("03-queue")

        let filament = shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8)
        XCTAssertTrue(filament.exists)
        filament.tap()
        XCTAssertTrue(app.buttons["inventory.addSpool"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.buttons["inventory.filter.all"].waitForExistence(timeout: 10))
        XCTAssertFalse(app.staticTexts["Printer assignment unavailable"].exists)
        try capture("04-filament")

        app.buttons["navigation.scan"].tap()
        for identifier in ["scan.primary", "scan.nfc"] {
            let button = app.buttons[identifier]
            XCTAssertTrue(button.waitForExistence(timeout: 8))
            XCTAssertTrue(button.isEnabled)
        }
        try capture("05-scan")

        // A camera-equipped printer shows the camera header above full-width media (#3496 D2).
        relaunchAppForTest(additionalArguments: ["--uitesting-issue3496-camera-snapshot"])
        XCUIDevice.shared.orientation = .portrait
        let cameraCard = app.buttons["farm-card-10000000-0001-0000-0000-000000000001"]
        XCTAssertTrue(cameraCard.waitForExistence(timeout: 10))
        cameraCard.tap()
        let showCamera = app.buttons["Show camera"]
        XCTAssertTrue(showCamera.waitForExistence(timeout: 10))
        showCamera.tap()
        let cameraTitle = app.staticTexts["printer.detail.camera.title"]
        XCTAssertTrue(cameraTitle.waitForExistence(timeout: 10))
        XCTAssertEqual(cameraTitle.label, "Camera")
        XCTAssertTrue(app.descendants(matching: .any)["printer.detail.camera.media"].waitForExistence(timeout: 10))
        for identifier in ["printer.detail.camera.rotate", "printer.detail.camera.refresh"] {
            XCTAssertTrue(app.buttons[identifier].waitForExistence(timeout: 8), identifier)
        }
        try capture("07-printer-camera")
    }

    /// Waits for a settled frame, asserts on that rendering, then attaches it only if
    /// a confirming frame is byte-identical, so the assertions cover the exact image.
    func capture(_ name: String) throws {
        var deadline = ProcessInfo.processInfo.systemUptime + 20
        var previous: Data?
        var penultimate: Data?
        var identicalFrames = 0
        var auditedFrame: Data?
        var auditIssues: [String] = []
        while ProcessInfo.processInfo.systemUptime < deadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.5))
            let data = XCUIScreen.main.screenshot().pngRepresentation
            identicalFrames = data == previous ? identicalFrames + 1 : 0
            penultimate = previous
            previous = data
            guard identicalFrames >= 3 else { continue }
            if let auditedFrame, data != auditedFrame { continue }
            // Store images must never show an unresolved status (whole word, any case).
            if !capturesCatalog {
                let unknown = app.descendants(matching: .any)
                    .matching(NSPredicate(format: "label MATCHES[c] %@", "(?s).*\\bunknown\\b.*"))
                XCTAssertEqual(
                    unknown.count, 0,
                    "Store screen \(name) shows unknown text: \(unknown.allElementsBoundByIndex.map(\.label))"
                )
            }
            if capturesCatalog && auditedFrame == nil {
                // Handle every finding in the receipt; the catalog test fails
                // after all screens so one defect cannot hide later audits.
                try app.performAccessibilityAudit(for: .all) { issue in
                    let element = issue.element?.debugDescription ?? "Element unavailable"
                    auditIssues.append("\(issue.compactDescription): \(issue.detailedDescription)\n\(element)")
                    return true
                }
                try restoreAfterAccessibilityAudit(for: name)
                // The audit changes Dynamic Type temporarily. Require the original
                // bytes to settle again, without re-running the audit during restoration.
                auditedFrame = data
                deadline = ProcessInfo.processInfo.systemUptime + 20
                identicalFrames = 0
                previous = nil
                continue
            }
            let confirmed = XCUIScreen.main.screenshot()
            guard confirmed.pngRepresentation == data else {
                identicalFrames = 0
                continue
            }
            if capturesCatalog {
                let catalogImage = XCTAttachment(data: data, uniformTypeIdentifier: "public.png")
                catalogImage.name = "catalog-image-\(name)"
                catalogImage.lifetime = .keepAlways
                add(catalogImage)
                let receipt: [String: String] = [
                    "scenarioId": name,
                    "audit": auditIssues.isEmpty ? "passed" : "failed",
                    "auditIssues": auditIssues.joined(separator: "\n"),
                    "sha256": SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined(),
                    "appearance": captureThemeMode == "system"
                        ? (XCUIDevice.shared.appearance == .light ? "light" : "dark")
                        : captureThemeMode,
                    "themeMode": captureThemeMode,
                    "contentSize": captureContentSize,
                    "locale": Locale.current.identifier,
                    "orientation": XCUIDevice.shared.orientation == .portrait ? "portrait"
                        : (XCUIDevice.shared.orientation == .landscapeLeft
                            || XCUIDevice.shared.orientation == .landscapeRight ? "landscape" : "other"),
                    "device": ProcessInfo.processInfo.environment["SIMULATOR_MODEL_IDENTIFIER"] ?? "unknown",
                    "runtime": UIDevice.current.systemVersion,
                ]
                let receiptAttachment = XCTAttachment(
                    data: try JSONSerialization.data(withJSONObject: receipt, options: [.sortedKeys]),
                    uniformTypeIdentifier: "public.json"
                )
                receiptAttachment.name = "catalog-receipt-\(name)"
                receiptAttachment.lifetime = .keepAlways
                add(receiptAttachment)
                catalogAuditFailures.append(contentsOf: auditIssues.map { "\(name): \($0)" })
            } else {
                let attachment = XCTAttachment(screenshot: confirmed)
                attachment.name = "app-store-\(name)"
                attachment.lifetime = .keepAlways
                add(attachment)
            }
            return
        }
        if capturesCatalog {
            for (label, data) in [("audited", auditedFrame), ("previous", penultimate), ("last", previous)] {
                if let data {
                    let attachment = XCTAttachment(data: data, uniformTypeIdentifier: "public.png")
                    attachment.name = "catalog-unsettled-\(name)-\(label)"
                    attachment.lifetime = .keepAlways
                    add(attachment)
                }
            }
            let tree = XCTAttachment(string: app.debugDescription)
            tree.name = "catalog-unsettled-\(name)-accessibility-tree"
            tree.lifetime = .keepAlways
            add(tree)
            if !auditIssues.isEmpty {
                let issues = XCTAttachment(string: auditIssues.joined(separator: "\n"))
                issues.name = "catalog-unsettled-\(name)-audit-issues"
                issues.lifetime = .keepAlways
                add(issues)
            }
            let stage = auditedFrame == nil ? "initial rendering" : "restoration of the audited rendering"
            catalogAuditFailures.append(contentsOf: auditIssues.map { "\(name): \($0)" })
            catalogAuditFailures.append("\(name) did not settle within 20 seconds for \(stage).")
            return
        }
        let stage = auditedFrame == nil ? "initial rendering" : "restoration of the audited rendering"
        XCTFail("Store screen \(name) did not settle within 20 seconds for \(stage).")
    }

    private func restoreJobDetailScrollPositionAfterAudit() {
        let detail = app.scrollViews.containing(
            .button,
            identifier: "jobDetail.harvestToInventory"
        ).firstMatch
        let collapsedTitle = app.navigationBars.staticTexts["benchy calibration, G-code file"]
        guard detail.exists else { return }
        for _ in 0..<6 where collapsedTitle.exists {
            detail.swipeDown()
        }
    }

    func restoreAfterAccessibilityAudit(for name: String) throws {
        if name == "08-account" || name == "44-navigation-account" {
            let backButton = app.navigationBars["Account"].buttons["BackButton"]
            guard backButton.waitForExistence(timeout: 10), backButton.isHittable else {
                XCTFail("Account must expose its back button after the accessibility audit.")
                return
            }
            backButton.tap()
            let accountButton = app.buttons["navigation.account"].firstMatch
            guard accountButton.waitForExistence(timeout: 10), accountButton.isHittable else {
                XCTFail("The root must expose Account after dismissing the audited screen.")
                return
            }
            accountButton.tap()
            XCTAssertTrue(app.navigationBars["Account"].waitForExistence(timeout: 10))
        } else if name == "05-scan" {
            let done = app.navigationBars.buttons["Done"]
            guard done.waitForExistence(timeout: 10), done.isHittable else {
                XCTFail("\(name) must expose Done after the accessibility audit.")
                return
            }
            done.tap()
            let scan = app.buttons["navigation.scan"]
            guard scan.waitForExistence(timeout: 10), scan.isHittable else {
                XCTFail("The root must expose Scan after dismissing the audited screen.")
                return
            }
            scan.tap()
            XCTAssertTrue(app.buttons["scan.primary"].waitForExistence(timeout: 10))
        } else if name == "12-server-editor" {
            let cancel = app.navigationBars.buttons["Cancel"]
            guard cancel.waitForExistence(timeout: 10), cancel.isHittable else {
                XCTFail("Server editor must expose Cancel after the accessibility audit.")
                return
            }
            cancel.tap()
            let add = app.navigationBars["Servers"].buttons["Add Server"]
            guard add.waitForExistence(timeout: 10), add.isHittable else {
                XCTFail("Servers must expose Add Server after dismissing the audited editor.")
                return
            }
            add.tap()
            XCTAssertTrue(app.textFields["serverNameField"].waitForExistence(timeout: 10))
            XCTAssertTrue(app.textFields["serverURLField"].waitForExistence(timeout: 10))
        } else if name == "32-scan-permission-error" {
            let title = app.staticTexts["Scan Error"]
            let okay = app.buttons["OK"]
            guard okay.waitForExistence(timeout: 10), okay.isHittable else {
                XCTFail("Scan Error must expose OK after the accessibility audit.")
                return
            }
            okay.tap()
            let scan = app.buttons["scan.primary"]
            guard scan.waitForExistence(timeout: 10), scan.isHittable else {
                XCTFail("The scanner must be available after dismissing the synthetic error.")
                return
            }
            scan.tap()
            XCTAssertTrue(title.waitForExistence(timeout: 10))
        } else if name == "38-part-lookup" {
            let cancel = app.navigationBars["Printed Parts"].buttons["Cancel"]
            guard cancel.waitForExistence(timeout: 10), cancel.isHittable else {
                XCTFail("Part lookup must expose Cancel after the accessibility audit.")
                return
            }
            cancel.tap()
            let scan = app.buttons["inventory.scan"]
            guard scan.waitForExistence(timeout: 10), scan.isHittable else {
                XCTFail("Printed Parts must expose Scan after dismissing part lookup.")
                return
            }
            scan.tap()
            let lookup = app.buttons["inventory.partLookup"]
            guard lookup.waitForExistence(timeout: 10), lookup.isHittable else {
                XCTFail("Scan must expose part lookup after the accessibility audit.")
                return
            }
            lookup.tap()
            XCTAssertTrue(app.buttons["inventory.partLookup.row.BRKT-01"].waitForExistence(timeout: 10))
        } else if name == "20-material-picker" {
            let cancel = app.buttons["spoolPicker.navigation"]
            guard cancel.waitForExistence(timeout: 10), cancel.isHittable else {
                XCTFail("Material picker must expose Cancel after the accessibility audit.")
                return
            }
            cancel.tap()
            let change = app.buttons.matching(
                NSPredicate(format: "identifier CONTAINS %@", "/printer/change")
            ).firstMatch
            guard change.waitForExistence(timeout: 10), change.isHittable else {
                XCTFail("Filament must expose its spool picker after dismissal.")
                return
            }
            change.tap()
            XCTAssertTrue(app.navigationBars["Select Material"].waitForExistence(timeout: 10))
        } else if name == "39-qr-scanner-unavailable" {
            let cancel = app.buttons["qrScanner.cancel"]
            guard cancel.waitForExistence(timeout: 10), cancel.isHittable else {
                XCTFail("QR scanner must expose Cancel after the accessibility audit.")
                return
            }
            cancel.tap()
            let scan = app.buttons["Scan QR code"]
            guard scan.waitForExistence(timeout: 10), scan.isHittable else {
                XCTFail("Spool picker must expose Scan QR code after dismissing the scanner.")
                return
            }
            scan.tap()
            XCTAssertTrue(app.staticTexts["Scanner Unavailable"].waitForExistence(timeout: 10))
        } else if name == "14-parts-inventory" || name == "16-barcode-intake" {
            relaunchAppForTest(additionalArguments: [])
            let filament = shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8)
            guard filament.waitForExistence(timeout: 10), filament.isHittable else {
                XCTFail("\(name) must expose Filament after relaunch.")
                return
            }
            filament.tap()
            let actions = app.buttons["inventory.actions"]
            guard actions.waitForExistence(timeout: 10), actions.isHittable else {
                XCTFail("\(name) must expose inventory actions after relaunch.")
                return
            }
            actions.tap()
            let destination = app.buttons[
                name == "14-parts-inventory" ? "filament.printedParts" : "inventory.scan.barcodeIntake"
            ]
            guard destination.waitForExistence(timeout: 10), destination.isHittable else {
                XCTFail("\(name) must expose its destination after relaunch.")
                return
            }
            destination.tap()
            let title = name == "14-parts-inventory" ? "Printed Parts" : "Barcode Intake"
            XCTAssertTrue(app.navigationBars[title].waitForExistence(timeout: 10))
        } else if name == "19-harvest" {
            restoreHarvestSheetAfterAudit()
        } else if ["09-settings", "10-notifications", "28-offline-write-review"].contains(name) {
            let backButton = app.navigationBars.buttons["Account"]
            guard backButton.waitForExistence(timeout: 10) else {
                XCTFail("\(name) must expose the Account back button after the accessibility audit.")
                return
            }
            backButton.tap()
            let destination: String
            switch name {
            case "09-settings": destination = "settings"
            case "28-offline-write-review": destination = "offlineQueue"
            default: destination = "notifications"
            }
            let destinationButton = app.buttons["account.destination.\(destination)"]
            guard destinationButton.waitForExistence(timeout: 10), destinationButton.isHittable else {
                XCTFail("Account must expose \(destination) after dismissing the audited screen.")
                return
            }
            destinationButton.tap()
            let restored = name == "10-notifications"
                ? app.staticTexts["notifications.title"]
                : app.navigationBars[name == "09-settings" ? "Settings" : "Offline Queue"]
            XCTAssertTrue(restored.waitForExistence(timeout: 10), "\(name) must be restored after the audit.")
        } else if name == "52-inline-idle-sensors" {
            let heat = app.buttons["printer.controls.segment.heat"]
            guard heat.waitForExistence(timeout: 10), heat.isHittable else {
                XCTFail("Heat must be available to restore the audited sensors screen.")
                return
            }
            if !heat.isSelected {
                heat.tap()
            }
            let control = app.descendants(matching: .any)["printer.detail.panel.control"]
            let target = app.descendants(matching: .any)[
                "printer.controls.sensor.heater_generic chamber.TargetTemperature.value"
            ]
            for _ in 0..<4 where !target.isHittable { control.swipeUp() }
            XCTAssertTrue(target.waitForExistence(timeout: 10) && target.isHittable)
        } else if app.buttons["jobDetail.harvestToInventory"].exists {
            restoreJobDetailScrollPositionAfterAudit()
        }
    }

    private func restoreHarvestSheetAfterAudit() {
        let accessibilityCancel = app.buttons["harvest.cancel"]
        let cancel = accessibilityCancel.exists ? accessibilityCancel : app.buttons["Cancel"]
        guard cancel.waitForExistence(timeout: 10), cancel.isHittable else {
            XCTFail("Harvest must expose a hittable Cancel action after the accessibility audit.")
            return
        }
        cancel.tap()
        restoreJobDetailScrollPositionAfterAudit()
        let harvest = app.buttons["jobDetail.harvestToInventory"]
        let detail = app.scrollViews.containing(.button, identifier: "jobDetail.harvestToInventory").firstMatch
        for _ in 0..<4 where !harvest.isHittable {
            detail.swipeUp()
        }
        guard harvest.waitForExistence(timeout: 10), harvest.isHittable else {
            XCTFail("Job Detail must expose Harvest after dismissing the audited sheet.")
            return
        }
        harvest.tap()
        XCTAssertTrue(app.navigationBars["Harvest Plate"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.textFields["harvest.binCode"].waitForExistence(timeout: 10))
    }

    /// Captures an animated loading state only when its named activity indicator
    /// moves and every pixel outside that element's exact bounds remains identical.
    func captureAnimated(
        _ name: String,
        activityIdentifier: String,
        activityLabel: String
    ) throws {
        let activity = app.descendants(matching: .any)
            .matching(identifier: activityIdentifier).firstMatch
        guard activity.waitForExistence(timeout: 10), activity.isHittable,
              activity.label.contains(activityLabel) else {
            catalogAuditFailures.append("\(name) is missing its accessible active indicator.")
            return
        }

        let initialScreenshot = XCUIScreen.main.screenshot()
        let initialData = initialScreenshot.pngRepresentation
        guard let baseline = ScreenshotPixelBuffer(pngData: initialData),
              let region = ScreenshotPixelRect(
                points: activity.frame,
                window: app.windows.firstMatch.frame,
                imageWidth: baseline.width,
                imageHeight: baseline.height
              ),
              region.isValid(in: baseline) else {
            catalogAuditFailures.append("\(name) has an invalid spinner pixel region.")
            return
        }

        let beforeAudit = sampleAnimatedFrames(
            baseline: baseline,
            baselineData: initialData,
            region: region
        )
        var auditIssues: [String] = []
        try app.performAccessibilityAudit(for: .all) { issue in
            let element = issue.element?.debugDescription ?? "Element unavailable"
            auditIssues.append("\(issue.compactDescription): \(issue.detailedDescription)\n\(element)")
            return true
        }
        let afterAudit = sampleAnimatedFrames(
            baseline: baseline,
            baselineData: initialData,
            region: region
        )

        var contractIssues: [String] = []
        if !beforeAudit.staticPixelsMatch {
            contractIssues.append("static pixels changed before the accessibility audit")
        }
        if !beforeAudit.activityChanged {
            contractIssues.append("spinner pixels did not change before the accessibility audit")
        }
        if !afterAudit.staticPixelsMatch {
            contractIssues.append("static pixels changed after the accessibility audit")
        }
        if !afterAudit.activityChanged {
            contractIssues.append("spinner pixels did not change after the accessibility audit")
        }
        if !activity.exists || !activity.isHittable || !activity.label.contains(activityLabel) {
            contractIssues.append("accessible active indicator disappeared after the accessibility audit")
        }
        catalogAuditFailures.append(contentsOf: auditIssues.map { "\(name): \($0)" })
        catalogAuditFailures.append(contentsOf: contractIssues.map { "\(name): \($0)" })

        guard contractIssues.isEmpty, let finalData = afterAudit.finalFrame else {
            for (label, data) in [
                ("initial", initialData),
                ("last-before-audit", beforeAudit.finalFrame),
                ("last-after-audit", afterAudit.finalFrame),
            ] {
                if let data {
                    let attachment = XCTAttachment(data: data, uniformTypeIdentifier: "public.png")
                    attachment.name = "catalog-animated-\(name)-\(label)"
                    attachment.lifetime = .keepAlways
                    add(attachment)
                }
            }
            if !auditIssues.isEmpty {
                let attachment = XCTAttachment(string: auditIssues.joined(separator: "\n"))
                attachment.name = "catalog-animated-\(name)-audit-issues"
                attachment.lifetime = .keepAlways
                add(attachment)
            }
            let contract = XCTAttachment(string: contractIssues.joined(separator: "\n"))
            contract.name = "catalog-animated-\(name)-contract-failures"
            contract.lifetime = .keepAlways
            add(contract)
            return
        }

        let image = XCTAttachment(data: finalData, uniformTypeIdentifier: "public.png")
        image.name = "catalog-image-\(name)"
        image.lifetime = .keepAlways
        add(image)
        let receipt: [String: String] = [
            "scenarioId": name,
            "audit": auditIssues.isEmpty ? "passed" : "failed",
            "auditIssues": auditIssues.joined(separator: "\n"),
            "sha256": SHA256.hash(data: finalData).map { String(format: "%02x", $0) }.joined(),
            "appearance": captureThemeMode == "system"
                ? (XCUIDevice.shared.appearance == .light ? "light" : "dark")
                : captureThemeMode,
            "themeMode": captureThemeMode,
            "contentSize": captureContentSize,
            "locale": Locale.current.identifier,
            "orientation": XCUIDevice.shared.orientation == .portrait ? "portrait"
                : (XCUIDevice.shared.orientation == .landscapeLeft
                    || XCUIDevice.shared.orientation == .landscapeRight ? "landscape" : "other"),
            "device": ProcessInfo.processInfo.environment["SIMULATOR_MODEL_IDENTIFIER"] ?? "unknown",
            "runtime": UIDevice.current.systemVersion,
            "staticPixels": "exact outside activity bounds",
            "dynamicRegion": activityIdentifier,
            "dynamicPixels": "changed before and after audit",
            "maskedPixels": "activity element bounds only",
        ]
        let receiptAttachment = XCTAttachment(
            data: try JSONSerialization.data(withJSONObject: receipt, options: [.sortedKeys]),
            uniformTypeIdentifier: "public.json"
        )
        receiptAttachment.name = "catalog-receipt-\(name)"
        receiptAttachment.lifetime = .keepAlways
        add(receiptAttachment)
    }

    private func sampleAnimatedFrames(
        baseline: ScreenshotPixelBuffer,
        baselineData: Data,
        region: ScreenshotPixelRect
    ) -> (staticPixelsMatch: Bool, activityChanged: Bool, finalFrame: Data?) {
        var staticPixelsMatch = true
        var activityChanged = false
        var finalFrame: Data?
        for _ in 0..<4 {
            RunLoop.current.run(until: Date().addingTimeInterval(0.35))
            let data = XCUIScreen.main.screenshot().pngRepresentation
            guard let frame = ScreenshotPixelBuffer(pngData: data) else {
                staticPixelsMatch = false
                continue
            }
            staticPixelsMatch = staticPixelsMatch
                && baseline.hasSamePixels(as: frame, outside: region)
            activityChanged = activityChanged
                || baseline.hasDifferentPixels(from: frame, inside: region)
            finalFrame = data
        }
        if finalFrame == nil {
            finalFrame = baselineData
        }
        return (staticPixelsMatch, activityChanged, finalFrame)
    }
}

@MainActor
final class AppStoreScreenshotUITests: ScreenshotCaptureUITestCase {
    func testCaptureStoreScreens() throws {
        try captureScreens()
    }
}

@MainActor
final class CatalogVisualAccessibilityUITests: ScreenshotCaptureUITestCase {
    override var capturesCatalog: Bool { true }

    func testAnimatedCaptureContractMasksOnlySpinnerBounds() {
        let baseline = ScreenshotPixelBuffer(
            width: 4,
            height: 4,
            rgba: [UInt8](repeating: 0, count: 4 * 4 * 4)
        )
        let spinner = ScreenshotPixelRect(x: 1, y: 1, width: 2, height: 2)
        var changedSpinnerPixels = baseline.rgba
        changedSpinnerPixels[(1 * 4 + 1) * 4] = 255
        let changedSpinner = ScreenshotPixelBuffer(width: 4, height: 4, rgba: changedSpinnerPixels)
        XCTAssertTrue(baseline.hasSamePixels(as: changedSpinner, outside: spinner))
        XCTAssertTrue(baseline.hasDifferentPixels(from: changedSpinner, inside: spinner))

        var changedStaticPixels = baseline.rgba
        changedStaticPixels[(0 * 4 + 0) * 4] = 255
        let changedStatic = ScreenshotPixelBuffer(width: 4, height: 4, rgba: changedStaticPixels)
        XCTAssertFalse(baseline.hasSamePixels(as: changedStatic, outside: spinner))
        XCTAssertFalse(baseline.hasDifferentPixels(from: changedStatic, inside: spinner))
    }

    override func tearDownWithError() throws {
        let failures = catalogAuditFailures
        if !failures.isEmpty {
            XCTFail(failures.joined(separator: "\n"))
        }
        try super.tearDownWithError()
    }

    func testCaptureCatalogWithAccessibilityAudits() throws {
        try captureScreens()
    }

    func testCaptureAccount() throws {
        try openAccount()
        try capture("08-account")
    }

    func testCaptureNavigationAxis() throws {
        XCUIDevice.shared.orientation = .portrait
        for identifier in ["tab.farm", "tab.queue", "tab.filament"] {
            try require(shellDestinationButton(tabIdentifier: identifier, timeout: 8))
        }
        try require(app.buttons["navigation.scan"])
        try require(app.descendants(matching: .any)["navigation.account"])
        try tapRequired(shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8))
        try require(app.buttons["farm-card-10000000-0001-0000-0000-000000000001"])
        try capture("41-navigation-farm")
        try tapRequired(shellDestinationButton(tabIdentifier: "tab.queue", timeout: 8))
        try require(app.descendants(matching: .any)["jobList.section.queued"])
        try capture("42-navigation-queue")
        try openFilament()
        try capture("43-navigation-filament")
        try openAccount()
        try require(app.buttons["account.destination.settings"])
        try capture("44-navigation-account")
    }

    func testCaptureAppearanceAxis() throws {
        let previousAppearance = XCUIDevice.shared.appearance
        defer { XCUIDevice.shared.appearance = previousAppearance }
        XCUIDevice.shared.appearance = .light
        try relaunchProfile(theme: "light")
        try capture("47-appearance-light")
        try relaunchProfile(theme: "dark")
        try capture("48-appearance-dark")
        try relaunchProfile(theme: "system")
        XCTAssertEqual(XCUIDevice.shared.appearance, .light)
        try capture("49-appearance-system-light")
    }

    func testCaptureViewportAxis() throws {
        defer { XCUIDevice.shared.orientation = .portrait }
        try relaunchProfile(theme: "dark", contentSize: "UICTContentSizeCategoryAccessibilityXXXL")
        try capture("50-viewport-largest-text")
        try tapRequired(shellDestinationButton(tabIdentifier: "tab.queue", timeout: 8))
        try require(app.descendants(matching: .any)["jobList.section.printing"])
        try tapRequired(shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8))
        try requireFarmCard()
        try relaunchProfile(theme: "dark")
        XCUIDevice.shared.orientation = .landscapeLeft
        let deadline = ProcessInfo.processInfo.systemUptime + 10
        while app.windows.firstMatch.frame.width <= app.windows.firstMatch.frame.height
            && ProcessInfo.processInfo.systemUptime < deadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.2))
        }
        XCTAssertGreaterThan(app.windows.firstMatch.frame.width, app.windows.firstMatch.frame.height)
        try capture("51-viewport-landscape")
    }

    func testQueueHeadersAtLargestText() throws {
        func recentFailureHeights() throws -> (CGFloat, CGFloat, CGFloat) {
            let list = app.descendants(matching: .any)["jobList.root"]
            try require(list)
            let header = app.descendants(matching: .any)["jobList.section.recent-failures"]
            let retry = app.buttons["job.retry.30000000-0003-0000-0000-000000000009"]
            for _ in 0..<12 where !retry.isHittable { list.swipeUp() }
            try require(retry)
            let retryText = retry.staticTexts["Retry"]
            try require(retryText)
            let retryHeight = retryText.frame.height
            for _ in 0..<12 where !header.isHittable { list.swipeDown() }
            try require(header)
            let title = header.staticTexts["Recent failures"]
            let count = header.staticTexts["1"]
            try require(title)
            try require(count)
            return (title.frame.height, count.frame.height, retryHeight)
        }

        try tapRequired(shellDestinationButton(tabIdentifier: "tab.queue", timeout: 8))
        let normalHeights = try recentFailureHeights()

        try relaunchProfile(theme: "dark", contentSize: "UICTContentSizeCategoryAccessibilityXXXL")
        try tapRequired(shellDestinationButton(tabIdentifier: "tab.queue", timeout: 8))
        try require(app.descendants(matching: .any)["jobList.section.printing"])
        let list = app.descendants(matching: .any)["jobList.root"]
        try require(list)
        let queuedJob = app.buttons["job.row.32590000-0000-0000-0000-000000000106"]
        for _ in 0..<12 where !queuedJob.isHittable {
            list.swipeUp()
        }
        try require(queuedJob)
        let queuedJobName = queuedJob.staticTexts["gear_set_v4"]
        try require(queuedJobName)
        XCTAssertEqual(queuedJobName.label, "gear_set_v4")
        XCTAssertGreaterThan(queuedJobName.frame.height, 35)
        let retry = app.buttons["job.retry.30000000-0003-0000-0000-000000000009"]
        for _ in 0..<12 where !retry.isHittable {
            list.swipeUp()
        }
        XCTAssertTrue(retry.isHittable)
        XCTAssertGreaterThanOrEqual(retry.frame.width, 44)
        XCTAssertGreaterThan(retry.frame.height, 44)
        let heights = try recentFailureHeights()
        XCTAssertGreaterThan(heights.0, normalHeights.0)
        XCTAssertGreaterThan(heights.1, normalHeights.1)
        XCTAssertGreaterThan(heights.2, normalHeights.2)
        let history = app.buttons["jobList.history.open"]
        for _ in 0..<8 where !history.isHittable {
            list.swipeDown()
        }
        try tapRequired(history)
        try tapRequired(app.buttons["jobList.history.select"])
        try require(app.descendants(matching: .any)["jobList.history"])
    }

    private func relaunchProfile(
        theme: String, contentSize: String = "UICTContentSizeCategoryL"
    ) throws {
        captureThemeMode = theme
        captureContentSize = contentSize
        app.launchArguments = ["--uitesting"] + additionalLaunchArguments
        relaunchAppForTest(additionalArguments: [])
        XCUIDevice.shared.orientation = .portrait
        try requireFarmCard(restorePosition: true)
    }

    private func requireFarmCard(restorePosition: Bool = false) throws {
        let card = app.buttons["farm-card-10000000-0001-0000-0000-000000000001"]
        let identifiedList = app.scrollViews["farm.printerList"]
        let list = identifiedList.exists
            ? identifiedList
            : app.scrollViews.matching(identifier: "farm.root")
                .containing(.button, identifier: "farm-card-10000000-0001-0000-0000-000000000001")
                .firstMatch
        try require(list)
        var swipes = 0
        while !card.exists && swipes < 20 {
            list.swipeUp()
            swipes += 1
        }
        try require(card)
        if restorePosition {
            for _ in 0..<swipes { list.swipeDown() }
        }
    }

    func testCaptureIdleInlineControls() throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-issue3259-control-idle"])
        XCUIDevice.shared.orientation = .portrait
        try tapRequired(app.buttons["farm-card-10000000-0001-0000-0000-000000000001"])
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        try tapRequired(selector.buttons["Control"])
        try require(app.descendants(matching: .any)["printer.detail.panel.control"])
        let move = app.buttons["printer.controls.segment.move"]
        try require(move)
        XCTAssertTrue(move.isSelected)
        XCTAssertFalse(app.buttons["printer.controls.segment.tune"].isEnabled)
        try require(app.otherElements["printer.controls.position"])
        try require(app.otherElements["printer.controls.motion-group"])
        try require(app.buttons["printer.detail.control.emergencyStop"])
        for identifier in ["home.all", "home.xy", "home.z", "jog.step.1", "jog.step.10", "jog.step.50"] {
            try require(app.buttons["printer.controls.\(identifier)"])
        }
        // Inspect controls only: no motion, temperature, preset or emergency command.
        try capture("45-inline-idle-move")
        try tapRequired(app.buttons["printer.controls.segment.heat"])
        try require(app.staticTexts["printer.controls.hotend.measured"])
        XCTAssertEqual(app.staticTexts["printer.controls.hotend.measured"].label, "Current 24 degrees")
        XCTAssertEqual(app.staticTexts["printer.controls.bed.measured"].label, "Current 23 degrees")
        try require(app.buttons["printer.controls.hotend.increase"])
        XCTAssertTrue(app.buttons["printer.controls.hotend.increase"].isEnabled)
        try require(app.buttons["printer.detail.control.emergencyStop"])
        try capture("46-inline-idle-heat")
    }

    func testPositionReadoutsAreStaticText() throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-issue3259-control-idle"])
        try tapRequired(app.buttons["farm-card-10000000-0001-0000-0000-000000000001"])
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        try tapRequired(selector.buttons["Control"])
        for axis in ["x", "y", "z"] {
            let readout = app.staticTexts["printer.controls.position.\(axis)"]
            try require(readout)
            XCTAssertTrue(readout.label.contains("position"))
        }
    }

    func testCaptureIdleSensors() throws {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-control-idle", "--uitesting-issue3496-tune-sensors"
        ])
        XCUIDevice.shared.orientation = .portrait
        try tapRequired(app.buttons["farm-card-10000000-0001-0000-0000-000000000001"])
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        try tapRequired(selector.buttons["Control"])
        try tapRequired(app.buttons["printer.controls.segment.heat"])
        let control = app.descendants(matching: .any)["printer.detail.panel.control"]
        let sensor = "printer.controls.sensor.heater_generic chamber.TargetTemperature"
        let target = app.descendants(matching: .any)["\(sensor).value"]
        for _ in 0..<4 where !target.isHittable { control.swipeUp() }
        try require(target)
        try require(app.buttons["\(sensor).increase"])
        XCTAssertTrue(app.buttons["\(sensor).increase"].isEnabled)
        try require(app.buttons["\(sensor).decrease"])
        // Present the synthetic heater controls without changing their targets.
        try capture("52-inline-idle-sensors")
    }

    func testCaptureSettings() throws {
        try openAccount()
        try tapRequired(app.buttons["account.destination.settings"])
        try require(app.navigationBars["Settings"])
        try capture("09-settings")
    }

    func testSettingsPickersAtLargestText() throws {
        try relaunchProfile(theme: "dark", contentSize: "UICTContentSizeCategoryAccessibilityXXXL")
        try openAccount()
        try tapRequired(app.buttons["account.destination.settings"])
        func scrollSettingsRowIntoView(_ row: XCUIElement) throws {
            try require(row)
            for _ in 0..<8 {
                let start = app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
                if row.frame.minY < app.navigationBars["Settings"].frame.maxY {
                    start.press(
                        forDuration: 0.05,
                        thenDragTo: app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.66))
                    )
                } else if row.frame.maxY > app.frame.maxY - 80 {
                    start.press(
                        forDuration: 0.05,
                        thenDragTo: app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.34))
                    )
                } else if row.isHittable {
                    return
                } else {
                    break
                }
            }
            XCTFail("Settings row did not become fully visible and hittable: \(row)\n\(app.debugDescription)")
            throw CatalogNavigationError.missingElement
        }
        let theme = app.buttons["Theme"]
        try require(theme)
        XCTAssertEqual(theme.value as? String, "PrintFarmer Dark")
        XCTAssertGreaterThan(theme.frame.height, 130)
        let screenshot = XCTAttachment(screenshot: app.screenshot())
        screenshot.name = "settings-pickers-largest"
        screenshot.lifetime = .keepAlways
        add(screenshot)
        try scrollSettingsRowIntoView(theme)
        try tapRequired(theme)
        try tapRequired(app.buttons["Light"])
        try require(theme)
        XCTAssertEqual(theme.value as? String, "Light")

        let format = app.buttons["Write Format"]
        try scrollSettingsRowIntoView(format)
        if format.frame.width < 500 {
            XCTAssertGreaterThan(format.frame.height, 130)
        }
        guard let previousFormat = format.value as? String else {
            XCTFail("Write Format did not expose its selected value")
            return
        }
        let nextFormat = previousFormat == "OpenSpool" ? "OpenPrintTag" : "OpenSpool"
        let description = nextFormat == "OpenSpool"
            ? "JSON format used by Bambu Lab and other OpenSpool-compatible printers."
            : "OpenPrintTag CBOR payload in an application/vnd.openprinttag NDEF record."
        let formatScreenshot = XCTAttachment(screenshot: app.screenshot())
        formatScreenshot.name = "settings-format-largest"
        formatScreenshot.lifetime = .keepAlways
        add(formatScreenshot)
        try tapRequired(format)
        try tapRequired(app.buttons[nextFormat])
        try require(format)
        XCTAssertEqual(format.value as? String, nextFormat)
        let formatDescription = app.staticTexts[description]
        for _ in 0..<4 where !formatDescription.exists {
            app.swipeUp()
        }
        try require(formatDescription)

        try scrollSettingsRowIntoView(format)
        try tapRequired(format)
        try tapRequired(app.buttons[previousFormat])
        try require(format)
        XCTAssertEqual(format.value as? String, previousFormat)
        try scrollSettingsRowIntoView(theme)
        try tapRequired(theme)
        try tapRequired(app.buttons["PrintFarmer Dark"])
        try require(theme)
        XCTAssertEqual(theme.value as? String, "PrintFarmer Dark")
    }

    func testCaptureNotifications() throws {
        try openAccount()
        try tapRequired(app.buttons["account.destination.notifications"])
        try require(app.staticTexts["notifications.title"])
        try capture("10-notifications")
    }

    func testNotificationRetryTouchTarget() throws {
        try openAccount()
        try tapRequired(app.buttons["account.destination.notifications"])
        let retry = app.buttons["notifications.retry"]
        try require(retry)
        XCTAssertGreaterThanOrEqual(retry.frame.width, 44)
        XCTAssertGreaterThanOrEqual(retry.frame.height, 44)
    }

    func testCaptureServersAndEditor() throws {
        try openAccount()
        try tapRequired(app.buttons["account.destination.manageServers"])
        try require(app.navigationBars["Servers"])
        try require(app.descendants(matching: .any)["serversList"])
        try capture("11-servers")
        try tapRequired(app.navigationBars["Servers"].buttons["Add Server"])
        try require(app.textFields["serverNameField"])
        try require(app.textFields["serverURLField"])
        try capture("12-server-editor")
    }

    func testServerEditorCancelAtLargestText() throws {
        app.launchArguments.removeAll {
            $0 == "-UIPreferredContentSizeCategoryName" || $0 == "UICTContentSizeCategoryL"
        }
        relaunchAppForTest(additionalArguments: [
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL"
        ])
        try openAccount()
        try tapRequired(app.buttons["account.destination.manageServers"])
        try tapRequired(app.navigationBars["Servers"].buttons["Add Server"])
        try require(app.textFields["serverURLField"])
        let cancel = app.buttons["serverEditor.cancel"]
        try tapRequired(cancel)
        try require(app.navigationBars["Servers"])
    }

    func testServerEditorAddEditSaveAndCancel() throws {
        try openAccount()
        try tapRequired(app.buttons["account.destination.manageServers"])
        let add = app.navigationBars["Servers"].buttons["Add Server"]
        try tapRequired(add)
        let cancelledName = app.textFields["serverNameField"]
        try tapRequired(cancelledName)
        cancelledName.typeText("Cancelled Server")
        try tapRequired(app.navigationBars["Add Server"].buttons["Cancel"])
        try require(add)
        XCTAssertFalse(app.staticTexts["Cancelled Server"].exists)

        try tapRequired(add)
        let name = app.textFields["serverNameField"]
        let url = app.textFields["serverURLField"]
        try tapRequired(name)
        name.typeText("Fixture Server")
        try tapRequired(url)
        url.typeText("http://127.0.0.1:1\n")
        try tapRequired(app.buttons["saveServerButton"])

        try openAccount()
        try tapRequired(app.buttons["account.destination.manageServers"])
        let row = app.descendants(matching: .any).matching(
            NSPredicate(format: "label BEGINSWITH %@", "Fixture Server,")
        ).firstMatch
        try require(row)
        row.press(forDuration: 1)
        try tapRequired(app.buttons["Edit"])
        let editName = app.textFields["serverNameField"]
        try tapRequired(editName)
        editName.typeText(" Cancelled")
        try tapRequired(app.navigationBars["Edit Server"].buttons["Cancel"])
        try require(row)

        row.press(forDuration: 1)
        try tapRequired(app.buttons["Edit"])
        try tapRequired(editName)
        XCTAssertEqual(editName.value as? String, "Fixture Server")
        editName.typeText(" Updated")
        try tapRequired(app.buttons["saveServerButton"])
        try openAccount()
        try tapRequired(app.buttons["account.destination.manageServers"])
        let updated = app.descendants(matching: .any).matching(
            NSPredicate(format: "label BEGINSWITH %@", "Fixture Server Updated,")
        ).firstMatch
        try require(updated)
        XCTAssertFalse(row.exists)
    }

    func testCaptureAddSpool() throws {
        try openFilament()
        try tapRequired(app.buttons["inventory.addSpool"])
        try require(app.staticTexts["addSpool.title"])
        try capture("13-add-spool")
    }

    func testAddSpoolSaveAndCancelLifecycle() throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-add-spool-lifecycle"])
        try openFilament()
        let allFilter = app.buttons["inventory.filter.all"]
        XCTAssertEqual(allFilter.label, "All 8")
        try tapRequired(app.buttons["inventory.addSpool"])
        try tapRequired(app.buttons["addSpool.cancel"])
        XCTAssertFalse(app.staticTexts["addSpool.title"].waitForExistence(timeout: 2))
        XCTAssertEqual(allFilter.label, "All 8")

        try tapRequired(app.buttons["inventory.addSpool"])
        let picker = app.buttons["addSpool.filament"]
        try tapRequired(picker)
        let filament = app.buttons.matching(
            NSPredicate(format: "label BEGINSWITH %@", "#1 · Prusament PLA")
        ).firstMatch
        try tapRequired(filament)
        if filament.waitForExistence(timeout: 2) {
            XCTAssertTrue(filament.isSelected)
            app.navigationBars["Existing Filament"].buttons["BackButton"].tap()
        }
        try require(picker)
        XCTAssertTrue((picker.value as? String)?.contains("Prusament PLA") == true)
        let save = app.buttons["addSpool.save"]
        try tapRequired(save)
        XCTAssertFalse(app.staticTexts["addSpool.title"].waitForExistence(timeout: 5))
        let countUpdated = XCTNSPredicateExpectation(predicate: NSPredicate(format: "label == %@", "All 9"), object: allFilter)
        XCTAssertEqual(XCTWaiter.wait(for: [countUpdated], timeout: 10), .completed)
        let created = app.descendants(matching: .any)["inventory.spool.9001"]
        let inventory = app.collectionViews["inventory.spoolList"]
        for _ in 0..<8 where !created.exists { inventory.swipeUp() }
        try require(created)
        XCTAssertTrue(created.label.contains("Prusament PLA"))
    }

    func testAddSpoolAtLargestText() throws {
        try relaunchProfile(theme: "dark", contentSize: "UICTContentSizeCategoryAccessibilityXXXL")
        try openFilament()
        let destination = app.buttons["sidebar.filament"].exists
            ? app.buttons["sidebar.filament"] : app.buttons["tab.filament"]
        let destinationText = destination.staticTexts["Filament"]
        XCTAssertTrue(destinationText.exists)
        XCTAssertGreaterThan(destinationText.frame.width, 120, "Filament must not wrap mid-word")
        XCTAssertLessThanOrEqual(destinationText.frame.maxX, app.windows.firstMatch.frame.maxX, "Selected destination must be fully visible")
        try require(app.buttons["inventory.filter.all"])
        XCTAssertTrue(app.buttons["inventory.filter.all"].isHittable)
        let filters = app.descendants(matching: .any)["inventory.filters"]
        let all = app.buttons["inventory.filter.all"]
        let loaded = app.buttons["inventory.filter.loaded"]
        XCTAssertTrue(loaded.waitForExistence(timeout: 5))
        XCTAssertEqual(all.frame.midY, loaded.frame.midY, accuracy: 1)
        XCTAssertGreaterThan(loaded.frame.width, 120, "Loaded must not wrap within a narrow chip")
        let filterScreenshot = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        filterScreenshot.name = "filament-largest-filters"
        filterScreenshot.lifetime = .keepAlways
        add(filterScreenshot)
        let originalX = all.frame.minX
        filters.swipeLeft()
        XCTAssertLessThan(all.frame.minX, originalX - 16, "Large filters must scroll")
        try tapRequired(app.buttons["inventory.addSpool"])
        try require(app.staticTexts["addSpool.title"])
        let filamentPicker = app.buttons["addSpool.filament"]
        for _ in 0..<8 where !filamentPicker.isHittable { app.swipeUp() }
        XCTAssertTrue(filamentPicker.isHittable)
        XCTAssertEqual(filamentPicker.value as? String, "Select a filament")
        let pickerScreenshot = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        pickerScreenshot.name = "add-spool-largest-filament-picker"
        pickerScreenshot.lifetime = .keepAlways
        add(pickerScreenshot)
        filamentPicker.tap()
        let filament = app.buttons.matching(
            NSPredicate(format: "label BEGINSWITH %@", "#1 · Prusament PLA")
        ).firstMatch
        guard filament.waitForExistence(timeout: 10) else { XCTFail("Missing filament option"); return }
        filament.tap()
        if filament.waitForExistence(timeout: 2) {
            XCTAssertTrue(filament.isSelected)
            app.navigationBars["Existing Filament"].buttons["BackButton"].tap()
        }
        XCTAssertTrue(filamentPicker.waitForExistence(timeout: 10))
        XCTAssertTrue((filamentPicker.value as? String)?.contains("Prusament PLA") == true)
        for label in ["Total weight in grams", "Spool weight in grams"] {
            let field = app.textFields[label]
            for _ in 0..<8 where !field.isHittable { app.swipeUp() }
            XCTAssertTrue(field.isHittable, "\(label) must remain reachable")
            XCTAssertGreaterThanOrEqual(field.frame.height, 44)
        }
        let screenshot = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        screenshot.name = "add-spool-largest-weight"
        screenshot.lifetime = .keepAlways
        add(screenshot)
    }

    func testShellDestinationsAtLargestText() throws {
        try relaunchProfile(theme: "dark", contentSize: "UICTContentSizeCategoryAccessibilityXXXL")
        for name in ["queue", "filament", "farm"] {
            let destination = shellDestinationButton(tabIdentifier: "tab.\(name)", timeout: 10)
            destination.tap()
            XCTAssertTrue(destination.isSelected, "\(name) must remain reachable")
            let text = destination.staticTexts[name.capitalized]
            XCTAssertTrue(text.exists)
            XCTAssertGreaterThanOrEqual(text.frame.minX, app.windows.firstMatch.frame.minX)
            XCTAssertLessThanOrEqual(text.frame.maxX, app.windows.firstMatch.frame.maxX)
        }
    }

    func testCapturePartsAndSelectedPart() throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-catalog-read-only", "--uitesting-catalog-parts"])
        try openFilament()
        try tapRequired(app.buttons["inventory.actions"])
        try tapRequired(app.buttons["filament.printedParts"])
        try require(app.navigationBars["Printed Parts"])
        let bracket = app.buttons["partsInventory.row.BRKT-01"]
        try require(bracket)
        try capture("14-parts-inventory")
        try tapRequired(bracket)
        try require(app.staticTexts["Part Details"])
        try require(app.steppers["partScan.deltaStepper"])
        try require(app.buttons["partScan.applyAdjustment"])
        try capture("15-selected-part")
    }

    func testCaptureBarcodeIntake() throws {
        try openFilament()
        try tapRequired(app.buttons["inventory.actions"])
        try tapRequired(app.buttons["inventory.scan.barcodeIntake"])
        try require(app.navigationBars["Barcode Intake"])
        try capture("16-barcode-intake")
    }

    func testBarcodeEmptyStateTextScalesAtAccessibilitySize() throws {
        let description = "Scanned spools will appear here and can be edited later from inventory."
        try openFilament()
        try tapRequired(app.buttons["inventory.actions"])
        try tapRequired(app.buttons["inventory.scan.barcodeIntake"])
        let normalText = app.staticTexts[description]
        let normalTitle = app.staticTexts["No Imports Yet"]
        let normalHeader = app.staticTexts["Imported This Session (0)"]
        let normalList = app.descendants(matching: .any)["barcodeIntake.list"]
        try require(normalList)
        for _ in 0..<4 where !normalHeader.exists {
            normalList.swipeUp()
        }
        try require(normalHeader)
        let normalHeaderHeight = normalHeader.frame.height
        for _ in 0..<4 where !normalText.exists || !normalTitle.exists {
            normalList.swipeUp()
        }
        try require(normalText)
        try require(normalTitle)
        let normalHeight = normalText.frame.height
        let normalTitleHeight = normalTitle.frame.height

        var launchArguments = app.launchArguments
        guard let sizeArgumentIndex = launchArguments.firstIndex(of: "-UIPreferredContentSizeCategoryName"),
              launchArguments.indices.contains(sizeArgumentIndex + 1) else {
            XCTFail("The normal Dynamic Type launch category is required for comparison.")
            return
        }
        launchArguments[sizeArgumentIndex + 1] = "UICTContentSizeCategoryAccessibilityXXXL"
        app.launchArguments = launchArguments
        relaunchAppForTest(additionalArguments: ["--uitesting-catalog-read-only"])

        try openFilament()
        try tapRequired(app.buttons["inventory.actions"])
        try tapRequired(app.buttons["inventory.scan.barcodeIntake"])
        let accessibilityText = app.staticTexts[description]
        let accessibilityTitle = app.staticTexts["No Imports Yet"]
        let accessibilityHeader = app.staticTexts["Imported This Session (0)"]
        let accessibilityList = app.descendants(matching: .any)["barcodeIntake.list"]
        try require(accessibilityList)
        for _ in 0..<12 where !accessibilityHeader.exists {
            accessibilityList.swipeUp()
        }
        try require(accessibilityHeader)
        let accessibilityHeaderHeight = accessibilityHeader.frame.height
        for _ in 0..<12 where !accessibilityText.exists || !accessibilityTitle.exists {
            accessibilityList.swipeUp()
        }
        try require(accessibilityText)
        try require(accessibilityTitle)
        XCTAssertGreaterThan(
            accessibilityText.frame.height,
            normalHeight + 20,
            "The empty-state description should grow at the largest Dynamic Type size."
        )
        XCTAssertGreaterThan(
            accessibilityTitle.frame.height,
            normalTitleHeight + 10,
            "The empty-state title should grow at the largest Dynamic Type size."
        )
        XCTAssertGreaterThan(
            accessibilityHeaderHeight,
            normalHeaderHeight + 10,
            "The imported-session section header should grow at the largest Dynamic Type size."
        )
    }

    func testCapturePartLookup() throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-catalog-read-only", "--uitesting-catalog-parts"])
        try openFilament()
        try tapRequired(app.buttons["inventory.actions"])
        try tapRequired(app.buttons["filament.printedParts"])
        try require(app.buttons["partsInventory.row.BRKT-01"])
        try tapRequired(app.buttons["inventory.scan"])
        try tapRequired(app.buttons["inventory.partLookup"])
        try require(app.buttons["inventory.partLookup.row.BRKT-01"])
        try require(app.buttons["Cancel"])
        try capture("38-part-lookup")
    }

    func testCaptureNFCWritePreview() throws {
        try openFilament()
        let spool = app.descendants(matching: .any)["inventory.spool.3"]
        try require(spool)
        guard spool.isHittable else {
            XCTFail("Synthetic spool must be visible before opening its context menu.")
            throw CatalogNavigationError.missingElement
        }
        spool.press(forDuration: 1)
        try tapRequired(app.buttons["Write NFC Tag"])
        try require(app.navigationBars["Write NFC Tag"])
        try require(app.buttons["Write Tag"])
        // Preview only: never invoke the NFC session or submit a spool update.
        try capture("40-nfc-write-preview")
    }

    func testNFCWritePreviewAtLargestText() throws {
        try relaunchProfile(theme: "dark", contentSize: "UICTContentSizeCategoryAccessibilityXXXL")
        try openFilament()
        let filters = app.descendants(matching: .any)["inventory.filters"]
        let petg = app.buttons["inventory.filter.material.PETG"]
        try require(filters)
        let more = app.buttons["inventory.filter.more"]
        if !petg.exists {
            try require(more)
            for _ in 0..<4 where !filters.frame.contains(more.frame) {
                filters.swipeLeft()
            }
            try tapRequired(more)
        } else {
            for _ in 0..<4 where !filters.frame.contains(petg.frame) {
                filters.swipeLeft()
            }
        }
        try require(petg)
        try tapRequired(petg)
        let spool = app.descendants(matching: .any)["inventory.spool.3"]
        let inventory = app.collectionViews["inventory.spoolList"]
        try require(inventory)
        for _ in 0..<12 where !spool.isHittable {
            inventory.swipeUp()
        }
        guard spool.exists && spool.isHittable else {
            XCTFail("The spool must be reachable at the largest text size.\n\(app.debugDescription)")
            return
        }
        spool.press(forDuration: 1)
        try tapRequired(app.buttons["Write NFC Tag"])
        try require(app.buttons["Write Tag"])
        let preview = app.scrollViews["nfcWrite.preview"]
        try require(preview)
        let finalField = app.staticTexts["spool_id"]
        let write = app.buttons["Write Tag"]
        for _ in 0..<8 where !finalField.isHittable || finalField.frame.maxY > write.frame.minY {
            preview.swipeUp()
        }
        XCTAssertTrue(finalField.isHittable)
        XCTAssertLessThanOrEqual(finalField.frame.maxY, write.frame.minY)
        XCTAssertTrue(write.isHittable)
    }

    func testCaptureHistoryJobAndHarvest() throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-catalog-read-only", "--uitesting-catalog-history"])
        XCUIDevice.shared.orientation = .portrait
        openJobHistoryMenuAndSelect()
        try require(app.descendants(matching: .any)["jobList.history"])
        let done = app.buttons["Done"]
        try require(done)
        XCTAssertGreaterThanOrEqual(done.frame.height, 44)
        let job = app.buttons["job.row.30000000-0003-0000-0000-000000000007"]
        try require(job)
        try capture("17-job-history")
        try tapRequired(job)
        try require(app.buttons["jobDetail.harvestToInventory"])
        try capture("18-job-detail")
        let harvest = app.buttons["jobDetail.harvestToInventory"]
        let detail = app.scrollViews.containing(.button, identifier: "jobDetail.harvestToInventory").firstMatch
        for _ in 0..<4 where !harvest.isHittable { detail.swipeUp() }
        try tapRequired(harvest)
        try require(app.navigationBars["Harvest Plate"])
        try require(app.textFields["harvest.binCode"])
        try require(app.buttons["harvest.submit"])
        try capture("19-harvest")
    }

    func testHarvestTextScalesAtAccessibilitySize() throws {
        func openHarvest() throws {
            relaunchAppForTest(additionalArguments: ["--uitesting-catalog-read-only", "--uitesting-catalog-history"])
            XCUIDevice.shared.orientation = .portrait
            openJobHistoryMenuAndSelect()
            try tapRequired(app.buttons["job.row.30000000-0003-0000-0000-000000000007"])
            let harvest = app.buttons["jobDetail.harvestToInventory"]
            let detail = app.scrollViews.containing(.button, identifier: "jobDetail.harvestToInventory").firstMatch
            for _ in 0..<4 where !harvest.isHittable {
                detail.swipeUp()
            }
            try tapRequired(harvest)
            try require(app.navigationBars["Harvest Plate"])
        }

        captureContentSize = "UICTContentSizeCategoryL"
        app.launchArguments = ["--uitesting"] + additionalLaunchArguments
        try openHarvest()
        let normalForm = app.collectionViews.firstMatch
        try require(normalForm)
        let normalFooter = app.staticTexts[
            "Quantities are prefilled from the plate's output mapping. Adjust if the actual harvested count differs."
        ]
        let normalHeader = app.staticTexts["Destination Bin"]
        let normalScanLabel = app.staticTexts["Scan or Select Bin"]
        try require(normalFooter)
        try require(normalHeader)
        try require(normalScanLabel)
        let normalFooterHeight = normalFooter.frame.height
        let normalHeaderHeight = normalHeader.frame.height
        let normalScanHeight = normalScanLabel.frame.height

        captureContentSize = "UICTContentSizeCategoryAccessibilityXXXL"
        app.launchArguments = ["--uitesting"] + additionalLaunchArguments
        try openHarvest()
        let accessibilityForm = app.collectionViews.firstMatch
        try require(accessibilityForm)
        let accessibilityCancel = app.buttons["harvest.cancel"]
        try require(accessibilityCancel)
        XCTAssertTrue(accessibilityCancel.isHittable)
        XCTAssertGreaterThanOrEqual(accessibilityCancel.frame.height, 44)
        let accessibilityFooter = app.staticTexts[
            "Quantities are prefilled from the plate's output mapping. Adjust if the actual harvested count differs."
        ]
        let accessibilityHeader = app.staticTexts["Destination Bin"]
        let accessibilityScanLabel = app.staticTexts["Scan or Select Bin"]
        for _ in 0..<12 where !accessibilityFooter.exists {
            accessibilityForm.swipeUp()
        }
        try require(accessibilityFooter)
        let accessibilityFooterHeight = accessibilityFooter.frame.height
        for _ in 0..<12 where !accessibilityHeader.exists {
            accessibilityForm.swipeUp()
        }
        try require(accessibilityHeader)
        let accessibilityHeaderHeight = accessibilityHeader.frame.height
        for _ in 0..<12 where !accessibilityScanLabel.exists {
            accessibilityForm.swipeUp()
        }
        try require(accessibilityScanLabel)
        XCTAssertGreaterThan(accessibilityFooterHeight, normalFooterHeight + 20)
        XCTAssertGreaterThan(accessibilityHeaderHeight, normalHeaderHeight + 10)
        XCTAssertGreaterThan(accessibilityScanLabel.frame.height, normalScanHeight + 10)
    }

    func testJobHistoryDoneScalesAtAccessibilitySize() throws {
        func openHistory() throws {
            relaunchAppForTest(additionalArguments: ["--uitesting-catalog-read-only", "--uitesting-catalog-history"])
            XCUIDevice.shared.orientation = .portrait
            openJobHistoryMenuAndSelect()
            try require(app.descendants(matching: .any)["jobList.history"])
        }

        captureContentSize = "UICTContentSizeCategoryL"
        app.launchArguments = ["--uitesting"] + additionalLaunchArguments
        try openHistory()
        let normalDone = app.buttons["jobList.history.done"]
        try require(normalDone)
        let normalDoneHeight = normalDone.frame.height

        captureContentSize = "UICTContentSizeCategoryAccessibilityXXXL"
        app.launchArguments = ["--uitesting"] + additionalLaunchArguments
        try openHistory()
        let accessibilityDone = app.buttons["jobList.history.done"]
        try require(accessibilityDone)
        XCTAssertTrue(accessibilityDone.isHittable)
        XCTAssertGreaterThan(accessibilityDone.frame.height, normalDoneHeight + 10)
    }

    func testJobDetailsAtLargestText() throws {
        captureContentSize = "UICTContentSizeCategoryAccessibilityXXXL"
        app.launchArguments = ["--uitesting"] + additionalLaunchArguments
        relaunchAppForTest(additionalArguments: ["--uitesting-catalog-read-only", "--uitesting-catalog-history"])
        XCUIDevice.shared.orientation = .portrait
        openJobHistoryMenuAndSelect()
        let historyJob = app.buttons["job.row.30000000-0003-0000-0000-000000000007"]
        try require(historyJob)
        let historyTitle = historyJob.staticTexts["benchy_calibration.gcode"]
        try require(historyTitle)
        XCTAssertGreaterThan(historyTitle.frame.height, 35)
        try tapRequired(historyJob)
        let title = app.staticTexts["job.detail.title"]
        try require(title)
        XCTAssertEqual(title.label, "benchy calibration, G-code file")
        XCTAssertGreaterThan(title.frame.height, 40)
        let detail = app.scrollViews.containing(.button, identifier: "jobDetail.harvestToInventory").firstMatch
        try require(detail)
        let filename = detail.staticTexts["benchy calibration, G-code file"].firstMatch
        for _ in 0..<12 where !filename.isHittable { detail.swipeUp() }
        try require(filename)
        XCTAssertTrue(filename.isHittable)
        XCTAssertGreaterThan(filename.frame.height, 40)
        let screenshot = XCTAttachment(screenshot: app.screenshot())
        screenshot.name = "job-detail-largest-text"
        screenshot.lifetime = .keepAlways
        add(screenshot)
        let harvest = app.buttons["jobDetail.harvestToInventory"]
        for _ in 0..<12 where !harvest.isHittable { detail.swipeUp() }
        XCTAssertTrue(harvest.isHittable)
    }

    func testCaptureSpoolPicker() throws {
        XCUIDevice.shared.orientation = .portrait
        try tapRequired(app.buttons["farm-card-10000000-0001-0000-0000-000000000001"])
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        try require(selector)
        try tapRequired(selector.buttons["Filament"])
        try require(app.descendants(matching: .any)["printer.detail.panel.filament"])
        let change = app.buttons.matching(
            NSPredicate(format: "identifier CONTAINS %@", "/printer/change")
        ).firstMatch
        try tapRequired(change)
        try require(app.navigationBars["Select Material"])
        XCTAssertGreaterThanOrEqual(app.buttons["spoolPicker.navigation"].frame.height, 44)
        try capture("20-material-picker")
        try tapRequired(app.buttons["spoolPicker.material.PLA"])
        try require(app.navigationBars["Select Spool"])
        XCTAssertGreaterThanOrEqual(app.buttons["spoolPicker.navigation"].frame.height, 44)
        try require(app.buttons["spoolPicker.spool.2"])
        let allFilter = app.buttons["All"]
        XCTAssertGreaterThanOrEqual(allFilter.frame.width, 44)
        XCTAssertGreaterThanOrEqual(allFilter.frame.height, 44)
        try capture("21-spool-picker")
        try tapRequired(app.buttons["Scan QR code"])
        try require(app.navigationBars["Scan QR Code"])
        try require(app.staticTexts["Scanner Unavailable"])
        XCTAssertFalse(app.alerts["Camera Access Required"].exists)
        try capture("39-qr-scanner-unavailable")
    }

    func testCaptureScanPermissionError() throws {
        try openSyntheticScan("--uitesting-catalog-scan-error")
        try require(app.staticTexts["Scan Error"])
        try require(app.buttons["OK"])
        try capture("32-scan-permission-error")
    }

    func testDiagnosticScanErrorNativeAudit() throws {
        try openSyntheticScan("--uitesting-catalog-scan-error")
        try require(app.staticTexts["Scan Error"])
        try app.performAccessibilityAudit(for: .all)
    }

    func testScanErrorAcknowledgmentAndReturnAtTextSizes() throws {
        var token: Int32 = NOTIFY_TOKEN_INVALID
        XCTAssertEqual(
            notify_register_check("com.olyforge3d.printfarmer.sheet-lifecycle.scan-error-invocations", &token),
            UInt32(NOTIFY_STATUS_OK)
        )
        defer { notify_cancel(token) }
        func scanCount() -> UInt64 {
            var value: UInt64 = 0
            XCTAssertEqual(notify_get_state(token, &value), UInt32(NOTIFY_STATUS_OK))
            return value
        }
        for category in [
            "UICTContentSizeCategoryL", "UICTContentSizeCategoryXXXL",
            "UICTContentSizeCategoryAccessibilityM", "UICTContentSizeCategoryAccessibilityXXXL"
        ] {
            XCTAssertEqual(notify_set_state(token, 0), UInt32(NOTIFY_STATUS_OK))
            captureContentSize = category
            app.launchArguments = ["--uitesting"] + additionalLaunchArguments
            relaunchAppForTest(additionalArguments: [
                "--uitesting-catalog-scanner", "--uitesting-catalog-scan-error",
                "--uitesting-sheet-lifecycle"
            ])
            XCUIDevice.shared.orientation = .portrait
            try tapRequired(app.buttons["navigation.scan"])
            XCTAssertEqual(scanCount(), 0, "Opening Scan must not request the camera.")
            let scan = app.buttons["scan.primary"]
            try tapRequired(scan)
            let title = app.staticTexts["Scan Error"]
            let message = app.staticTexts["Permission denied. Check Settings."]
            let okay = app.buttons["OK"]
            try require(title)
            try require(message)
            try require(okay)
            XCTAssertTrue(title.isHittable && message.isHittable && okay.isHittable)
            XCTAssertFalse(scan.isHittable, "The error must keep the underlying scanner modal.")
            XCTAssertEqual(scanCount(), 1)
            let measurements: [String: Any] = [
                "category": category, "nativeAlert": app.alerts["Scan Error"].exists,
                "titleFrame": NSStringFromCGRect(title.frame),
                "messageFrame": NSStringFromCGRect(message.frame),
                "okayFrame": NSStringFromCGRect(okay.frame),
                "windowFrame": NSStringFromCGRect(app.windows.firstMatch.frame)
            ]
            let frames = XCTAttachment(
                data: try JSONSerialization.data(withJSONObject: measurements, options: [.sortedKeys]),
                uniformTypeIdentifier: "public.json"
            )
            frames.name = "scan-error-frames-\(category)"
            frames.lifetime = .keepAlways
            add(frames)
            let image = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
            image.name = "scan-error-\(category)"
            image.lifetime = .keepAlways
            add(image)
            try tapRequired(okay)
            XCTAssertTrue(title.waitForNonExistence(timeout: 10))
            try require(scan)
            XCTAssertTrue(scan.isHittable)
            XCTAssertEqual(scanCount(), 1, "Acknowledgment alone must not retry the camera.")
            try tapRequired(scan)
            try require(title)
            XCTAssertEqual(scanCount(), 2, "A new explicit scan must still reach the service.")
            try tapRequired(okay)
            XCTAssertTrue(title.waitForNonExistence(timeout: 10))
            let done = category.contains("Accessibility")
                ? app.buttons["scan.done"] : app.navigationBars.buttons["Done"]
            for _ in 0..<8 where !done.isHittable { app.collectionViews.firstMatch.swipeUp() }
            try tapRequired(done)
            try require(app.buttons["navigation.scan"])
            XCTAssertFalse(title.exists)
            XCTAssertEqual(scanCount(), 2)
        }
    }

    private func openSyntheticScan(_ scenario: String) throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-catalog-scanner", scenario])
        XCUIDevice.shared.orientation = .portrait
        try tapRequired(app.buttons["navigation.scan"])
        try tapRequired(app.buttons["scan.primary"])
    }

    private func openAccount() throws {
        XCUIDevice.shared.orientation = .portrait
        let account = app.buttons["navigation.account"].firstMatch
        try require(account)
        let hittable = XCTNSPredicateExpectation(
            predicate: NSPredicate(format: "isHittable == true"), object: account
        )
        guard XCTWaiter.wait(for: [hittable], timeout: 15) == .completed else {
            XCTFail("Account did not become hittable.\n\(app.debugDescription)")
            throw CatalogNavigationError.missingElement
        }
        try tapRequired(account)
        try require(app.navigationBars["Account"])
    }

    private func openFilament() throws {
        XCUIDevice.shared.orientation = .portrait
        try tapRequired(shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8))
        try require(app.buttons["inventory.addSpool"])
    }

    private func require(_ element: XCUIElement) throws {
        guard element.waitForExistence(timeout: 10) else {
            XCTFail("Required catalog navigation element missing: \(element)\n\(app.debugDescription)")
            throw CatalogNavigationError.missingElement
        }
    }

    private func tapRequired(_ element: XCUIElement) throws {
        try require(element)
        guard element.isHittable else {
            XCTFail("Required catalog navigation element is not hittable: \(element)")
            throw CatalogNavigationError.missingElement
        }
        element.tap()
    }

    private enum CatalogNavigationError: Error {
        case missingElement
    }
}

@MainActor
final class CatalogRootVisualAccessibilityUITests: ScreenshotCaptureUITestCase {
    override var capturesCatalog: Bool { true }
    override var waitsForNavigationReadiness: Bool { false }
    override var additionalLaunchArguments: [String] {
        rootArguments(onboardingSeen: true, permissionCompleted: true)
    }

    override func tearDownWithError() throws {
        let failures = catalogAuditFailures
        if !failures.isEmpty {
            XCTFail(failures.joined(separator: "\n"))
        }
        try super.tearDownWithError()
    }

    func testCaptureLogin() throws {
        XCUIDevice.shared.orientation = .portrait
        XCTAssertTrue(app.textFields["usernameField"].waitForExistence(timeout: 10))
        XCTAssertEqual(app.textFields["usernameField"].label, "Username or Email")
        XCTAssertTrue(app.secureTextFields["passwordField"].exists)
        XCTAssertTrue(app.buttons["loginButton"].exists)
        XCTAssertFalse(app.buttons["loginButton"].isEnabled)
        for identifier in ["login.server.expand", "login.demo"] {
            let button = app.buttons[identifier]
            XCTAssertTrue(button.exists, "\(identifier) must be available on the login screen.")
            XCTAssertGreaterThanOrEqual(button.frame.height, 44, "\(identifier) needs a 44-point target.")
        }
        try capture("22-login")
    }

    func testCaptureOnboardingPages() throws {
        relaunchRoot(onboardingSeen: false, permissionCompleted: false)
        XCTAssertTrue(app.staticTexts["Monitor Your Farm"].waitForExistence(timeout: 10))
        try capture("23-onboarding-monitor")
        let queue = app.buttons["pageIndicator.page.queue"]
        XCTAssertTrue(queue.waitForExistence(timeout: 10) && queue.isHittable)
        queue.tap()
        XCTAssertTrue(app.staticTexts["Smart Job Queue"].waitForExistence(timeout: 10))
        try capture("24-onboarding-queue")
        let alerts = app.buttons["pageIndicator.page.alerts"]
        XCTAssertTrue(alerts.waitForExistence(timeout: 10) && alerts.isHittable)
        alerts.tap()
        XCTAssertTrue(app.staticTexts["Stay Informed"].waitForExistence(timeout: 10))
        try capture("25-onboarding-alerts")
    }

    func testOnboardingNavigationAtLargestText() {
        captureContentSize = "UICTContentSizeCategoryAccessibilityXXXL"
        app.launchArguments = ["--uitesting", "--uitesting-unauthenticated", "-isDemoModeActive", "NO"]
            + renderProfileArguments
        relaunchAppForTest(additionalArguments: [])
        XCUIDevice.shared.orientation = .portrait
        let alerts = app.buttons["pageIndicator.page.alerts"]
        XCTAssertTrue(alerts.waitForExistence(timeout: 10) && alerts.isHittable)
        alerts.tap()
        let start = app.buttons["Get Started"]
        XCTAssertTrue(start.waitForExistence(timeout: 10))
        if !start.isHittable {
            app.scrollViews.firstMatch.swipeUp()
        }
        XCTAssertTrue(start.isHittable)
        start.tap()
        XCTAssertTrue(app.staticTexts["Local Network Access"].waitForExistence(timeout: 10))
        let networkScreen = XCTAttachment(screenshot: app.screenshot())
        networkScreen.name = "largest-text-local-network"
        networkScreen.lifetime = .keepAlways
        add(networkScreen)
        let enableNetwork = app.buttons["Enable Network Access"]
        XCTAssertTrue(enableNetwork.waitForExistence(timeout: 10))
        if !enableNetwork.isHittable {
            app.scrollViews.firstMatch.swipeUp()
        }
        XCTAssertTrue(enableNetwork.isHittable)
    }

    func testCaptureLocalNetworkExplanation() throws {
        relaunchRoot(onboardingSeen: true, permissionCompleted: false)
        XCTAssertTrue(app.staticTexts["Local Network Access"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.buttons["Enable Network Access"].exists)
        // Capture the app-owned explanation, not an OS permission prompt.
        try capture("26-local-network-explanation")
    }

    func testCaptureColdOfflineFarmAndWriteReview() throws {
        app.launchArguments = ["--uitesting", "--uitesting-cold-offline-shell"] + renderProfileArguments
        relaunchAppForTest(additionalArguments: [])
        XCUIDevice.shared.orientation = .portrait
        let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 10)
        XCTAssertTrue(farm.waitForExistence(timeout: 10) && farm.isHittable)
        farm.tap()
        XCTAssertTrue(app.buttons["connection-status-bar-stale"].waitForExistence(timeout: 15))
        XCTAssertTrue(app.descendants(matching: .any)["cold-offline-shell"].exists)
        try capture("27-cold-offline-farm")
        let account = app.buttons["navigation.account"]
        XCTAssertTrue(account.waitForExistence(timeout: 10) && account.isHittable)
        account.tap()
        let offlineQueue = app.buttons["account.destination.offlineQueue"]
        XCTAssertTrue(offlineQueue.waitForExistence(timeout: 10) && offlineQueue.isHittable)
        offlineQueue.tap()
        XCTAssertTrue(app.navigationBars["Offline Queue"].waitForExistence(timeout: 10))
        try capture("28-offline-write-review")
    }

    func testCaptureLaunchSplash() throws {
        relaunchCatalogRoot("splash")
        XCTAssertTrue(app.descendants(matching: .any)["launchSplash"].waitForExistence(timeout: 10))
        try captureAnimated(
            "33-launch-splash",
            activityIdentifier: "launchSplash.activity",
            activityLabel: "Starting PrintFarmer"
        )
    }

    func testCaptureFirstServer() throws {
        relaunchCatalogRoot("first-server")
        XCTAssertTrue(app.staticTexts["Add Your First Server"].waitForExistence(timeout: 10))
        try capture("34-first-server")
    }

    func testFirstServerAtLargestText() {
        captureContentSize = "UICTContentSizeCategoryAccessibilityXXXL"
        relaunchCatalogRoot("first-server")
        XCTAssertTrue(app.staticTexts["Add Your First Server"].waitForExistence(timeout: 10))
        let form = app.collectionViews.firstMatch
        XCTAssertTrue(form.waitForExistence(timeout: 10))
        let introduction = app.staticTexts.matching(
            NSPredicate(format: "label BEGINSWITH %@", "Register a PrintFarmer server before signing in.")
        ).firstMatch
        let save = app.buttons["saveServerButton"]
        XCTAssertTrue(introduction.waitForExistence(timeout: 10))
        XCTAssertTrue(save.waitForExistence(timeout: 10))
        for _ in 0..<8 where introduction.frame.maxY > save.frame.minY {
            form.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.65))
                .press(forDuration: 0.1, thenDragTo: form.coordinate(
                    withNormalizedOffset: CGVector(dx: 0.5, dy: 0.55)
                ))
        }
        XCTAssertGreaterThanOrEqual(introduction.frame.minY, form.frame.minY)
        XCTAssertLessThanOrEqual(introduction.frame.maxY, save.frame.minY)
        let reachability = app.staticTexts["Reachability"]
        for _ in 0..<5 where !reachability.isHittable {
            form.swipeUp()
        }
        XCTAssertTrue(reachability.isHittable)
        XCTAssertGreaterThan(reachability.frame.height, 30)
        let reachabilityHelp = app.staticTexts.matching(
            NSPredicate(format: "label BEGINSWITH %@", "PrintFarmer checks /health and /healthz.")
        ).firstMatch
        for _ in 0..<5 where !reachabilityHelp.isHittable {
            form.swipeUp()
        }
        XCTAssertTrue(reachabilityHelp.isHittable)
        XCTAssertGreaterThan(reachabilityHelp.frame.height, 40)
        for _ in 0..<5 where !save.isHittable {
            form.swipeUp()
        }
        XCTAssertTrue(save.isHittable)
        XCTAssertFalse(save.isEnabled)
        let serverURL = app.textFields["serverURLField"]
        for _ in 0..<5 where !serverURL.isHittable {
            form.swipeUp()
        }
        XCTAssertTrue(serverURL.isHittable)
        serverURL.tap()
        serverURL.typeText("https://print.example.com\n")
        for _ in 0..<5 where !save.isHittable {
            form.swipeUp()
        }
        XCTAssertTrue(save.isEnabled)
    }

    func testCaptureBackendLoading() throws {
        relaunchCatalogRoot("loading")
        XCTAssertTrue(app.descendants(matching: .any)["backendConnectionGate"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.staticTexts["Connecting to services..."].exists)
        try captureAnimated(
            "35-backend-loading",
            activityIdentifier: "launchSplash.activity",
            activityLabel: "Connecting to backend services"
        )
    }

    func testCaptureSnapshotActivation() throws {
        relaunchCatalogRoot("snapshot")
        XCTAssertTrue(app.descendants(matching: .any)["snapshotActivationPendingView"].waitForExistence(timeout: 10))
        try capture("36-snapshot-activation")
    }

    func testSnapshotActivationAtLargestText() {
        captureContentSize = "UICTContentSizeCategoryAccessibilityXXXL"
        relaunchCatalogRoot("snapshot")
        let retry = app.buttons["snapshotActivationRetryButton"]
        XCTAssertTrue(retry.waitForExistence(timeout: 10))
        if !retry.isHittable {
            app.scrollViews.firstMatch.swipeUp()
        }
        XCTAssertTrue(retry.isHittable)
        let signOut = app.buttons["snapshotActivationSignOutButton"]
        if !signOut.isHittable {
            app.scrollViews.firstMatch.swipeUp()
        }
        XCTAssertTrue(signOut.isHittable)
    }

    func testCaptureSyntheticCertificate() throws {
        relaunchCatalogRoot("certificate")
        let sheet = app.descendants(matching: .any)["certificateTrustSheet"]
        XCTAssertTrue(sheet.waitForExistence(timeout: 10))
        let endpoint = app.staticTexts.matching(identifier: "certificateTrustEndpointText")
            .matching(NSPredicate(format: "label CONTAINS %@", "synthetic.printfarmer.invalid")).firstMatch
        XCTAssertTrue(endpoint.exists)
        try capture("37-certificate-trust")
        let list = sheet.collectionViews.firstMatch
        let accept = app.buttons["certificateTrustAcceptButton"]
        let cancel = app.buttons["certificateTrustCancelButton"]
        for _ in 0..<12 where !accept.isHittable { list.swipeUp() }
        XCTAssertTrue(accept.isHittable)
        for _ in 0..<12 where !cancel.isHittable { list.swipeUp() }
        XCTAssertTrue(cancel.isHittable)
        cancel.tap()
        let dismissed = XCTNSPredicateExpectation(
            predicate: NSPredicate(format: "exists == false"),
            object: app.descendants(matching: .any)["certificateTrustSheet"]
        )
        XCTAssertEqual(XCTWaiter.wait(for: [dismissed], timeout: 5), .completed)
    }

    func testCertificateActionsAtLargestText() {
        captureContentSize = "UICTContentSizeCategoryAccessibilityXXXL"
        relaunchCatalogRoot("certificate")
        let sheet = app.descendants(matching: .any)["certificateTrustSheet"]
        XCTAssertTrue(sheet.waitForExistence(timeout: 10))
        let close = app.buttons["certificateTrustCancelToolbarButton"]
        XCTAssertTrue(close.waitForExistence(timeout: 10) && close.isHittable)
        close.tap()
        let initialDismissal = XCTNSPredicateExpectation(
            predicate: NSPredicate(format: "exists == false"),
            object: sheet
        )
        XCTAssertEqual(XCTWaiter.wait(for: [initialDismissal], timeout: 5), .completed)
        relaunchCatalogRoot("certificate")
        XCTAssertTrue(sheet.waitForExistence(timeout: 10))
        let list = sheet.collectionViews.firstMatch
        XCTAssertTrue(list.waitForExistence(timeout: 10))
        let fingerprint = app.staticTexts["certificateFingerprintText"]
        for _ in 0..<12 where !fingerprint.isHittable { list.swipeUp() }
        XCTAssertTrue(fingerprint.isHittable)
        let metadataHeadings = [
            "Subject common name — Reported by the server — not verified",
            "Issuer common name — Reported by the server — not verified",
            "Valid from — Reported by the server — not verified",
            "Valid until — Reported by the server — not verified",
            "Subject alternative names — Reported by the server — not verified",
        ]
        for heading in metadataHeadings {
            let text = app.staticTexts[heading]
            for _ in 0..<12 where !text.exists { list.swipeUp() }
            XCTAssertTrue(text.exists, "Missing certificate metadata: \(heading)")
        }
        let accept = app.buttons["certificateTrustAcceptButton"]
        let cancel = app.buttons["certificateTrustCancelButton"]
        for _ in 0..<20 where !accept.isHittable { list.swipeUp() }
        XCTAssertTrue(accept.isHittable)
        for _ in 0..<20 where !cancel.isHittable { list.swipeUp() }
        XCTAssertTrue(cancel.isHittable)
        cancel.tap()
        let dismissed = XCTNSPredicateExpectation(predicate: NSPredicate(format: "exists == false"), object: sheet)
        XCTAssertEqual(XCTWaiter.wait(for: [dismissed], timeout: 5), .completed)
    }

    func testCertificateTrustAndCancellationCompleteOnce() {
        var resultToken: Int32 = NOTIFY_TOKEN_INVALID
        var countToken: Int32 = NOTIFY_TOKEN_INVALID
        XCTAssertEqual(notify_register_check("com.olyforge3d.printfarmer.sheet-lifecycle.certificate-result", &resultToken), UInt32(NOTIFY_STATUS_OK))
        XCTAssertEqual(notify_register_check("com.olyforge3d.printfarmer.sheet-lifecycle.certificate-completions", &countToken), UInt32(NOTIFY_STATUS_OK))
        defer { notify_cancel(resultToken); notify_cancel(countToken) }

        for accepted in [false, true] {
            XCTAssertEqual(notify_set_state(resultToken, 0), UInt32(NOTIFY_STATUS_OK))
            XCTAssertEqual(notify_set_state(countToken, 0), UInt32(NOTIFY_STATUS_OK))
            relaunchCatalogRoot("certificate", extraArguments: ["--uitesting-sheet-lifecycle"])
            let sheet = app.descendants(matching: .any)["certificateTrustSheet"]
            XCTAssertTrue(sheet.waitForExistence(timeout: 10))
            let button = accepted
                ? app.buttons["certificateTrustAcceptButton"]
                : app.buttons["certificateTrustCancelToolbarButton"]
            if accepted {
                let list = sheet.collectionViews.firstMatch
                for _ in 0..<12 where !button.isHittable { list.swipeUp() }
            }
            XCTAssertTrue(button.isHittable)
            button.tap()
            let dismissed = XCTNSPredicateExpectation(predicate: NSPredicate(format: "exists == false"), object: sheet)
            XCTAssertEqual(XCTWaiter.wait(for: [dismissed], timeout: 5), .completed)
            var result: UInt64 = 0
            var count: UInt64 = 0
            for _ in 0..<20 {
                XCTAssertEqual(notify_get_state(countToken, &count), UInt32(NOTIFY_STATUS_OK))
                if count == 1 { break }
                RunLoop.current.run(until: Date().addingTimeInterval(0.25))
            }
            XCTAssertEqual(notify_get_state(resultToken, &result), UInt32(NOTIFY_STATUS_OK))
            XCTAssertEqual(count, 1)
            XCTAssertEqual(result, accepted ? 2 : 1)
        }
    }

    private func relaunchCatalogRoot(_ state: String, extraArguments: [String] = []) {
        app.launchArguments = ["--uitesting", "--uitesting-catalog-root",
                               "--uitesting-catalog-root-\(state)"] + rootArguments(
            onboardingSeen: true, permissionCompleted: true
        ) + extraArguments
        relaunchAppForTest(additionalArguments: [])
        XCUIDevice.shared.orientation = .portrait
    }

    private func rootArguments(onboardingSeen: Bool, permissionCompleted: Bool) -> [String] {
        [
            "--uitesting-unauthenticated",
            "-hasSeenOnboarding", onboardingSeen ? "YES" : "NO",
            "-hasCompletedNetworkPermission", permissionCompleted ? "YES" : "NO",
            "-isDemoModeActive", "NO",
        ] + renderProfileArguments
    }

    private func relaunchRoot(onboardingSeen: Bool, permissionCompleted: Bool) {
        app.launchArguments = ["--uitesting"] + rootArguments(
            onboardingSeen: onboardingSeen, permissionCompleted: permissionCompleted
        )
        relaunchAppForTest(additionalArguments: [])
        XCUIDevice.shared.orientation = .portrait
    }
}
