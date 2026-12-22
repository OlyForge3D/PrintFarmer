import XCTest
import UIKit
import notify

@MainActor
final class ScanSpoolLifecycleUITests: ScanInteractionTestCase {
    nonisolated(unsafe) private var spoolProbeTokens: [String: Int32] = [:]

    override func tearDown() {
        for token in spoolProbeTokens.values { notify_cancel(token) }
        spoolProbeTokens.removeAll()
        super.tearDown()
    }

    func testInventoryScannedAddSpoolSaveCancelAndFilamentSelection() throws {
        try exerciseAddSpool(from: .inventory)
    }

    func testPickerScannedAddSpoolSaveCancelAndFilamentSelection() throws {
        try exerciseAddSpool(from: .picker)
    }

    func testPrinterScannedAddSpoolSaveCancelAndFilamentSelection() throws {
        try exerciseAddSpool(from: .printer)
    }

    func testSharedNFCAddSpoolSaveCancelAndScannerReturn() throws {
        try exerciseAddSpool(from: .scanner)
    }

    func testSharedMissingSpoolSaveCancelAndDeferredScannerReturn() throws {
        try exerciseAddSpool(from: .missingSpool)
    }

    func testInventoryNFCTagCreationSaveCancelAndLink() throws {
        try exerciseNFCTagCreation(fromSharedScanner: false)
    }

    func testSharedNFCTagCreationSaveCancelAndNavigation() throws {
        try exerciseNFCTagCreation(fromSharedScanner: true)
    }

    private enum AddSpoolEntry {
        case inventory, picker, printer, scanner, missingSpool
    }

    func testInvalidWeightsExplainCorrectionAtStandardText() throws {
        try exerciseWeightValidation(contentSize: "UICTContentSizeCategoryL")
    }

    func testInvalidWeightsExplainCorrectionAtLargestText() throws {
        try exerciseWeightValidation(contentSize: "UICTContentSizeCategoryAccessibilityXXXL")
    }

    /// #4126: an invalid weight is explained on its own field, keeps the form and
    /// focus, and clears with Save re-enabled once a valid value is restored.
    private func exerciseWeightValidation(contentSize: String) throws {
        let suffix = contentSize.hasSuffix("XXXL") ? "largest" : "standard"
        prepareAddSpoolFixture(contentSize: contentSize)
        try spoolTap(shellDestinationButton(tabIdentifier: "tab.filament", timeout: 10))
        try spoolTap(app.buttons["inventory.addSpool"])
        try assertAdaptiveAddSpool()
        try selectExistingSpoolFilament()

        let save = app.buttons["addSpool.save"]
        let total = weightField("Total weight in grams")
        let spool = weightField("Spool weight in grams")
        let totalMessage = "Total weight must be greater than 0\u{00A0}g."
        let spoolMessage = "Spool weight must be 0\u{00A0}g or more."

        try replaceWeight(spool, with: "0")
        XCTAssertFalse(spool.label.contains(spoolMessage), "A zero spool weight is valid.")
        XCTAssertTrue(save.isEnabled, "A zero spool weight must not disable Save.")
        // Focus the total (still valid) so both weight rows are loaded before measuring.
        try replaceWeight(total, with: "1000")
        XCTAssertTrue(save.isEnabled)
        let validGap = spool.frame.minY - total.frame.minY

        try replaceWeight(total, with: "0")
        attachScreenshot(named: "add-spool-invalid-total-\(suffix)")
        try assertWeightExplained(total, next: spool, message: totalMessage, validGap: validGap, gate: save)
        XCTAssertFalse(spool.label.contains(spoolMessage))
        XCTAssertEqual(total.value as? String, "0")
        XCTAssertEqual(spool.value as? String, "0")

        try replaceWeight(total, with: "750")
        try assertWeightCleared(total, next: spool, message: totalMessage, validGap: validGap, gate: save)
        XCTAssertEqual(spool.value as? String, "0")
        attachScreenshot(named: "add-spool-restored-total-\(suffix)")

        // Large text scrolls the filament row out of the loaded Form, so return to it.
        let picker = app.buttons["addSpool.filament"]
        for _ in 0..<10 where !(picker.exists && picker.isHittable) { app.swipeDown() }
        XCTAssertTrue(
            (picker.value as? String)?.contains("Prusament PLA") == true,
            "The selected filament must be kept through invalid entry."
        )

        // Empty or unparseable entries must not keep a stale weight behind their text.
        for entry in ["", "1.2.3"] {
            try replaceWeight(total, with: entry)
            try assertWeightExplained(total, next: spool, message: totalMessage, validGap: validGap, gate: save)
            try replaceWeight(total, with: "750")
            try assertWeightCleared(total, next: spool, message: totalMessage, validGap: validGap, gate: save)
        }

        try spoolTap(app.buttons["addSpool.cancel"])
        XCTAssertTrue(app.staticTexts["addSpool.title"].waitForNonExistence(timeout: 10))
        XCTAssertEqual(spoolProbe("spool-created-count"), 0, "Invalid entry must never write a spool.")
    }

