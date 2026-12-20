import XCTest

/// ContentUnavailableView fits itself to the height it is offered. In a bounded
/// container it drops its image at the largest sizes, which the Dynamic Type
/// audit reports as "partially unsupported" for its title, description and
/// actions (catalog scenario 39). Each state must pass the audit at the default
/// size. The demo services serve the empty and failed states through
/// `--uitesting-unavailable-content`.
@MainActor
final class ContentUnavailableDynamicTypeUITests: PrintFarmerUITestCase {
    override var waitsForNavigationReadiness: Bool { true }

    func testScannerUnavailableSupportsDynamicType() throws {
        openPrinterSpoolPicker()
        let pla = app.buttons["spoolPicker.material.PLA"]
        XCTAssertTrue(pla.waitForExistence(timeout: 10), "The spool picker must offer PLA")
        pla.tap()
        let scanQR = app.buttons["Scan QR code"]
        XCTAssertTrue(scanQR.waitForExistence(timeout: 10), "The spool list must offer QR scanning")
        scanQR.tap()
        XCTAssertTrue(app.staticTexts["Scanner Unavailable"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.staticTexts["This device does not support barcode scanning."].exists)

        try assertSupportsDynamicType("The scanner-unavailable state")
    }

    func testNoMatchingSpoolsSupportsDynamicType() throws {
        let filament = shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8)
        XCTAssertTrue(filament.exists, "Filament must be reachable")
        filament.tap()
        let loaded = app.buttons["inventory.filter.loaded"]
        XCTAssertTrue(loaded.waitForExistence(timeout: 8), "Inventory must offer the Loaded filter")
        loaded.tap()
        let more = app.buttons["inventory.filter.more"]
        XCTAssertTrue(more.waitForExistence(timeout: 5), "Inventory must offer more filters")
        more.tap()
        // No TPU spool is loaded in the demo inventory.
        let tpu = app.buttons["inventory.filter.material.TPU"]
        XCTAssertTrue(tpu.waitForExistence(timeout: 5), "More must offer the TPU filter")
        tpu.tap()
        XCTAssertTrue(app.staticTexts["No Matching Spools"].waitForExistence(timeout: 8))
        XCTAssertTrue(app.buttons["Reset"].exists)

        try assertSupportsDynamicType("The no-matching-spools state")
    }

    func testPickerNoMatchingSpoolsSupportsDynamicType() throws {
        openPrinterSpoolPicker()
        let pla = app.buttons["spoolPicker.material.PLA"]
        XCTAssertTrue(pla.waitForExistence(timeout: 10), "The spool picker must offer PLA")
        pla.tap()
        // The picker never lists empty spools, so the Empty filter matches none.
        let empty = app.buttons["Empty"].firstMatch
        XCTAssertTrue(empty.waitForExistence(timeout: 8), "The spool list must offer the Empty filter")
        empty.tap()
        XCTAssertTrue(app.staticTexts["No Matching Spools"].waitForExistence(timeout: 8))
        XCTAssertTrue(app.buttons["Clear Filters"].exists)

        try assertSupportsDynamicType("The picker no-matching-spools state")
    }

