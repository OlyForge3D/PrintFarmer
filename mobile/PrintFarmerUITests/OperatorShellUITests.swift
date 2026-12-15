import XCTest

@MainActor
final class OperatorShellUITests: PrintFarmerUITestCase {
    override var waitsForNavigationReadiness: Bool { true }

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

    func testCompactRootSwipeUpdatesSelectedDestination() {
        guard UIDevice.current.userInterfaceIdiom == .phone else { return }
        let printing = app.buttons["farm.filter.Printing"]
        XCTAssertTrue(printing.waitForExistence(timeout: 8))
        printing.tap()
        XCTAssertTrue(printing.isSelected)
        let list = app.scrollViews["farm.printerList"]
        XCTAssertTrue(list.waitForExistence(timeout: 8))
        list.swipeLeft()
        let queue = app.buttons["tab.queue"]
        XCTAssertTrue(queue.wait(for: \.isSelected, toEqual: true, timeout: 5))
        XCTAssertTrue(app.descendants(matching: .any)["jobList.root"].waitForExistence(timeout: 8))
        XCTAssertTrue(app.buttons["navigation.account"].isHittable)
        XCTAssertFalse(list.exists)
        app.buttons["tab.farm"].tap()
        XCTAssertTrue(list.waitForExistence(timeout: 8))
        XCTAssertTrue(app.buttons["tab.farm"].isSelected)
        XCTAssertTrue(printing.isSelected)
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
        defer { XCUIDevice.shared.orientation = .portrait }
        let queue = app.buttons["tab.queue"]
        queue.tap()
        let root = app.descendants(matching: .any)["jobList.root"]
        XCTAssertTrue(root.waitForExistence(timeout: 8))
        for orientation in [UIDeviceOrientation.landscapeLeft, .portrait] {
            XCUIDevice.shared.orientation = orientation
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
            }
        }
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
        relaunchAppForTest(additionalArguments: ["-pf_theme_mode", "light"])
        app.buttons["navigation.account"].tap()
        app.buttons["account.destination.settings"].tap()
        XCTAssertTrue(app.navigationBars["Settings"].waitForExistence(timeout: 5))
        let settings = XCTAttachment(screenshot: app.screenshot())
        settings.name = "settings-light"
        settings.lifetime = .keepAlways
        add(settings)
        try app.performAccessibilityAudit(for: .all)
        XCTAssertTrue(app.staticTexts["Theme"].waitForExistence(timeout: 5))
        XCTAssertTrue(app.staticTexts["Write Format"].exists)
    }
}