    private func prepareAddSpoolFixture(
        extraArguments: [String] = [],
        contentSize: String = "UICTContentSizeCategoryL"
    ) {
        for name in ["spool-created-count", "spool-created-id", "spool-created-filament",
                     "nfc-link-count", "nfc-link-spool", "nfc-scan-count"] {
            var token: Int32 = NOTIFY_TOKEN_INVALID
            XCTAssertEqual(
                notify_register_check("com.olyforge3d.printfarmer.sheet-lifecycle.\(name)", &token),
                UInt32(NOTIFY_STATUS_OK)
            )
            spoolProbeTokens[name] = token
            XCTAssertEqual(notify_set_state(token, 0), UInt32(NOTIFY_STATUS_OK))
        }
        XCUIDevice.shared.orientation = .portrait
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
            "--uitesting-add-spool-lifecycle", "--uitesting-sheet-lifecycle",
            "-pf_theme_mode", "dark",
            "-UIPreferredContentSizeCategoryName", contentSize,
        ] + extraArguments)
    }

    private func exerciseAddSpool(from entry: AddSpoolEntry) throws {
        prepareAddSpoolFixture(extraArguments: [
            "--uitesting-scan-code", "printfarmer://spool/987654"
        ])
        switch entry {
        case .inventory:
            try spoolTap(shellDestinationButton(tabIdentifier: "tab.filament", timeout: 10))
        case .picker, .printer:
            try openSpoolTestPrinter()
            if entry == .picker {
                try spoolTap(app.buttons.matching(
                    NSPredicate(format: "identifier CONTAINS %@", "/printer/change")
                ).firstMatch)
                try spoolRequire(app.buttons["spoolPicker.material.PLA"])
            }
        case .scanner, .missingSpool:
            try spoolTap(app.buttons["navigation.scan"])
        }

        for saves in [false, true] {
            switch entry {
            case .inventory:
                try spoolTap(app.buttons["inventory.actions"])
                try spoolTap(app.buttons["inventory.scan.nfc"])
            case .picker:
                try spoolTap(app.buttons["Scan NFC tag"])
            case .printer:
                try spoolTap(printerNFCAction)
            case .scanner:
                try spoolTap(app.buttons["scan.nfc"])
            case .missingSpool:
                try spoolTap(app.buttons["scan.primary"])
                try spoolRequire(app.staticTexts["Spool Not Found"])
                XCTAssertFalse(app.staticTexts["addSpool.title"].exists)
                try spoolTap(app.buttons["scan.unrecognized.addSpool"])
            }
            try assertAdaptiveAddSpool()
            XCTAssertEqual(
                app.staticTexts["Pre-filled from NFC tag scan"].exists,
                entry != .missingSpool
            )
            if saves {
                try selectExistingSpoolFilament()
                XCTAssertEqual(spoolProbe("spool-created-count"), 0, "Selection alone must not create a spool.")
                try spoolTap(app.buttons["addSpool.save"])
            } else {
                try spoolTap(app.buttons["addSpool.cancel"])
            }
            XCTAssertTrue(app.staticTexts["addSpool.title"].waitForNonExistence(timeout: 10))
            switch entry {
            case .inventory: try spoolRequire(app.buttons["inventory.actions"])
            case .picker: try spoolRequire(app.buttons["spoolPicker.material.PLA"])
            case .printer: try spoolRequire(printerNFCAction)
            case .scanner, .missingSpool: try spoolRequire(app.buttons["scan.primary"])
            }
            XCTAssertEqual(spoolProbe("spool-created-count"), saves ? 1 : 0)
            XCTAssertEqual(spoolProbe("nfc-link-count"), 0)
        }
        assertCreatedSpool()
        if entry == .scanner || entry == .missingSpool {
            // A new request must work after both the cancel and save transitions.
            if entry == .scanner {
                try spoolTap(app.buttons["scan.nfc"])
                try assertAdaptiveAddSpool()
                XCTAssertEqual(spoolProbe("nfc-scan-count"), 3)
                try spoolTap(app.buttons["addSpool.cancel"])
            } else {
                try spoolTap(app.buttons["scan.primary"])
                try spoolRequire(app.staticTexts["Spool Not Found"])
                try spoolTap(app.navigationBars["Not Found"].buttons["Done"])
            }
            try spoolRequire(app.buttons["scan.primary"])
            try spoolTap(app.buttons["Done"])
            try spoolRequire(app.buttons["navigation.scan"])
        } else {
            XCTAssertEqual(spoolProbe("nfc-scan-count"), 2)
        }
    }

    private func exerciseNFCTagCreation(fromSharedScanner: Bool) throws {
        prepareAddSpoolFixture(extraArguments: ["--uitesting-add-spool-unlinked-nfc"])
        if fromSharedScanner {
            try spoolTap(app.buttons["navigation.scan"])
            try spoolTap(app.buttons["scan.nfc"])
        } else {
            try spoolTap(shellDestinationButton(tabIdentifier: "tab.filament", timeout: 10))
            try spoolTap(app.buttons["inventory.actions"])
            try spoolTap(app.buttons["inventory.scan.nfc"])
        }
        try spoolRequire(app.navigationBars["Link NFC Tag"])
        try spoolTap(app.buttons["Create spool"])
        try assertAdaptiveAddSpool()
        try spoolTap(app.buttons["addSpool.cancel"])
        try spoolRequire(app.buttons["Create spool"])
        XCTAssertEqual(spoolProbe("spool-created-count"), 0)
        XCTAssertEqual(spoolProbe("nfc-link-count"), 0)

        try spoolTap(app.buttons["Create spool"])
        try assertAdaptiveAddSpool()
        try selectExistingSpoolFilament()
        try spoolTap(app.buttons["addSpool.save"])
        XCTAssertTrue(app.staticTexts["addSpool.title"].waitForNonExistence(timeout: 10))
        XCTAssertTrue(app.navigationBars["Link NFC Tag"].waitForNonExistence(timeout: 10))
        try spoolRequire(app.buttons["inventory.actions"])
        assertCreatedSpool()
        XCTAssertEqual(spoolProbe("nfc-link-count"), 1)
        XCTAssertEqual(spoolProbe("nfc-link-spool"), 9001)
        XCTAssertEqual(spoolProbe("nfc-scan-count"), 1)
        XCTAssertFalse(app.buttons["scan.primary"].exists)
        let updated = XCTNSPredicateExpectation(
            predicate: NSPredicate(format: "label == %@", "All 9"),
            object: app.buttons["inventory.filter.all"]
        )
        XCTAssertEqual(XCTWaiter.wait(for: [updated], timeout: 10), .completed)
    }

    private func openSpoolTestPrinter() throws {
        try spoolTap(app.buttons["farm-card-10000000-0001-0000-0000-000000000001"])
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        try spoolRequire(selector)
        try spoolTap(selector.buttons["Filament"])
    }

    private var printerNFCAction: XCUIElement {
        app.buttons.matching(NSPredicate(format: "identifier CONTAINS %@", "/printer/scanNFC")).firstMatch
    }

    private func assertAdaptiveAddSpool() throws {
        try spoolRequire(app.staticTexts["addSpool.title"])
        let cancel = app.buttons["addSpool.cancel"]
        let save = app.buttons["addSpool.save"]
        try spoolRequire(cancel)
        let window = app.windows.firstMatch.frame
        if UIDevice.current.userInterfaceIdiom == .pad {
            XCTAssertLessThan(cancel.frame.minX - window.minX, 64, "iPad Add Spool must fill the screen.")
            XCTAssertLessThan(window.maxX - save.frame.maxX, 64, "iPad must not retain a centered sheet.")
        } else {
            XCTAssertGreaterThan(cancel.frame.minY - window.minY, 70, "iPhone must retain its inset sheet.")
        }
        attachScreenshot(named: "add-spool-adaptive-presentation")
    }

    private func selectExistingSpoolFilament() throws {
        let toggle = app.switches["addSpool.createFilament"]
        try spoolRequire(toggle)
        if toggle.value as? String == "1" { try spoolTap(toggle) }
        let picker = app.buttons["addSpool.filament"]
        try spoolTap(picker)
        let option = app.buttons.matching(
            NSPredicate(format: "label BEGINSWITH %@", "#1 · Prusament PLA")
        ).firstMatch
        try spoolTap(option)
        if option.waitForExistence(timeout: 2) {
            XCTAssertTrue(option.isSelected)
            try spoolTap(app.navigationBars["Existing Filament"].buttons["BackButton"])
        }
        try spoolRequire(picker)
        XCTAssertTrue((picker.value as? String)?.contains("Prusament PLA") == true)
        XCTAssertTrue(app.buttons["addSpool.save"].isEnabled)
    }

    private func assertCreatedSpool() {
        XCTAssertEqual(spoolProbe("spool-created-count"), 1)
        XCTAssertEqual(spoolProbe("spool-created-id"), 9001)
        XCTAssertEqual(spoolProbe("spool-created-filament"), 1)
    }

    private func spoolProbe(_ name: String) -> UInt64 {
        var value: UInt64 = 0
        XCTAssertEqual(notify_get_state(spoolProbeTokens[name]!, &value), UInt32(NOTIFY_STATUS_OK))
        return value
    }
}

@MainActor
class ScanInteractionTestCase: PrintFarmerUITestCase {
    override var waitsForNavigationReadiness: Bool { true }

    func spoolRequire(_ element: XCUIElement) throws {
        guard element.waitForExistence(timeout: 10) else {
            XCTFail("Missing Add Spool lifecycle element: \(element)")
            throw NSError(domain: "AddSpoolLifecycle", code: 1)
        }
        XCTAssertTrue(element.isHittable)
    }

