import XCTest
import UIKit
import notify

@MainActor
final class OperatorShellUITests: QueueUITestBase {
    override var waitsForNavigationReadiness: Bool { true }

    override func setUp() {
        MainActor.assumeIsolated {
            if UIDevice.current.userInterfaceIdiom == .phone {
                XCUIDevice.shared.orientation = .portrait
            }
        }
        super.setUp()
    }

    override func tearDown() {
        // XCTest can interrupt a failing assertion without unwinding defer.
        MainActor.assumeIsolated {
            if UIDevice.current.userInterfaceIdiom == .phone {
                XCUIDevice.shared.orientation = .portrait
            }
        }
        super.tearDown()
    }

    func testAppLaunchesOnFarmWithExactlyThreeDestinations() {
        let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8)
        XCTAssertTrue(farm.exists)
        XCTAssertTrue(farm.isSelected)
        for id in ["tab.farm", "tab.queue", "tab.filament"] {
            XCTAssertTrue(shellDestinationButton(tabIdentifier: id, timeout: 8).exists)
        }
        if UIDevice.current.userInterfaceIdiom == .pad {
            XCTAssertFalse(app.descendants(matching: .any)["navigation.tabBar"].exists)
            for id in ["farm", "queue", "filament"] {
                XCTAssertTrue(app.buttons["sidebar.\(id)"].exists)
            }
        } else {
            XCTAssertTrue(app.descendants(matching: .any)["navigation.tabBar"].exists)
            XCTAssertEqual(
                app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH %@", "tab.")).count,
                3
            )
        }
        for retired in ["attention", "tasks", "inventory", "oversight", "overview", "fleet", "jobs", "upkeep", "reports"] {
            XCTAssertFalse(compactTabExists(tabIdentifier: "tab.\(retired)"))
            XCTAssertFalse(app.buttons["sidebar.\(retired)"].exists)
        }
        XCTAssertFalse(app.segmentedControls["navigation.modeControl"].exists)
    }

    func testScanAndAccountAreAvailableOnEveryRoot() {
        for id in ["tab.farm", "tab.queue", "tab.filament"] {
            let destination = shellDestinationButton(tabIdentifier: id, timeout: 8)
            XCTAssertTrue(destination.exists)
            destination.tap()
            let scan = app.buttons["navigation.scan"]
            XCTAssertTrue(scan.waitForExistence(timeout: 8))
            XCTAssertGreaterThanOrEqual(scan.frame.height, 44)
            XCTAssertTrue(app.buttons["navigation.account"].waitForExistence(timeout: 8))
            XCTAssertEqual(app.buttons.matching(identifier: "navigation.account").count, 1)
            XCTAssertFalse(app.buttons["navigation.serverSwitcher"].exists)
        }
    }

    func testQueueAndInventoryRowsClearScanFooter() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL"
        ])
        if UIDevice.current.userInterfaceIdiom == .phone {
            XCTAssertGreaterThan(app.frame.height, app.frame.width)
        }
        let scan = app.buttons["navigation.scan"]
        shellDestinationButton(tabIdentifier: "tab.queue", timeout: 8).tap()
        let job = app.buttons["job.row.32590000-0000-0000-0000-000000000106"]
        XCTAssertTrue(job.waitForExistence(timeout: 8))
        XCTAssertTrue(job.isHittable)
        XCTAssertLessThanOrEqual(job.frame.maxY, scan.frame.minY - 8)

        shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8).tap()
        let rows = app.descendants(matching: .any)
        let spool = rows["inventory.spool.6"]
        XCTAssertTrue(spool.waitForExistence(timeout: 8))
        XCTAssertTrue(spool.label.contains("Hatchbox ABS"))
        XCTAssertLessThanOrEqual(spool.frame.maxY, scan.frame.minY - 8)
        let last = rows["inventory.spool.8"]
        let list = rows["inventory.spoolList"]
        for _ in 0..<4 where !last.exists || last.frame.maxY > scan.frame.minY - 8 {
            list.swipeUp()
        }
        XCTAssertTrue(last.isHittable)
        XCTAssertLessThanOrEqual(last.frame.maxY, scan.frame.minY - 8)
    }

    func testLandscapeQueueRowClearsScanFooterAfterScrolling() {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL"
        ])
        XCUIDevice.shared.orientation = .landscapeLeft
        XCTAssertGreaterThan(app.frame.width, app.frame.height)
        shellDestinationButton(tabIdentifier: "tab.queue", timeout: 8).tap()
        let list = app.descendants(matching: .any)["jobList.root"]
        XCTAssertTrue(list.waitForExistence(timeout: 8))
        let scan = app.buttons["navigation.scan"]
        let job = app.buttons["job.row.32590000-0000-0000-0000-000000000106"]
        capture("landscape-queue")
        for _ in 0..<8 where !job.exists || job.frame.maxY > scan.frame.minY - 8 {
            let start = list.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.8))
            let end = list.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
            start.press(forDuration: 0.05, thenDragTo: end, withVelocity: .slow, thenHoldForDuration: 0.1)
        }
        XCTAssertTrue(job.isHittable)
        XCTAssertLessThanOrEqual(job.frame.maxY, scan.frame.minY - 8)
        capture("landscape-queue-row")
    }

    func testCompactRootSwipeUpdatesSelectedDestination() {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        XCTAssertGreaterThan(app.frame.height, app.frame.width)
        verifySingleRootSwipe()
    }

    func testCompactLandscapeSwipeUpdatesSelectedDestination() {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        XCUIDevice.shared.orientation = .landscapeLeft
        XCTAssertGreaterThan(app.frame.width, app.frame.height)
        if app.buttons["sidebar.farm"].exists {
            XCTAssertTrue(app.buttons["sidebar.farm"].isSelected)
            return
        }
        verifySingleRootSwipe()
    }

    private func verifySingleRootSwipe() {
        let printing = app.buttons["farm.filter.Printing"]
        XCTAssertTrue(printing.waitForExistence(timeout: 8))
        printing.tap()
        XCTAssertTrue(printing.isSelected)
        let list = app.scrollViews["farm.printerList"]
        XCTAssertTrue(list.waitForExistence(timeout: 8))
        list.swipeLeft()
        let queue = app.buttons["tab.queue"]
        XCTAssertTrue(queue.wait(for: \.isSelected, toEqual: true, timeout: 5))
        let root = app.descendants(matching: .any)["jobList.root"]
        XCTAssertTrue(root.waitForExistence(timeout: 8))
        XCTAssertEqual(root.frame.midX, app.frame.midX, accuracy: 1)
        XCTAssertTrue(app.buttons["navigation.account"].isHittable)
        XCTAssertFalse(list.exists)
        capture(app.frame.width > app.frame.height ? "landscape-swipe" : "portrait-swipe")
        app.buttons["tab.farm"].tap()
        XCTAssertTrue(list.waitForExistence(timeout: 8))
        XCTAssertTrue(app.buttons["tab.farm"].isSelected)
        XCTAssertTrue(printing.isSelected)
    }

    func testReadyLinkDismissesQueueHistoryBeforePresentingConfirmation() throws {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        openJobHistoryMenuAndSelect()
        try verifyReadyLinkFromHistory()
    }

    func testReadyLinkDismissesNestedHistoryDetailBeforePresentingConfirmation() throws {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        let detail = openCompletedHistoryJob()
        try verifyReadyLinkFromHistory()
        XCTAssertFalse(detail.exists)
    }

    func testExplicitFarmClosesHistoryPrinterBeforeAnotherReadyLink() throws {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        let detail = openHistoryPrinter()
        let farm = app.buttons["printer.detail.farm"]
        XCTAssertTrue(farm.waitForExistence(timeout: 8))
        farm.tap()
        XCTAssertTrue(app.descendants(matching: .any)["jobList.history"].waitForNonExistence(timeout: 8))
        XCTAssertTrue(app.scrollViews["farm.printerList"].waitForExistence(timeout: 8))
        XCTAssertTrue(app.buttons["tab.farm"].isSelected)
        XCTAssertTrue(app.buttons["navigation.account"].isHittable)
        XCTAssertFalse(detail.exists)
        capture("history-explicit-farm")
        try verifyReadyLinkFromHistory()
    }

    private func openHistoryPrinter() -> XCUIElement {
        let detail = openCompletedHistoryJob()
        let printer = app.buttons.matching(NSPredicate(format: "label CONTAINS %@", "Prusa MK4 #2")).firstMatch
        XCTAssertTrue(printer.waitForExistence(timeout: 8))
        printer.tap()
        return detail
    }

    func testHistoryPrinterPickerDefersReadyUntilAssignmentFeedbackIsAcknowledged() throws {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        let detail = openHistoryPrinter()
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Filament"].tap()
        let assign = app.buttons.matching(NSPredicate(format: "identifier ENDSWITH %@", "/printer/set")).firstMatch
        XCTAssertTrue(assign.waitForExistence(timeout: 8))
        assign.tap()
        let material = app.buttons["spoolPicker.material.PLA"]
        XCTAssertTrue(material.waitForExistence(timeout: 8))
        material.tap()
        let spool = app.buttons["spoolPicker.spool.2"]
        XCTAssertTrue(spool.waitForExistence(timeout: 8))
        try verifyReadyLinkFromHistory {
            XCTAssertTrue(spool.isHittable)
            spool.tap()
            // The demo printer intentionally has no reviewed row version.
            let failure = app.alerts["Action Failed"]
            XCTAssertTrue(failure.waitForExistence(timeout: 8))
            XCTAssertFalse(app.alerts["Mark Printer Ready?"].exists)
            capture("history-assignment-before-ready")
            failure.buttons["OK"].tap()
        }
        XCTAssertFalse(detail.exists)
    }

    private func openCompletedHistoryJob() -> XCUIElement {
        openJobHistoryMenuAndSelect()
        let completed = "30000000-0003-0000-0000-000000000007"
        let row = app.buttons["job.row.\(completed)"]
        XCTAssertTrue(row.waitForExistence(timeout: 8))
        row.tap()
        let detail = app.descendants(matching: .any)["job.detail.destination.\(completed)"]
        XCTAssertTrue(detail.waitForExistence(timeout: 8))
        return detail
    }

    private func verifyReadyLinkFromHistory(beforeReady: () -> Void = {}) throws {
        let history = app.descendants(matching: .any)["jobList.history"]
        let printer = "10000000-0001-0000-0000-000000000003"
        let link = try XCTUnwrap(URL(string: "printfarmer://printer/\(printer)/ready"))
        XCUIDevice.shared.system.open(link)
        let open = XCUIApplication(bundleIdentifier: "com.apple.springboard").alerts.buttons["Open"]
        if open.waitForExistence(timeout: 2) { open.tap() }
        beforeReady()
        let alert = app.alerts["Mark Printer Ready?"]
        XCTAssertTrue(alert.waitForExistence(timeout: 8))
        XCTAssertTrue(alert.buttons["Mark Ready"].isHittable)
        capture("history-to-ready")
        alert.buttons["Cancel"].tap()
        XCTAssertTrue(alert.waitForNonExistence(timeout: 5))
        XCTAssertFalse(history.exists)
        XCTAssertTrue(app.staticTexts["printer.detail.destination.\(printer)"].waitForExistence(timeout: 5))
        XCTAssertTrue(app.buttons["printer.detail.farm"].isHittable)
    }

    func testCompactTabsKeepFarmSearchAndLoadedSpools() {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots"
        ])
        let search = app.buttons["farm.search"]
        XCTAssertTrue(search.waitForExistence(timeout: 8))
        search.tap()
        let field = app.searchFields.firstMatch
        XCTAssertTrue(field.waitForExistence(timeout: 5))
        field.tap()
        field.typeText("Prusa")

        app.buttons["tab.filament"].tap()
        XCTAssertTrue(app.keyboards.firstMatch.waitForNonExistence(timeout: 5))
        let loaded = app.buttons["inventory.filter.loaded"]
        XCTAssertTrue(loaded.waitForExistence(timeout: 8))
        let rows = app.descendants(matching: .any)
        let unassigned = rows["inventory.spool.2"]
        XCTAssertTrue(unassigned.waitForExistence(timeout: 5))
        loaded.tap()
        XCTAssertTrue(unassigned.waitForNonExistence(timeout: 5))
        app.buttons["tab.farm"].tap()
        XCTAssertTrue(field.waitForExistence(timeout: 5))
        XCTAssertEqual(field.value as? String, "Prusa")
        app.buttons["tab.filament"].tap()
        XCTAssertTrue(rows["inventory.spool.1"].waitForExistence(timeout: 5))
        XCTAssertTrue(rows["inventory.spool.3"].exists)
        XCTAssertFalse(unassigned.exists)
        XCTAssertEqual(app.buttons.matching(identifier: "navigation.account").count, 1)
    }

    func testCompactQueueStaysSelectedAcrossRotation() {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        let queue = app.buttons["tab.queue"]
        queue.tap()
        let root = app.descendants(matching: .any)["jobList.root"]
        XCTAssertTrue(root.waitForExistence(timeout: 8))
        for orientation in [UIDeviceOrientation.landscapeLeft, .portrait] {
            XCUIDevice.shared.orientation = orientation
            XCTAssertEqual(app.frame.width > app.frame.height, orientation == .landscapeLeft)
            XCTAssertTrue(app.buttons["navigation.account"].wait(for: \.isHittable, toEqual: true, timeout: 8))
            XCTAssertTrue(root.exists)
            let sidebarQueue = app.buttons["sidebar.queue"]
            if orientation == .landscapeLeft && sidebarQueue.exists {
                XCTAssertTrue(sidebarQueue.isSelected)
                XCTAssertFalse(queue.exists)
                XCTAssertFalse(root.frame.intersects(sidebarQueue.frame))
            } else {
                XCTAssertTrue(queue.isSelected)
                XCTAssertEqual(root.frame.midX, app.frame.midX, accuracy: 1)
                if orientation == .landscapeLeft { capture("landscape-rotation") }
            }
        }
    }

    func testCompactTabsStayOnScreenAndSelectableAtLargestText() throws {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL"
        ])
        let titles = ["tab.farm": "Farm", "tab.queue": "Queue", "tab.filament": "Filament"]
        let shell = app.descendants(matching: .any).matching(
            NSPredicate(format: "identifier IN %@", ["navigation.tabBar", "sidebar.farm"])
        ).firstMatch
        for orientation in [UIDeviceOrientation.portrait, .landscapeLeft] {
            XCUIDevice.shared.orientation = orientation
            XCTAssertEqual(app.frame.width > app.frame.height, orientation == .landscapeLeft)
            XCTAssertTrue(shell.waitForExistence(timeout: 8))
            // A regular-width landscape iPhone shows the sidebar instead of the tab bar.
            guard shell.identifier == "navigation.tabBar" else { continue }
            // Filament first: the old scrolling bar pushed Farm off-screen once it was selected (#4435).
            for selectedID in ["tab.filament", "tab.queue", "tab.farm"] {
                app.buttons[selectedID].tap()
                XCTAssertTrue(app.buttons[selectedID].wait(for: \.isSelected, toEqual: true, timeout: 5), selectedID)
                for (id, title) in titles {
                    let tab = app.buttons[id]
                    let context = "\(id) with \(selectedID) selected in \(orientation.rawValue): \(tab.frame)"
                    XCTAssertEqual(tab.label, title, context)
                    XCTAssertTrue(tab.isHittable, context)
                    XCTAssertGreaterThanOrEqual(tab.frame.minX, app.frame.minX, context)
                    XCTAssertLessThanOrEqual(tab.frame.maxX, app.frame.maxX, context)
                }
            }
            let bar = shell.frame
            let frames = ["tab.farm", "tab.queue", "tab.filament"].map { app.buttons[$0].frame }
            let row = frames.dropFirst().reduce(frames[0]) { $0.union($1) }
            let layout = "\(frames) in \(bar)"
            for (leading, trailing) in zip(frames, frames.dropFirst()) {
                XCTAssertEqual(leading.width, trailing.width, accuracy: 1, "Tabs must be equal thirds: \(layout)")
                XCTAssertEqual(leading.maxX, trailing.minX, accuracy: 1, "Tabs must be contiguous: \(layout)")
            }
            XCTAssertGreaterThanOrEqual(row.minX, bar.minX, layout)
            XCTAssertLessThanOrEqual(row.maxX, bar.maxX, layout)
            XCTAssertGreaterThan(row.width, bar.width * 0.8, "The three tabs must span the bar: \(layout)")
            // Landscape safe areas inset the bar, but it must never shrink to fit fixed-width tabs.
            XCTAssertGreaterThan(bar.width, app.frame.width * 0.75, "The bar must span the window \(app.frame): \(layout)")
            try app.performAccessibilityAudit(for: .all) { issue in
                !(issue.element?.identifier.hasPrefix("tab.") ?? false)
            }
        }
    }

    func testFarmCardSaysItsETAIsLoadingUntilStatusArrives() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
            "--uitesting-hold-printer-status"
        ])
        let card = app.buttons["farm-card-32590000-0000-0000-0000-000000000003"]
        XCTAssertTrue(card.waitForExistence(timeout: 8))
        XCTAssertTrue(card.label.contains("47% complete, Loading ETA,"), card.label)
        XCTAssertFalse(card.label.contains("ETA unavailable"), card.label)

        // The held status answers with 1,320 s left at the fixture clock (10:03 UTC).
        notify_post("com.olyforge3d.printfarmer.uitesting.release-printer-status")
        let reported = NSPredicate(
            format: "label CONTAINS %@ AND NOT (label CONTAINS %@) AND NOT (label CONTAINS %@)",
            "47% complete, 22m left · Done 10:03", "Loading ETA", "ETA unavailable"
        )
        let arrived = expectation(for: reported, evaluatedWith: card)
        XCTAssertEqual(XCTWaiter.wait(for: [arrived], timeout: 10), .completed, card.label)
    }

    func testReturningToFilteredInventoryRetriesTheScannedSpoolWithoutRescanning() {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
            "--uitesting-retry-scanned-spool", "--uitesting-scan-code", "printfarmer://spool/2"
        ])
        let filament = app.buttons["tab.filament"]
        filament.tap()
        let rows = app.descendants(matching: .any)
        XCTAssertTrue(rows["inventory.spool.1"].waitForExistence(timeout: 8))
        XCTAssertFalse(rows["inventory.spool.2"].exists)
        app.buttons["inventory.filter.low"].tap()
        let reset = app.buttons["Reset"]
        XCTAssertTrue(reset.waitForExistence(timeout: 5))
        app.buttons["navigation.scan"].tap()
        let scan = app.buttons["scan.primary"]
        XCTAssertTrue(scan.waitForExistence(timeout: 5))
        scan.tap()
        let alert = app.alerts["Scan Error"]
        XCTAssertTrue(alert.waitForExistence(timeout: 8))
        alert.buttons["OK"].tap()
        XCTAssertTrue(reset.waitForExistence(timeout: 5))
        app.buttons["tab.farm"].tap()
        XCTAssertTrue(app.buttons["farm.filter.All"].waitForExistence(timeout: 8))
        filament.tap()
        XCTAssertTrue(rows["inventory.spool.2"].waitForExistence(timeout: 8))
        XCTAssertFalse(reset.exists)
        XCTAssertFalse(alert.exists)
    }

    func testCompactQueueKeepsRetryDisabledAcrossTabChanges() {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-hold-queue-rerun"
        ])
        let queue = app.buttons["tab.queue"]
        queue.tap()
        let list = app.descendants(matching: .any)["jobList.root"]
        XCTAssertTrue(list.waitForExistence(timeout: 8))
        let retry = list.buttons["job.retry.30000000-0003-0000-0000-000000000009"]
        for _ in 0..<8 where !retry.isHittable { list.swipeUp() }
        XCTAssertTrue(retry.wait(for: \.isEnabled, toEqual: true, timeout: 5))
        retry.tap()
        XCTAssertTrue(retry.wait(for: \.isEnabled, toEqual: false, timeout: 5))
        app.buttons["tab.farm"].tap()
        XCTAssertTrue(app.buttons["farm.filter.All"].waitForExistence(timeout: 8))
        queue.tap()
        XCTAssertTrue(retry.waitForExistence(timeout: 5))
        XCTAssertFalse(retry.isEnabled)
    }

    func testAvatarOpensSettingsAndServers() {
        let avatar = app.buttons["navigation.account"]
        XCTAssertTrue(avatar.waitForExistence(timeout: 8))
        avatar.tap()
        for id in ["settings", "manageServers", "notifications", "offlineQueue"] {
            XCTAssertTrue(app.buttons["account.destination.\(id)"].waitForExistence(timeout: 5))
        }
        app.buttons["account.destination.settings"].tap()
        XCTAssertTrue(app.navigationBars["Settings"].waitForExistence(timeout: 5))
        XCTAssertFalse(app.buttons["settings.navigation"].exists)
    }

    func testServersRestoresFirstRowAfterLiveTextSizeChanges() throws {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL",
            "-AppleLanguages", "(en)", "-AppleLocale", "en_US"
        ])
        app.buttons["navigation.account"].tap()
        app.buttons["account.destination.manageServers"].tap()
        let list = app.descendants(matching: .any)["serversList"]
        XCTAssertTrue(list.waitForExistence(timeout: 8))
        let firstRow = list.descendants(matching: .any)
            .matching(NSPredicate(format: "label BEGINSWITH %@", "UI Test Server,")).firstMatch
        XCTAssertTrue(firstRow.wait(for: \.isHittable, toEqual: true, timeout: 8))
        let originalFrame = firstRow.frame
        XCTAssertFalse(originalFrame.isEmpty)

        try app.performAccessibilityAudit(for: .dynamicType)

        XCTAssertTrue(
            firstRow.wait(for: \.frame, toEqual: originalFrame, timeout: 5),
            "First server moved from \(originalFrame) to \(firstRow.frame)"
        )
        XCTAssertTrue(firstRow.isHittable)
    }

    /// #4224: the same live text-size round trip must leave Offline Queue,
    /// Barcode Intake and Scan content in place for the native contrast audit.
    func testShellSheetsRestoreContentAfterLiveTextSizeChanges() throws {
        continueAfterFailure = true
        let base = app.launchArguments
        for screen in ["offlineQueue", "barcodeIntake", "scan"] {
            app.launchArguments = base
            relaunchAppForTest(additionalArguments: [
                "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
                "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL",
                "-AppleLanguages", "(en)", "-AppleLocale", "en_US"
            ])
            let content: XCUIElement
            if screen == "offlineQueue" {
                app.buttons["navigation.account"].tap()
                app.buttons["account.destination.offlineQueue"].tap()
                content = app.descendants(matching: .any)["offlineQueue.empty"]
            } else if screen == "scan" {
                app.buttons["navigation.scan"].tap()
                content = app.buttons["scan.nfc"]
            } else {
                shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8).tap()
                app.buttons["inventory.actions"].tap()
                let intake = app.buttons["inventory.scan.barcodeIntake"]
                XCTAssertTrue(intake.waitForExistence(timeout: 5))
                intake.tap()
                content = app.staticTexts["No Imports Yet"]
            }
            XCTAssertTrue(content.wait(for: \.isHittable, toEqual: true, timeout: 8), screen)
            let originalFrame = content.frame
            XCTAssertFalse(originalFrame.isEmpty, screen)

            try app.performAccessibilityAudit(for: .dynamicType)

            XCTAssertTrue(
                content.wait(for: \.frame, toEqual: originalFrame, timeout: 5),
                "\(screen) moved from \(originalFrame) to \(content.frame)"
            )
        }
    }

    func testTabletAccountWithFilamentSelectedPassesNativeAudit() throws {
        guard UIDevice.current.userInterfaceIdiom == .pad else { return }
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
            "-pf_theme_mode", "dark", "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL",
            "-AppleLanguages", "(en)", "-AppleLocale", "en_US"
        ])
        app.buttons["sidebar.queue"].tap()
        XCTAssertTrue(app.descendants(matching: .any)["jobList.section.queued"].waitForExistence(timeout: 8))
        let filament = app.buttons["sidebar.filament"]
        filament.tap()
        XCTAssertTrue(app.descendants(matching: .any)["inventory.spool.1"].waitForExistence(timeout: 8))
        app.buttons["navigation.account"].tap()
        XCTAssertTrue(app.buttons["account.destination.settings"].waitForExistence(timeout: 8))
        XCTAssertTrue(filament.isSelected)
        try app.performAccessibilityAudit(for: .all)
    }

    func testSettingsRespondToLiveTextSizeChangesInLightAppearance() throws {
        try verifyLightSettings(landscape: false)
    }

    func testLandscapeLightSettingsRespondToLiveTextSizeChanges() throws {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        try verifyLightSettings(landscape: true)
    }

    /// #4277: a real contrast failure at the screen edge is re-measured fully in
    /// view and still fails; only the measurement position changes.
    func testEdgeContrastRemeasureStillFailsALowContrastRow() throws {
        relaunchAppForTest(additionalArguments: ["-pf_theme_mode", "light", "--uitesting-edge-contrast-fixture"])
        app.buttons["navigation.account"].tap()
        app.buttons["account.destination.settings"].tap()
        XCTAssertTrue(app.navigationBars["Settings"].waitForExistence(timeout: 5))
        let list = app.collectionViews["settings.list"]
        let fixture = app.staticTexts["settings.edgeContrastFixture"]
        for _ in 0..<8 where !fixture.exists { list.swipeUp() }
        XCTAssertTrue(fixture.waitForExistence(timeout: 5), "The fixture row must render")
        let landing = try XCTUnwrap(settledFrame(fixture), "The fixture row must come to rest")
        let screen = app.frame
        // Like the Account header, its frame runs just past the bottom edge. Its glyphs stay on screen: the audit
        // reports text cut by the edge only intermittently and text wholly off screen never.
        dragContent(list, moving: fixture, by: screen.maxY + 4 - landing.maxY)
        let top = app.navigationBars["Settings"].frame.maxY
        XCTAssertEqual(
            EdgeContrastRemeasure.reason(isContrast: true, frame: fixture.frame, screen: screen, top: top), .pastScreenEdge,
            "The fixture must straddle the bottom screen edge: \(fixture.frame)"
        )
        XCTAssertLessThan(fixture.frame.maxY, screen.maxY + 8, "Its glyphs must stay on screen: \(fixture.frame)")

        let outcome = try edgeAwareAccessibilityAudit(app, for: .contrast, scrolling: list)
        let record = outcome.remeasurements.first { $0.element.contains("settings.edgeContrastFixture") }
        XCTAssertEqual(
            record?.reason, .pastScreenEdge,
            "The edge issue must take the re-measure path: \(outcome.remeasurements) \(outcome.failures)"
        )
        XCTAssertNotNil(record?.inViewFrame, "The fixture must be measured fully in view")
        XCTAssertFalse(record?.reproduced.isEmpty ?? true, "The low contrast must reproduce in view")
        XCTAssertTrue(
            outcome.failures.contains { $0.contains("settings.edgeContrastFixture") && $0.contains("reproduces fully in view") },
            "A real contrast failure at the edge must still fail: \(outcome.failures)"
        )
    }

    private func verifyLightSettings(landscape: Bool) throws {
        relaunchAppForTest(additionalArguments: ["-pf_theme_mode", "light"])
        if landscape { XCUIDevice.shared.orientation = .landscapeLeft }
        if UIDevice.current.userInterfaceIdiom == .phone {
            XCTAssertEqual(app.frame.width > app.frame.height, landscape)
        }
        app.buttons["navigation.account"].tap()
        app.buttons["account.destination.settings"].tap()
        XCTAssertTrue(app.navigationBars["Settings"].waitForExistence(timeout: 5))
        capture(landscape ? "settings-light-landscape" : "settings-light")
        // #4277: a header straddling the bottom edge is re-measured in view, not waived.
        try assertEdgeAwareAccessibilityAudit(app, scrolling: app.collectionViews["settings.list"])
        XCTAssertTrue(app.staticTexts["Theme"].waitForExistence(timeout: 5))
        XCTAssertTrue(app.staticTexts["Write Format"].exists)
        // DR-4277D-02: each picker keeps its name, not only its visible label.
        XCTAssertTrue(app.buttons["Theme"].exists, "The Theme picker must be named")
        XCTAssertTrue(app.buttons["Write Format"].exists, "The Write Format picker must be named")
        XCTAssertEqual(app.buttons["Theme"].value as? String, "Light", "The Theme picker must read its selection")
        XCTAssertTrue(["OpenSpool", "OpenPrintTag", "OpenTag3D"].contains(app.buttons["Write Format"].value as? String ?? ""))
    }

    private func capture(_ name: String) {
        // The app crop can discard half of a rotated screen before EXIF is applied.
        let raw = XCUIScreen.main.screenshot().image
        let upright = UIGraphicsImageRenderer(size: raw.size).image { _ in
            raw.draw(in: CGRect(origin: .zero, size: raw.size))
        }
        let attachment = XCTAttachment(image: upright)
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }
}
