import XCTest
import UIKit
import CryptoKit
import Vision
import notify

struct ScreenshotPixelRect: Equatable {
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

struct ScreenshotPixelBuffer {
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

    init?(cgImage: CGImage, colorSpace: CGColorSpace = CGColorSpaceCreateDeviceRGB()) {
        width = cgImage.width
        height = cgImage.height
        let imageWidth = cgImage.width, imageHeight = cgImage.height
        var pixels = [UInt8](repeating: 0, count: imageWidth * imageHeight * 4)
        let drawn = pixels.withUnsafeMutableBytes { storage in
            guard let context = CGContext(
                data: storage.baseAddress,
                width: imageWidth,
                height: imageHeight,
                bitsPerComponent: 8,
                bytesPerRow: imageWidth * 4,
                space: colorSpace,
                bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
            ) else { return false }
            context.interpolationQuality = .none
            context.draw(cgImage, in: CGRect(x: 0, y: 0, width: imageWidth, height: imageHeight))
            return true
        }
        guard drawn else { return nil }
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

    func textContrast(in words: [ScreenshotPixelRect]) -> (ratio: Double, backgroundLuminance: Double)? {
        guard let first = words.first, let colors = textColors(in: first),
              words.dropFirst().allSatisfy({ textColors(in: $0) == colors }) else { return nil }
        let background = relativeLuminance(colors.background)
        let foreground = relativeLuminance(colors.foreground)
        return ((max(background, foreground) + 0.05) / (min(background, foreground) + 0.05), background)
    }

    private struct TextColors: Equatable {
        let foreground: UInt32
        let background: UInt32
    }

    private func textColors(in word: ScreenshotPixelRect) -> TextColors? {
        let margin = 2
        let surrounded = ScreenshotPixelRect(
            x: word.x - margin, y: word.y - margin,
            width: word.width + 2 * margin, height: word.height + 2 * margin
        )
        guard word.isValid(in: self), surrounded.isValid(in: self) else { return nil }
        let background = rgb(x: surrounded.x, y: surrounded.y)
        var palette: [UInt32: Int] = [:]
        for y in surrounded.y..<(surrounded.y + surrounded.height) {
            for x in surrounded.x..<(surrounded.x + surrounded.width) {
                let color = rgb(x: x, y: y)
                if word.contains(x: x, y: y) {
                    palette[color, default: 0] += 1
                } else if color != background {
                    return nil
                }
            }
        }
        // Each tight word crop must show the same flat fill and solid glyph color.
        guard let backgroundCount = palette.removeValue(forKey: background),
              backgroundCount > word.width * word.height / 2,
              let foreground = palette.max(by: { $0.value < $1.value }),
              !palette.contains(where: { $0.key != foreground.key && $0.value == foreground.value }) else {
            return nil
        }
        return TextColors(foreground: foreground.key, background: background)
    }

    private func rgb(x: Int, y: Int) -> UInt32 {
        let offset = (y * width + x) * 4
        return (UInt32(rgba[offset]) << 16) | (UInt32(rgba[offset + 1]) << 8) | UInt32(rgba[offset + 2])
    }

    private func relativeLuminance(_ rgb: UInt32) -> Double {
        func linear(_ shift: UInt32) -> Double {
            let c = Double((rgb >> shift) & 0xFF) / 255
            return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4)
        }
        return 0.2126 * linear(16) + 0.7152 * linear(8) + 0.0722 * linear(0)
    }

    struct GlyphContrast {
        let ratio: Double
        let fill: UInt32
        let glyph: UInt32
    }