    func spoolTap(_ element: XCUIElement) throws {
        try spoolRequire(element)
        XCTAssertTrue(element.isEnabled)
        element.tap()
    }

    /// The visible correction is hidden from accessibility (the field's label carries it),
    /// so prove it is laid out by the next row moving down within the same section.
    /// Pass a nil gate to skip checking Save/Create when doing so would scroll away.
    func assertWeightExplained(
        _ field: XCUIElement, next: XCUIElement, message: String, validGap: CGFloat, gate: XCUIElement?
    ) throws {
        let explained = XCTNSPredicateExpectation(
            predicate: NSPredicate(format: "label CONTAINS %@", message), object: field
        )
        XCTAssertEqual(XCTWaiter.wait(for: [explained], timeout: 5), .completed,
                       "VoiceOver must hear the correction on the invalid field.")
        try loadPair(field, next)
        XCTAssertGreaterThan(next.frame.minY - field.frame.minY, validGap + 8,
                             "The correction must be shown inline below its field.")
        XCTAssertEqual(field.value(forKey: "hasKeyboardFocus") as? Bool, true,
                       "Feedback must not take focus while typing.")
        guard let gate else { return }
        try requireGate(gate)
        XCTAssertFalse(gate.isEnabled, "An invalid weight must disable saving.")
    }

    func assertWeightCleared(
        _ field: XCUIElement, next: XCUIElement, message: String, validGap: CGFloat, gate: XCUIElement?
    ) throws {
        let cleared = XCTNSPredicateExpectation(
            predicate: NSPredicate(format: "NOT (label CONTAINS %@)", message), object: field
        )
        XCTAssertEqual(XCTWaiter.wait(for: [cleared], timeout: 5), .completed,
                       "Correcting the weight must clear its message.")
        try loadPair(field, next)
        XCTAssertEqual(next.frame.minY - field.frame.minY, validGap, accuracy: 1)
        guard let gate else { return }
        try requireGate(gate)
        XCTAssertTrue(gate.isEnabled, "A valid weight must re-enable saving.")
    }

    /// A correction can push the next row out of the loaded rows (the iPad keyboard at the
    /// largest size), so drag the content up until both rows of a measured pair exist.
    private func loadPair(_ field: XCUIElement, _ next: XCUIElement) throws {
        var nudges = 0
        while nudges < 4 && field.exists && !next.exists {
            nudges += 1
            drag(towardTop: true)
        }
        // Rows behind the keyboard still report frames, so measuring needs existence only.
        guard field.exists, next.exists else {
            XCTFail("Missing measured row: \(field.exists ? next : field)")
            throw NSError(domain: "WeightValidation", code: 2)
        }
    }

    /// A short drag inside the visible band, which scrolls without moving keyboard focus.
    private func drag(towardTop: Bool) {
        let band = visibleBand()
        let window = app.windows.firstMatch
        let midY = (band.top + band.bottom) / 2
        let step = min(160, (band.bottom - band.top) / 3)
        let start = window.coordinate(withNormalizedOffset: .zero)
            .withOffset(CGVector(dx: window.frame.midX, dy: midY))
        start.press(forDuration: 0.05, thenDragTo: start.withOffset(CGVector(dx: 0, dy: towardTop ? -step : step)))
    }

    /// A gate inside a large-text List may be unloaded below the fields; scroll to it.
    func requireGate(_ gate: XCUIElement) throws {
        // `while`, not `for … where`: the latter re-queries on every remaining iteration.
        var swipes = 0
        while !gate.exists && swipes < 6 { app.swipeUp(); swipes += 1 }
        guard gate.exists else {
            XCTFail("Missing save control: \(gate)")
            throw NSError(domain: "WeightValidation", code: 1)
        }
    }

    /// The visible band of a scrolling form: below every navigation bar (a sheet's bar
    /// overlays its rows) and above the keyboard. XCUI reports rows behind either as hittable.
    private func visibleBand() -> (top: CGFloat, bottom: CGFloat) {
        let top = app.navigationBars.allElementsBoundByIndex.map(\.frame.maxY).max() ?? 0
        let keyboard = app.keyboards.firstMatch
        let bottom = keyboard.exists ? keyboard.frame.minY : app.windows.firstMatch.frame.maxY
        return (top, bottom)
    }

    private func isReachable(_ field: XCUIElement) -> Bool {
        guard field.exists, field.isHittable else { return false }
        let band = visibleBand()
        return field.frame.minY >= band.top && field.frame.maxY <= band.bottom
    }

    func weightField(_ label: String) -> XCUIElement {
        app.textFields.matching(NSPredicate(format: "label BEGINSWITH %@", label)).firstMatch
    }

    func replaceWeight(_ field: XCUIElement, with text: String) throws {
        try reveal(field)
        if field.value(forKey: "hasKeyboardFocus") as? Bool != true {
            field.coordinate(withNormalizedOffset: CGVector(dx: 0.95, dy: 0.5)).tap()
        }
        // A scroll drag can leave the caret mid-value; select what remains and delete it.
        for attempt in 0..<3 {
            let current = (field.value as? String) ?? ""
            if current.isEmpty || current == field.placeholderValue { break }
            if attempt > 0 { field.doubleTap() }
            field.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: current.count + 2))
        }
        let cleared = (field.value as? String) ?? ""
        XCTAssertTrue(cleared.isEmpty || cleared == field.placeholderValue, "The field must clear before typing.")
        if !text.isEmpty { field.typeText(text) }
    }

    /// Scrolls a form row into the visible band.
    func reveal(_ field: XCUIElement) throws {
        // Large text keeps off-screen Form rows unloaded; search below first, then above.
        var swipes = 0
        while !field.exists && swipes < 4 { app.swipeUp(); swipes += 1 }
        swipes = 0
        while !field.exists && swipes < 10 { app.swipeDown(velocity: .slow); swipes += 1 }
        // Then nudge it into the visible band with short drags inside that band.
        var nudges = 0
        while nudges < 8 && field.exists && !isReachable(field) {
            nudges += 1
            drag(towardTop: field.frame.minY >= visibleBand().top)
        }
        try spoolRequire(field)
        XCTAssertTrue(isReachable(field), "The row must be visible between the navigation bar and keyboard.")
    }

    func requireField(_ field: XCUIElement) throws {
        var swipes = 0
        while !(field.exists && field.isHittable) && swipes < 4 { app.swipeUp(); swipes += 1 }
        try spoolRequire(field)
    }

    func openScanAndScan() {
        let scan = app.buttons["navigation.scan"]
        XCTAssertTrue(scan.waitForExistence(timeout: 8))
        scan.tap()
        let primary = app.buttons["scan.primary"]
        XCTAssertTrue(primary.waitForExistence(timeout: 5))
        primary.tap()
    }

    func attachScreenshot(named name: String) {
        let attachment = XCTAttachment(screenshot: app.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }
}

