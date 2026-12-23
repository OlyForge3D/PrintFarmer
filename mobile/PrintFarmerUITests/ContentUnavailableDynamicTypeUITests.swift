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
        XCTAssertTrue(app.navigationBars["Unrecognized"].buttons["Done"].exists, "Done stays in the toolbar")
        XCTAssertFalse(app.buttons["scan.unrecognized.done"].exists, "The footer Done is for accessibility sizes")

        try assertSupportsDynamicType("The unrecognized-code sheet")
    }

    /// At accessibility sizes Done leaves the toolbar, so the footer Done is
    /// the only button out of an unrecognized code.
    func testUnrecognizedCodeDoneDismissesAtLargestText() {
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "12-34-56", contentSize, largestText])
        scanStubbedCode()
        let title = app.staticTexts["Unrecognized Code"]
        XCTAssertTrue(title.waitForExistence(timeout: 10))
        tapSoleInlineAction("scan.unrecognized.done", replacing: "Done", in: app.navigationBars["Unrecognized"])
        XCTAssertTrue(title.waitForNonExistence(timeout: 5), "Done must dismiss the unrecognized code")
        XCTAssertTrue(app.buttons["scan.primary"].waitForExistence(timeout: 5), "Done must return to Scan")
    }

    /// At accessibility sizes both actions are whole on the first screen,
    /// before any scroll: Add Spool comes before the explanation, and Done
    /// stays pinned in the footer while the explanation scrolls under it.
    /// Swipe-down still dismisses the sheet.
    func testUnrecognizedCodeActionsNeedNoScrollAtLargestText() {
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "12-34-56", contentSize, largestText])
        scanStubbedCode()
        let title = app.staticTexts["Unrecognized Code"]
        XCTAssertTrue(title.waitForExistence(timeout: 10))
        let addSpool = app.buttons["scan.unrecognized.addSpool"]
        let done = app.buttons["scan.unrecognized.done"]
        let explanation = app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH %@", "\"12-34-56\"")).firstMatch
        XCTAssertTrue(explanation.waitForExistence(timeout: 5), "The explanation must render")
        let screen = app.windows.firstMatch.frame
        let sheet = app.navigationBars["Unrecognized"].frame
        for action in [addSpool, done] {
            XCTAssertTrue(action.waitForExistence(timeout: 5), "\(action.identifier) must exist")
            XCTAssertTrue(action.isHittable, "\(action.identifier) must be hittable before any scroll")
            XCTAssertTrue(screen.contains(action.frame), "\(action.identifier) must be whole on the first screen")
            // Only the content padding separates a full-width action from the sheet's edges.
            XCTAssertGreaterThanOrEqual(action.frame.width, sheet.width - 48,
                                        "\(action.identifier) must span the sheet (sheet \(sheet.width) pt)")
        }
        XCTAssertEqual(addSpool.frame.width, done.frame.width, accuracy: 1, "Add Spool and Done must share one width")
        XCTAssertLessThanOrEqual(title.frame.maxY, addSpool.frame.minY, "Add Spool must follow the title")
        XCTAssertLessThanOrEqual(addSpool.frame.maxY, explanation.frame.minY, "Add Spool must precede the explanation")
        XCTAssertLessThanOrEqual(addSpool.frame.maxY, done.frame.minY, "The footer must not cover Add Spool")
        XCTAssertGreaterThan(explanation.frame.maxY, done.frame.minY,
                             "The explanation must overflow under the footer, or the scroll below proves nothing")
        let pinned = done.frame
        let explanationTop = explanation.frame.minY
        app.swipeUp()
        XCTAssertLessThan(explanation.frame.minY, explanationTop - 20, "The explanation must scroll")
        XCTAssertEqual(done.frame, pinned, "Done must stay pinned while the explanation scrolls")
        XCTAssertTrue(done.isHittable, "Done must stay hittable after a scroll")
        let grab = app.navigationBars["Unrecognized"].coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
        grab.press(forDuration: 0.05, thenDragTo: grab.withOffset(CGVector(dx: 0, dy: screen.height * 0.6)),
                   withVelocity: .fast, thenHoldForDuration: 0)
        XCTAssertTrue(title.waitForNonExistence(timeout: 5), "Swipe-down must still dismiss the sheet")
    }

    func testRememberCodeSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "X0022Z40I1"])
        scanStubbedCode()
        XCTAssertTrue(app.buttons["mapBarcode.selectMaterial"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.navigationBars["Remember Code"].buttons["Skip"].exists, "Skip stays in the toolbar")
        XCTAssertFalse(app.buttons["mapBarcode.skip"].exists, "The inline Skip is for accessibility sizes")
        assertRememberCodePickersNamed()
        try assertSupportsDynamicType("Remember Code")
        assertRememberCodePickersFollowSelection()
    }

    /// The pickers' visible labels are DynamicTypeText views, which SwiftUI
    /// cannot read as their names, so each picker is named explicitly.
    func testRememberCodePickersKeepNamesAtLargestText() {
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "X0022Z40I1", contentSize, largestText])
        scanStubbedCode()
        XCTAssertTrue(app.staticTexts["mapBarcode.code"].waitForExistence(timeout: 10))
        assertRememberCodePickersNamed()
    }

    /// At accessibility sizes Skip leaves the toolbar, so the inline Skip is
    /// the only way out of Remember Code.
    func testRememberCodeSkipDismissesAtLargestText() {
        relaunchAppForTest(additionalArguments: ["--uitesting-scan-code", "X0022Z40I1", contentSize, largestText])
        scanStubbedCode()
        let code = app.staticTexts["mapBarcode.code"]
        XCTAssertTrue(code.waitForExistence(timeout: 10))
        tapSoleInlineAction("mapBarcode.skip", replacing: "Skip", in: app.navigationBars["Remember Code"])
        XCTAssertTrue(code.waitForNonExistence(timeout: 5), "Skip must dismiss Remember Code")
        XCTAssertTrue(app.navigationBars["Barcode Intake"].waitForExistence(timeout: 5), "Skip must return to intake")
    }

    func testFarmErrorSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: [unavailableContentArgument, "printers-fail"])
        openTab("tab.farm")
        assertErrorState()

        try assertSupportsDynamicType("The Farm error state")
    }

    /// A live Farm with no printers whose refresh fails shows its error in
    /// PrinterListView rather than the Dashboard's own error state.
    func testLiveFarmRefreshErrorSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: [unavailableContentArgument, "printers-refresh-fail"])
        failLiveFarmRefresh()

        try assertSupportsDynamicType("The live Farm refresh error")
    }

    func testLiveFarmRefreshErrorKeepsRetryReachableAtLargestText() {
        relaunchAppForTest(additionalArguments: [
            unavailableContentArgument, "printers-refresh-fail", contentSize, largestText,
        ])
        failLiveFarmRefresh()
        let retry = app.buttons["Retry"]
        let scan = app.buttons["navigation.scan"]
        // The opaque Scan footer is not part of isHittable; Retry must clear it.
        func reachable() -> Bool {
            retry.isHittable && (!scan.exists || retry.frame.maxY <= scan.frame.minY)
        }
        for _ in 0..<6 where !reachable() { app.swipeUp() }
        XCTAssertTrue(reachable(), "Retry must be reachable above the Scan footer: \(retry.frame)")
    }

    func testNoCachedFleetSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-cold-offline-shell", unavailableContentArgument, "fleet-absent",
        ])
        openTab("tab.farm")
        XCTAssertTrue(app.staticTexts["No Cached Fleet"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.buttons["Retry"].exists)
        XCTAssertTrue(identified("farm-absent-state").exists, "The absent fleet must keep its identifier")

        try assertSupportsDynamicType("The no-cached-fleet state")
    }

    /// EmptyStateView hosts its content in a scroll view, so both Farm empty
    /// states that use it pass the audit and keep their identifiers.
    func testNoPrintersSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: [unavailableContentArgument, "printers-empty"])
        openTab("tab.farm")
        XCTAssertTrue(app.staticTexts["No Printers"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.staticTexts["No printers are registered yet."].exists)

        try assertSupportsDynamicType("The empty Farm")
    }

    func testCachedEmptyFleetSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-cold-offline-shell", unavailableContentArgument, "fleet-empty",
        ])
        openTab("tab.farm")
        XCTAssertTrue(app.staticTexts["No Printers"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.staticTexts["The last saved snapshot for this server had no printers."].exists)
        XCTAssertTrue(identified("farm-cached-empty-state").exists, "The cached empty fleet must keep its identifier")

        try assertSupportsDynamicType("The cached empty Farm")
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

    /// A printer link with nothing cached shows PrinterDetailView's own error.
    func testPrinterDetailErrorSupportsDynamicType() throws {
        relaunchAppForTest(additionalArguments: [unavailableContentArgument, "printer-detail-fail"])
        openTab("tab.farm")
        XCTAssertTrue(app.staticTexts["No Printers"].waitForExistence(timeout: 10), "Nothing may be cached for the printer")
        XCUIDevice.shared.system.open(try XCTUnwrap(URL(string: "printfarmer://printer/10000000-0001-0000-0000-000000000001")))
        let open = XCUIApplication(bundleIdentifier: "com.apple.springboard").alerts.buttons["Open"]
        if open.waitForExistence(timeout: 2) { open.tap() }
        assertErrorState()

        try assertSupportsDynamicType("The printer detail error state")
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
private let contentSize = "-UIPreferredContentSizeCategoryName"
private let largestText = "UICTContentSizeCategoryAccessibilityXXXL"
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

    /// Asserts `title` has left the toolbar and exactly one inline control
    /// `identifier` replaces it, then scrolls that control into view and taps it.
    func tapSoleInlineAction(_ identifier: String, replacing title: String, in bar: XCUIElement) {
        XCTAssertTrue(bar.waitForExistence(timeout: 5), "The screen must keep its navigation bar")
        XCTAssertFalse(bar.buttons[title].exists, "\(title) must leave the toolbar at accessibility sizes")
        let controls = app.buttons.matching(identifier: identifier)
        XCTAssertTrue(controls.firstMatch.waitForExistence(timeout: 5), "\(identifier) must exist")
        XCTAssertEqual(controls.count, 1, "Exactly one \(identifier) must replace the toolbar \(title)")
        let action = controls.firstMatch
        for _ in 0..<6 where !action.isHittable { app.swipeUp() }
        XCTAssertTrue(action.isHittable, "\(identifier) must be hittable")
        XCTAssertEqual(action.label, title)
        action.tap()
    }

    func identified(_ identifier: String) -> XCUIElement {
        app.descendants(matching: .any).matching(identifier: identifier).firstMatch
    }

    /// Opens the live, empty Farm, then sends the app to the background and
    /// back, so its foreground refresh fails (`printers-refresh-fail`).
    func failLiveFarmRefresh() {
        openTab("tab.farm")
        XCTAssertTrue(app.staticTexts["No Printers"].waitForExistence(timeout: 10), "The live Farm starts empty")
        XCUIDevice.shared.press(.home)
        app.activateForPrintFarmerUITest()
        assertErrorState()
    }

    /// Each Remember Code picker is named for its field and reads its
    /// selection, scrolling to it at accessibility sizes.
    func assertRememberCodePickersNamed() {
        for (identifier, name) in [("selectMaterial", "Material"), ("selectVendor", "Vendor"), ("selectFilament", "Filament name")] {
            let picker = app.buttons["mapBarcode.\(identifier)"]
            for _ in 0..<6 where !picker.exists { app.swipeUp() }
            XCTAssertTrue(picker.exists, "The \(name) picker must be reachable")
            XCTAssertEqual(picker.label, name, "The \(name) picker must be named for its field")
            XCTAssertEqual(picker.value as? String, "Select…", "The \(name) picker must read its selection")
        }
    }

    /// Each picker reads its new selection, as a system-labelled picker would.
    func assertRememberCodePickersFollowSelection() {
        for (identifier, choice) in [("selectMaterial", "PLA"), ("selectVendor", "Prusa Research"), ("selectFilament", "Prusament PLA (#1)")] {
            let picker = app.buttons["mapBarcode.\(identifier)"]
            picker.tap()
            app.buttons[choice].firstMatch.tap()
            XCTAssertEqual(picker.value as? String, choice, "The \(identifier) picker must read its new selection")
        }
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