    /// Text occupies a minority of a label's frame, so the median-luminance pixel
    /// is its fill, even over glass; the pixel farthest from that fill is the glyph
    /// ink (#4218, #4251). Antialiasing only lowers other pixels' contrast.
    func glyphContrast(in region: ScreenshotPixelRect) -> GlyphContrast? {
        guard region.isValid(in: self) else { return nil }
        var colors: [(rgb: UInt32, luminance: Double)] = []
        for y in region.y..<(region.y + region.height) {
            for x in region.x..<(region.x + region.width) {
                let color = rgb(x: x, y: y)
                colors.append((color, relativeLuminance(color)))
            }
        }
        colors.sort { $0.luminance < $1.luminance }
        guard let first = colors.first, let last = colors.last else { return nil }
        let fill = colors[colors.count / 2]
        func ratio(_ luminance: Double) -> Double {
            (max(luminance, fill.luminance) + 0.05) / (min(luminance, fill.luminance) + 0.05)
        }
        let glyph = ratio(first.luminance) >= ratio(last.luminance) ? first : last
        return GlyphContrast(ratio: ratio(glyph.luminance), fill: fill.rgb, glyph: glyph.rgb)
    }
}

extension XCTestCase {
    /// #4218: at accessibility sizes a navigation bar's text actions and title
    /// must stay inside the window and never overlap. Keeps the capture.
    @MainActor
    func assertNavigationBarFits(
        _ bar: XCUIElement, title: String, buttons: [String], in app: XCUIApplication, name: String,
        file: StaticString = #filePath, line: UInt = #line
    ) {
        let window = app.windows.firstMatch.frame
        var frames: [(String, CGRect)] = []
        for label in buttons {
            let button = bar.buttons[label]
            XCTAssertTrue(button.waitForExistence(timeout: 10), "\(name): \(label) missing", file: file, line: line)
            XCTAssertTrue(button.isHittable, "\(name): \(label) not hittable", file: file, line: line)
            frames.append((label, button.frame))
        }
        let titleText = bar.staticTexts[title]
        if titleText.exists, !titleText.frame.isEmpty {
            frames.append((title, titleText.frame))
        }
        for (label, frame) in frames {
            XCTAssertTrue(
                window.contains(frame), "\(name): \(label) \(frame) leaves the window \(window)", file: file, line: line
            )
        }
        for (i, a) in frames.enumerated() {
            for b in frames[(i + 1)...] {
                XCTAssertFalse(
                    a.1.intersects(b.1), "\(name): \(a.0) \(a.1) overlaps \(b.0) \(b.1)", file: file, line: line
                )
            }
        }
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = "bar-fit-\(name)"
        attachment.lifetime = .keepAlways
        add(attachment)
    }
}

struct RenderedTextContrast {
    let ratio: Double
    let auditIssues: [String]
}

extension XCTestCase {
    /// Measures the settled, lossless rendering of `element` and runs the native
    /// contrast audit on the same screen. The screenshot and a receipt are kept
    /// as before/after evidence (#4218, #4251).
    @MainActor
    func measureRenderedTextContrast(
        of element: XCUIElement,
        in app: XCUIApplication,
        inset: CGFloat = 0,
        name: String
    ) throws -> RenderedTextContrast {
        let deadline = ProcessInfo.processInfo.systemUptime + 20
        var previous: Data?
        var matchingFrames = 0
        var settled: Data?
        var frame = CGRect.null
        while ProcessInfo.processInfo.systemUptime < deadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.5))
            let current = element.exists && element.isHittable ? element.frame : .null
            let data = XCUIScreen.main.screenshot().pngRepresentation
            matchingFrames = !current.isNull && current == frame && data == previous ? matchingFrames + 1 : 0
            previous = data
            frame = current
            if matchingFrames >= 3 {
                settled = data
                break
            }
        }
        if let previous {
            let attachment = XCTAttachment(data: previous, uniformTypeIdentifier: "public.png")
            attachment.name = "contrast-\(name)"
            attachment.lifetime = .keepAlways
            add(attachment)
        }
        let image = try XCTUnwrap(settled, "\(name) did not settle")
        let sRGB = try XCTUnwrap(CGColorSpace(name: CGColorSpace.sRGB))
        let cgImage = try XCTUnwrap(UIImage(data: image)?.cgImage)
        let pixels = try XCTUnwrap(ScreenshotPixelBuffer(cgImage: cgImage, colorSpace: sRGB))
        let region = try XCTUnwrap(ScreenshotPixelRect(
            points: frame.insetBy(dx: inset, dy: inset),
            window: app.windows.firstMatch.frame,
            imageWidth: pixels.width,
            imageHeight: pixels.height
        ), "\(name) frame \(frame) is outside the window")
        let sample = try XCTUnwrap(pixels.glyphContrast(in: region), "\(name) has no measurable pixels")

        var auditIssues: [String] = []
        try app.performAccessibilityAudit(for: .contrast) { issue in
            let element = issue.element.map { "\($0.label) \(NSCoder.string(for: $0.frame))" } ?? "unavailable"
            auditIssues.append("\(issue.compactDescription): \(element)")
            return true
        }
        let receipt: [String: Any] = [
            "name": name,
            "ratio": (sample.ratio * 1000).rounded() / 1000,
            "fill": String(format: "#%06x", sample.fill),
            "glyph": String(format: "#%06x", sample.glyph),
            "framePoints": NSCoder.string(for: frame),
            "inset": inset,
            "nativeContrastAudit": auditIssues,
            "device": ProcessInfo.processInfo.environment["SIMULATOR_MODEL_IDENTIFIER"] ?? "unknown",
            "runtime": UIDevice.current.systemVersion,
            "sha256": SHA256.hash(data: image).map { String(format: "%02x", $0) }.joined(),
        ]
        let receiptAttachment = XCTAttachment(
            data: try JSONSerialization.data(withJSONObject: receipt, options: [.sortedKeys]),
            uniformTypeIdentifier: "public.json"
        )
        receiptAttachment.name = "contrast-receipt-\(name)"
        receiptAttachment.lifetime = .keepAlways
        add(receiptAttachment)
        return RenderedTextContrast(ratio: sample.ratio, auditIssues: auditIssues)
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
                     "request-count", "active-spool", "bound-spool", "bound-toolhead", "response-status"] {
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
    /// After the catalog audit, the restored frame must match the audited one within
    /// `CatalogFrameComparison`'s compositor-noise tolerance.
    func capture(_ name: String) throws {
        var deadline = ProcessInfo.processInfo.systemUptime + 20
        var previous: Data?
        var penultimate: Data?
        var identicalFrames = 0
        var auditedFrame: Data?
        var auditedReference: CatalogFrameComparison.Frame?
        var auditIssues: [String] = []
        while ProcessInfo.processInfo.systemUptime < deadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.5))
            let data = XCUIScreen.main.screenshot().pngRepresentation
            identicalFrames = data == previous ? identicalFrames + 1 : 0
            penultimate = previous
            previous = data
            guard identicalFrames >= 3 else { continue }
            if let auditedReference, !CatalogFrameComparison.matches(data, auditedReference) { continue }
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
                // Persist findings before restoration, so a restoration failure
                // that stops the test cannot discard what the audit already found.
                if !auditIssues.isEmpty {
                    let issues = XCTAttachment(string: auditIssues.joined(separator: "\n"))
                    issues.name = "catalog-audit-issues-\(name)"
                    issues.lifetime = .keepAlways
                    add(issues)
                    catalogAuditFailures.append(contentsOf: auditIssues.map { "\(name): \($0)" })
                }
                try restoreAfterAccessibilityAudit(for: name)
                // The audit changes Dynamic Type temporarily. Require the original
                // rendering to settle again, without re-running the audit during
                // restoration; only sub-perceptual compositor noise may differ (#4166).
                auditedFrame = data
                auditedReference = CatalogFrameComparison.Frame(data)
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
                var restoration = ["restoration": "none"]
                if let auditedFrame, let auditedReference {
                    let comparison = CatalogFrameComparison.compare(CatalogFrameComparison.Frame(data), auditedReference)
                    restoration = [
                        "restoration": data == auditedFrame ? "exact" : "withinNoise",
                        "auditedSha256": SHA256.hash(data: auditedFrame).map { String(format: "%02x", $0) }.joined(),
                        "restorationChangedPixels": comparison.map { String($0.changedPixels) } ?? "0",
                        "restorationMaximumDelta": comparison.map { String($0.maximumDelta) } ?? "0",
                    ]
                }
                let receipt: [String: String] = restoration.merging([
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
                ], uniquingKeysWith: { current, _ in current })
                let receiptAttachment = XCTAttachment(
                    data: try JSONSerialization.data(withJSONObject: receipt, options: [.sortedKeys]),
                    uniformTypeIdentifier: "public.json"
                )
                receiptAttachment.name = "catalog-receipt-\(name)"
                receiptAttachment.lifetime = .keepAlways
                add(receiptAttachment)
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
            let stage = auditedFrame == nil ? "initial rendering" : "restoration of the audited rendering"
            var difference = ""
            if let auditedReference, let previous {
                switch CatalogFrameComparison.compare(CatalogFrameComparison.Frame(previous), auditedReference) {
                case let comparison? where comparison.matches:
                    difference = " Last frame matches the audited frame but did not settle."
                case let comparison?:
                    difference = " Last frame differs from the audited frame by at least "
                        + "\(comparison.maximumDelta)/255 on at least \(comparison.changedPixels) pixels."
                case nil:
                    difference = " Last frame cannot be compared with the audited frame."
                }
            }
            catalogAuditFailures.append("\(name) did not settle within 20 seconds for \(stage).\(difference)")
            return
        }
        let stage = auditedFrame == nil ? "initial rendering" : "restoration of the audited rendering"
        XCTFail("Store screen \(name) did not settle within 20 seconds for \(stage).")
    }

    private func restoreJobDetailScrollPositionAfterAudit() {
        let detail = app.scrollViews["job.detail.scroll"]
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
            let alert = app.alerts["Scan Error"]
            let okay = alert.buttons["OK"]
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
            XCTAssertTrue(alert.waitForExistence(timeout: 10))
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
        } else if name == "21-spool-picker" {
            // The audit's Dynamic Type round trip leaves sub-pixel residue on the
            // navigation bar and search field edges, so rebuild the spool step (#4155).
            let back = app.buttons["spoolPicker.navigation"]
            guard back.waitForExistence(timeout: 10), back.isHittable else {
                XCTFail("Spool picker must expose Back after the accessibility audit.")
                return
            }
            back.tap()
            let material = app.buttons["spoolPicker.material.PLA"]
            guard material.waitForExistence(timeout: 10), material.isHittable else {
                XCTFail("Spool picker must expose PLA after returning to materials.")
                return
            }
            material.tap()
            XCTAssertTrue(app.navigationBars["Select Spool"].waitForExistence(timeout: 10))
            XCTAssertTrue(app.buttons["spoolPicker.spool.2"].waitForExistence(timeout: 10))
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
        } else if name == "16-barcode-intake" {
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
            let destination = app.buttons["inventory.scan.barcodeIntake"]
            guard destination.waitForExistence(timeout: 10), destination.isHittable else {
                XCTFail("\(name) must expose its destination after relaunch.")
                return
            }
            destination.tap()
            XCTAssertTrue(app.navigationBars["Barcode Intake"].waitForExistence(timeout: 10))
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
        } else if name == "18-job-detail" {
            restoreJobDetailScrollPositionAfterAudit()
        }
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
        let recentFailuresTitle = app.descendants(matching: .any)["jobList.section.recent-failures"]
            .staticTexts["Recent failures"]
        XCTAssertGreaterThan(recentFailuresTitle.frame.width, recentFailuresTitle.frame.height,
                             "The Recent failures title must keep its width instead of wrapping one word per line.")
        let history = app.buttons["jobList.history.open"]
        for _ in 0..<8 where !history.isHittable {
            list.swipeDown()
        }
        try tapRequired(history)
        try tapRequired(app.buttons["jobList.history.select"])
        try require(app.descendants(matching: .any)["jobList.history"])
    }

    private func relaunchProfile(
        theme: String, contentSize: String = "UICTContentSizeCategoryL",
        restoreFarmPosition: Bool = true, additionalArguments: [String] = []
    ) throws {
        captureThemeMode = theme
        captureContentSize = contentSize
        app.launchArguments = ["--uitesting"] + additionalLaunchArguments
        relaunchAppForTest(additionalArguments: additionalArguments)
        XCUIDevice.shared.orientation = .portrait
        try requireFarmCard(restorePosition: restoreFarmPosition)
    }

    private func requireFarmCard(restorePosition: Bool = false) throws {
        let card = app.buttons["farm-card-10000000-0001-0000-0000-000000000001"]
        let list = app.scrollViews["farm.printerList"]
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

    private func stepLabelHeight(_ title: String, size: String, idle: Bool) throws -> CGFloat {
        try relaunchProfile(
            theme: "dark", contentSize: size, restoreFarmPosition: false,
            additionalArguments: idle ? ["--uitesting-issue3259-control-idle"] : []
        )
        let cardID = "farm-card-10000000-0001-0000-0000-000000000001"
        let card = app.buttons[cardID]
        let scan = app.buttons["navigation.scan"]
        try require(scan)
        let list = app.scrollViews["farm.printerList"]
        // Hittability ignores the opaque Scan footer, which starts 8 pt above its only accessible
        // element, the button. Where the list scrolls beneath that footer, XCTest can still tap a
        // hittable card's frame centre beneath it, so the tap lands on the footer instead (#4103).
        let footerTop = scan.frame.minY - 8
        let footerCoversList = list.frame.maxY > footerTop
        let cardIsClear = { card.isHittable && (!footerCoversList || card.frame.midY < footerTop) }
        var isClear = cardIsClear()
        for _ in 0..<12 {
            guard !isClear else { break }
            list.swipeUp()
            isClear = cardIsClear()
        }
        guard isClear else {
            XCTFail("Printer card is not hittable clear of the Scan footer.\n\(app.debugDescription)")
            throw CatalogNavigationError.missingElement
        }
        try tapRequired(card)
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        try tapRequired(selector.buttons["Control"])
        let control = app.descendants(matching: .any)["printer.detail.panel.control"]
        try require(control)
        let label = app.staticTexts[title]
        for _ in 0..<8 where !label.isHittable { control.swipeUp() }
        try require(label)
        XCTAssertTrue(label.isHittable)
        return label.frame.height
    }

    func testBabystepLabelScalesAtLargestText() throws {
        let standardHeight = try stepLabelHeight("Babystep (mm)", size: "UICTContentSizeCategoryL", idle: false)
        let accessibleHeight = try stepLabelHeight(
            "Babystep (mm)", size: "UICTContentSizeCategoryAccessibilityXXXL", idle: false
        )
        XCTAssertGreaterThanOrEqual(standardHeight, 19, "The step heading must use a readable text size.")
        XCTAssertGreaterThan(accessibleHeight, standardHeight + 10)
    }

    func testJogLabelScalesAtLargestText() throws {
        let standardHeight = try stepLabelHeight("Jog distance (mm)", size: "UICTContentSizeCategoryL", idle: true)
        let accessibleHeight = try stepLabelHeight(
            "Jog distance (mm)", size: "UICTContentSizeCategoryAccessibilityXXXL", idle: true
        )
        XCTAssertGreaterThanOrEqual(standardHeight, 19, "The step heading must use a readable text size.")
        XCTAssertGreaterThan(accessibleHeight, standardHeight + 10)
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
        let window = app.windows.firstMatch.frame
        let sidebar = app.buttons["sidebar.filament"]
        if sidebar.exists {
            let destinationText = sidebar.staticTexts["Filament"]
            XCTAssertTrue(destinationText.exists)
            XCTAssertGreaterThan(destinationText.frame.width, 120, "Filament must not wrap mid-word")
            XCTAssertLessThanOrEqual(destinationText.frame.maxX, window.maxX, "Selected destination must be fully visible")
        } else {
            // Accessibility-size tabs show icons only; the button still names its destination (#4435).
            let tab = app.buttons["tab.filament"]
            XCTAssertEqual(tab.label, "Filament")
            XCTAssertTrue(tab.isSelected)
            XCTAssertTrue(tab.isHittable)
            XCTAssertGreaterThanOrEqual(tab.frame.minX, window.minX, "Selected destination must be fully visible")
            XCTAssertLessThanOrEqual(tab.frame.maxX, window.maxX, "Selected destination must be fully visible")
        }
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
            let visible: XCUIElement
            let sidebar = app.buttons["sidebar.\(name)"]
            if sidebar.exists {
                visible = sidebar.staticTexts[name.capitalized]
                XCTAssertTrue(visible.exists)
            } else {
                // Accessibility-size tabs show icons only; the button names its destination (#4435).
                XCTAssertEqual(destination.label, name.capitalized)
                visible = destination
            }
            XCTAssertGreaterThanOrEqual(visible.frame.minX, app.windows.firstMatch.frame.minX)
            XCTAssertLessThanOrEqual(visible.frame.maxX, app.windows.firstMatch.frame.maxX)
        }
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
        let petgIsChip = petg.exists
        if !petgIsChip {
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
        if !petgIsChip {
            // #4257: at accessibility sizes More is a list whose rows toggle in place.
            try tapRequired(app.buttons["inventory.filter.more.done"])
        }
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

    func testCaptureHistoryAndJobDetail() throws {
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
        let detail = app.scrollViews["job.detail.scroll"]
        try require(detail)
        let title = detail.staticTexts["job.detail.title"]
        try require(title)
        XCTAssertEqual(title.label, "benchy calibration, G-code file")
        XCTAssertTrue(detail.frame.contains(title.frame), "The complete job title must be visible in the scroll content.")
        try capture("18-job-detail")
        XCTAssertTrue(title.exists, "The same content title must remain after live text-size changes.")
        XCTAssertTrue(detail.frame.contains(title.frame))
    }

    func testJobHistoryNavigationAndReopening() throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-catalog-read-only", "--uitesting-catalog-history"])
        XCUIDevice.shared.orientation = .portrait
        func assertQueueActive() throws {
            let retry = app.buttons["job.retry.30000000-0003-0000-0000-000000000009"]
            let list = app.descendants(matching: .any)["jobList.root"]
            try require(list)
            for _ in 0..<8 where !retry.exists {
                list.swipeUp()
            }
            try require(retry)
            let enabled = XCTNSPredicateExpectation(
                predicate: NSPredicate(format: "enabled == true"),
                object: retry
            )
            XCTAssertEqual(XCTWaiter.wait(for: [enabled], timeout: 10), .completed,
                           "Queue actions must reactivate after dismissing History.")
        }

        openJobHistoryMenuAndSelect()
        let history = app.descendants(matching: .any)["jobList.history"]
        let historyBar = app.navigationBars["Job History"]
        try require(historyBar)
        if UIDevice.current.userInterfaceIdiom == .pad {
            XCTAssertEqual(historyBar.frame.width, app.windows.firstMatch.frame.width, accuracy: 2)
        } else {
            XCTAssertGreaterThan(historyBar.frame.minY, app.windows.firstMatch.frame.minY + 60)
        }

        let job = app.buttons["job.row.30000000-0003-0000-0000-000000000007"]
        try tapRequired(job)
        let detail = app.scrollViews["job.detail.scroll"]
        try require(detail)
        try tapRequired(app.navigationBars.buttons["BackButton"])
        try require(job)
        try tapRequired(app.buttons["jobList.history.done"])
        XCTAssertTrue(history.waitForNonExistence(timeout: 10))
        try assertQueueActive()
        openJobHistoryMenuAndSelect()
        try require(job)
        XCTAssertFalse(detail.exists, "Reopening History must start at its list.")
        try tapRequired(app.buttons["jobList.history.done"])
        XCTAssertTrue(history.waitForNonExistence(timeout: 10))
        try assertQueueActive()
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

    /// #4166: at default and accessibility sizes History exposes one Done with
    /// its stable ID and a 44 × 44 pt frame, and a tap at its centre and near
    /// each corner dismisses History back to Queue. After every tap, including
    /// the last at each size, Queue reopens History at its list in the same
    /// process. Each activation records the settled frame, its normalized
    /// point and the screen point it resolved to. That proves activation at
    /// those points only, not the full hit extent or which handler ran.
    func testJobHistoryDoneFrameDismissesFromEachCorner() throws {
        let points: [(name: String, offset: CGVector)] = [
            ("centre", CGVector(dx: 0.5, dy: 0.5)),
            ("top-leading", CGVector(dx: 0.1, dy: 0.1)), ("top-trailing", CGVector(dx: 0.9, dy: 0.1)),
            ("bottom-leading", CGVector(dx: 0.1, dy: 0.9)), ("bottom-trailing", CGVector(dx: 0.9, dy: 0.9)),
        ]
        for size in [
            "UICTContentSizeCategoryL", "UICTContentSizeCategoryXXXL", "UICTContentSizeCategoryAccessibilityXXXL",
        ] {
            captureContentSize = size
            app.launchArguments = ["--uitesting"] + additionalLaunchArguments
            relaunchAppForTest(additionalArguments: ["--uitesting-catalog-read-only", "--uitesting-catalog-history"])
            XCUIDevice.shared.orientation = .portrait
            let history = app.descendants(matching: .any)["jobList.history"]
            let job = app.buttons["job.row.30000000-0003-0000-0000-000000000007"]
            let queue = app.descendants(matching: .any)["jobList.root"]
            let reopen = app.buttons["jobList.history.open"]
            var activations = ["size\tpoint\tnormalized\tframe\tscreenPoint"]
            defer {
                let record = XCTAttachment(string: activations.joined(separator: "\n"))
                record.name = "4166-history-done-activations-\(size)"
                record.lifetime = .keepAlways
                add(record)
            }
            let select = app.buttons["jobList.history.select"]
            openJobHistoryMenuAndSelect()
            for point in points {
                try require(history)
                let matches = app.buttons.matching(identifier: "jobList.history.done")
                XCTAssertEqual(matches.count, 1, "History must expose one Done at \(size)")
                let done = matches.element
                try require(done)
                let jobFrame = try settledFrame(of: job, "\(size) \(point.name): the History job")
                let frame = try settledFrame(of: done, "\(size) \(point.name): Done")
                XCTAssertEqual(job.frame, jobFrame, "\(size) \(point.name): the History job must stay put")
                XCTAssertEqual(done.label, "Done")
                XCTAssertGreaterThanOrEqual(frame.width, 44, "Done width at \(size): \(frame)")
                XCTAssertGreaterThanOrEqual(frame.height, 44, "Done height at \(size): \(frame)")
                if point.name == "centre" {
                    let screenshot = XCTAttachment(data: app.screenshot().pngRepresentation, uniformTypeIdentifier: "public.png")
                    screenshot.name = "4166-history-done-\(size)"
                    screenshot.lifetime = .keepAlways
                    add(screenshot)
                }
                let target = done.coordinate(withNormalizedOffset: point.offset)
                let screenPoint = target.screenPoint
                activations.append("\(size)\t\(point.name)\t\(point.offset.dx),\(point.offset.dy)\t\(frame)\t\(screenPoint)")
                target.tap()
                XCTAssertTrue(
                    history.waitForNonExistence(timeout: 10),
                    "A tap at \(point.name) \(screenPoint) inside Done \(frame) must dismiss History at \(size)"
                )
                try require(queue)
                XCTAssertFalse(history.exists, "History must stay dismissed at \(size) after \(point.name)")
                // Queue must be interactive again: reopen History at its list from Queue, in this process,
                // after every activation including the last.
                let ready = XCTNSPredicateExpectation(
                    predicate: NSPredicate(format: "isEnabled == true AND isHittable == true"), object: reopen
                )
                XCTAssertEqual(
                    XCTWaiter().wait(for: [ready], timeout: 5), .completed,
                    "Queue's History control must be enabled and hittable after \(point.name) at \(size)"
                )
                reopen.tap()
                XCTAssertTrue(
                    select.waitForExistence(timeout: 5),
                    "Queue's History menu must open after \(point.name) at \(size)"
                )
                select.tap()
                XCTAssertTrue(
                    history.waitForExistence(timeout: 8), "History must reopen after \(point.name) at \(size)"
                )
                try require(job)
            }
        }
    }

    /// Waits for two equal, non-empty frames 0.25 s apart.
    private func settledFrame(of element: XCUIElement, _ context: String) throws -> CGRect {
        try require(element)
        var previous = element.frame
        for _ in 0..<20 {
            Thread.sleep(forTimeInterval: 0.25)
            let current = element.frame
            if current == previous, !current.isEmpty { return current }
            previous = current
        }
        XCTFail("\(context) never settled; last frame \(previous)")
        throw CatalogNavigationError.missingElement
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
        let detail = app.scrollViews["job.detail.scroll"]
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
        try require(app.alerts["Scan Error"])
        try require(app.alerts["Scan Error"].buttons["OK"])
        try capture("32-scan-permission-error")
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
        // These elements are unique. A lazy firstMatch walk stalled the app's main run loop (#4099).
        let form = app.collectionViews.element
        XCTAssertTrue(form.waitForExistence(timeout: 10))
        let introduction = app.staticTexts.matching(
            NSPredicate(format: "label BEGINSWITH %@", "Register a PrintFarmer server before signing in.")
        ).element
        let save = app.buttons["saveServerButton"]
        XCTAssertTrue(introduction.waitForExistence(timeout: 10))
        XCTAssertTrue(save.waitForExistence(timeout: 10))
        for _ in 0..<8 {
            guard introduction.frame.maxY > save.frame.minY else { break }
            // Stop before lifting so momentum cannot carry the first line past the form's top.
            let start = form.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.65))
            let end = form.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
            start.press(forDuration: 0.1, thenDragTo: end, withVelocity: .slow, thenHoldForDuration: 0.1)
        }
        XCTAssertGreaterThanOrEqual(introduction.frame.minY, form.frame.minY)
        XCTAssertLessThanOrEqual(introduction.frame.maxY, save.frame.minY)
        XCTAssertTrue(introduction.isHittable)
        let reachability = app.staticTexts["Reachability"]
        for _ in 0..<5 where !reachability.isHittable {
            form.swipeUp()
        }
        XCTAssertTrue(reachability.isHittable)
        XCTAssertGreaterThan(reachability.frame.height, 30)
        let reachabilityHelp = app.staticTexts.matching(
            NSPredicate(format: "label BEGINSWITH %@", "PrintFarmer checks /health and /healthz.")
        ).element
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

    func testCertificateWarningHeadingHasReadableContrast() throws {
        let title = "Untrusted Certificate"
        let sRGB = try XCTUnwrap(CGColorSpace(name: CGColorSpace.sRGB))
        for appearance in ["light", "dark"] {
            captureThemeMode = appearance
            relaunchCatalogRoot("certificate")
            let heading = app.staticTexts[title]
            let screenshot = try settledCertificateHeadingFrame(heading, appearance: appearance)
            let image = try XCTUnwrap(screenshot.image.cgImage)
            let request = VNRecognizeTextRequest()
            request.recognitionLevel = .accurate
            try VNImageRequestHandler(cgImage: image).perform([request])
            // Vision can read the warning triangle as a letter before the heading.
            let match = request.results?.compactMap { observation -> (VNRecognizedText, Range<String.Index>)? in
                guard let text = observation.topCandidates(1).first,
                      let range = text.string.range(of: title, options: [.anchored, .backwards]),
                      range.lowerBound == text.string.startIndex
                        || text.string[..<range.lowerBound].last?.isWhitespace == true else { return nil }
                return (text, range)
            }.first
            let (text, titleRange) = try XCTUnwrap(match, "Heading not recognized in \(appearance) mode")
            let words = try text.string[titleRange].split(separator: " ").map { word in
                let box = try XCTUnwrap(text.boundingBox(for: word.startIndex..<word.endIndex)).boundingBox
                let rect = try XCTUnwrap(ScreenshotPixelRect(
                    points: CGRect(x: box.minX, y: 1 - box.maxY, width: box.width, height: box.height),
                    window: CGRect(x: 0, y: 0, width: 1, height: 1),
                    imageWidth: image.width, imageHeight: image.height
                ))
                // Vision's word bounds can trim antialiasing at the top or bottom.
                return ScreenshotPixelRect(x: rect.x, y: rect.y - 4, width: rect.width, height: rect.height + 8)
            }
            let pixels = try XCTUnwrap(ScreenshotPixelBuffer(cgImage: image, colorSpace: sRGB))
            let sample = try XCTUnwrap(pixels.textContrast(in: words), "Ambiguous glyph or form fill in \(appearance) mode")
            if appearance == "light" {
                XCTAssertGreaterThan(sample.backgroundLuminance, 0.5, "Expected a light form row")
            } else {
                XCTAssertLessThan(sample.backgroundLuminance, 0.5, "Expected a dark form row")
            }
            XCTAssertGreaterThanOrEqual(sample.ratio, 4.5, "\(title) against its form row in \(appearance) mode")
        }
    }

    private func settledCertificateHeadingFrame(_ heading: XCUIElement, appearance: String) throws -> XCUIScreenshot {
        let deadline = ProcessInfo.processInfo.systemUptime + 20
        var latest = XCUIScreen.main.screenshot()
        var previous: Data?
        var matchingFrames = 0
        var settled: XCUIScreenshot?
        while ProcessInfo.processInfo.systemUptime < deadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.5))
            let hittable = heading.exists && heading.isHittable
            latest = XCUIScreen.main.screenshot()
            let data = latest.pngRepresentation
            matchingFrames = hittable && data == previous ? matchingFrames + 1 : 0
            previous = hittable ? data : nil
            if matchingFrames >= 3 {
                settled = latest
                break
            }
        }
        let attachment = XCTAttachment(screenshot: latest)
        attachment.name = "certificate-heading-contrast-\(appearance)"
        attachment.lifetime = .keepAlways
        add(attachment)
        return try XCTUnwrap(settled, "The certificate heading did not settle in \(appearance) mode")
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