@MainActor
final class ScanStationUITests: ScanInteractionTestCase {
    func testFloatingScanOpensBarcodeAndNFCFromEveryTab() {
        for id in ["tab.farm", "tab.queue", "tab.filament"] {
            let destination = shellDestinationButton(tabIdentifier: id, timeout: 8)
            XCTAssertTrue(destination.exists)
            destination.tap()
            let scan = app.buttons["navigation.scan"]
            XCTAssertTrue(scan.waitForExistence(timeout: 5))
            scan.tap()
            XCTAssertTrue(app.buttons["scan.primary"].waitForExistence(timeout: 5))
            XCTAssertTrue(app.buttons["scan.nfc"].exists)
            XCTAssertTrue(app.staticTexts["scan.nfc.hint"].exists)
            app.buttons["Done"].tap()
            XCTAssertTrue(scan.waitForExistence(timeout: 5))
        }
    }

    func testScannerTextDoesNotClip() throws {
        let scan = app.buttons["navigation.scan"]
        XCTAssertTrue(scan.waitForExistence(timeout: 8))
        scan.tap()
        XCTAssertTrue(app.staticTexts["scan.nfc.hint"].waitForExistence(timeout: 8))
        try app.performAccessibilityAudit(for: .textClipped)
    }

    func testScannerHintScalesAtLargestTextSize() {
        relaunchAppForTest(additionalArguments: ["-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL"])
        app.buttons["navigation.scan"].tap()
        let standardHint = app.staticTexts["scan.nfc.hint"]
        XCTAssertTrue(standardHint.waitForExistence(timeout: 8))
        let standardHeight = standardHint.frame.height

        app.launchArguments.removeAll { $0 == "-UIPreferredContentSizeCategoryName" || $0 == "UICTContentSizeCategoryL" }
        relaunchAppForTest(additionalArguments: [
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL"
        ])
        app.buttons["navigation.scan"].tap()
        let enlargedHint = app.staticTexts["scan.nfc.hint"]
        let list = app.collectionViews.firstMatch
        for _ in 0..<4 where !enlargedHint.exists { list.swipeUp() }
        XCTAssertTrue(enlargedHint.waitForExistence(timeout: 8))
        XCTAssertGreaterThan(enlargedHint.frame.height, standardHeight, "The NFC hint must scale with Dynamic Type")
        let done = app.buttons["scan.done"]
        for _ in 0..<4 where !done.isHittable { list.swipeUp() }
        XCTAssertTrue(done.isHittable)
        done.tap()
        XCTAssertTrue(app.buttons["navigation.scan"].waitForExistence(timeout: 8))
    }

