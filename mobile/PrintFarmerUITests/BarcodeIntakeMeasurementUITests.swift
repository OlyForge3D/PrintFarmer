import XCTest

/// Barcode Intake's new-filament measurement feedback (#4289). Kept out of
/// ScanStationUITests: its long large-text flows run in their own shard-1 CI step with a
/// separate 1440-second budget; shard 2 is already near that limit.
final class BarcodeIntakeMeasurementUITests: ScanInteractionTestCase {
    /// #4317: on a loaded runner one visibility evaluation outlasted the 5-second budget and
    /// XCTWaiter failed before reading any geometry. The evaluation running at the deadline
    /// must decide the result, and a correction that stays hidden must still fail.
    func testCorrectionVisibilityPollFinishesEvaluationAtDeadline() {
        var evaluations = 0
        XCTAssertTrue(Self.poll(budget: 0.1) {
            evaluations += 1
            Thread.sleep(forTimeInterval: 0.3)
            return true
        })
        XCTAssertEqual(evaluations, 1)
        evaluations = 0
        XCTAssertFalse(Self.poll(budget: 0.1) {
            evaluations += 1
            return false
        })
        XCTAssertGreaterThan(evaluations, 0)
    }

    /// #4289: the new-filament form explains an invalid weight on its own field, as Add
    /// Spool does, instead of silently omitting it from the created filament. Create is
    /// checked only at the transitions that matter: reaching it scrolls the list away.
    func testBarcodeIntakeInvalidWeightsExplainCorrectionAtStandardText() throws {
        let name = try openBarcodeIntakeCreateForm(contentSize: "UICTContentSizeCategoryL")
        let create = app.buttons["mapBarcode.create"]
        let total = measurementField("Total weight in grams")
        let spool = measurementField("Spool weight in grams")
        let diameter = measurementField("Filament diameter in millimeters")
        try reveal(spool)
        try reveal(total)
        let totalGap = spool.frame.minY - total.frame.minY

        try replaceMeasurement(total, with: "0")
        attachScreenshot(named: "barcode-intake-invalid-total-standard")
        XCTAssertFalse(spool.label.contains(Self.spoolMessage), "Only the invalid field is explained.")
        try assertMeasurementExplained(total, next: spool, message: Self.totalMessage, validGap: totalGap, gate: nil)
        // Unparseable text is explained too, and tapping the disabled Create writes nothing;
        // the fixture's create fails visibly, so no error proves nothing was sent.
        try replaceMeasurement(total, with: "1.2.3")
        try assertMeasurementExplained(total, next: spool, message: Self.totalMessage, validGap: totalGap, gate: create)
        create.tap()
        XCTAssertFalse(app.staticTexts["mapBarcode.error"].waitForExistence(timeout: 2),
                       "An invalid weight must not attempt to create the filament.")
        try replaceMeasurement(total, with: "750")
        try assertMeasurementCleared(total, next: spool, message: Self.totalMessage, validGap: totalGap, gate: nil)
        attachScreenshot(named: "barcode-intake-restored-total-standard")

        try reveal(diameter)
        let spoolGap = diameter.frame.minY - spool.frame.minY
        try replaceMeasurement(spool, with: "")
        attachScreenshot(named: "barcode-intake-invalid-spool-standard")
        XCTAssertFalse(total.label.contains(Self.totalMessage), "Only the invalid field is explained.")
        try assertMeasurementExplained(spool, next: diameter, message: Self.spoolMessage, validGap: spoolGap, gate: nil)
        try replaceMeasurement(spool, with: "0")
        try assertMeasurementCleared(spool, next: diameter, message: Self.spoolMessage, validGap: spoolGap, gate: create)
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
        let total = measurementField("Total weight in grams")
        let spool = measurementField("Spool weight in grams")
        let diameter = measurementField("Filament diameter in millimeters")
        try reveal(spool)
        try reveal(total)
        let totalGap = spool.frame.minY - total.frame.minY
        try replaceMeasurement(total, with: "0")
        attachScreenshot(named: "barcode-intake-invalid-total-largest")
        try assertMeasurementExplained(total, next: spool, message: Self.totalMessage, validGap: totalGap, gate: nil)
        try replaceMeasurement(total, with: "750")
        try assertMeasurementCleared(total, next: spool, message: Self.totalMessage, validGap: totalGap, gate: nil)
        attachScreenshot(named: "barcode-intake-restored-total-largest")

        try reveal(diameter)
        let spoolGap = diameter.frame.minY - spool.frame.minY
        try replaceMeasurement(spool, with: "")
        attachScreenshot(named: "barcode-intake-invalid-spool-largest")
        try assertMeasurementExplained(spool, next: diameter, message: Self.spoolMessage, validGap: spoolGap, gate: nil)
        try replaceMeasurement(spool, with: "200")
        try assertMeasurementCleared(spool, next: diameter, message: Self.spoolMessage, validGap: spoolGap, gate: nil)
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
        let diameter = measurementField("Filament diameter in millimeters")
        let density = measurementField("Filament density in grams per cubic centimeter")
        let diameterMessage = "Diameter must be greater than 0\u{00A0}mm."
        let densityMessage = "Density must be greater than 0\u{00A0}g/cm³."
        try reveal(diameter)
        try reveal(density)
        let diameterGap = density.frame.minY - diameter.frame.minY
        try replaceMeasurement(diameter, with: "0")
        try assertMeasurementExplained(diameter, next: density, message: diameterMessage, validGap: diameterGap, gate: nil)
        // Not the 1.75 mm default, so a reset to the default would be caught below.
        try replaceMeasurement(diameter, with: "2.85")
        try assertMeasurementCleared(diameter, next: density, message: diameterMessage, validGap: diameterGap, gate: nil)
        try requireGate(create)
        try reveal(density)
        let densityGap = create.frame.minY - density.frame.minY
        placeAtVisibleBottom(density)
        try replaceMeasurement(density, with: "")
        attachScreenshot(named: "barcode-intake-invalid-density-largest")
        try assertMeasurementExplained(density, next: create, message: densityMessage, validGap: densityGap, gate: create)
        try replaceMeasurement(density, with: "1.24")
        try assertMeasurementCleared(density, next: create, message: densityMessage, validGap: densityGap, gate: create)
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
        // A locked value keeps primary text, so the lock is explained rather than shown
        // only as dimming that reads like placeholder text.
        let notice = app.descendants(matching: .any)["mapBarcode.lockedNotice"].firstMatch
        try reveal(notice)
        XCTAssertTrue(notice.label.contains("locked so Retry adds a spool"), "Locked entries are explained.")
        attachScreenshot(named: "barcode-intake-locked-retry-standard")
        let total = measurementField("Total weight in grams")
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