    func testPickerNoSpoolsSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: [unavailableContentArgument, "spools-empty"])
        openPrinterSpoolPicker()
        let pla = app.buttons["spoolPicker.material.PLA"]
        XCTAssertTrue(pla.waitForExistence(timeout: 10), "The spool picker must offer PLA")
        pla.tap()
        XCTAssertTrue(app.staticTexts["No Spools"].waitForExistence(timeout: 8))

        try assertSupportsDynamicType("The picker no-spools state")
    }

    func testPickerSpoolErrorSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: [unavailableContentArgument, "spools-fail"])
        openPrinterSpoolPicker()
        let pla = app.buttons["spoolPicker.material.PLA"]
        XCTAssertTrue(pla.waitForExistence(timeout: 10), "The spool picker must offer PLA")
        pla.tap()
        assertErrorState()

        try assertSupportsDynamicType("The picker spool error state")
    }

    func testUnrecognizedCodeSupportsDynamicType() throws {
        // Hyphens make the code neither a spool ID nor a rememberable code.
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "12-34-56"])
        scanStubbedCode()
        XCTAssertTrue(app.staticTexts["Unrecognized Code"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.buttons["scan.unrecognized.addSpool"].exists)

        try assertSupportsDynamicType("The unrecognized-code sheet")
    }

    func testRememberCodeSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "X0022Z40I1"])
        scanStubbedCode()
        XCTAssertTrue(app.buttons["mapBarcode.selectMaterial"].waitForExistence(timeout: 10))
        try assertSupportsDynamicType("Remember Code")
    }

    func testFarmErrorSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: [unavailableContentArgument, "printers-fail"])
        openTab("tab.farm")
        assertErrorState()

        try assertSupportsDynamicType("The Farm error state")
    }

    func testNoCachedFleetSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-cold-offline-shell", unavailableContentArgument, "fleet-absent",
        ])
        openTab("tab.farm")
        XCTAssertTrue(app.staticTexts["No Cached Fleet"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.buttons["Retry"].exists)

        try assertSupportsDynamicType("The no-cached-fleet state")
    }

    func testJobDetailErrorSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: [unavailableContentArgument, "job-detail-fail"])
        openTab("tab.queue")
        let job = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH %@", "job.row.")).firstMatch
        XCTAssertTrue(job.waitForExistence(timeout: 10), "The Queue must list a job")
        job.tap()
        assertErrorState()

        try assertSupportsDynamicType("The job detail error state")
    }
}

/// Every empty state the demo services can serve at once.
@MainActor
final class EmptyContentDynamicTypeUITests: PrintFarmerUITestCase {
    override var waitsForNavigationReadiness: Bool { true }
    override var additionalLaunchArguments: [String] {
        [
            unavailableContentArgument, "jobs-empty,notifications-empty,spools-empty,materials-empty,filaments-empty",
            // An Amazon FNSKU is rememberable, so it opens Remember Code.
            "--uitesting-scan-code", "X0022Z40I1",
        ]
    }

    func testQueueEmptySupportsDynamicType() throws {
        openTab("tab.queue")
        XCTAssertTrue(app.staticTexts["No Print Jobs"].waitForExistence(timeout: 10))

        try assertSupportsDynamicType("The empty Queue")
    }

    func testNotificationsEmptySupportsDynamicType() throws {
        openNotifications()
        XCTAssertTrue(app.staticTexts["No Notifications"].waitForExistence(timeout: 10))

        try assertSupportsDynamicType("The empty notifications list")
    }