    func testFilamentKeepsContinuousBarcodeIntake() {
        let filament = shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8)
        XCTAssertTrue(filament.exists)
        filament.tap()
        app.buttons["inventory.actions"].tap()
        let intake = app.buttons["inventory.scan.barcodeIntake"]
        XCTAssertTrue(intake.waitForExistence(timeout: 5))
        intake.tap()
        XCTAssertTrue(app.navigationBars["Barcode Intake"].waitForExistence(timeout: 5))
    }

    func testInventoryBarcodeIntakeScanDismissAndReopen() throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "4006381333931"])
        try spoolTap(shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8))
        for _ in 0..<2 {
            try spoolTap(app.buttons["inventory.actions"])
            try spoolTap(app.buttons["inventory.scan.barcodeIntake"])
            try assertAdaptiveBarcodeIntake()
            try spoolTap(app.buttons["Scan next barcode"])
            try spoolRequire(app.navigationBars["Map Barcode"])
            try spoolTap(app.buttons["Skip"])
            try spoolRequire(app.buttons["Done with barcode intake"])
            try spoolTap(app.buttons["Done with barcode intake"])
            XCTAssertTrue(app.navigationBars["Barcode Intake"].waitForNonExistence(timeout: 10))
        }
    }

    func testSharedScannerBarcodeIntakeDismissAndRescan() throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "4006381333931"])
        try spoolTap(app.buttons["navigation.scan"])
        for _ in 0..<2 {
            try spoolTap(app.buttons["scan.primary"])
            try spoolRequire(app.navigationBars["Map Barcode"])
            try spoolTap(app.buttons["Skip"])
            try assertAdaptiveBarcodeIntake()
            try spoolTap(app.buttons["Done with barcode intake"])
            XCTAssertTrue(app.navigationBars["Barcode Intake"].waitForNonExistence(timeout: 10))
            try spoolRequire(app.buttons["scan.primary"])
        }
        try spoolTap(app.navigationBars["Scan"].buttons["Done"])
        try spoolRequire(app.buttons["navigation.scan"])
    }

    private func assertAdaptiveBarcodeIntake() throws {
        let done = app.buttons["Done with barcode intake"]
        try spoolRequire(done)
        let window = app.windows.firstMatch.frame
        if UIDevice.current.userInterfaceIdiom == .pad {
            XCTAssertLessThan(done.frame.minX - window.minX, 64, "iPad Barcode Intake must fill the screen.")
        } else {
            XCTAssertGreaterThan(done.frame.minY - window.minY, 70, "iPhone must retain its inset sheet.")
        }
    }

    func testFnskuFirstScanRemembersPickedFilamentAndRescanAddsAnotherSpool() async throws {
        let isLive = try await configureLiveIntakeIfRequested()
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "X0022Z40I1"])
        openScanAndScan()

        XCTAssertTrue(app.navigationBars["Barcode Intake"].waitForExistence(timeout: 8))
        XCTAssertTrue(app.navigationBars["Remember Code"].waitForExistence(timeout: 8))
        XCTAssertFalse(app.staticTexts["Unrecognized Code"].exists, "the field-reported FNSKU must not dead-end")
        XCTAssertEqual(app.staticTexts["mapBarcode.code"].label, "X0022Z40I1")
        XCTAssertTrue(app.buttons["mapBarcode.showCreate"].waitForExistence(timeout: 8), "creating a new filament is offered")
        attachScreenshot(named: "fnsku-first-scan-cascading-empty")
        chooseExistingFilament(
            material: "PLA",
            vendor: isLive ? "Fixture Vendor" : "Prusa Research",
            name: isLive ? "PLA explicitly chosen (#42)" : "Prusament PLA (#1)"
        )
        attachScreenshot(named: "fnsku-first-scan-cascading-selection")
        app.buttons["mapBarcode.addSpool"].tap()

        XCTAssertTrue(app.staticTexts["Imported This Session (1)"].waitForExistence(timeout: 8), "a spool was created")
        XCTAssertFalse(app.navigationBars["Remember Code"].exists)
        attachScreenshot(named: "fnsku-first-scan-spool-added")
        app.buttons["Done with barcode intake"].tap()
        XCTAssertTrue(app.navigationBars["Barcode Intake"].waitForNonExistence(timeout: 8))

        if isLive {
            // A fresh app process must resolve the server's durable mapping.
            relaunchAppForTest(additionalArguments: [])
            openScanAndScan()
        } else {
            app.buttons["scan.primary"].tap()
        }
        XCTAssertTrue(app.navigationBars["Barcode Intake"].waitForExistence(timeout: 8))
        let addAnother = app.buttons["barcodeIntake.aliasAddSpool"]
        let intakeList = app.collectionViews["barcodeIntake.list"]
        XCTAssertTrue(intakeList.waitForExistence(timeout: 8))
        for _ in 0..<3 where !addAnother.isHittable { intakeList.swipeUp() }
        XCTAssertTrue(addAnother.waitForExistence(timeout: 8), "a rescan offers the remembered filament")
        XCTAssertTrue(addAnother.isHittable, "the remembered filament confirmation must be reachable")
        XCTAssertFalse(app.navigationBars["Remember Code"].exists, "a remembered code skips filament selection")
        XCTAssertFalse(app.staticTexts["Imported This Session (1)"].exists, "nothing is created before confirmation")
        attachScreenshot(named: "fnsku-rescan-remembered")
        addAnother.tap()
        XCTAssertTrue(addAnother.waitForNonExistence(timeout: 8))
        XCTAssertTrue(app.staticTexts["Imported This Session (1)"].waitForExistence(timeout: 8), "a second spool was added")
        attachScreenshot(named: "fnsku-rescan-second-spool")
    }

    func testFnskuFirstScanOffersCreatingANewFilament() async throws {
        let isLive = try await configureLiveIntakeIfRequested()
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "X0022Z40I1"])
        openScanAndScan()
        XCTAssertTrue(app.navigationBars["Remember Code"].waitForExistence(timeout: 8))
        let showCreate = app.buttons["mapBarcode.showCreate"]
        XCTAssertTrue(showCreate.waitForExistence(timeout: 5))
        showCreate.tap()
        let list = app.collectionViews["mapBarcode.list"]
        let materialField = app.textFields["mapBarcode.material"]
        if materialField.exists {
            materialField.tap()
            materialField.typeText("PLA")
        } else {
            app.buttons["mapBarcode.material"].tap()
            app.buttons["PLA"].firstMatch.tap()
        }
        let name = app.textFields["Filament Name"]
        XCTAssertTrue(name.waitForExistence(timeout: 5))
        name.tap()
        name.typeText("FNSKU new filament")
        let create = app.buttons["mapBarcode.create"]
        for _ in 0..<4 where !create.isHittable { list.swipeUp() }
        XCTAssertTrue(create.waitForExistence(timeout: 5))
        XCTAssertEqual(create.label, "Create filament and add spool")
        attachScreenshot(named: "fnsku-first-scan-create-filament")
        XCTAssertTrue(create.isEnabled)
        // DemoSpoolService deliberately rejects writes; connected runs prove submission.
        if isLive {
            create.tap()
            XCTAssertTrue(app.staticTexts["Imported This Session (1)"].waitForExistence(timeout: 8))
            XCTAssertFalse(app.navigationBars["Remember Code"].exists)
            attachScreenshot(named: "fnsku-new-filament-spool-added")
        }
    }

    func testFnskuRememberFailureShowsRetryInTheSheetAndRetryAddsOneSpool() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-scan-code", "X0022Z40I1",
            "--uitesting-scan-intake-fault", "alias-save-unreachable",
        ])
        openScanAndScan()
        XCTAssertTrue(app.navigationBars["Remember Code"].waitForExistence(timeout: 8))
        chooseExistingFilament(material: "PLA", vendor: "Prusa Research", name: "Prusament PLA (#1)")
        app.buttons["mapBarcode.addSpool"].tap()

        let retry = app.buttons["mapBarcode.retry"]
        XCTAssertTrue(retry.waitForExistence(timeout: 8), "a definite failure offers a labelled Retry in the sheet")
        XCTAssertEqual(retry.label, "Retry adding spool")
        XCTAssertTrue(app.navigationBars["Remember Code"].exists, "the sheet stays open after a failed save")
        attachScreenshot(named: "fnsku-remember-failure-retry")
        retry.tap()

        XCTAssertTrue(app.staticTexts["Imported This Session (1)"].waitForExistence(timeout: 8), "retry adds exactly one spool")
        XCTAssertFalse(app.navigationBars["Remember Code"].exists)
    }

    func testFnskuCatalogLoadFailureAllowsCreateAndRetry() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-scan-code", "X0022Z40I1",
            "--uitesting-scan-intake-fault", "catalog-load-unreachable",
        ])
        openScanAndScan()
        XCTAssertTrue(app.staticTexts["mapBarcode.loadError"].waitForExistence(timeout: 8))
        let retry = app.buttons["mapBarcode.retryLoad"]
        XCTAssertTrue(retry.exists)
        let create = app.buttons["mapBarcode.showCreate"]
        XCTAssertTrue(create.exists, "a catalog failure must not block creating a filament")
        XCTAssertFalse(app.buttons["mapBarcode.selectMaterial"].exists)
        attachScreenshot(named: "fnsku-catalog-load-failure")
        create.tap()
        XCTAssertTrue(app.textFields["Filament Name"].waitForExistence(timeout: 5))
        let chooseExisting = app.buttons["Choose Existing Instead"]
        let list = app.collectionViews["mapBarcode.list"]
        for _ in 0..<5 where !chooseExisting.isHittable { list.swipeUp() }
        XCTAssertTrue(chooseExisting.isHittable)
        chooseExisting.tap()
        for _ in 0..<5 where !retry.isHittable { list.swipeDown() }
        retry.tap()
        XCTAssertTrue(app.buttons["mapBarcode.selectMaterial"].waitForExistence(timeout: 8))
        XCTAssertFalse(app.staticTexts["mapBarcode.loadError"].exists)
    }

    func testFnskuChangingSelectionClearsFailedRetry() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-scan-code", "X0022Z40I1",
            "--uitesting-scan-intake-fault", "alias-save-unreachable",
        ])
        openScanAndScan()
        chooseExistingFilament(material: "PLA", vendor: "Prusa Research", name: "Prusament PLA (#1)")
        app.buttons["mapBarcode.addSpool"].tap()
        XCTAssertTrue(app.buttons["mapBarcode.retry"].waitForExistence(timeout: 8))
        app.buttons["mapBarcode.selectMaterial"].tap()
        app.buttons["PETG"].firstMatch.tap()
        XCTAssertFalse(app.buttons["mapBarcode.retry"].exists, "the failed filament must not be retried after selection changes")
        XCTAssertFalse(app.buttons["mapBarcode.addSpool"].exists)
    }

    func testFnskuVendorLoadFailureKeepsLoadedFilamentsSelectable() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-scan-code", "X0022Z40I1",
            "--uitesting-scan-intake-fault", "vendors-load-unreachable",
        ])
        openScanAndScan()
        XCTAssertTrue(app.staticTexts["mapBarcode.loadError"].waitForExistence(timeout: 8))
        XCTAssertTrue(app.buttons["mapBarcode.showCreate"].exists)
        attachScreenshot(named: "fnsku-partial-catalog-failure")
        chooseExistingFilament(material: "PLA", vendor: "Prusa Research", name: "Prusament PLA (#1)")
        XCTAssertTrue(app.buttons["mapBarcode.addSpool"].isEnabled)
        attachScreenshot(named: "fnsku-partial-catalog-selection")
    }

    func testFnskuUncertainSpoolOutcomeSurvivesPartialCatalogFailure() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-scan-code", "X0022Z40I1",
            "--uitesting-scan-intake-fault", "vendors-load-spool-timeout",
        ])
        openScanAndScan()
        XCTAssertTrue(app.staticTexts["mapBarcode.loadError"].waitForExistence(timeout: 8))
        chooseExistingFilament(material: "PLA", vendor: "Prusa Research", name: "Prusament PLA (#1)")
        app.buttons["mapBarcode.addSpool"].tap()
        let done = app.buttons["mapBarcode.uncertainDone"]
        XCTAssertTrue(done.waitForExistence(timeout: 8))
        XCTAssertTrue(app.staticTexts["mapBarcode.error"].exists)
        XCTAssertFalse(app.buttons["mapBarcode.retryLoad"].exists, "a catalog retry must not hide an uncertain spool outcome")
        XCTAssertFalse(app.buttons["mapBarcode.retry"].exists)
        let list = app.collectionViews["mapBarcode.list"]
        for _ in 0..<4 where !done.isHittable { list.swipeDown() }
        XCTAssertTrue(done.isHittable)
        attachScreenshot(named: "fnsku-uncertain-partial-catalog")
        done.tap()
        XCTAssertTrue(app.navigationBars["Remember Code"].waitForNonExistence(timeout: 8))
    }

    func testFnskuUncertainSpoolOutcomeWithholdsRetry() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-scan-code", "X0022Z40I1",
            "--uitesting-scan-intake-fault", "spool-create-timeout",
        ])
        openScanAndScan()
        XCTAssertTrue(app.navigationBars["Remember Code"].waitForExistence(timeout: 8))
        chooseExistingFilament(material: "PLA", vendor: "Prusa Research", name: "Prusament PLA (#1)")
        app.buttons["mapBarcode.addSpool"].tap()

        let done = app.buttons["mapBarcode.uncertainDone"]
        XCTAssertTrue(done.waitForExistence(timeout: 8))
        XCTAssertFalse(app.buttons["mapBarcode.retry"].exists, "a spool that may exist is never retried")
        XCTAssertFalse(app.buttons["mapBarcode.showCreate"].exists, "filament choices are withdrawn")
        attachScreenshot(named: "fnsku-uncertain-outcome")
        done.tap()
        XCTAssertTrue(app.navigationBars["Remember Code"].waitForNonExistence(timeout: 8))
    }

    func testAppLinkThatIsNotASpoolOffersManualAddSpool() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-scan-code", "printfarmer://printer/00000000-0000-0000-0000-000000000001/ready"
        ])
        openScanAndScan()
        XCTAssertTrue(app.staticTexts["Unrecognized Code"].waitForExistence(timeout: 5))
        let addSpool = app.buttons["scan.unrecognized.addSpool"]
        XCTAssertTrue(addSpool.waitForExistence(timeout: 5))
        attachScreenshot(named: "unrecognized-app-link")
        addSpool.tap()
        XCTAssertTrue(app.staticTexts["addSpool.title"].waitForExistence(timeout: 8))
        XCTAssertFalse(app.navigationBars["Barcode Intake"].exists, "an app link is never remembered")
    }

    func testUnknownGtinScanOpensBarcodeIntake() {
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "4006381333931"])
        openScanAndScan()
        XCTAssertTrue(app.navigationBars["Barcode Intake"].waitForExistence(timeout: 8))
        XCTAssertTrue(app.navigationBars["Map Barcode"].waitForExistence(timeout: 8))
    }

    func testMissingSpoolLinkOffersManualAddSpool() {
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "printfarmer://spool/987654"])
        openScanAndScan()
        XCTAssertTrue(app.staticTexts["Spool Not Found"].waitForExistence(timeout: 8))
        let addSpool = app.buttons["scan.unrecognized.addSpool"]
        XCTAssertTrue(addSpool.waitForExistence(timeout: 5))
        addSpool.tap()
        XCTAssertTrue(app.staticTexts["addSpool.title"].waitForExistence(timeout: 8))
        XCTAssertFalse(app.navigationBars["Barcode Intake"].exists, "a spool link never enters GTIN intake")
    }

    private func chooseExistingFilament(material: String, vendor: String, name: String) {
        let materialPicker = app.buttons["mapBarcode.selectMaterial"]
        XCTAssertTrue(materialPicker.waitForExistence(timeout: 8))
        materialPicker.tap()
        app.buttons[material].firstMatch.tap()
        let vendorPicker = app.buttons["mapBarcode.selectVendor"]
        XCTAssertTrue(vendorPicker.isEnabled)
        vendorPicker.tap()
        app.buttons[vendor].firstMatch.tap()
        let filamentPicker = app.buttons["mapBarcode.selectFilament"]
        XCTAssertTrue(filamentPicker.isEnabled)
        filamentPicker.tap()
        app.buttons[name].firstMatch.tap()
        let add = app.buttons["mapBarcode.addSpool"]
        let list = app.collectionViews["mapBarcode.list"]
        for _ in 0..<3 where !add.isHittable { list.swipeUp() }
        XCTAssertTrue(add.waitForExistence(timeout: 5))
    }

    private func configureLiveIntakeIfRequested() async throws -> Bool {
        guard let rawURL = ProcessInfo.processInfo.environment["PRINTFARMER_ALIAS_API_URL"] else { return false }
        let url = try XCTUnwrap(URL(string: rawURL))
        _ = try XCTUnwrap(url.scheme == "http" && url.host == "127.0.0.1" ? url : nil,
                          "Live intake fixtures must use a loopback HTTP API")
        let token = try XCTUnwrap(ProcessInfo.processInfo.environment["PRINTFARMER_ALIAS_API_TOKEN"])
        var components = try XCTUnwrap(URLComponents(
            url: url.appendingPathComponent("api/spoolman/code-aliases/filament"),
            resolvingAgainstBaseURL: false
        ))
        components.queryItems = [URLQueryItem(name: "code", value: "X0022Z40I1")]
        var request = URLRequest(url: try XCTUnwrap(components.url))
        request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        let (data, response) = try await URLSession.shared.data(for: request)
        XCTAssertEqual(try XCTUnwrap(response as? HTTPURLResponse).statusCode, 200)
        struct LookupState: Decodable { let state: String }
        let lookup = try JSONDecoder().decode(LookupState.self, from: data)
        XCTAssertEqual(lookup.state, "NotRemembered",
                       "Reset the isolated fixture's X0022Z40I1 alias before EACH connected first-scan test")
        app.launchEnvironment["PRINTFARMER_UITEST_INTAKE_URL"] = rawURL
        app.launchEnvironment["PRINTFARMER_UITEST_INTAKE_TOKEN"] = token
        return true
    }
}

/// Barcode Intake's new-filament measurement feedback (#4289). Kept out of
/// ScanStationUITests: its long large-text flows run in their own shard-1 CI step with a
/// separate 1440-second budget; shard 2 is already near that limit.
final class BarcodeIntakeMeasurementUITests: ScanInteractionTestCase {
    /// #4289: the new-filament form explains an invalid weight on its own field, as Add
    /// Spool does, instead of silently omitting it from the created filament. Create is
    /// checked only at the transitions that matter: reaching it scrolls the list away.
    func testBarcodeIntakeInvalidWeightsExplainCorrectionAtStandardText() throws {
        let name = try openBarcodeIntakeCreateForm(contentSize: "UICTContentSizeCategoryL")
        let create = app.buttons["mapBarcode.create"]
        let total = weightField("Total weight in grams")
        let spool = weightField("Spool weight in grams")
        let diameter = weightField("Filament diameter in millimeters")
        try reveal(spool)
        try reveal(total)
        let totalGap = spool.frame.minY - total.frame.minY

        try replaceWeight(total, with: "0")
        attachScreenshot(named: "barcode-intake-invalid-total-standard")
        XCTAssertFalse(spool.label.contains(Self.spoolMessage), "Only the invalid field is explained.")
        try assertWeightExplained(total, next: spool, message: Self.totalMessage, validGap: totalGap, gate: nil)
        // Unparseable text is explained too, and tapping the disabled Create writes nothing;
        // the fixture's create fails visibly, so no error proves nothing was sent.
        try replaceWeight(total, with: "1.2.3")
        try assertWeightExplained(total, next: spool, message: Self.totalMessage, validGap: totalGap, gate: create)
        create.tap()
        XCTAssertFalse(app.staticTexts["mapBarcode.error"].waitForExistence(timeout: 2),
                       "An invalid weight must not attempt to create the filament.")
        try replaceWeight(total, with: "750")
        try assertWeightCleared(total, next: spool, message: Self.totalMessage, validGap: totalGap, gate: nil)
        attachScreenshot(named: "barcode-intake-restored-total-standard")

        try reveal(diameter)
        let spoolGap = diameter.frame.minY - spool.frame.minY
        try replaceWeight(spool, with: "")
        attachScreenshot(named: "barcode-intake-invalid-spool-standard")
        XCTAssertFalse(total.label.contains(Self.totalMessage), "Only the invalid field is explained.")
        try assertWeightExplained(spool, next: diameter, message: Self.spoolMessage, validGap: spoolGap, gate: nil)
        try replaceWeight(spool, with: "0")
        try assertWeightCleared(spool, next: diameter, message: Self.spoolMessage, validGap: spoolGap, gate: create)
        try reveal(total)
        XCTAssertEqual(total.value as? String, "750", "Correcting one weight must keep the other.")
        try reveal(name)
        XCTAssertEqual(name.value as? String, "Invalid weight check", "Invalid entry must keep the form.")
    }