    func testInventoryEmptySupportsDynamicType() throws {
        openTab("tab.filament")
        XCTAssertTrue(app.staticTexts["No Spools"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.buttons["Add Spool"].exists)

        try assertSupportsDynamicType("The empty inventory")
    }

    func testPickerNoMaterialsSupportsDynamicType() throws {
        openPrinterSpoolPicker()
        XCTAssertTrue(app.staticTexts["No Materials"].waitForExistence(timeout: 10))

        try assertSupportsDynamicType("The picker no-materials state")
    }

    func testRememberCodeNoFilamentsSupportsDynamicType() throws {
        scanStubbedCode()
        XCTAssertTrue(app.staticTexts["No Filaments"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.buttons["mapBarcode.showCreate"].exists)

        try assertSupportsDynamicType("The Remember Code sheet without filaments")
    }
}

/// Every failed load the demo services can serve at once, with a message that
/// wraps over several lines.
@MainActor
final class FailedContentDynamicTypeUITests: PrintFarmerUITestCase {
    override var waitsForNavigationReadiness: Bool { true }
    override var additionalLaunchArguments: [String] {
        [unavailableContentArgument, "jobs-fail,notifications-fail,spools-fail,materials-fail"]
    }

    func testQueueErrorSupportsDynamicType() throws {
        openTab("tab.queue")
        assertErrorState()

        try assertSupportsDynamicType("The Queue error state")
    }

    func testNotificationsErrorSupportsDynamicType() throws {
        openNotifications()
        assertErrorState()

        try assertSupportsDynamicType("The notifications error state")
    }

    func testInventoryErrorSupportsDynamicType() throws {
        openTab("tab.filament")
        assertErrorState()

        try assertSupportsDynamicType("The inventory error state")
    }

    func testPickerMaterialErrorSupportsDynamicType() throws {
        openPrinterSpoolPicker()
        assertErrorState()

        try assertSupportsDynamicType("The picker material error state")
    }
}

private let unavailableContentArgument = "--uitesting-unavailable-content"
private let printerID = "10000000-0001-0000-0000-000000000001"
private let longErrorMessage = "The server took too long to respond, so PrintFarmer couldn't load this data. "
    + "Check that the server is running and reachable from this device, then try again."

@MainActor
private extension PrintFarmerUITestCase {
    func openTab(_ identifier: String) {
        let tab = shellDestinationButton(tabIdentifier: identifier, timeout: 8)
        XCTAssertTrue(tab.exists, "\(identifier) must be reachable")
        tab.tap()
    }

    func openNotifications() {
        let account = app.buttons["navigation.account"].firstMatch
        XCTAssertTrue(account.waitForExistence(timeout: 10), "Account must be reachable")
        account.tap()
        let notifications = app.buttons["account.destination.notifications"]
        XCTAssertTrue(notifications.waitForExistence(timeout: 8), "Account must offer Notifications")
        notifications.tap()
    }

    func scanStubbedCode() {
        let scan = app.buttons["navigation.scan"]
        XCTAssertTrue(scan.waitForExistence(timeout: 8), "Scan must be reachable")
        scan.tap()
        let primary = app.buttons["scan.primary"]
        XCTAssertTrue(primary.waitForExistence(timeout: 8), "Scan must offer its primary action")
        primary.tap()
    }

    /// Opens the spool picker from the first printer's Filament panel.
    func openPrinterSpoolPicker() {
        openTab("tab.farm")
        let card = app.buttons["farm-card-\(printerID)"]
        XCTAssertTrue(card.waitForExistence(timeout: 8), "Farm must show the printer card")
        card.tap()
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8), "Printer detail must show its panel selector")
        selector.buttons["Filament"].tap()
        let scroll = app.scrollViews["printer.detail.panel.filament"]
        XCTAssertTrue(scroll.waitForExistence(timeout: 8), "The Filament panel must render")
        let change = app.buttons.matching(NSPredicate(format: "identifier CONTAINS %@", "/printer/change")).firstMatch
        let scan = app.buttons["navigation.scan"]
        // The opaque Scan footer is not part of isHittable; keep the tap above it.
        func changeIsTappable() -> Bool {
            change.isHittable && (!scan.exists || change.frame.midY < scan.frame.minY - 8)
        }
        for _ in 0..<40 where !changeIsTappable() {
            let start = scroll.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.7))
            let end = scroll.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.6))
            start.press(forDuration: 0.05, thenDragTo: end, withVelocity: .slow, thenHoldForDuration: 0.1)
        }
        XCTAssertTrue(changeIsTappable(), "The spool change action must be tappable")
        change.tap()
    }

    func assertErrorState() {
        XCTAssertTrue(app.staticTexts["Error"].waitForExistence(timeout: 10), "The error state must render")
        let message = app.staticTexts.matching(NSPredicate(format: "label == %@", longErrorMessage)).firstMatch
        XCTAssertTrue(message.exists, "The error state must show the full server message")
    }

    func assertSupportsDynamicType(_ state: String) throws {
        var issues: [String] = []
        try app.performAccessibilityAudit(for: .dynamicType) { issue in
            let element = issue.element?.debugDescription.split(separator: "\n").first.map(String.init)
            issues.append("\(issue.compactDescription): \(element ?? "unknown element")")
            return true
        }
        XCTAssertEqual(issues, [], "\(state) must support Dynamic Type")
    }
}