    // The largest-size flow is split in two: on a loaded iPad runner one test covering all
    // four fields exceeded XCTest's 10-minute allowance and left no retry budget (#4289).

    /// At the largest size Total and Spool weight each explain their correction inline.
    func testBarcodeIntakeInvalidWeightsExplainCorrectionAtLargestText() throws {
        let name = try openBarcodeIntakeCreateForm(contentSize: "UICTContentSizeCategoryAccessibilityXXXL")
        let total = weightField("Total weight in grams")
        let spool = weightField("Spool weight in grams")
        let diameter = weightField("Filament diameter in millimeters")
        try reveal(spool)
        try reveal(total)
        let totalGap = spool.frame.minY - total.frame.minY
        try replaceWeight(total, with: "0")
        attachScreenshot(named: "barcode-intake-invalid-total-largest")
        try assertWeightExplained(total, next: spool, message: Self.totalMessage, validGap: totalGap, gate: nil)
        try replaceWeight(total, with: "750")
        try assertWeightCleared(total, next: spool, message: Self.totalMessage, validGap: totalGap, gate: nil)
        attachScreenshot(named: "barcode-intake-restored-total-largest")

        try reveal(diameter)
        let spoolGap = diameter.frame.minY - spool.frame.minY
        try replaceWeight(spool, with: "")
        attachScreenshot(named: "barcode-intake-invalid-spool-largest")
        try assertWeightExplained(spool, next: diameter, message: Self.spoolMessage, validGap: spoolGap, gate: nil)
        try replaceWeight(spool, with: "200")
        try assertWeightCleared(spool, next: diameter, message: Self.spoolMessage, validGap: spoolGap, gate: nil)
        try reveal(total)
        XCTAssertEqual(total.value as? String, "750", "Correcting one weight must keep the other.")
        try reveal(name)
        XCTAssertEqual(name.value as? String, "Invalid weight check", "Invalid entry must keep the form.")
    }

    /// At the largest size Diameter and Density, which used to clip and silently disable
    /// Create, explain their correction inline.
    func testBarcodeIntakeInvalidFilamentMeasurementsExplainCorrectionAtLargestText() throws {
        let name = try openBarcodeIntakeCreateForm(contentSize: "UICTContentSizeCategoryAccessibilityXXXL")
        let create = app.buttons["mapBarcode.create"]
        let diameter = weightField("Filament diameter in millimeters")
        let density = weightField("Filament density in grams per cubic centimeter")
        let diameterMessage = "Diameter must be greater than 0\u{00A0}mm."
        let densityMessage = "Density must be greater than 0\u{00A0}g/cm³."
        try reveal(diameter)
        try reveal(density)
        let diameterGap = density.frame.minY - diameter.frame.minY
        try replaceWeight(diameter, with: "0")
        try assertWeightExplained(diameter, next: density, message: diameterMessage, validGap: diameterGap, gate: nil)
        // Not the 1.75 mm default, so a reset to the default would be caught below.
        try replaceWeight(diameter, with: "2.85")
        try assertWeightCleared(diameter, next: density, message: diameterMessage, validGap: diameterGap, gate: nil)
        try requireGate(create)
        try reveal(density)
        let densityGap = create.frame.minY - density.frame.minY
        try replaceWeight(density, with: "")
        attachScreenshot(named: "barcode-intake-invalid-density-largest")
        try assertWeightExplained(density, next: create, message: densityMessage, validGap: densityGap, gate: create)
        try replaceWeight(density, with: "1.24")
        try assertWeightCleared(density, next: create, message: densityMessage, validGap: densityGap, gate: create)
        try reveal(diameter)
        XCTAssertEqual(diameter.value as? String, "2.85", "Correcting one measurement must keep the other.")
        try reveal(name)
        XCTAssertEqual(name.value as? String, "Invalid weight check", "Invalid entry must keep the form.")
    }

    /// Once the filament exists, Retry reuses it, so its entries are locked rather than
    /// left editable where a change would be ignored or could disable Retry.
    func testBarcodeIntakeRetryAfterCreatedFilamentKeepsEntriesLocked() throws {
        let name = try openBarcodeIntakeCreateForm(
            contentSize: "UICTContentSizeCategoryL", fault: "filament-create-then-alias-unreachable"
        )
        let create = app.buttons["mapBarcode.create"]
        try requireGate(create)
        XCTAssertTrue(create.isEnabled)
        create.tap()
        // The failure scrolls the sheet back to its explanation at the top.
        XCTAssertTrue(app.staticTexts["mapBarcode.error"].waitForExistence(timeout: 8),
                      "A definite remember failure is explained in the sheet.")
        try reveal(name)
        XCTAssertFalse(name.isEnabled, "The created filament's entries are locked.")
        attachScreenshot(named: "barcode-intake-locked-retry-standard")
        let total = weightField("Total weight in grams")
        try reveal(total)
        XCTAssertFalse(total.isEnabled, "The created filament's entries are locked.")
        try requireGate(create)
        XCTAssertEqual(create.label, "Retry adding spool", "The created filament is offered for Retry.")
        XCTAssertTrue(create.isEnabled, "Locked entries keep Retry available.")
        attachScreenshot(named: "barcode-intake-locked-retry-button-standard")
        create.tap()
        // The fixture fails a second filament creation, and any remember or spool request
        // for another filament, so this count proves Retry reused the created filament.
        XCTAssertTrue(app.staticTexts["Imported This Session (1)"].waitForExistence(timeout: 8),
                      "Retry reuses the created filament and adds one spool.")
    }

    private static let totalMessage = "Total weight must be greater than 0\u{00A0}g."
    private static let spoolMessage = "Spool weight must be 0\u{00A0}g or more."

    /// Opens Barcode Intake's new-filament form with a material and name entered.
    private func openBarcodeIntakeCreateForm(contentSize: String, fault: String? = nil) throws -> XCUIElement {
        XCUIDevice.shared.orientation = .portrait
        relaunchAppForTest(additionalArguments: [
            "--uitesting-scan-code", "X0022Z40I1",
            "-pf_theme_mode", "dark",
            "-UIPreferredContentSizeCategoryName", contentSize,
        ] + (fault.map { ["--uitesting-scan-intake-fault", $0] } ?? []))
        openScanAndScan()
        XCTAssertTrue(app.navigationBars["Remember Code"].waitForExistence(timeout: 8))
        let showCreate = app.buttons["mapBarcode.showCreate"]
        // Large text can leave the button below the loaded rows; wait for loading to finish.
        XCTAssertTrue(app.staticTexts["mapBarcode.code"].waitForExistence(timeout: 8))
        _ = showCreate.waitForExistence(timeout: 5)
        try requireField(showCreate)
        showCreate.tap()
        let materialField = app.textFields["mapBarcode.material"]
        if materialField.waitForExistence(timeout: 3) {
            try requireField(materialField)
            materialField.tap()
            materialField.typeText("PLA")
        } else {
            let materialPicker = app.buttons["mapBarcode.material"]
            try requireField(materialPicker)
            materialPicker.tap()
            try spoolTap(app.buttons["PLA"].firstMatch)
        }
        let name = app.textFields["Filament Name"]
        try requireField(name)
        name.tap()
        name.typeText("Invalid weight check\n")
        return name
    }
}

/// iOS 27 toolbar contrast and fit (#4218, #4224, catalog 05-scan). Kept out of
/// ScanStationUITests so the XCUI shard that runs Scan stays inside its budget.
@MainActor
final class ToolbarContrastUITests: ScanInteractionTestCase {
    /// Catalog 05-scan: the full native audit (as the catalog runs it) changes
    /// text size live; Scan's rows must not be left over the wrong fill.
    func testScanSheetPassesNativeContrastAuditAcrossTextSizeRoundTrip() throws {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
            "-pf_theme_mode", "dark", "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL",
            "-AppleLanguages", "(en)", "-AppleLocale", "en_US",
        ])
        XCUIDevice.shared.orientation = .portrait
        try spoolTap(app.buttons["navigation.scan"])
        try spoolRequire(app.buttons["scan.nfc"])
        var issues: [String] = []
        try app.performAccessibilityAudit(for: .all) { issue in
            if issue.auditType == .contrast {
                issues.append("\(issue.compactDescription): \(issue.element?.label ?? "unavailable")")
            }
            return true
        }
        XCTAssertEqual(issues, [])
    }

    /// #4218, #4224: at AX3 and AX5 the opaque bar actions and inline titles fit.
    func testOpaqueBarActionsFitAtAccessibilitySizes() throws {
        continueAfterFailure = true
        let base = app.launchArguments
        let sites: [(name: String, arguments: [String], open: String, bar: String, buttons: [String])] = [
            ("link-nfc-tag", [
                "--uitesting-add-spool-lifecycle", "--uitesting-sheet-lifecycle", "--uitesting-add-spool-unlinked-nfc"
            ], "scan.nfc", "Link NFC Tag", ["Cancel", "Create spool"]),
            ("map-barcode", ["--uitesting-scan-code", "4006381333931"], "scan.primary", "Map Barcode", ["Skip"]),
        ]
        for size in ["AccessibilityXL", "AccessibilityXXXL"] {
            for site in sites {
                app.launchArguments = base
                relaunchAppForTest(additionalArguments: [
                    "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
                    "-pf_theme_mode", "light",
                    "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategory\(size)",
                ] + site.arguments)
                XCUIDevice.shared.orientation = .portrait
                try spoolTap(app.buttons["navigation.scan"])
                // Accessibility sizes push later Scan rows below the fold.
                let entry = app.buttons[site.open]
                for _ in 0..<6 where !(entry.exists && entry.isHittable) {
                    app.swipeUp()
                }
                try spoolTap(entry)
                let bar = app.navigationBars[site.bar]
                try spoolRequire(bar)
                assertNavigationBarFits(
                    bar, title: site.bar, buttons: site.buttons, in: app, name: "\(site.name)-\(size)"
                )
                if site.name == "map-barcode" {
                    // Skip continues into Barcode Intake, whose title is now inline (#4224).
                    try spoolTap(bar.buttons["Skip"])
                    let intake = app.navigationBars["Barcode Intake"]
                    try spoolRequire(intake)
                    assertNavigationBarFits(
                        intake, title: "Barcode Intake", buttons: ["Done with barcode intake"], in: app,
                        name: "barcode-intake-\(size)"
                    )
                }
            }
        }
    }

    /// #4218: ordinary-size cancellation labels on the iOS 27 toolbar must
    /// clear 4.5:1 against their rendered background, with no native finding.
    func testScanResultAndIntakeDismissLabelsMeetContrastFloor() throws {
        // Report every site and appearance, not only the first failure.
        continueAfterFailure = true
        let base = app.launchArguments
        let sites: [(name: String, arguments: [String], bar: String, labels: [String])] = [
            ("scan-not-found-done", ["--uitesting-scan-code", "printfarmer://spool/987654"], "Not Found", ["Done"]),
            ("scan-unrecognized-done", [
                "--uitesting-scan-code", "printfarmer://printer/00000000-0000-0000-0000-000000000001/ready"
            ], "Unrecognized", ["Done"]),
            ("map-barcode-skip", ["--uitesting-scan-code", "4006381333931"], "Map Barcode", ["Skip"]),
            ("remember-code-skip", ["--uitesting-scan-code", "X0022Z40I1"], "Remember Code", ["Skip"]),
            ("link-nfc-tag-cancel", [
                "--uitesting-add-spool-lifecycle", "--uitesting-sheet-lifecycle", "--uitesting-add-spool-unlinked-nfc"
            ], "Link NFC Tag", ["Cancel", "Create spool"]),
        ]
        for site in sites {
            for appearance in ["dark", "light"] {
                app.launchArguments = base
                // Remember Code needs the demo intake service, which the
                // App Store screenshot fixture replaces.
                let fixture = site.bar == "Remember Code"
                    ? [] : ["--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots"]
                relaunchAppForTest(additionalArguments: fixture + [
                    "-pf_theme_mode", appearance,
                    "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL",
                ] + site.arguments)
                XCUIDevice.shared.orientation = .portrait
                try spoolTap(app.buttons["navigation.scan"])
                try spoolTap(app.buttons[site.bar == "Link NFC Tag" ? "scan.nfc" : "scan.primary"])
                for label in site.labels {
                    let button = app.navigationBars[site.bar].buttons[label]
                    try spoolRequire(button)
                    let name = site.labels.count == 1 ? site.name : "\(site.name)-\(label.lowercased().replacingOccurrences(of: " ", with: "-"))"
                    // Inset past the control's rim and shadow, as #4215 does.
                    let result = try measureRenderedTextContrast(
                        of: button, in: app, inset: 6, name: "\(name)-\(appearance)"
                    )
                    XCTAssertGreaterThanOrEqual(result.ratio, 4.5, "\(name) in \(appearance) mode")
                    XCTAssertFalse(
                        result.auditIssues.contains { $0.contains(": \(label) ") },
                        "\(name) in \(appearance) mode: \(result.auditIssues)"
                    )
                }
            }
        }
    }
}
