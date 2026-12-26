import XCTest
import UIKit

/// XCUI acceptance for the Status/Controls paging integration (issue #2522).
///
/// Runs against the deterministic `--uitesting` authenticated operator-shell
/// bootstrap (same as `OperatorShellUITests`) — no fake-service scenario
/// override is needed since these assertions only depend on demo fleet data.
///
/// Deterministic-test discipline: every wait is a bounded
/// `waitForExistence`; no `Thread.sleep`/`Task.sleep`/retry-until-pass. The
/// navigation-entry helper (`openFirstPrinterDetail`) asserts every REQUIRED
/// step of the deterministic bootstrap — the Farm tab and a printer card
/// always exist in this environment, so a missing one is a
/// real regression, not tolerated as "environment variance" (Hicks review
/// finding 18). The one deliberate exception is the farm-card-vs-collection-
/// cell choice inside `openFirstPrinterDetail`: that is picking between two
/// equally valid ways to reach the SAME target, not tolerating its absence.
/// Once a test has actually reached printer detail, every assertion about
/// the Status page, the panel selector, the Controls page, and Emergency
/// Stop is likewise a deterministic `XCTAssertTrue`/`XCTAssertFalse`.
@MainActor
final class PrinterDetailPanelsUITests: PrintFarmerUITestCase {
    override var waitsForNavigationReadiness: Bool { true }
    override var additionalLaunchArguments: [String] {
        ["-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL"]
    }

    // MARK: - Navigation helpers

    /// Navigates to the first printer's detail screen. Every step is a
    /// REQUIRED precondition of the deterministic `--uitesting` bootstrap
    /// and is asserted, not silently tolerated.
    private func openFirstPrinterDetail() {
        let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 5)
        XCTAssertTrue(
            farm.exists,
            "The Farm destination must be reachable in the deterministic UI-test bootstrap"
        )
        farm.tap()

        let farmCard = app.buttons
            .matching(NSPredicate(format: "identifier BEGINSWITH %@", "farm-card-"))
            .firstMatch
        if farmCard.waitForExistence(timeout: 5) {
            farmCard.tap()
            return
        }
        // Deliberate choice between two equally valid ways to reach the SAME
        // target (a stable farm-card wrapper vs. the raw collection-view
        // cell) — not a tolerance for the fleet being empty.
        let firstPrinter = app.collectionViews.cells.firstMatch
        XCTAssertTrue(
            firstPrinter.waitForExistence(timeout: 5),
            "The deterministic UI-test fleet must expose at least one printer card or collection cell"
        )
        firstPrinter.tap()
    }

    private func panelSelector() -> XCUIElement {
        // The segmented selector reports a different accessibility element
        // type on iPhone and iPad; its identifier is stable across both.
        app.descendants(matching: .any)["printer.detail.panel.selector"]
    }

    // MARK: - Default entry / gating

    func testEssentialIdentityRemainsAboveBothPagesAndSelectorStaysCompact() {
        openFirstPrinterDetail()
        let farmButton = app.buttons["printer.detail.farm"]
        XCTAssertTrue(farmButton.waitForExistence(timeout: 5))
        XCTAssertEqual(farmButton.label, "‹ Farm")
        let webLink = app.descendants(matching: .any)["printer.detail.web"]
        XCTAssertFalse(webLink.exists, "The demo fleet has no configured native frontend URL")
        let identity = app.otherElements["printer.detail.identity"]
        XCTAssertTrue(identity.waitForExistence(timeout: 8))
        let names = app.staticTexts.matching(NSPredicate(
            format: "identifier BEGINSWITH %@", "printer.detail.destination."
        ))
        XCTAssertEqual(names.count, 1)
        let name = names.firstMatch.label
        let selector = panelSelector()
        XCTAssertTrue(selector.exists)
        XCTAssertLessThan(identity.frame.maxY, selector.frame.minY)
        XCTAssertGreaterThanOrEqual(selector.frame.height, 44)
        XCTAssertEqual(identity.frame.minX, selector.frame.minX, accuracy: 1)
        for title in ["Status", "Control", "Filament", "Queue", "Status"] {
            selector.buttons[title].tap()
            let page = app.descendants(matching: .any)["printer.detail.panel.\(title.lowercased())"]
            XCTAssertTrue(page.waitForExistence(timeout: 5))
            XCTAssertEqual(names.count, 1, "Printer identity must not be duplicated in a page")
            XCTAssertEqual(names.firstMatch.label, name)
            XCTAssertLessThan(identity.frame.maxY, selector.frame.minY)
            XCTAssertLessThanOrEqual(selector.frame.maxY, page.frame.minY)
            if title == "Control" {
                let emergency = app.buttons["printer.detail.control.emergencyStop"]
                XCTAssertTrue(emergency.exists)
                XCTAssertGreaterThan(emergency.frame.midY, page.frame.midY)
            } else {
                XCTAssertFalse(app.buttons["printer.detail.control.emergencyStop"].exists)
            }
            let screenshot = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
            screenshot.name = "Essential complete page \(title)"
            screenshot.lifetime = .keepAlways
            add(screenshot)
        }
    }

    #if DEBUG
    @MainActor
    class Issue3259MockupTestBase: PrintFarmerUITestCase {
        /// #3509 sorts the Farm by state group, then name, so at large text sizes
        /// the card can sit below the fold or under the Scan dock. tap() targets its
        /// centre, so filter the Farm by name and tap the card's top edge clear of the dock.
        func openFarmCard(_ printerID: String) {
            let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8)
            XCTAssertTrue(farm.waitForExistence(timeout: 8))
            farm.tap()
            let printerCard = app.buttons["farm-card-\(printerID)"]
            let farmScroll = app.scrollViews["farm.printerList"]
            XCTAssertTrue(farmScroll.waitForExistence(timeout: 8))
            // At accessibility sizes a card can be taller than the space above the
            // Scan dock and keyboard, so tap near its top edge rather than its centre.
            func tapPoint() -> CGPoint? {
                guard printerCard.exists, printerCard.isHittable, farmScroll.exists else { return nil }
                let card = printerCard.frame
                let point = CGPoint(x: card.midX, y: card.minY + min(44, card.height / 2))
                var bottom = farmScroll.frame.maxY
                let scan = app.buttons["navigation.scan"]
                if scan.exists { bottom = min(bottom, scan.frame.minY - 8) }
                let inlineSearch = app.textFields["farm.search.field"]
                if inlineSearch.exists { bottom = min(bottom, inlineSearch.frame.minY - 8) }
                let keyboard = app.keyboards.firstMatch
                if keyboard.exists { bottom = min(bottom, keyboard.frame.minY - 8) }
                return farmScroll.frame.contains(point) && point.y < bottom ? point : nil
            }
            // Search by name rather than scrolling through the full grid to locate a target card.
            if tapPoint() == nil, let name = Self.fixturePrinterNames[printerID] {
                searchFarm(name)
                // The app-owned field dismisses the keyboard on Return; native search may keep it on iPad.
                if app.textFields["farm.search.field"].exists {
                    XCTAssertTrue(app.keyboards.element.waitForNonExistence(timeout: 8))
                }
                _ = printerCard.waitForExistence(timeout: 8)
            }
            guard let point = tapPoint() else {
                XCTFail("The top of the printer card must be visible above the Scan dock and keyboard before tapping")
                return
            }
            app.coordinate(withNormalizedOffset: .zero)
                .withOffset(CGVector(dx: point.x, dy: point.y))
                .tap()
        }

        /// Filters the Farm by name so a target card can be located without scrolling the full grid.
        /// Submitting dismisses the keyboard so it stops covering cards and the dock.
        func searchFarm(_ query: String, beforeSubmit: (() -> Void)? = nil) {
            let searchButton = app.buttons["farm.search"]
            let inline = app.textFields["farm.search.field"]
            let native = app.searchFields.element
            let either = app.descendants(matching: .any).matching(NSPredicate(
                format: "identifier == 'farm.search.field' OR elementType == %d",
                XCUIElement.ElementType.searchField.rawValue
            )).firstMatch
            func presentField() -> XCUIElement {
                if !inline.exists && !native.exists {
                    XCTAssertTrue(searchButton.waitForExistence(timeout: 8))
                    searchButton.tap()
                }
                // iOS 27.2 at accessibility sizes inserts the app-owned field; wait before choosing.
                XCTAssertTrue(either.waitForExistence(timeout: 8))
                let field = inline.exists ? inline : native
                field.tap()
                return field
            }
            var field = presentField()
            let clear = inline.exists ? app.buttons["farm.search.clear"] : field.buttons["Clear text"]
            if clear.exists {
                let clearsInline = inline.exists
                clear.tap()
                if clearsInline {
                    // Clear must keep the inline field editing, not close search (#4240).
                    XCTAssertTrue(
                        inline.waitForExistence(timeout: 2) && app.keyboards.element.waitForExistence(timeout: 8),
                        "Clear must keep the search field and keyboard"
                    )
                } else {
                    field = presentField()
                }
            }
            let current = (field.value as? String) ?? ""
            XCTAssertTrue(
                current.isEmpty || current == field.placeholderValue,
                "Farm search must be empty before typing a new query, found '\(current)'."
            )
            if let beforeSubmit {
                field.typeText(query)
                beforeSubmit()
                field.typeText("\n")
            } else {
                field.typeText(query + "\n")
            }
        }

        static let fixturePrinterNames = [
            "10000000-0001-0000-0000-000000000001": "Prusa MK4 #1",
            "10000000-0001-0000-0000-000000000002": "Prusa MK4 #2",
        ]

        override var waitsForNavigationReadiness: Bool { true }
        var contentSizeCategory: String { "UICTContentSizeCategoryL" }

        override var additionalLaunchArguments: [String] {
            [
                "--uitesting-issue3259-visual-acceptance",
                "-pf_theme_mode", "dark",
                "-UIPreferredContentSizeCategoryName", contentSizeCategory
            ]
        }

        func attachScreen(_ name: String) {
            let screenshot = XCUIScreen.main.screenshot()
            let image = screenshot.image
            let normalizedImage = UIGraphicsImageRenderer(size: image.size).image { _ in
                image.draw(in: CGRect(origin: .zero, size: image.size))
            }
            let attachment = XCTAttachment(image: normalizedImage)
            attachment.name = "Issue 3259 \(name)"
            attachment.lifetime = .keepAlways
            add(attachment)
        }
    }

    @MainActor
    class Issue3259MockupCaptureUITests: Issue3259MockupTestBase {
        @discardableResult
        private func assertAccountToolbar() -> XCUIElement {
            let account = app.descendants(matching: .any)["navigation.account"]
            XCTAssertTrue(account.waitForExistence(timeout: 5), "Every iPhone root tab must expose the compact account avatar.")
            XCTAssertTrue(account.isHittable, "The account avatar must remain reachable at the current text size.")
            return account
        }

        func captureApprovedMockupScreens() {
            let isIPad = UIDevice.current.userInterfaceIdiom == .pad
            if isIPad {
                XCUIDevice.shared.orientation = .landscapeLeft
            }
            defer {
                if isIPad {
                    XCUIDevice.shared.orientation = .portrait
                }
            }
            let device = isIPad ? "iPad" : "iPhone"
            let size = contentSizeCategory == "UICTContentSizeCategoryL" ? "normal" : "largest"

            let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8)
            XCTAssertTrue(farm.exists)
            farm.tap()
            XCTAssertFalse(
                app.tabBars.firstMatch.exists,
                "The native glass tab capsule must stay hidden behind the flat custom dock."
            )
            XCTAssertTrue(
                app.staticTexts["navigation.title"].waitForExistence(timeout: 8)
                    || app.navigationBars["Farm"].waitForExistence(timeout: 8)
            )
            if !isIPad {
                let accountButton = assertAccountToolbar()
                let farmSearchButton = app.buttons["farm.search"]
                XCTAssertTrue(farmSearchButton.isHittable)
                XCTAssertGreaterThan(
                    accountButton.frame.minX,
                    farmSearchButton.frame.maxX,
                    "The Farm search action and compact account avatar must not overlap."
                )
            }
            let farmAllFilter = app.buttons["farm.filter.All"]
            XCTAssertTrue(farmAllFilter.waitForExistence(timeout: 8))
            let scanButton = app.buttons["navigation.scan"]
            XCTAssertTrue(scanButton.isHittable)
            if size == "largest" {
                XCTAssertLessThanOrEqual(
                    scanButton.frame.height,
                    88,
                    "The primary Scan action must remain compact enough not to dominate the screen at accessibility text sizes."
                )
            }
            let filterButtons = app.buttons.matching(
                NSPredicate(format: "identifier BEGINSWITH %@", "farm.filter.")
            )
            XCTAssertEqual(filterButtons.count, 4, "Farm must expose all four status filters.")
            XCTAssertEqual(app.buttons["farm.filter.All"].label, "All 12")
            XCTAssertEqual(app.buttons["farm.filter.Printing"].label, "Printing 5")
            XCTAssertEqual(app.buttons["farm.filter.Needs attention"].label, "Needs attention 2")
            XCTAssertEqual(app.buttons["farm.filter.Idle"].label, "Idle 3")
            if isIPad {
                let farmCount = app.staticTexts["sidebar.count.farm"]
                XCTAssertTrue(farmCount.waitForExistence(timeout: 8))
                XCTAssertEqual(farmCount.label, "Farm count 12")
                let queueCount = app.staticTexts["sidebar.count.queue"]
                XCTAssertTrue(queueCount.waitForExistence(timeout: 8))
                // #3284 derives totalPrinting from the fleet: 4 queued + 5 printing.
                XCTAssertEqual(queueCount.label, "Queue count 9")
                XCTAssertTrue(app.staticTexts["sidebar.count.filament"].waitForExistence(timeout: 8))
                XCTAssertTrue(app.buttons["sidebar.settings"].exists)
            }
            attachScreen("\(device)-\(size)-farm")
            let printerList = app.descendants(matching: .any)["farm.printerList"]
            if !isIPad {
                XCTAssertTrue(printerList.exists, "Farm printer cards must remain in a scrollable list.")
            }
            // Locate cards directly with Farm search; PrinterListViewModelTests covers the #3509 sort.
            func farmCard(_ name: String, _ detail: String? = nil) -> XCUIElement {
                searchFarm(name)
                let predicate = detail.map {
                    NSPredicate(format: "label CONTAINS %@ AND label CONTAINS %@", name, $0)
                } ?? NSPredicate(format: "label CONTAINS %@", name)
                let card = app.buttons.matching(predicate).firstMatch
                XCTAssertTrue(card.waitForExistence(timeout: 8), "\(name) must appear in the Farm.")
                return card
            }
            _ = farmCard("Ender 3 S1", "Paused")
            _ = farmCard("Prusa MK4 #1", "benchy_0.2mm_PLA.gcode")
            let miniCard = farmCard("Prusa Mini", "clip_holder_x4.gcode")
            XCTAssertTrue(miniCard.label.contains("22m left"))
            let bedClearPrinter = farmCard("Bambu X1C")
            XCTAssertTrue(
                bedClearPrinter.label.localizedCaseInsensitiveContains("Bed clear"),
                "Bambu X1C must use the mockup's real PendingReady demo state rather than appear as a second print."
            )
            XCTAssertFalse(bedClearPrinter.label.contains("% complete"))
            XCTAssertFalse(bedClearPrinter.label.contains("ETA unavailable"))
            let failureCard = farmCard("Voron 2.4", "Failure suspected:")
            XCTAssertTrue(failureCard.label.contains("gear_set_v3.gcode"))
            XCTAssertTrue(failureCard.label.contains("22% progress at failure"))
            XCTAssertTrue(failureCard.label.contains("2h 41m left"))
            XCTAssertTrue(failureCard.label.contains("Done"))
            XCTAssertTrue(failureCard.isHittable, "A Farm card must sit above floating navigation.")
            XCTAssertLessThanOrEqual(
                failureCard.frame.minY,
                scanButton.frame.minY - 8,
                "Farm cards must start above the floating Scan control."
            )
            let allFilterButton = app.buttons["farm.filter.All"]
            XCTAssertTrue(allFilterButton.waitForExistence(timeout: 8))
            XCTAssertTrue(
                allFilterButton.isHittable,
                "Farm filters must remain reachable after scrolling through the cards. "
                    + "Filter frame: \(allFilterButton.frame), list frame: \(printerList.frame), "
                    + "Scan frame: \(scanButton.frame)."
            )
            XCTAssertFalse(app.staticTexts.containing(
                NSPredicate(format: "label BEGINSWITH %@", "Attention unavailable:")
            ).firstMatch.exists)
            for index in 0..<filterButtons.count {
                let button = filterButtons.element(boundBy: index)
                XCTAssertTrue(button.isHittable, "\(button.identifier) must be visible and tappable.")
            }
            let queue = shellDestinationButton(tabIdentifier: "tab.queue", timeout: 8)
            XCTAssertTrue(queue.exists)
            queue.tap()
            XCTAssertTrue(app.descendants(matching: .any)["jobList.root"].waitForExistence(timeout: 8))
            if !isIPad { assertAccountToolbar() }
            let queueList = app.descendants(matching: .any)["jobList.root"]
            XCTAssertTrue(queueList.exists)
            XCTAssertTrue(app.buttons["navigation.scan"].isHittable)
            let activeETA = queueList.staticTexts[
                "job.active.eta.30000000-0003-0000-0000-000000000001"
            ]
            XCTAssertTrue(activeETA.waitForExistence(timeout: 8))
            XCTAssertTrue(activeETA.label.contains("38m left"), "Queue ETA must use printer-status telemetry.")
            XCTAssertTrue(queueList.descendants(matching: .any)["jobList.section.printing"].exists)
            attachScreen("\(device)-\(size)-global-queue")
            let queuedThumbnail = queueList.descendants(matching: .any)
                .matching(identifier: "job.thumbnail.32590000-0000-0000-0000-000000000101")
                .firstMatch
            for _ in 0..<12 where !queuedThumbnail.isHittable {
                queueList.swipeUp()
            }
            XCTAssertTrue(queuedThumbnail.waitForExistence(timeout: 8))
            XCTAssertEqual(queuedThumbnail.value as? String, "Thumbnail loaded")
            attachScreen("\(device)-\(size)-global-queue-queued-thumbnail")
            for section in ["queued", "recent-failures"] {
                let heading = queueList.descendants(matching: .any)["jobList.section.\(section)"]
                if section == "queued" {
                    for _ in 0..<16 where !heading.isHittable {
                        queueList.swipeDown()
                    }
                } else {
                    for _ in 0..<16 where !heading.isHittable {
                        queueList.swipeUp()
                    }
                }
                XCTAssertTrue(heading.exists, "The \(section) section must remain in the combined queue.")
                if section == "recent-failures" {
                    XCTAssertTrue(heading.isHittable, "Recent failures must be reachable in the shared queue.")
                    let failedJob = queueList.buttons["job.row.30000000-0003-0000-0000-000000000009"]
                    let scan = app.buttons["navigation.scan"]
                    for _ in 0..<12 {
                        if failedJob.isHittable,
                           failedJob.frame.maxY <= scan.frame.minY - 8 {
                            break
                        }
                        queueList.swipeUp()
                    }
                    settle(failedJob, below: heading, above: scan.frame.minY - 8, in: queueList)
                    let failedJobExists = failedJob.waitForExistence(timeout: 5)
                    XCTAssertTrue(failedJobExists, "The visual acceptance fixture must expose the first failed job.")
                    guard failedJobExists else { return }
                    XCTAssertTrue(failedJob.label.localizedCaseInsensitiveContains("cable_chain"))
                    let retryButton = queueList.buttons["job.retry.30000000-0003-0000-0000-000000000009"]
                    XCTAssertTrue(retryButton.waitForExistence(timeout: 5))
                    XCTAssertTrue(retryButton.isEnabled, "Queue.Write-authorized operators can rerun a failed job.")
                    XCTAssertTrue(heading.isHittable, "Recent failures must remain visible while inspecting its rows.")
                    attachScreen("\(device)-\(size)-global-queue-recent-failures")
                    XCTAssertTrue(
                        retryButton.isHittable,
                        "Retry must remain visible beside the failed job. Retry: \(retryButton.frame), row: \(failedJob.frame), Scan: \(scan.frame)."
                    )
                    if size == "normal" {
                        XCTAssertLessThan(retryButton.frame.width, 80, "Retry should stay a compact inline action.")
                    }
                    XCTAssertTrue(
                        failedJob.isHittable,
                        "A failed-job row must be visible in Recent failures. Row: \(failedJob.frame), scan: \(scan.frame), list: \(queueList.frame)."
                    )
                    XCTAssertTrue(failedJob.label.localizedCaseInsensitiveContains("failed status"))
                    XCTAssertFalse(
                        failedJob.frame.intersects(heading.frame),
                        "The failed-job row must not overlap the Recent failures heading."
                    )
                    XCTAssertLessThanOrEqual(
                        failedJob.frame.maxY,
                        scan.frame.minY - 8,
                        "The failure row must be completely above the floating Scan action."
                    )
                    XCTAssertFalse(
                        failedJob.frame.intersects(scan.frame),
                        "The floating Scan action must not obscure failure details."
                    )

                }
                if section == "queued" {
                    let assignedSubheading = queueList.descendants(matching: .any)["jobList.assigned.subheading"]
                    XCTAssertFalse(
                        assignedSubheading.exists,
                        "Assigned jobs must not create a peer heading under Queued."
                    )
                    let queuedAssignments = [
                        ("32590000-0000-0000-0000-000000000101", "Unassigned"),
                        ("32590000-0000-0000-0000-000000000102", "Assigned to Prusa MK4 #2"),
                        ("32590000-0000-0000-0000-000000000103", "Assigned to Ender 3 S1"),
                        ("32590000-0000-0000-0000-000000000106", "Assigned to Voron 2.4")
                    ]
                    for (jobID, assignment) in queuedAssignments {
                        let row = queueList.buttons["job.row.\(jobID)"]
                        for _ in 0..<16 where !row.isHittable { queueList.swipeUp() }
                        XCTAssertTrue(row.waitForExistence(timeout: 5), "Queued fixture row \(jobID) must exist.")
                        XCTAssertTrue(
                            row.label.localizedCaseInsensitiveContains(assignment),
                            "Queued fixture row \(jobID) must state \(assignment), not imply compatibility. Found: \(row.label)"
                        )
                    }
                    XCTAssertFalse(
                        queueList.descendants(matching: .any)["jobList.section.assigned"].exists,
                        "Assigned must not become a fourth top-level queue group."
                    )
                    attachScreen("\(device)-\(size)-global-queue-assigned")
                }
            }

            let inventory = shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8)
            XCTAssertTrue(inventory.exists)
            inventory.tap()
            XCTAssertTrue(app.buttons["inventory.addSpool"].waitForExistence(timeout: 8))
            if !isIPad { assertAccountToolbar() }
            XCTAssertTrue(app.buttons["navigation.scan"].isHittable)
            let inventoryFilters = app.descendants(matching: .any)["inventory.filters"]
            XCTAssertTrue(inventoryFilters.waitForExistence(timeout: 5))
            let inventoryFilterButtons = app.buttons.matching(
                NSPredicate(format: "identifier BEGINSWITH %@", "inventory.filter.")
            )
            XCTAssertGreaterThanOrEqual(inventoryFilterButtons.count, 5)
            if size == "largest" {
                // From large text the row scrolls sideways (#3595), so each chip
                // is scrolled into it before it is checked.
                for identifier in [
                    "inventory.filter.all",
                    "inventory.filter.loaded",
                    "inventory.filter.low",
                    "inventory.filter.material.PLA",
                ] {
                    let filter = app.buttons[identifier]
                    revealInFilters(filter, in: inventoryFilters)
                    XCTAssertGreaterThanOrEqual(filter.frame.minX, inventoryFilters.frame.minX - 1)
                    XCTAssertLessThanOrEqual(filter.frame.maxX, inventoryFilters.frame.maxX + 1)
                    XCTAssertGreaterThanOrEqual(filter.frame.height, 44, "\(identifier) must keep a 44 pt target.")
                }
            } else {
                for index in 0..<inventoryFilterButtons.count {
                    let button = inventoryFilterButtons.element(boundBy: index)
                    XCTAssertGreaterThanOrEqual(button.frame.minX, inventoryFilters.frame.minX - 1)
                    XCTAssertLessThanOrEqual(button.frame.maxX, inventoryFilters.frame.maxX + 1)
                    XCTAssertLessThanOrEqual(button.frame.maxY, inventoryFilters.frame.maxY + 1)
                }
            }
            let moreFilters = app.buttons["inventory.filter.more"]
            if size == "largest" {
                revealInFilters(moreFilters, in: inventoryFilters)
            } else {
                XCTAssertTrue(moreFilters.isHittable, "Additional inventory filters must be reachable without horizontal scrolling.")
            }
            moreFilters.tap()
            let missingNFCFilter = app.buttons["inventory.filter.no-nfc"]
            XCTAssertTrue(missingNFCFilter.waitForExistence(timeout: 5))
            missingNFCFilter.tap()
            if size == "largest" {
                // #4257: at accessibility sizes More is a list whose rows toggle in place.
                let done = app.buttons["inventory.filter.more.done"]
                XCTAssertTrue(done.waitForExistence(timeout: 5), "The More list must offer Done")
                done.tap()
            }
            let allFilter = app.buttons["inventory.filter.all"]
            if size == "largest" {
                revealInFilters(allFilter, in: inventoryFilters)
            } else {
                XCTAssertTrue(allFilter.isHittable, "The All filter must remain visible after selecting a secondary filter.")
            }
            allFilter.tap()
            attachScreen("\(device)-\(size)-filament-inventory")
            farm.tap()
            openFarmCard("10000000-0001-0000-0000-000000000001")
            XCTAssertFalse(
                app.buttons["navigation.scan"].exists,
                "The root-level scanner must not cover printer-detail controls; in-page spool scan remains available."
            )

            let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
            XCTAssertTrue(selector.waitForExistence(timeout: 8))
            for panel in ["Status", "Control", "Filament", "Queue"] {
                selector.buttons[panel].tap()
                let page = app.descendants(matching: .any)["printer.detail.panel.\(panel.lowercased())"]
                XCTAssertTrue(page.waitForExistence(timeout: 8))
                if panel == "Control" {
                    let emergency = app.buttons["printer.detail.control.emergencyStop"]
                    XCTAssertTrue(emergency.waitForExistence(timeout: 5))
                    XCTAssertGreaterThanOrEqual(
                        emergency.frame.minY,
                        selector.frame.maxY,
                        "Emergency Stop stays at the bottom of the Control page, below its selector."
                    )
                }
                if panel == "Queue" {
                    XCTAssertTrue(page.staticTexts["Up next"].waitForExistence(timeout: 5))
                    XCTAssertFalse(page.staticTexts["printer.detail.queue.reorderNote"].exists)
                    XCTAssertFalse(
                        page.staticTexts["Assigned"].exists,
                        "Assigned jobs must not appear as a section before Up next."
                    )
                    let thumbnail = page.descendants(matching: .any)
                        .matching(
                            NSPredicate(
                                format: "identifier BEGINSWITH %@ AND value == %@",
                                "printer.detail.queue.thumbnail.",
                                "Thumbnail loaded"
                            )
                        )
                        .firstMatch
                    XCTAssertTrue(thumbnail.waitForExistence(timeout: 5))
                }
                if panel == "Status" {
                    XCTAssertTrue(app.staticTexts["Print progress 64 percent"].waitForExistence(timeout: 5))
                    XCTAssertEqual(
                        app.staticTexts["printer.detail.job.name"].label,
                        "Current print, benchy_0.2mm_PLA.gcode"
                    )
                    let remainingTime = app.staticTexts
                        .matching(identifier: "printer.detail.job.fact.remaining")
                        .matching(NSPredicate(format: "label CONTAINS %@", "38m"))
                        .firstMatch
                    XCTAssertTrue(remainingTime.waitForExistence(timeout: 5))
                    let finishTime = app.staticTexts
                        .matching(identifier: "printer.detail.job.fact.eta")
                        .matching(NSPredicate(format: "label BEGINSWITH %@ AND NOT label CONTAINS %@", "Done at", "Unknown"))
                        .firstMatch
                    XCTAssertTrue(finishTime.exists)
                    // The fixture omits layer counters (#3284), so the Layer cell is
                    // omitted rather than showing a "--" placeholder (#3496).
                    XCTAssertFalse(
                        app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH %@", "Layer")).firstMatch.exists
                    )
                    XCTAssertFalse(
                        page.staticTexts.matching(NSPredicate(format: "label CONTAINS[c] %@", "Unavailable")).firstMatch.exists,
                        "Missing Status values use the -- placeholder, not Unavailable."
                    )
                    let preview = app.images["printer.detail.camera.media"]
                    XCTAssertTrue(preview.waitForExistence(timeout: 5))
                    XCTAssertEqual(preview.label, "Current print preview")
                    XCTAssertEqual(app.staticTexts["printer.detail.camera.title"].label, "Print preview")
                    if size == "largest" {
                        let pause = app.buttons["printer.detail.control.pause"]
                        let cancel = app.buttons["printer.detail.control.cancel"]
                        for _ in 0..<8 where !pause.isHittable || !cancel.isHittable {
                            swipeUp(on: page)
                        }
                        XCTAssertTrue(pause.isHittable, "Large text must let users scroll to Pause.")
                        XCTAssertTrue(cancel.isHittable, "Large text must let users scroll to Cancel.")
                        attachScreen("\(device)-largest-printer-status-actions")
                    }
                }
                if panel == "Control" {
                    XCTAssertTrue(
                        app.otherElements["printer.controls.runtime"].waitForExistence(timeout: 5),
                        "Control must open on Tune with the API-backed live Z-offset adjustment while printing."
                    )
                    XCTAssertFalse(app.buttons["printer.controls.segment.move"].isEnabled, "Move is unavailable while printing.")
                    XCTAssertFalse(app.buttons["printer.controls.segment.heat"].isEnabled, "Heat is unavailable while printing.")
                    XCTAssertTrue(
                        app.buttons["printer.controls.runtime.z-offset.increase"].exists,
                        "Live Z-offset adjustments must be driven by the authenticated backend-capability response."
                    )
                }
                if panel == "Filament" {
                    let warning = app.descendants(matching: .any)["printer.filament.attention"]
                    XCTAssertTrue(warning.waitForExistence(timeout: 5))
                    XCTAssertEqual(warning.label, "84 g / needs 140 g")
                    XCTAssertEqual(
                        app.descendants(matching: .any).matching(
                            // The combined filament row repeats its children for VoiceOver; count visible copies only.
                            NSPredicate(
                                format: "label CONTAINS %@ AND NOT (identifier BEGINSWITH %@)",
                                "needs 140 g", "printer.filament.row."
                            )
                        ).count,
                        1,
                        "The current-job demand warning should be visible once."
                    )
                    let swap = app.buttons.matching(
                        NSPredicate(format: "identifier ENDSWITH %@", "/change")
                    ).firstMatch
                    let unassign = app.buttons.matching(
                        NSPredicate(format: "identifier ENDSWITH %@", "/clearAssignment")
                    ).firstMatch
                    XCTAssertTrue(swap.waitForExistence(timeout: 5))
                    XCTAssertTrue(unassign.exists)
                    XCTAssertTrue(swap.isEnabled, "Changing the inventory assignment does not issue a physical load.")
                    XCTAssertTrue(unassign.isEnabled, "Unassigning remains distinct from physical unload.")
                    let physicalLoad = app.buttons["printer.detail.filament.load"]
                    let physicalUnload = app.buttons["printer.detail.filament.unload"]
                    XCTAssertTrue(physicalLoad.exists)
                    XCTAssertTrue(physicalUnload.exists)
                    XCTAssertFalse(physicalLoad.isEnabled)
                    XCTAssertFalse(physicalUnload.isEnabled)
                    XCTAssertTrue(
                        app.staticTexts["printer.detail.filament.extruder.heading"].exists,
                        "Load and Unload belong directly beneath the loaded-spool hero."
                    )
                    XCTAssertFalse(
                        app.staticTexts["printer.detail.filament.printingLockout"].exists,
                        "Dimmed buttons and their VoiceOver hint replace the lockout caption (#3496)."
                    )
                    attachScreen("\(device)-\(size)-printer-filament")
                    if size == "largest" {
                        for _ in 0..<8 where !physicalLoad.isHittable || !physicalUnload.isHittable {
                            swipeUp(on: page)
                        }
                        XCTAssertTrue(physicalLoad.isHittable, "Large text must let users scroll to Load.")
                        XCTAssertTrue(physicalUnload.isHittable, "Large text must let users scroll to Unload.")
                        attachScreen("\(device)-largest-printer-filament-physical-controls")
                        for _ in 0..<8 where !unassign.isHittable {
                            swipeUp(on: page)
                        }
                    } else {
                        XCTAssertTrue(physicalLoad.isHittable, "Load remains visible on the compact detail page.")
                        XCTAssertTrue(physicalUnload.isHittable, "Unload remains visible on the compact detail page.")
                    }
                    XCTAssertTrue(unassign.isHittable, "Unassign remains reachable in the filament page.")
                    XCTAssertGreaterThan(
                        unassign.frame.minY,
                        physicalUnload.frame.maxY,
                        "Physical Load/Unload precede inventory Unassign."
                    )
                    attachScreen("\(device)-\(size)-printer-filament-unassign")
                    XCTAssertEqual(app.staticTexts["printer.filament.heading"].label, "Loaded")
                    XCTAssertFalse(app.staticTexts["Filament details"].exists)
                    XCTAssertFalse(app.staticTexts["Advanced filament tools"].exists)
                    let demand = app.descendants(matching: .any)
                        .matching(NSPredicate(format: "label CONTAINS %@", "Total demand: 140 g"))
                        .firstMatch
                    XCTAssertFalse(demand.exists, "Technical coverage details stay out of the compact loaded-spool hero.")
                    continue
                }
                let printStateSuffix = ["Control", "Queue"].contains(panel) ? "-active-print" : ""
                attachScreen("\(device)-\(size)-printer-\(panel.lowercased())\(printStateSuffix)")
            }
        }

        private func swipeUp(on page: XCUIElement) {
            let start = page.coordinate(withNormalizedOffset: CGVector(dx: 0.75, dy: 0.82))
            let end = page.coordinate(withNormalizedOffset: CGVector(dx: 0.75, dy: 0.24))
            start.press(forDuration: 0.1, thenDragTo: end)
        }

        func testRuntimeControlsUseAuthenticatedCommandsAndServerReadback() {
            openFarmCard("10000000-0001-0000-0000-000000000001")

            let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
            XCTAssertTrue(selector.waitForExistence(timeout: 8))
            selector.buttons["Control"].tap()
            let tune = app.buttons["printer.controls.segment.tune"]
            XCTAssertTrue(tune.waitForExistence(timeout: 8))
            tune.tap()
            XCTAssertTrue(app.otherElements["printer.controls.runtime"].waitForExistence(timeout: 8))

            let zOffsetValue = app.staticTexts["printer.controls.runtime.z-offset.value"]
            XCTAssertTrue(zOffsetValue.waitForExistence(timeout: 5))
            XCTAssertEqual(zOffsetValue.label, "Z offset +0.025 mm")
            app.buttons["printer.controls.runtime.z-offset.increase"].tap()
            let updatedZOffset = app.staticTexts.matching(identifier: "printer.controls.runtime.z-offset.value")
                .matching(NSPredicate(format: "label == %@", "Z offset +0.030 mm")).firstMatch
            XCTAssertTrue(updatedZOffset.waitForExistence(timeout: 5), "Live Z-offset readback must reflect the accepted API command.")
            attachScreen("control-authenticated-command-readback")
        }

        func testSpeedAndFlowSteppersSitAboveBabystepAndApplyServerReadback() {
            openFarmCard("10000000-0001-0000-0000-000000000001")

            let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
            XCTAssertTrue(selector.waitForExistence(timeout: 8))
            selector.buttons["Control"].tap()
            let tune = app.buttons["printer.controls.segment.tune"]
            XCTAssertTrue(tune.waitForExistence(timeout: 8))
            tune.tap()

            let speedValue = app.staticTexts["printer.controls.runtime.speed-factor.value"]
            let flowValue = app.staticTexts["printer.controls.runtime.flow-factor.value"]
            XCTAssertTrue(speedValue.waitForExistence(timeout: 8))
            XCTAssertTrue(flowValue.waitForExistence(timeout: 5))
            XCTAssertEqual(speedValue.label, "Speed 100 percent")
            XCTAssertEqual(flowValue.label, "Flow 98 percent")
            let babystep = app.buttons["printer.controls.runtime.z-offset.increase"]
            XCTAssertTrue(babystep.waitForExistence(timeout: 5))
            XCTAssertLessThan(speedValue.frame.minY, flowValue.frame.minY, "Speed precedes Flow")
            XCTAssertLessThan(flowValue.frame.minY, babystep.frame.minY, "Factors sit above babystep")

            let speedIncrease = app.buttons["printer.controls.runtime.speed-factor.increase"]
            XCTAssertEqual(speedIncrease.label, "Increase speed by 5 percent")
            XCTAssertGreaterThanOrEqual(speedIncrease.frame.height, 44)
            speedIncrease.tap()
            let updatedSpeed = app.staticTexts.matching(identifier: "printer.controls.runtime.speed-factor.value")
                .matching(NSPredicate(format: "label == %@", "Speed 105 percent")).firstMatch
            XCTAssertTrue(updatedSpeed.waitForExistence(timeout: 5), "Speed must reflect accepted command readback")
            XCTAssertEqual(flowValue.label, "Flow 98 percent", "A speed step never changes flow")
            attachScreen("control-tune-speed-flow")
        }
    }

    #endif

    func testStatusUsesAvailableWidthAcrossRotation() {
        openFirstPrinterDetail()
        defer { XCUIDevice.shared.orientation = .portrait }
        for orientation in [UIDeviceOrientation.portrait, .landscapeLeft] {
            XCUIDevice.shared.orientation = orientation
            let overview = app.descendants(matching: .any)["printer.detail.panel.status"]
            XCTAssertTrue(overview.waitForExistence(timeout: 8))
            let expectedLayout = overview.frame.width >= 760
                ? "printer.detail.columns" : "printer.detail.readingColumn"
            XCTAssertTrue(app.otherElements[expectedLayout].waitForExistence(timeout: 5))
            let job = app.otherElements["printer.detail.job"]
            XCTAssertTrue(job.waitForExistence(timeout: 5))
            XCTAssertTrue(overview.descendants(matching: .any)["printer.detail.temperatures"].exists)
            XCTAssertFalse(app.descendants(matching: .any)["printer.detail.sensors"].exists)

            XCTAssertFalse(app.buttons["printer.detail.control.emergencyStop"].exists)
            let window = app.windows.firstMatch
            let isLandscape = orientation.isLandscape
            let settled = NSPredicate { _, _ in (window.frame.width > window.frame.height) == isLandscape }
            wait(for: [XCTNSPredicateExpectation(predicate: settled, object: nil)], timeout: 8)
            // Redraw upright so viewers that ignore EXIF orientation show true landscape (#3496 N14).
            let raw = XCUIScreen.main.screenshot().image
            let upright = UIGraphicsImageRenderer(size: raw.size).image { _ in
                raw.draw(in: CGRect(origin: .zero, size: raw.size))
            }
            let screenshot = XCTAttachment(image: upright)
            screenshot.name = "Essential Status \(orientation == .portrait ? "portrait" : "landscape")"
            screenshot.lifetime = .keepAlways
            add(screenshot)
        }
    }

    func testAccessibilityTextKeepsReadingColumnAndLabeledEmergencyOnBothPages() {
        app.launchArguments.removeAll {
            $0 == "-UIPreferredContentSizeCategoryName" || $0 == "UICTContentSizeCategoryL"
        }
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance",
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL",
            "-pf_theme_mode", "dark"
        ])
        openFirstPrinterDetail()
        XCTAssertTrue(app.otherElements["printer.detail.readingColumn"].waitForExistence(timeout: 8))
        let identity = app.descendants(matching: .any)["printer.detail.identity"]
        XCTAssertTrue(identity.waitForExistence(timeout: 5))
        let printerName = identity.descendants(matching: .any).matching(
            NSPredicate(format: "identifier BEGINSWITH %@", "printer.detail.destination.")
        ).firstMatch
        XCTAssertTrue(printerName.exists)
        XCTAssertGreaterThan(printerName.frame.height, 32, "Printer name must scale at the largest text size")
        XCTAssertGreaterThanOrEqual(identity.frame.height + 1, printerName.frame.height)
        XCTAssertGreaterThanOrEqual(printerName.frame.minY + 1, identity.frame.minY)
        XCTAssertLessThanOrEqual(printerName.frame.maxY, identity.frame.maxY + 1)
        let farm = app.buttons["printer.detail.farm"]
        XCTAssertTrue(farm.isHittable)
        XCTAssertGreaterThan(farm.frame.height, 44, "Farm navigation must scale at the largest text size")
        let selector = app.descendants(matching: .any)
            .matching(identifier: "printer.detail.panel.selector").firstMatch
        XCTAssertTrue(selector.exists)
        for title in ["Status", "Control", "Filament", "Queue"] {
            XCTAssertTrue(selector.buttons[title].isHittable)
            selector.buttons[title].tap()
            XCTAssertTrue(selector.buttons[title].isSelected)
            let page = app.descendants(matching: .any)["printer.detail.panel.\(title.lowercased())"]
            XCTAssertTrue(page.exists)
            XCTAssertGreaterThanOrEqual(page.frame.height, 100, "The pinned header must leave a usable page viewport")
            if title == "Status" {
                // printer.detail.job propagates to several children; the reading
                // column is the single element that scrolls with the job block.
                let readingColumn = app.otherElements["printer.detail.readingColumn"]
                let beforeScroll = readingColumn.frame.minY
                let statusContent = app.descendants(matching: .any)
                    .matching(identifier: "printer.detail.status.content").firstMatch
                XCTAssertTrue(statusContent.exists)
                XCTAssertGreaterThanOrEqual(statusContent.frame.minY, page.frame.minY, "Status content starts inside the page")
                // Contract: the whole Status content either fits (regular-width
                // iPads at AX sizes) or scrolling brings its end into the page.
                // Clipped, unreachable content leaves maxY below the page and fails.
                var swipes = 0
                while statusContent.frame.maxY > page.frame.maxY + 1, swipes < 10 {
                    let before = readingColumn.frame.minY
                    page.swipeUp()
                    swipes += 1
                    if readingColumn.frame.minY >= before { break }
                }
                if swipes > 0 {
                    XCTAssertLessThan(readingColumn.frame.minY, beforeScroll, "The reading column must actually scroll")
                }
                XCTAssertLessThanOrEqual(
                    statusContent.frame.maxY, page.frame.maxY + 1,
                    "The end of the Status content must fit or be reachable by scrolling"
                )
                let progress = app.staticTexts.matching(
                    NSPredicate(format: "label BEGINSWITH %@", "Print progress ")
                ).firstMatch
                XCTAssertGreaterThan(progress.frame.height, 50, "Progress must scale at the largest text size")
                for identifier in ["printer.detail.control.pause", "printer.detail.control.cancel"] {
                    let action = app.buttons[identifier]
                    XCTAssertTrue(action.isHittable, "\(identifier) must remain reachable at the largest text size")
                    XCTAssertGreaterThan(action.frame.height, 52, "\(identifier) must scale beyond the capped size")
                }
            }
            let emergency = app.buttons["printer.detail.control.emergencyStop"]
            if title == "Control" {
                XCTAssertTrue(emergency.isHittable)
                XCTAssertGreaterThan(emergency.frame.height, 44, "Emergency Stop must grow with the largest text size")
                XCTAssertGreaterThanOrEqual(emergency.frame.width, 44)
                XCTAssertEqual(emergency.label, "Emergency stop printer")
            } else {
                XCTAssertFalse(emergency.exists)
            }
            let screenshot = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
            screenshot.name = "Essential \(title) accessibility text"
            screenshot.lifetime = .keepAlways
            add(screenshot)
        }
    }

    func testDefaultEntryLandsOnStatusPage() {
        openFirstPrinterDetail()

        let overviewPage = app.descendants(matching: .any)["printer.detail.panel.status"]
        XCTAssertTrue(
            overviewPage.waitForExistence(timeout: 8),
            "Printer detail must default to the Status page"
        )
    }

    // MARK: - Selector reachability once Controls is available

    func testUnsettledControlsContextCannotExposeMaterialActuationAndKeepsEmergencyIndependent() {
        openFirstPrinterDetail()
        panelSelector().buttons["Control"].tap()
        // A short empty state replaces the technical explanation (#3496 N15).
        XCTAssertTrue(app.staticTexts["Reconnect to control"].waitForExistence(timeout: 8))
        XCTAssertTrue(app.buttons["printer.detail.control.reconnect"].isHittable)
        XCTAssertFalse(app.staticTexts[
            "Controls require a settled registered server connection. Reopen this printer after reconnecting."
        ].exists)
        XCTAssertFalse(app.buttons["printer.controls.extrude"].exists,
                       "Demo targets and spool assignment cannot establish physical-control access")
        for operation in ["load", "unload", "change"] {
            let action = app.buttons["printer.controls.filament-\(operation)"]
            XCTAssertFalse(action.exists, "An unsettled control composition must not expose physical actuation")
        }
        XCTAssertFalse(app.buttons["printer.controls.calibration-start"].exists)
        let emergency = app.buttons["printer.detail.control.emergencyStop"]
        XCTAssertTrue(emergency.isHittable)
        XCTAssertTrue(emergency.isEnabled)
        XCTAssertGreaterThanOrEqual(emergency.frame.height, 44)
        emergency.tap()
        XCTAssertTrue(app.alerts.firstMatch.waitForExistence(timeout: 3))
        app.alerts.firstMatch.buttons["Cancel"].tap()
        let evidence = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        evidence.name = "Unsettled material context blocked; independent confirmed emergency"
        evidence.lifetime = .keepAlways
        add(evidence)
    }

    func testSelectorTapSwitchesToControlsPageAndBackToStatus() {
        openFirstPrinterDetail()

        let selector = panelSelector()
        XCTAssertTrue(
            selector.waitForExistence(timeout: 8),
            "The panel selector must remain discoverable while Controls authorization is gated"
        )

        let controlsSegment = selector.buttons["Control"]
        XCTAssertTrue(
            controlsSegment.waitForExistence(timeout: 3),
            "Selector must expose a Control segment for an online printer"
        )
        controlsSegment.tap()

        XCTAssertTrue(
            app.descendants(matching: .any)["printer.detail.panel.control"]
                .waitForExistence(timeout: 8),
            "Tapping the Control segment must reveal the Controls page"
        )

        let statusSegment = selector.buttons["Status"]
        XCTAssertTrue(
            statusSegment.waitForExistence(timeout: 3),
            "Selector must expose a Status segment"
        )
        statusSegment.tap()

        XCTAssertTrue(
            app.descendants(matching: .any)["printer.detail.panel.status"]
                .waitForExistence(timeout: 8),
            "Tapping the Status segment must return to the Status page"
        )
    }

    func testFilamentChangeOpensMaterialAndSpoolSelection() {
        openFirstPrinterDetail()

        let selector = panelSelector()
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Filament"].tap()
        XCTAssertTrue(
            app.descendants(matching: .any)["printer.detail.panel.filament"]
                .waitForExistence(timeout: 8)
        )

        let changeSpool = app.buttons.matching(
            NSPredicate(format: "identifier CONTAINS %@", "/printer/change")
        ).firstMatch
        XCTAssertTrue(changeSpool.waitForExistence(timeout: 5))
        changeSpool.tap()

        XCTAssertTrue(app.navigationBars["Select Material"].waitForExistence(timeout: 5))
        app.buttons["spoolPicker.material.PLA"].tap()
        XCTAssertTrue(app.navigationBars["Select Spool"].waitForExistence(timeout: 5))

        let availableSpool = app.buttons["spoolPicker.spool.2"]
        XCTAssertTrue(availableSpool.waitForExistence(timeout: 5))
        availableSpool.tap()

        XCTAssertTrue(
            app.descendants(matching: .any)["printer.detail.panel.filament"]
                .waitForExistence(timeout: 5),
            "Selecting a spool must return to the printer's Filament page"
        )
    }

    func testRunActionBarStaysReachableAcrossPanelSwitch() {
        openFirstPrinterDetail()

        let selector = panelSelector()
        XCTAssertTrue(
            selector.waitForExistence(timeout: 8),
            "Panel selector must appear for an online printer"
        )

        // Emergency Stop remains available for any online printer, but follows
        // the Control page content so it stays at the bottom of the composition.
        // Queried by its own stable identifier (Hicks review finding 22):
        // `PrinterRunActionBar`'s container previously combined
        // `.accessibilityIdentifier(...)` with `.accessibilityElement
        // (children: .contain)` in the wrong order, which made every
        // descendant button report the CONTAINER's identifier instead of
        // its own; fixed at the source by reordering those two modifiers
        // (`.contain` first, then the container's own identifier) so child
        // identifiers are reachable again.
        XCTAssertFalse(app.buttons["printer.detail.control.emergencyStop"].exists)

        let controlsSegment = selector.buttons["Control"]
        XCTAssertTrue(
            controlsSegment.waitForExistence(timeout: 3),
            "Selector must expose a Control segment for an online printer"
        )
        controlsSegment.tap()

        XCTAssertTrue(
            app.buttons["printer.detail.control.emergencyStop"].waitForExistence(timeout: 8),
            "Emergency Stop remains available at the bottom of Controls"
        )
        let emergency = app.buttons["printer.detail.control.emergencyStop"]
        XCTAssertGreaterThanOrEqual(emergency.frame.height, 44)
        XCTAssertGreaterThanOrEqual(emergency.frame.width, 44)
        XCTAssertGreaterThan(emergency.frame.minY, selector.frame.maxY)
        let controlPage = app.descendants(matching: .any)["printer.detail.panel.control"]
        for _ in 0..<5 where !emergency.isHittable {
            controlPage.swipeUp()
        }
        XCTAssertTrue(emergency.isHittable, "Emergency Stop must be reachable at the bottom of Control.")
        app.buttons["printer.detail.control.emergencyStop"].tap()
        XCTAssertTrue(app.alerts.firstMatch.waitForExistence(timeout: 3))
        app.alerts.firstMatch.buttons["Cancel"].tap()
    }

    // MARK: - Native horizontal swipe (Hicks review finding 11)

    func testSwipingTraversesAllFourPagesWithoutStatusMotionBadges() {
        openFirstPrinterDetail()
        let selector = panelSelector()
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        for (current, next) in [("status", "Control"), ("control", "Filament"), ("filament", "Queue")] {
            let page = app.descendants(matching: .any)["printer.detail.panel.\(current)"]
            XCTAssertTrue(page.waitForExistence(timeout: 5))
            if current == "status" {
                XCTAssertFalse(app.staticTexts["Homed axes"].exists)
                XCTAssertFalse(app.staticTexts["Not homed"].exists)
            }
            page.swipeLeft()
            XCTAssertTrue(app.descendants(matching: .any)["printer.detail.panel.\(next.lowercased())"]
                .waitForExistence(timeout: 5))
            XCTAssertTrue(selector.buttons[next].isSelected)
        }
        for (current, next) in [("queue", "Filament"), ("filament", "Control"), ("control", "Status")] {
            app.descendants(matching: .any)["printer.detail.panel.\(current)"].swipeRight()
            XCTAssertTrue(app.descendants(matching: .any)["printer.detail.panel.\(next.lowercased())"]
                .waitForExistence(timeout: 5))
            XCTAssertTrue(selector.buttons[next].isSelected)
        }
    }

    func testSwipeLeftToControlsPageSyncsSelectorAndExcludesStatusFromAccessibility() {
        openFirstPrinterDetail()

        let selector = panelSelector()
        XCTAssertTrue(
            selector.waitForExistence(timeout: 8),
            "Panel selector must appear for an online printer"
        )

        let overviewPage = app.descendants(matching: .any)["printer.detail.panel.status"]
        XCTAssertTrue(overviewPage.waitForExistence(timeout: 8), "Must start on the Status page")

        // A native horizontal swipe — not a selector tap — must move the
        // pager exactly like tapping the Control segment does.
        overviewPage.swipeLeft()

        XCTAssertTrue(
            app.descendants(matching: .any)["printer.detail.panel.control"]
                .waitForExistence(timeout: 8),
            "Swiping left over the Status page must reveal the Controls page"
        )
        XCTAssertTrue(
            selector.buttons["Control"].isSelected,
            "The selector must sync to Controls after a native swipe, not just after a segment tap"
        )
        XCTAssertFalse(
            app.descendants(matching: .any)["printer.detail.panel.status"].exists,
            "The inactive Status page must be excluded from the accessibility tree (accessibilityHidden), not merely scrolled off"
        )
    }

    func testSwipeRightBackToStatusPageSyncsSelectorAndExcludesControlsFromAccessibility() {
        openFirstPrinterDetail()

        let selector = panelSelector()
        XCTAssertTrue(
            selector.waitForExistence(timeout: 8),
            "Panel selector must appear for an online printer"
        )

        // Reach Controls first via the selector (already covered by
        // testSelectorTapSwitchesToControlsPageAndBackToStatus), then swipe
        // back natively so this test isolates the swipe-back behavior.
        let controlsSegment = selector.buttons["Control"]
        XCTAssertTrue(controlsSegment.waitForExistence(timeout: 3))
        controlsSegment.tap()

        let controlsPage = app.descendants(matching: .any)["printer.detail.panel.control"]
        XCTAssertTrue(controlsPage.waitForExistence(timeout: 8), "Must reach the Controls page before swiping back")

        controlsPage.swipeRight()

        XCTAssertTrue(
            app.descendants(matching: .any)["printer.detail.panel.status"]
                .waitForExistence(timeout: 8),
            "Swiping right over the Controls page must return to the Status page"
        )
        XCTAssertTrue(
            selector.buttons["Status"].isSelected,
            "The selector must sync back to Status after a native swipe, not just after a segment tap"
        )
        XCTAssertFalse(
            app.descendants(matching: .any)["printer.detail.panel.control"].exists,
            "The inactive Controls page must be excluded from the accessibility tree (accessibilityHidden) once swiped away from"
        )
    }
}

#if DEBUG
@MainActor
final class Issue3259MockupNormalUITests: PrinterDetailPanelsUITests.Issue3259MockupCaptureUITests {
    func testCaptureApprovedScreensAtNormalTextSize() {
        captureApprovedMockupScreens()
    }

    /// #4416: lazily realized Farm cards could stay out of the accessibility tree even after
    /// scrolling back to them, so the fixture fleet exposes every card before any scroll.
    func testFarmExposesEveryCardToAccessibilityBeforeScrolling() {
        assertFarmExposesEveryCard(context: "default text size")
        app.launchArguments.removeAll {
            $0 == "-UIPreferredContentSizeCategoryName" || $0 == contentSizeCategory
        }
        relaunchAppForTest(additionalArguments: [
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL"
        ])
        assertFarmExposesEveryCard(context: "accessibility text size")
    }

    private func assertFarmExposesEveryCard(context: String) {
        let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8)
        XCTAssertTrue(farm.waitForExistence(timeout: 8))
        farm.tap()
        XCTAssertTrue(app.scrollViews["farm.printerList"].waitForExistence(timeout: 8))
        let allFilter = app.buttons["farm.filter.All"]
        XCTAssertTrue(allFilter.waitForExistence(timeout: 8))
        let fleetSize = allFilter.label.split(separator: " ").last.flatMap { Int($0) }
        XCTAssertEqual(fleetSize, 12, "\(context): the All filter must count the fixture fleet")
        let cards = app.buttons.matching(NSPredicate(format: "identifier BEGINSWITH %@", "farm-card-"))
        let everyCard = XCTNSPredicateExpectation(
            predicate: NSPredicate(format: "count == %d", fleetSize ?? 12), object: cards
        )
        let exposed = XCTWaiter.wait(for: [everyCard], timeout: 8) == .completed
        XCTAssertTrue(
            exposed,
            "\(context): every Farm card must be in the accessibility tree before scrolling; found "
                + cards.allElementsBoundByIndex.map(\.identifier).joined(separator: ", ")
        )
    }

    func testLastFarmCardClearsBottomNavigationChrome() {
        let isIPad = UIDevice.current.userInterfaceIdiom == .pad
        let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8)
        XCTAssertTrue(farm.waitForExistence(timeout: 8))
        farm.tap()

        let farmScroll = app.scrollViews["farm.printerList"]
        XCTAssertTrue(farmScroll.waitForExistence(timeout: 8))
        let scanButton = app.buttons["navigation.scan"]
        XCTAssertTrue(scanButton.waitForExistence(timeout: 8))
        // All-filter orders offline printers last; Sovol is the only offline card in this fixture.
        let lastFarmCard = app.buttons["farm-card-32590000-0000-0000-0000-000000000004"]
        let precedingFarmCard = app.buttons["farm-card-10000000-0001-0000-0000-000000000002"]

        for _ in 0..<16 where
            !lastFarmCard.isHittable
                || lastFarmCard.frame.maxY > scanButton.frame.minY - 112
        {
            farmScroll.swipeUp()
        }

        XCTAssertTrue(lastFarmCard.waitForExistence(timeout: 8), "The final offline Farm card must exist.")
        XCTAssertTrue(lastFarmCard.label.contains("Sovol SV06"))
        XCTAssertTrue(precedingFarmCard.waitForExistence(timeout: 8), "The prior idle card must exist.")
        let precedingCardFrame = precedingFarmCard.frame
        let lastCardFrame = lastFarmCard.frame
        let precedingCardComesFirst =
            precedingCardFrame.minY < lastCardFrame.minY - 1
                || (
                    abs(precedingCardFrame.minY - lastCardFrame.minY) <= 1
                        && precedingCardFrame.minX < lastCardFrame.minX
                )
        XCTAssertTrue(
            precedingCardComesFirst,
            "The final sorted Farm card must follow the preceding card in grid reading order."
        )
        let visibleFarmCards = app.buttons.matching(
            NSPredicate(format: "identifier BEGINSWITH %@", "farm-card-")
        ).allElementsBoundByIndex.filter(\.isHittable)
        let lastVisibleFarmCard = visibleFarmCards.max {
            if abs($0.frame.minY - $1.frame.minY) > 1 {
                return $0.frame.minY < $1.frame.minY
            }
            return $0.frame.minX < $1.frame.minX
        }
        XCTAssertEqual(
            lastVisibleFarmCard?.identifier,
            lastFarmCard.identifier,
            "The final sorted Farm card must be the bottom-most visible card."
        )
        XCTAssertTrue(lastFarmCard.isHittable, "The final Farm card must scroll above bottom navigation.")
        XCTAssertLessThanOrEqual(
            lastFarmCard.frame.maxY,
            scanButton.frame.minY - 112,
            isIPad
                ? "The final Farm card must retain 112 points of clearance above the Scan footer and home-indicator area."
                : "The final Farm card must retain 112 points of clearance above the Scan footer and tab bar."
        )
    }

    /// The "Camera" header sits above the media, which spans the card width (#3496).
    func testCameraHeaderSitsAboveFullWidthMedia() {
        openFarmCard("10000000-0001-0000-0000-000000000001")

        let content = app.descendants(matching: .any)["printer.detail.status.content"]
        let title = app.staticTexts["printer.detail.camera.title"]
        let preview = app.images["printer.detail.camera.media"]
        XCTAssertTrue(content.waitForExistence(timeout: 8))
        XCTAssertTrue(title.waitForExistence(timeout: 8))
        XCTAssertTrue(preview.waitForExistence(timeout: 8))
        // Without a camera the hero shows the sliced-model preview (#3496 D3).
        XCTAssertEqual(title.label, "Print preview")
        XCTAssertEqual(preview.label, "Current print preview")
        XCTAssertLessThanOrEqual(title.frame.maxY, preview.frame.minY + 1, "The header row sits above the media")
        XCTAssertLessThan(title.frame.midX, preview.frame.midX, "The title sits at the top left")
        XCTAssertLessThanOrEqual(
            preview.frame.height, app.windows.firstMatch.frame.height * 0.6 + 1,
            "The media height is capped relative to the container (#3496 B01)"
        )
        attachScreen("status-print-preview-header-full-width-media")
    }

    /// Tune is selected mid-print; when the print ends Tune disables and
    /// Control falls back to Move (#3496).
    func testTuneSegmentFallsBackToMoveWhenPrintEnds() {
        openFarmCard("10000000-0001-0000-0000-000000000001")

        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Control"].tap()
        let tune = app.buttons["printer.controls.segment.tune"]
        let move = app.buttons["printer.controls.segment.move"]
        XCTAssertTrue(tune.waitForExistence(timeout: 8))
        XCTAssertTrue(tune.isEnabled, "Tune is enabled while printing")
        XCTAssertTrue(tune.isSelected, "Control opens on Tune while printing")
        XCTAssertFalse(move.isEnabled)

        selector.buttons["Status"].tap()
        let page = app.descendants(matching: .any)["printer.detail.panel.status"]
        let cancel = app.buttons["printer.detail.control.cancel"]
        XCTAssertTrue(cancel.waitForExistence(timeout: 8))
        for _ in 0..<8 where !cancel.isHittable {
            page.swipeUp()
        }
        cancel.tap()
        let confirm = app.alerts.buttons["Confirm"]
        XCTAssertTrue(confirm.waitForExistence(timeout: 5))
        confirm.tap()

        selector.buttons["Control"].tap()
        let tuneDisabled = NSPredicate(format: "isEnabled == false")
        expectation(for: tuneDisabled, evaluatedWith: tune)
        waitForExpectations(timeout: 10)
        XCTAssertTrue(move.isEnabled)
        XCTAssertTrue(move.isSelected, "Tune falls back to Move when the print ends")
        XCTAssertFalse(app.otherElements["printer.controls.runtime"].exists)
        attachScreen("control-tune-fallback-after-print-ends")
    }

    func testRetryFailedQueueJobUsesAuthenticatedRerunEndpoint() {
        let queue = shellDestinationButton(tabIdentifier: "tab.queue", timeout: 8)
        XCTAssertTrue(queue.waitForExistence(timeout: 8))
        queue.tap()
        let queueList = app.descendants(matching: .any)["jobList.root"]
        XCTAssertTrue(queueList.waitForExistence(timeout: 8))

        let retryButton = queueList.buttons["job.retry.30000000-0003-0000-0000-000000000009"]
        for _ in 0..<8 where !retryButton.isHittable {
            queueList.swipeUp()
        }
        XCTAssertTrue(retryButton.waitForExistence(timeout: 5))
        XCTAssertTrue(retryButton.isEnabled)
        retryButton.tap()

        let rerunRow = app.descendants(matching: .any)
            .matching(identifier: "job.row.32590000-0000-0000-0000-000000000104")
            .firstMatch
        for _ in 0..<12 where !rerunRow.isHittable {
            queueList.swipeDown()
        }
        XCTAssertTrue(
            rerunRow.waitForExistence(timeout: 8),
            "A successful authenticated rerun should add the new copy to the queue."
        )
    }
}

@MainActor
final class FarmScrollControlUITests: PrintFarmerUITestCase {
    override var waitsForNavigationReadiness: Bool { true }
    override var additionalLaunchArguments: [String] {
        [
            "--uitesting-issue3259-visual-acceptance",
            "-pf_theme_mode", "dark",
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL",
            "--uitesting-issue3259-control-idle",
        ]
    }

    private func attachScreen(_ name: String) {
        let attachment = XCTAttachment(screenshot: app.screenshot())
        attachment.name = "Issue 3620 \(name)"
        attachment.lifetime = .keepAlways
        add(attachment)
    }

    /// #3620: openFarmCard uses search, which bypasses the failing unsearched Farm swipe.
    func testUnsearchedFarmScrollReachesIdlePrinter() {
        let provenance = XCTAttachment(string: [
            "launchArguments=\(app.launchArguments.joined(separator: " "))",
            "device=\(ProcessInfo.processInfo.environment["SIMULATOR_MODEL_IDENTIFIER"] ?? "unknown")",
            "systemVersion=\(UIDevice.current.systemVersion)",
            "windowPoints=\(app.windows.firstMatch.frame)",
        ].joined(separator: "\n"))
        provenance.name = "Issue 3620 unsearched Farm provenance"
        provenance.lifetime = .keepAlways
        add(provenance)

        let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8)
        XCTAssertTrue(farm.waitForExistence(timeout: 8))
        farm.tap()
        let cardIdentifier = "farm-card-10000000-0001-0000-0000-000000000001"
        let farmScroll = app.scrollViews.matching(identifier: "farm.printerList")
            .containing(.button, identifier: cardIdentifier)
            .firstMatch
        XCTAssertTrue(farmScroll.waitForExistence(timeout: 8))
        XCTAssertFalse(app.searchFields.firstMatch.exists)
        attachScreen("farm-unsearched-before-scroll")

        let card = app.buttons[cardIdentifier]
        func tapPoint() -> CGPoint? {
            guard card.exists, card.isHittable else { return nil }
            let frame = card.frame
            let point = CGPoint(x: frame.midX, y: frame.minY + min(44, frame.height / 2))
            var bottom = farmScroll.frame.maxY
            let scan = app.buttons["navigation.scan"]
            if scan.exists { bottom = min(bottom, scan.frame.minY - 8) }
            let keyboard = app.keyboards.firstMatch
            if keyboard.exists { bottom = min(bottom, keyboard.frame.minY - 8) }
            return farmScroll.frame.contains(point) && point.y < bottom ? point : nil
        }

        var swipeCount = 0
        for _ in 0..<16 {
            farmScroll.swipeUp()
            swipeCount += 1
            if tapPoint() != nil { break }
        }
        XCTAssertGreaterThan(swipeCount, 0, "The unsearched control must exercise a real Farm swipe")
        let scrollEvidence = XCTAttachment(string: "swipeCount=\(swipeCount)")
        scrollEvidence.name = "Issue 3620 executed Farm swipes"
        scrollEvidence.lifetime = .keepAlways
        add(scrollEvidence)
        attachScreen("farm-unsearched-after-scroll")
        XCTAssertFalse(app.searchFields.firstMatch.exists, "Scrolling must not activate Farm search")
        guard let point = tapPoint() else {
            let geometry = XCTAttachment(string: [
                "scrollIdentifier=\(farmScroll.identifier)",
                "scrollFrame=\(farmScroll.frame)",
                "cardExists=\(card.exists)",
                "cardHittable=\(card.isHittable)",
                "cardFrame=\(card.frame)",
                "scanFrame=\(app.buttons["navigation.scan"].frame)",
            ].joined(separator: "\n"))
            geometry.name = "Issue 3620 rejected tap-point geometry"
            geometry.lifetime = .keepAlways
            add(geometry)
            XCTFail("The top of Prusa MK4 #1 must be reachable without search")
            return
        }
        XCTAssertTrue(card.label.contains("Prusa MK4 #1"))
        app.coordinate(withNormalizedOffset: .zero)
            .withOffset(CGVector(dx: point.x, dy: point.y))
            .tap()

        XCTAssertTrue(app.buttons["printer.detail.farm"].waitForExistence(timeout: 8))
        XCTAssertTrue(app.otherElements["printer.detail.identity"].waitForExistence(timeout: 8))
        XCTAssertTrue(app.staticTexts["No active print"].waitForExistence(timeout: 8))
        attachScreen("idle-detail-from-unsearched-farm")
    }
}

@MainActor
class Issue3259ControlIdleUITests: PrinterDetailPanelsUITests.Issue3259MockupCaptureUITests {
    override var additionalLaunchArguments: [String] {
        super.additionalLaunchArguments + ["--uitesting-issue3259-control-idle"]
    }

    /// Speed, Flow and babystep only apply to a running print, so the Tune
    /// segment is disabled while idle and Control stays on Move (#3496).
    override func testSpeedAndFlowSteppersSitAboveBabystepAndApplyServerReadback() {
        assertTuneSegmentDisabledWhileIdle()
        attachScreen("control-tune-segment-idle-disabled")
    }

    override func testRuntimeControlsUseAuthenticatedCommandsAndServerReadback() {
        assertTuneSegmentDisabledWhileIdle()
    }

    func testIdleStatusIgnoresStaleFileNameAndShowsNoActivePrint() {
        openFarmCard("10000000-0001-0000-0000-000000000001")

        let status = app.descendants(matching: .any)["printer.detail.panel.status"]
        XCTAssertTrue(status.waitForExistence(timeout: 8))
        XCTAssertTrue(app.staticTexts["No active print"].waitForExistence(timeout: 8))
        XCTAssertFalse(
            app.staticTexts.matching(NSPredicate(format: "label CONTAINS[c] %@", "gear_set")).firstMatch.exists,
            "A stale Moonraker file name must not render as the current job"
        )
        XCTAssertFalse(
            app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH %@", "Layer")).firstMatch.exists
        )
        attachScreen("status-idle-no-active-print")
    }

    private func assertTuneSegmentDisabledWhileIdle() {
        openFarmCard("10000000-0001-0000-0000-000000000001")

        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Control"].tap()
        let tune = app.buttons["printer.controls.segment.tune"]
        let move = app.buttons["printer.controls.segment.move"]
        XCTAssertTrue(tune.waitForExistence(timeout: 8))
        XCTAssertFalse(tune.isEnabled, "Tune is disabled while the printer is not printing")
        XCTAssertTrue(move.isEnabled)
        XCTAssertTrue(move.isSelected, "Control opens on Move while idle")
        tune.tap()
        XCTAssertTrue(move.isSelected, "A disabled Tune segment cannot be selected")
        XCTAssertFalse(app.otherElements["printer.controls.runtime"].exists)
        XCTAssertFalse(app.buttons["printer.controls.runtime.z-offset.increase"].exists)
        XCTAssertFalse(app.staticTexts["printer.controls.runtime.speed-factor.value"].exists)
        XCTAssertFalse(
            app.staticTexts.matching(NSPredicate(format: "label CONTAINS[c] %@", "while printing")).firstMatch.exists,
            "The disabled segment carries no visible explanation"
        )
    }

    /// #3547: ± applies that heater on its own after a short pause; there is no Go button.
    func testCompactHeatStepperAppliesAfterPauseAndUsesAuthenticatedAPI() {
        openFarmCard("10000000-0001-0000-0000-000000000001")

        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Control"].tap()
        let heat = app.buttons["printer.controls.segment.heat"]
        XCTAssertTrue(heat.waitForExistence(timeout: 8))
        heat.tap()
        let increase = app.buttons["printer.controls.hotend.increase"]
        XCTAssertTrue(increase.waitForExistence(timeout: 8))
        increase.tap()

        XCTAssertFalse(app.buttons["printer.controls.heat.set-targets"].exists, "Targets apply without a Go button")
        // Success is silent (#3496): no progress or confirmation text, and no error banner.
        XCTAssertFalse(app.buttons["printer.controls.dismiss-error"].waitForExistence(timeout: 3))
        for phrase in ["Command pending", "Request accepted", "Matching telemetry", "Command accepted"] {
            XCTAssertFalse(
                app.staticTexts.matching(NSPredicate(format: "label CONTAINS %@", phrase)).firstMatch.exists,
                "\(phrase) must not be shown after a successful command"
            )
        }
    }

    func testHeatPresetRowOffersMoreMenuWhileIdle() {
        openFarmCard("10000000-0001-0000-0000-000000000002")
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Control"].tap()
        let heat = app.buttons["printer.controls.segment.heat"]
        XCTAssertTrue(heat.waitForExistence(timeout: 8))
        heat.tap()

        let slots = ["Preheat for PLA", "Preheat for PETG", "Preheat for ABS", "printer.controls.preheat.more", "Cool down"]
        for key in slots {
            let slot = app.buttons[key]
            XCTAssertTrue(slot.waitForExistence(timeout: 5), key)
            XCTAssertTrue(slot.isEnabled, key)
            XCTAssertGreaterThanOrEqual(slot.frame.height, 44, key)
        }
        // N-AX2: More shares its row with Cool down and must match its height.
        XCTAssertEqual(
            app.buttons["printer.controls.preheat.more"].frame.height,
            app.buttons["Cool down"].frame.height, accuracy: 1
        )
        let device = UIDevice.current.userInterfaceIdiom == .pad ? "iPad" : "iPhone"
        attachScreen("\(device)-heat-presets-idle")

        app.buttons["printer.controls.preheat.more"].tap()
        for material in ["asa", "tpu", "pc", "nylon"] {
            XCTAssertTrue(app.buttons["printer.controls.preheat.\(material)"].waitForExistence(timeout: 5), material)
        }
        attachScreen("\(device)-heat-presets-more-open")
        // The native menu doesn't scroll, so Custom… must be fully visible
        // without scrolling at every text size.
        let custom = app.buttons["printer.controls.preheat.custom"]
        XCTAssertTrue(custom.waitForExistence(timeout: 5), "Custom…")
        // The menu's open animation can briefly report its items as not hittable.
        let hittable = expectation(for: NSPredicate(format: "isHittable == true"), evaluatedWith: custom)
        wait(for: [hittable], timeout: 5)
        XCTAssertGreaterThanOrEqual(custom.frame.minY, app.windows.firstMatch.frame.minY, "Custom… top edge")
        XCTAssertLessThanOrEqual(
            custom.frame.maxY, app.buttons["printer.detail.control.emergencyStop"].frame.minY,
            "Custom… must sit fully above the Emergency Stop bar"
        )
        attachScreen("\(device)-heat-presets-more-custom")
    }

    func testCaptureApprovedIdleControlScreen() {
        let isIPad = UIDevice.current.userInterfaceIdiom == .pad
        if isIPad {
            XCUIDevice.shared.orientation = .landscapeLeft
        }
        defer {
            if isIPad {
                XCUIDevice.shared.orientation = .portrait
            }
        }

        openFarmCard("10000000-0001-0000-0000-000000000002")
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Control"].tap()
        XCTAssertTrue(app.descendants(matching: .any)["printer.detail.panel.control"].waitForExistence(timeout: 8))
        let controlPage = app.descendants(matching: .any)["printer.detail.panel.control"]
        XCTAssertFalse(
            app.descendants(matching: .any)["navigation.tabBar"].exists,
            "Printer detail should not retain the shell tab bar."
        )
        XCTAssertFalse(
            app.descendants(matching: .any)["printer.controls.temperatures"].exists,
            "The detail Control page must not repeat temperatures in a separate strip."
        )
        XCTAssertTrue(
            app.buttons["printer.detail.control.emergencyStop"].exists,
            "Emergency Stop must stay visible while the Control page is selected."
        )
        let emergency = app.buttons["printer.detail.control.emergencyStop"]
        XCTAssertGreaterThan(
            emergency.frame.midY,
            controlPage.frame.midY,
            "For an idle printer, the full-width Emergency Stop belongs at the bottom of Control."
        )
        XCTAssertGreaterThanOrEqual(
            emergency.frame.width,
            controlPage.frame.width * 0.85,
            "Idle Emergency Stop must fill the Control page width rather than use the compact active-print placement."
        )
        XCTAssertTrue(app.otherElements["printer.controls.position"].waitForExistence(timeout: 5))
        XCTAssertTrue(app.otherElements["printer.controls.motion-group"].waitForExistence(timeout: 5))
        for identifier in ["home.all", "home.xy", "home.z", "jog.step.1", "jog.step.10", "jog.step.50"] {
            XCTAssertTrue(app.buttons["printer.controls.\(identifier)"].exists, identifier)
        }
        XCTAssertFalse(app.buttons["printer.controls.jog.step.0.1"].exists, "0.1 mm jogging is replaced by babystep.")
        XCTAssertFalse(app.buttons["printer.controls.disable-motors"].exists)
        XCTAssertFalse(app.buttons["printer.controls.calibration-start"].exists)
        let device = isIPad ? "iPad" : "iPhone"
        let size = contentSizeCategory == "UICTContentSizeCategoryL" ? "normal" : "largest"
        let motion = app.otherElements["printer.controls.motion-group"]
        for _ in 0..<4 where !motion.isHittable {
            controlPage.swipeUp()
        }
        XCTAssertTrue(motion.isHittable, "Idle motion controls must be visible in the approved Control composition.")
        attachScreen("\(device)-\(size)-printer-control-idle-motion")

        app.buttons["printer.controls.segment.heat"].tap()
        XCTAssertTrue(app.staticTexts["printer.controls.hotend.measured"].waitForExistence(timeout: 5))
        XCTAssertEqual(app.staticTexts["printer.controls.hotend.measured"].label, "Current 24 degrees")
        XCTAssertEqual(app.staticTexts["printer.controls.bed.measured"].label, "Current 23 degrees")
        XCTAssertTrue(app.buttons["printer.controls.hotend.increase"].exists)
        XCTAssertTrue(app.buttons["printer.controls.hotend.increase"].isEnabled)
        attachScreen("\(device)-\(size)-printer-control-idle")
        assertNoLockoutText(in: app, "idle Heat")

        XCTAssertFalse(app.buttons["printer.controls.segment.tune"].isEnabled, "Tune is print-only (#3496)")

        selector.buttons["Filament"].tap()
        let filamentPage = app.descendants(matching: .any)["printer.detail.panel.filament"]
        XCTAssertTrue(filamentPage.waitForExistence(timeout: 5))
        let physicalLoad = app.buttons["printer.detail.filament.load"]
        let physicalUnload = app.buttons["printer.detail.filament.unload"]
        XCTAssertTrue(physicalLoad.waitForExistence(timeout: 5))
        XCTAssertTrue(physicalUnload.waitForExistence(timeout: 5))
        // #3516: firmware owns the cold-extrusion floor; the app no longer pre-blocks idle load/unload.
        XCTAssertTrue(physicalLoad.isEnabled, "Idle physical filament load defers temperature safety to firmware.")
        XCTAssertTrue(physicalUnload.isEnabled, "Idle physical filament unload defers temperature safety to firmware.")
        assertNoLockoutText(in: app, "idle Filament")
        attachScreen("\(device)-\(size)-printer-filament-idle")

        selector.buttons["Queue"].tap()
        let queue = app.descendants(matching: .any)["printer.detail.panel.queue"]
        XCTAssertTrue(queue.waitForExistence(timeout: 5))
        XCTAssertFalse(
            queue.staticTexts["Assigned"].exists,
            "Assigned jobs must not appear as a peer section ahead of Up next."
        )
        XCTAssertTrue(queue.staticTexts["Up next"].exists)
        XCTAssertTrue(queue.staticTexts["Then"].exists)
        XCTAssertTrue(queue.staticTexts["clip_holder ×4"].exists)
        XCTAssertTrue(queue.staticTexts["shelf_bracket ×6"].exists)
        XCTAssertFalse(queue.descendants(matching: .any)["printer.detail.queue.reorderNote"].exists)
        XCTAssertFalse(
            queue.descendants(matching: .any).matching(
                NSPredicate(format: "label CONTAINS[c] %@", "benchy_0.2mm_PLA.gcode")
            ).firstMatch.exists,
            "An idle printer must not show the hidden active-print job from the shared demo fixture."
        )
        let startNext = app.buttons["printer.detail.queue.dispatch.32590000-0000-0000-0000-000000000020"]
        XCTAssertTrue(startNext.waitForExistence(timeout: 5))
        for _ in 0..<4 where !startNext.isHittable {
            queue.swipeUp()
        }
        XCTAssertTrue(startNext.isEnabled, "The idle printer's authenticated Start next action must be enabled.")
        XCTAssertTrue(startNext.isHittable, "The enabled Start next action must be visible in the idle Queue capture.")
        attachScreen("\(device)-\(size)-printer-queue-idle")
    }

    func testSafeIdlePrinterDispatchesAuthenticatedFilamentLoadAndUnload() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-control-idle",
            "--uitesting-issue3259-safe-filament-actions"
        ])
        openFarmCard("10000000-0001-0000-0000-000000000001")

        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Filament"].tap()

        let load = app.buttons["printer.detail.filament.load"]
        let unload = app.buttons["printer.detail.filament.unload"]
        XCTAssertTrue(load.waitForExistence(timeout: 8))
        XCTAssertTrue(unload.waitForExistence(timeout: 8))
        let loadEnabled = XCTNSPredicateExpectation(
            predicate: NSPredicate(format: "isEnabled == true"),
            object: load
        )
        let enabledResult = XCTWaiter().wait(for: [loadEnabled], timeout: 8)
        let visibleText = app.staticTexts.allElementsBoundByIndex.map(\.label).joined(separator: " | ")
        XCTAssertEqual(enabledResult, .completed, "Verified backend support and fresh 220 °C telemetry authorize Load. UI: \(visibleText)")
        XCTAssertTrue(unload.isEnabled, "Verified backend support and fresh 220 °C telemetry authorize Unload. UI: \(visibleText)")

        load.tap()
        let loadConfirmation = app.buttons["Load"]
        XCTAssertTrue(loadConfirmation.waitForExistence(timeout: 5))
        loadConfirmation.tap()
        XCTAssertFalse(app.alerts["Action Failed"].waitForExistence(timeout: 2))

        unload.tap()
        let unloadConfirmation = app.buttons["Unload"]
        XCTAssertTrue(unloadConfirmation.waitForExistence(timeout: 5))
        unloadConfirmation.tap()
        XCTAssertFalse(app.alerts["Action Failed"].waitForExistence(timeout: 2))
    }
}

@MainActor
final class Issue3484MissingRuntimeFactorsUITests: PrinterDetailPanelsUITests.Issue3259MockupCaptureUITests {
    /// Runs only the Speed/Flow override; the inherited Z-offset runtime test
    /// is already covered by the base capture classes.
    override class var defaultTestSuite: XCTestSuite {
        let suite = XCTestSuite(name: String(describing: self))
        for test in super.defaultTestSuite.tests
        where test.name.contains("testSpeedAndFlowSteppersSitAboveBabystepAndApplyServerReadback") {
            suite.addTest(test)
        }
        return suite
    }

    override var additionalLaunchArguments: [String] {
        super.additionalLaunchArguments + ["--uitesting-issue3484-missing-runtime-factors"]
    }

    /// Supported Speed/Flow without readback render the "--" placeholder that
    /// VoiceOver reads as "not reported", with disabled steppers.
    override func testSpeedAndFlowSteppersSitAboveBabystepAndApplyServerReadback() {
        openFarmCard("10000000-0001-0000-0000-000000000001")

        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Control"].tap()
        let tune = app.buttons["printer.controls.segment.tune"]
        XCTAssertTrue(tune.waitForExistence(timeout: 8))
        tune.tap()

        for (id, title) in [("speed", "Speed"), ("flow", "Flow")] {
            let value = app.staticTexts["printer.controls.runtime.\(id)-factor.value"]
            XCTAssertTrue(value.waitForExistence(timeout: 8), "\(title) stays visible without readback")
            // Wait for the fixture status refresh; the row can briefly show an earlier snapshot.
            let notReported = XCTNSPredicateExpectation(
                predicate: NSPredicate(format: "label == %@", "\(title) not reported"),
                object: value
            )
            XCTAssertEqual(XCTWaiter().wait(for: [notReported], timeout: 8), .completed)
            XCTAssertEqual(value.label, "\(title) not reported")
            // The spoken label masks the Text; the UI-test harness mirrors the
            // rendered glyph into the accessibility value.
            XCTAssertEqual(value.value as? String, "--", "\(title) renders the placeholder, not a number")
            let row = XCTAttachment(screenshot: value.screenshot())
            row.name = "\(id)-factor-value-placeholder"
            row.lifetime = .keepAlways
            add(row)
            for direction in ["increase", "decrease"] {
                let button = app.buttons["printer.controls.runtime.\(id)-factor.\(direction)"]
                XCTAssertTrue(button.waitForExistence(timeout: 5))
                XCTAssertFalse(button.isEnabled, "\(title) \(direction) is disabled without readback")
            }
        }
        attachScreen("control-tune-speed-flow-not-reported")
    }
}

@MainActor
final class FarmSearchTapUITests: PrinterDetailPanelsUITests.Issue3259MockupTestBase {
    private let printerID = "10000000-0001-0000-0000-000000000001"

    override var contentSizeCategory: String {
        "UICTContentSizeCategoryAccessibilityXL"
    }

    override var additionalLaunchArguments: [String] {
        var arguments = super.additionalLaunchArguments + ["--uitesting-issue3259-control-idle"]
        if name.contains("testNativeFloatingSearchStillBlocksFormerBand") {
            arguments.append("--uitesting-native-farm-search")
        }
        return arguments
    }

    func testReturnLetsTapReachPrinterInsideFormerFloatingSearchBand() throws {
        let (card, band) = try submitSearchInsideFloatingBand()
        let destination = app.staticTexts["printer.detail.destination.\(printerID)"]
        tap(band)
        XCTAssertTrue(destination.waitForExistence(timeout: 8), "The tap inside the former band must open the printer")

        // Returning to the filtered Farm must keep the query without reopening the keyboard.
        let back = app.buttons["printer.detail.farm"]
        XCTAssertTrue(back.waitForExistence(timeout: 8))
        back.tap()
        XCTAssertTrue(card.waitForExistence(timeout: 8))
        XCTAssertFalse(app.buttons["farm-card-10000000-0001-0000-0000-000000000002"].exists)
        XCTAssertFalse(app.keyboards.element.waitForExistence(timeout: 2), "Returning to Farm must not refocus search")
        attachScreen("farm-search-after-back")

        // Editing the kept query directly must not hide the field when it empties.
        let field = app.textFields["farm.search.field"]
        field.tap()
        XCTAssertTrue(app.keyboards.element.waitForExistence(timeout: 8))
        app.buttons["farm.search.clear"].tap()
        XCTAssertTrue(field.exists, "Clearing a directly edited query must keep the search field")
        XCTAssertTrue(app.keyboards.element.exists, "Clearing a directly edited query must keep the keyboard")

        // Clear on a kept query that is not being edited must start a new search, not cancel.
        field.typeText("Prusa MK4 #1\n")
        XCTAssertTrue(app.keyboards.element.waitForNonExistence(timeout: 8))
        app.buttons["farm.search.clear"].tap()
        XCTAssertTrue(field.waitForExistence(timeout: 2), "Clear on a submitted query must keep the search field")
        XCTAssertTrue(app.keyboards.element.waitForExistence(timeout: 8), "Clear on a submitted query must keep editing")
    }

    /// Canary for #4255: with the workaround disabled, the native bar must still swallow the tap.
    /// When this fails, the OS no longer reproduces #4240 and the workaround can be removed.
    func testNativeFloatingSearchStillBlocksFormerBand() throws {
        guard #available(iOS 27.2, *) else {
            throw XCTSkip("#4240 does not reproduce before iOS 27.2")
        }
        let (_, band) = try submitSearchInsideFloatingBand(requiresKeyboardOnFirstTap: false)
        XCTAssertFalse(app.textFields["farm.search.field"].exists, "The canary must exercise the native search bar")
        tap(band)
        XCTAssertFalse(
            app.staticTexts["printer.detail.destination.\(printerID)"].waitForExistence(timeout: 4),
            "iOS no longer reproduces #4240: verify on the shipping OS and remove the workaround (#4255)"
        )
    }

    /// Searches at an accessibility size, submits, and returns the matching card plus the part
    /// of it inside the search field's keyboard-up frame.
    private func submitSearchInsideFloatingBand(
        requiresKeyboardOnFirstTap: Bool = true
    ) throws -> (XCUIElement, CGRect) {
        if UIDevice.current.userInterfaceIdiom == .pad {
            throw XCTSkip("#4240 and its mitigation are compact-width only")
        }
        let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8)
        XCTAssertTrue(farm.waitForExistence(timeout: 8))
        farm.tap()
        let searchButton = app.buttons["farm.search"]
        XCTAssertTrue(searchButton.waitForExistence(timeout: 8))
        searchButton.tap()
        if requiresKeyboardOnFirstTap {
            XCTAssertTrue(app.keyboards.element.waitForExistence(timeout: 8), "Search must open the keyboard on the first tap")
        }
        var keyboardUpField = CGRect.null
        searchFarm("Prusa MK4 #1") {
            XCTAssertTrue(self.app.keyboards.element.waitForExistence(timeout: 8))
            let inline = self.app.textFields["farm.search.field"]
            keyboardUpField = (inline.exists ? inline : self.app.searchFields.element).frame
            self.attachScreen("farm-search-editing")
        }
        XCTAssertTrue(app.keyboards.element.waitForNonExistence(timeout: 8))

        let card = app.buttons["farm-card-\(printerID)"]
        XCTAssertTrue(card.waitForExistence(timeout: 8))
        XCTAssertFalse(app.buttons["farm-card-10000000-0001-0000-0000-000000000002"].exists)

        // iOS 27.2's native floating bar kept intercepting touches at its keyboard-up frame (#4240).
        let window = app.windows.element(boundBy: 0).frame
        XCTAssertFalse(keyboardUpField.isNull, "The keyboard-up search field frame must be recorded")
        let geometry = XCTAttachment(string: "device=\(ProcessInfo.processInfo.environment["SIMULATOR_DEVICE_NAME"] ?? UIDevice.current.model) window=\(window) " +
            "keyboardUpField=\(keyboardUpField) card=\(card.frame)")
        geometry.name = "farm-search-geometry"
        geometry.lifetime = .keepAlways
        add(geometry)
        let overlap = keyboardUpField.insetBy(dx: 8, dy: 8).intersection(card.frame.insetBy(dx: 8, dy: 8))
        XCTAssertFalse(overlap.isEmpty, "The regression tap must hit the card inside the former band")
        attachScreen("farm-search-submitted")
        return (card, overlap)
    }

    private func tap(_ rect: CGRect) {
        let window = app.windows.element(boundBy: 0).frame
        app.coordinate(withNormalizedOffset: .zero)
            .withOffset(CGVector(dx: rect.midX - window.minX, dy: rect.midY - window.minY))
            .tap()
    }
}

@MainActor
final class Issue3259ControlIdleAccessibilityUITests: PrinterDetailPanelsUITests.Issue3259MockupTestBase {
    override var contentSizeCategory: String {
        "UICTContentSizeCategoryAccessibilityXXXL"
    }

    override var additionalLaunchArguments: [String] {
        super.additionalLaunchArguments + ["--uitesting-issue3259-control-idle"]
    }

    func testSpoolPickerAtLargestTextSize() {
        openFarmCard("10000000-0001-0000-0000-000000000001")
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Filament"].tap()
        let change = app.buttons.matching(NSPredicate(format: "identifier CONTAINS %@", "/printer/change")).firstMatch
        let scroll = app.scrollViews["printer.detail.panel.filament"]
        XCTAssertTrue(scroll.waitForExistence(timeout: 8))
        for _ in 0..<40 where !change.isHittable {
            let start = scroll.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.7))
            let end = scroll.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.6))
            start.press(forDuration: 0.05, thenDragTo: end, withVelocity: .slow, thenHoldForDuration: 0.1)
        }
        XCTAssertTrue(change.isHittable)
        change.tap()
        XCTAssertTrue(app.navigationBars["Select Material"].waitForExistence(timeout: 10))
        let cancel = app.buttons["spoolPicker.navigation"]
        XCTAssertTrue(cancel.waitForExistence(timeout: 10) && cancel.isHittable)
        XCTAssertGreaterThan(cancel.frame.width, 100)
        XCTAssertGreaterThan(cancel.frame.height, 44)
        attachScreen("largest-material-picker")
        let pla = app.buttons["spoolPicker.material.PLA"]
        XCTAssertTrue(pla.waitForExistence(timeout: 10) && pla.isHittable)
        pla.tap()
        XCTAssertTrue(app.navigationBars["Select Spool"].waitForExistence(timeout: 10))
        let back = app.buttons["spoolPicker.navigation"]
        XCTAssertTrue(back.waitForExistence(timeout: 10) && back.isHittable)
        XCTAssertGreaterThan(back.frame.width, 80)
        XCTAssertGreaterThan(back.frame.height, 44)
        let spool = app.buttons["spoolPicker.spool.1"]
        XCTAssertTrue(spool.waitForExistence(timeout: 10) && spool.isHittable)
        XCTAssertGreaterThan(spool.frame.width, 200)
        for value in ["Prusament PLA", "PLA", "Prusa Research", "84g"] {
            XCTAssertTrue(spool.label.contains(value), "The spool row must expose \(value).")
        }
        attachScreen("largest-spool-picker")
        app.buttons["Scan QR code"].tap()
        XCTAssertTrue(app.navigationBars["Scan QR Code"].waitForExistence(timeout: 10))
        let scanCancel = app.buttons["qrScanner.cancel"]
        XCTAssertTrue(scanCancel.waitForExistence(timeout: 10) && scanCancel.isHittable)
        XCTAssertGreaterThan(scanCancel.frame.width, 100)
        XCTAssertGreaterThan(scanCancel.frame.height, 44)
        let unavailable = app.staticTexts["This device does not support barcode scanning."]
        XCTAssertTrue(unavailable.waitForExistence(timeout: 10) && unavailable.isHittable)
        XCTAssertFalse(app.staticTexts["Point camera at QR code on spool"].exists)
        attachScreen("largest-qr-scanner")
        scanCancel.tap()
        XCTAssertTrue(back.waitForExistence(timeout: 10) && back.isHittable)
        back.tap()
        XCTAssertTrue(app.navigationBars["Select Material"].waitForExistence(timeout: 10))
        cancel.tap()
        XCTAssertTrue(app.descendants(matching: .any)["printer.detail.panel.filament"].waitForExistence(timeout: 10))
    }

    func testHeatPresetsAndEditorsStayReachableAtEveryAccessibilitySize() throws {
        let sizes: [UIContentSizeCategory] = [
            .accessibilityExtraExtraExtraLarge, .accessibilityExtraExtraLarge, .accessibilityExtraLarge,
            .accessibilityLarge, .accessibilityMedium
        ]
        let index = try XCTUnwrap(app.launchArguments.firstIndex(of: "-UIPreferredContentSizeCategoryName"))
        for size in sizes {
            if app.launchArguments[index + 1] != size.rawValue {
                app.launchArguments[index + 1] = size.rawValue
                relaunchAppForTest(additionalArguments: [])
            }
            let scroll = openIdleControl()
            let heat = app.buttons["printer.controls.segment.heat"]
            XCTAssertTrue(heat.waitForExistence(timeout: 8) && heat.isHittable)
            heat.tap()
            XCTAssertTrue(app.buttons["Preheat for PLA"].waitForExistence(timeout: 8) && heat.isSelected)
            let stop = app.buttons["printer.detail.control.emergencyStop"]
            XCTAssertTrue(stop.waitForExistence(timeout: 8) && stop.isHittable)
            attachScreen("heat-\(size.rawValue)-initial")
            let stopFrame = stop.frame
            let viewport = scroll.frame
            // Heat shares PrinterInstrumentPanelControls.maximumJogPadWidth on wide screens.
            let presetColumnWidth = min(viewport.width, 480)
            let bottom = min(stopFrame.minY, viewport.maxY)
            let controls = [
                app.buttons["Preheat for PLA"], app.buttons["Preheat for PETG"], app.buttons["Preheat for ABS"],
                app.buttons["printer.controls.preheat.more"], app.buttons["Cool down"],
                app.textFields["printer.controls.hotend.target"], app.textFields["printer.controls.bed.target"]
            ]
            for (slot, control) in controls.enumerated() {
                // Drag in the panel's outer gutter, never on a command or a field.
                let start = scroll.coordinate(withNormalizedOffset: .zero)
                    .withOffset(CGVector(dx: 10, dy: (bottom - viewport.minY) * 0.75))
                let end = start.withOffset(CGVector(dx: 0, dy: -min(110, (bottom - viewport.minY) / 4)))
                var moved = false
                for _ in 0..<20 {
                    if control.isHittable && control.frame.maxY <= bottom { break }
                    start.press(forDuration: 0.05, thenDragTo: end, withVelocity: .slow, thenHoldForDuration: 0.1)
                    moved = true
                }
                let name = "heat-\(size.rawValue)-\(slot)"
                if moved { attachScreen(name) }
                XCTAssertTrue(control.isEnabled && control.isHittable, name)
                XCTAssertGreaterThanOrEqual(control.frame.minY, viewport.minY, name)
                XCTAssertLessThanOrEqual(control.frame.maxY, bottom, name)
                XCTAssertGreaterThanOrEqual(control.frame.height, 44, name)
                if slot < 5 {
                    XCTAssertGreaterThan(control.frame.width, presetColumnWidth * 0.75, name)
                }
                XCTAssertTrue(stop.isHittable, name)
                XCTAssertEqual(stop.frame, stopFrame, name)
            }
        }
    }

    private func openIdleControl() -> XCUIElement {
        openFarmCard("10000000-0001-0000-0000-000000000001")
        let control = app.buttons["printer.detail.panel.select.control"]
        if control.waitForExistence(timeout: 3) {
            control.tap()
        } else {
            let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
            XCTAssertTrue(selector.waitForExistence(timeout: 8))
            selector.buttons["Control"].tap()
        }
        let scroll = app.scrollViews["printer.detail.panel.control"]
        XCTAssertTrue(scroll.waitForExistence(timeout: 8))
        XCTAssertTrue(scroll.otherElements["printer.controls.instrument-panel"].waitForExistence(timeout: 8))
        return scroll
    }

    func testPositionReadoutsAndMotionControlsAtLargestTextSize() {
        let scroll = openIdleControl()
        func scrollDown() {
            let start = scroll.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.7))
            let end = scroll.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
            start.press(forDuration: 0.05, thenDragTo: end)
        }
        func scrollDownGently() {
            let start = scroll.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.7))
            let end = scroll.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.6))
            start.press(forDuration: 0.05, thenDragTo: end, withVelocity: .slow, thenHoldForDuration: 0.1)
        }
        for axis in ["x", "y", "z"] {
            let readout = app.staticTexts["printer.controls.position.\(axis)"]
            for _ in 0..<20 where !readout.isHittable { scrollDown() }
            XCTAssertTrue(readout.isHittable)
            XCTAssertGreaterThan(readout.frame.height, 40)
        }
        attachScreen("control-largest-position")
        let motion = app.buttons["printer.controls.home.all"]
        for _ in 0..<20 where !motion.isHittable { scrollDown() }
        XCTAssertTrue(motion.isHittable)
        XCTAssertGreaterThan(motion.frame.height, 44, "Homing controls grow with Dynamic Type")
        attachScreen("control-largest-motion")
        for value in ["1", "10", "50"] {
            let step = app.buttons["printer.controls.jog.step.\(value)"]
            for _ in 0..<40 where !step.isHittable { scrollDownGently() }
            if !step.isHittable {
                let geometry = XCTAttachment(string: """
                    Jog distance \(value)
                    exists: \(step.exists)
                    label: \(step.label)
                    frame: \(step.frame)
                    scroll frame: \(scroll.frame)
                    emergency stop frame: \(app.buttons["printer.detail.control.emergencyStop"].frame)
                    """)
                geometry.name = "Jog distance \(value) reachability"
                geometry.lifetime = .keepAlways
                add(geometry)
                attachScreen("control-largest-jog-distance-\(value)-unreachable")
            }
            XCTAssertTrue(
                step.isHittable,
                "Jog distance \(value) remains reachable; exists: \(step.exists), frame: \(step.frame)"
            )
            XCTAssertGreaterThan(step.frame.height, 44, "Jog distance \(value) grows with Dynamic Type")
        }
        attachScreen("control-largest-jog-distance")
    }
}

/// Camera header layout with real camera media (#3496 D2): the title sits
/// top left, Rotate/Refresh top right, and the media spans the card below.
@MainActor
class Issue3496CameraLayoutUITests: PrintFarmerUITestCase {
    override var waitsForNavigationReadiness: Bool { true }
    var cameraLaunchArgument: String { "" }

    override var additionalLaunchArguments: [String] {
        [
            "--uitesting-issue3259-visual-acceptance",
            cameraLaunchArgument,
            "-pf_theme_mode", "dark",
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL"
        ]
    }

    func openPrimaryPrinterStatus() {
        let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8)
        XCTAssertTrue(farm.waitForExistence(timeout: 8))
        farm.tap()
        let printerCard = app.buttons["farm-card-10000000-0001-0000-0000-000000000001"]
        XCTAssertTrue(printerCard.waitForExistence(timeout: 8))
        printerCard.tap()
        XCTAssertTrue(
            app.descendants(matching: .any)["printer.detail.status.content"].waitForExistence(timeout: 8)
        )
    }

    func assertHeaderAboveMedia(
        buttons identifiers: [String],
        name: String,
        file: StaticString = #filePath,
        line: UInt = #line
    ) {
        let title = app.staticTexts["printer.detail.camera.title"]
        let media = app.descendants(matching: .any)["printer.detail.camera.media"]
        XCTAssertTrue(title.waitForExistence(timeout: 8), file: file, line: line)
        XCTAssertTrue(media.waitForExistence(timeout: 8), file: file, line: line)
        XCTAssertEqual(title.label, "Camera", file: file, line: line)
        XCTAssertLessThanOrEqual(title.frame.maxY, media.frame.minY + 1, file: file, line: line)
        for identifier in identifiers {
            let button = app.buttons[identifier]
            XCTAssertTrue(button.waitForExistence(timeout: 8), "\(identifier) is missing", file: file, line: line)
            XCTAssertLessThanOrEqual(
                button.frame.maxY, media.frame.minY + 1,
                "\(identifier) sits in the header row above the media", file: file, line: line
            )
            XCTAssertGreaterThan(button.frame.minX, title.frame.maxX, "\(identifier) sits right of the title",
                                 file: file, line: line)
            // XCUI frame subtraction can report a 44pt edge as 43.99999999999997.
            XCTAssertGreaterThanOrEqual(button.frame.width + 1e-9, 44, file: file, line: line)
            XCTAssertGreaterThanOrEqual(button.frame.height + 1e-9, 44, file: file, line: line)
            XCTAssertFalse(button.label.isEmpty, "\(identifier) keeps its VoiceOver label", file: file, line: line)
        }
        let card = app.descendants(matching: .any)["printer.detail.hero"]
        if media.frame.width < card.frame.width - 2 {
            // The height cap binds (e.g. a quarter-turned 4:3 image), so the
            // media aspect-fits inside the cap and centres in the card.
            XCTAssertLessThan(media.frame.width, media.frame.height, "Only portrait media narrows below the card width",
                              file: file, line: line)
            XCTAssertEqual(media.frame.midX, card.frame.midX, accuracy: 2, "Capped media is centred",
                           file: file, line: line)
        }
        XCTAssertLessThanOrEqual(
            media.frame.height, app.windows.firstMatch.frame.height * 0.6 + 1,
            "Media height is capped relative to the container", file: file, line: line
        )
        let screenshot = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        screenshot.name = "Issue 3496 \(UIDevice.current.userInterfaceIdiom == .pad ? "iPad" : "iPhone")-\(name)"
        screenshot.lifetime = .keepAlways
        add(screenshot)
    }
}

@MainActor
final class Issue3496SnapshotCameraLayoutUITests: Issue3496CameraLayoutUITests {
    override var cameraLaunchArgument: String { "--uitesting-issue3496-camera-snapshot" }

    func testSnapshotCameraHeaderSitsAboveFullWidthMedia() {
        openPrimaryPrinterStatus()
        let showCamera = app.buttons["Show camera"]
        XCTAssertTrue(showCamera.waitForExistence(timeout: 8))
        showCamera.tap()
        assertHeaderAboveMedia(
            buttons: ["printer.detail.camera.rotate", "printer.detail.camera.refresh"],
            name: "camera-snapshot"
        )
        XCTAssertTrue(app.images["Printer camera snapshot"].waitForExistence(timeout: 5))
        // Same header in every mode: the badge is gone (#3496 N08).
        XCTAssertFalse(app.staticTexts["SNAPSHOT"].exists)
        XCTAssertFalse(app.staticTexts["LIVE"].exists)
        XCTAssertFalse(app.staticTexts["printer.detail.camera.livepaused"].exists)
        let named = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        named.name = "status-camera-header-full-width-media"
        named.lifetime = .keepAlways
        add(named)
        // A quarter turn keeps the header above capped, full-width media.
        app.buttons["printer.detail.camera.rotate"].tap()
        assertHeaderAboveMedia(
            buttons: ["printer.detail.camera.rotate", "printer.detail.camera.refresh"],
            name: "camera-snapshot-rotated-90"
        )
        XCTAssertTrue(app.images["Printer camera snapshot"].exists)
    }
}

@MainActor
final class Issue3496MjpegCameraLayoutUITests: Issue3496CameraLayoutUITests {
    override var cameraLaunchArgument: String { "--uitesting-issue3496-camera-mjpeg" }

    func testMjpegCameraHeaderSitsAboveFullWidthMedia() {
        openPrimaryPrinterStatus()
        let showCamera = app.buttons["Show camera"]
        XCTAssertTrue(showCamera.waitForExistence(timeout: 8))
        showCamera.tap()
        // Live mode keeps the same header as snapshot mode (#3496 N05).
        assertHeaderAboveMedia(
            buttons: ["printer.detail.camera.rotate", "printer.detail.camera.refresh"],
            name: "camera-mjpeg"
        )
        let media = app.descendants(matching: .any)["printer.detail.camera.media"]
        let toggle = app.buttons["printer.detail.camera.livetoggle"]
        XCTAssertTrue(toggle.waitForExistence(timeout: 5))
        let liveViewPaused = app.staticTexts["printer.detail.camera.livepaused"]
        XCTAssertFalse(liveViewPaused.exists, "Live mode does not show the paused message")
        XCTAssertGreaterThanOrEqual(toggle.frame.minY, media.frame.minY - 1, "The mode toggle sits on the media, not in the header")
        XCTAssertTrue(
            app.descendants(matching: .any)["printer.detail.camera.stream.placeholder"].waitForExistence(timeout: 5),
            "An unreachable stream shows a compact placeholder rather than a tall blank panel"
        )
        XCTAssertLessThanOrEqual(media.frame.height, 160, "The placeholder stays compact")
        XCTAssertFalse(app.staticTexts["LIVE"].exists)

        // R3514-B12: a stream-only camera must stay switchable after choosing snapshot.
        toggle.tap()
        XCTAssertTrue(app.buttons["Switch to livestream"].waitForExistence(timeout: 5), "Toggle stays reachable in snapshot mode")
        XCTAssertTrue(liveViewPaused.waitForExistence(timeout: 5))
        XCTAssertEqual(liveViewPaused.label, "Live view paused")
        XCTAssertEqual(app.staticTexts["printer.detail.camera.title"].label, "Camera")
        app.buttons["Switch to livestream"].tap()
        XCTAssertTrue(app.buttons["Switch to snapshot"].waitForExistence(timeout: 5))
        XCTAssertFalse(liveViewPaused.exists, "Live mode hides the paused message")
        XCTAssertTrue(
            app.descendants(matching: .any)["printer.detail.camera.stream.placeholder"].waitForExistence(timeout: 5),
            "Livestream returns after switching back"
        )
    }
}

/// A printing printer with a writable chamber heater, a read-only part fan and
/// backend support for temperature control during a print. Tune still shows
/// only Speed, Flow and babystep (#3540).
@MainActor
final class Issue3496TuneSensorsUITests: Issue3496CameraLayoutUITests {
    override var cameraLaunchArgument: String { "--uitesting-issue3496-tune-sensors" }

    func testTuneWhilePrintingShowsOnlySpeedFlowAndBabystep() {
        openPrimaryPrinterStatus()
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        XCTAssertTrue(selector.waitForExistence(timeout: 8))
        selector.buttons["Control"].tap()
        let tune = app.buttons["printer.controls.segment.tune"]
        XCTAssertTrue(tune.waitForExistence(timeout: 8))
        XCTAssertTrue(tune.isEnabled, "Tune is available while printing")
        tune.tap()
        let control = app.descendants(matching: .any)["printer.controls.runtime"]
        XCTAssertTrue(control.waitForExistence(timeout: 8))
        let lower = app.buttons["printer.controls.runtime.z-offset.decrease"]
        for _ in 0..<4 where !lower.exists { control.swipeUp() }
        for id in [
            "printer.controls.runtime.speed-factor.increase", "printer.controls.runtime.flow-factor.increase",
            "printer.controls.runtime.z-offset.increase", "printer.controls.runtime.z-offset.decrease"
        ] {
            XCTAssertTrue(app.buttons[id].waitForExistence(timeout: 8), "\(id) shows on Tune")
        }
        let any = app.descendants(matching: .any)
        let sensor = "printer.controls.sensor.heater_generic chamber.TargetTemperature"
        for id in [
            "\(sensor).value", "\(sensor).increase", "\(sensor).decrease",
            "printer.controls.sensor.fan.FanSpeed.value",
            "printer.controls.runtime.temperatures", "printer.controls.heat-group",
            "printer.controls.hotend.increase", "printer.controls.bed.increase"
        ] {
            XCTAssertFalse(any[id].exists, "\(id) must not render: Tune is Speed, Flow and babystep only")
        }
        let device = UIDevice.current.userInterfaceIdiom == .pad ? "iPad" : "iPhone"
        let screenshot = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        screenshot.name = "Issue 3540 \(device)-tune-printing-speed-flow-babystep"
        screenshot.lifetime = .keepAlways
        add(screenshot)

        // #3548: disabled Move/Heat and the printing filament page carry no lockout text.
        assertNoLockoutText(in: app, "printing Tune")
        XCTAssertFalse(app.buttons["printer.controls.segment.move"].isEnabled)
        XCTAssertFalse(app.buttons["printer.controls.segment.heat"].isEnabled)
        selector.buttons["Filament"].tap()
        XCTAssertTrue(app.descendants(matching: .any)["printer.detail.panel.filament"].waitForExistence(timeout: 5))
        assertNoLockoutText(in: app, "printing Filament")
        let filament = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        filament.name = "Issue 3548 \(device)-filament-printing-no-lockout"
        filament.lifetime = .keepAlways
        add(filament)
    }
}

@MainActor
final class Issue3259MockupAccessibilityUITests: PrinterDetailPanelsUITests.Issue3259MockupCaptureUITests {
    override var contentSizeCategory: String {
        "UICTContentSizeCategoryAccessibilityXXXL"
    }

    func testCaptureApprovedScreensAtLargestTextSize() {
        captureApprovedMockupScreens()
    }
}
#endif

/// Production-mode acceptance against the isolated local API and real backend adapters.
/// This deliberately does not inherit PrintFarmerUITestCase, which launches the app with
/// `--uitesting` and substitutes the mock service container.
private struct LivePrinterHubUpdate {
    let target: String
    let payload: Data
}

@MainActor
final class PrinterSensorsLiveBackendUITests: XCTestCase {
    private struct Credentials {
        let username: String
        let password: String
        let apiURL: URL
        let controlURL: URL

        private struct FileConfiguration: Decodable {
            let username: String
            let password: String
            let apiURL: URL
            let controlURL: URL
        }

        init(fileURL: URL) throws {
            do {
                let configuration = try JSONDecoder().decode(
                    FileConfiguration.self,
                    from: Data(contentsOf: fileURL)
                )
                self.username = configuration.username
                self.password = configuration.password
                self.apiURL = configuration.apiURL
                self.controlURL = configuration.controlURL
            } catch {
                throw NSError(
                    domain: "PrinterSensorsLiveBackendUITests",
                    code: 1,
                    userInfo: [
                        NSLocalizedDescriptionKey:
                            "Run through the live sensor E2E harness; local test configuration could not be read."
                    ]
                )
            }
        }
    }

    private struct Printer: Decodable {
        let id: UUID
        let name: String
    }

    private struct LoginResult: Decodable {
        let token: String
    }

    func testLiveSensorsSignalRControlsAndReconnectAgainstBothBackends() async throws {
        let configurationURL = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("build/sensor-e2e-3419-config.json")
        let credentials = try Credentials(fileURL: configurationURL)
        let token = try await authenticate(credentials)
        let printers = try await loadPrinters(credentials, token: token)
        let testEmulator = try XCTUnwrap(printers.first { $0.name == "Test Printer Alpha" })
        let moonraker = try XCTUnwrap(printers.first { $0.name == "Moonraker Sensor E2E" })

        let app = XCUIApplication()
        app.launchArguments = [
            "-hasSeenOnboarding", "YES",
            "-hasCompletedNetworkPermission", "YES",
            "-isDemoModeActive", "NO",
        ]
        app.launchEnvironment["PRINTFARMER_API_URL"] = credentials.apiURL.absoluteString
        app.launch()
        defer { app.terminate() }
        try signIn(app, credentials: credentials)

        try await verifyBackend(
            printer: testEmulator,
            sensorID: "chamber",
            temperatureQuantity: "TargetTemperature",
            temperatureValue: 31,
            fanID: "fan_part",
            reconnectTemperatureValue: nil,
            app: app,
            credentials: credentials,
            token: token
        )
        try await verifyBackend(
            printer: moonraker,
            sensorID: "temperature_sensor endstop",
            temperatureQuantity: "Temperature",
            temperatureValue: 31.5,
            fanID: "fan_generic auxiliary",
            reconnectTemperatureValue: 39.2,
            app: app,
            credentials: credentials,
            token: token
        )
    }

    private func authenticate(_ credentials: Credentials) async throws -> String {
        var request = URLRequest(url: credentials.apiURL.appending(path: "/api/auth/login"))
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try JSONSerialization.data(withJSONObject: [
            "usernameOrEmail": credentials.username,
            "password": credentials.password,
        ])
        let (data, response) = try await URLSession.shared.data(for: request)
        try assertSuccess(response, data: data, operation: "API login")
        return try JSONDecoder().decode(LoginResult.self, from: data).token
    }

    private func loadPrinters(_ credentials: Credentials, token: String) async throws -> [Printer] {
        let data = try await apiRequest(
            credentials,
            token: token,
            path: "/api/printers",
            method: "GET"
        )
        return try JSONDecoder().decode([Printer].self, from: data)
    }

    private func signIn(_ app: XCUIApplication, credentials: Credentials) throws {
        let firstServerName = app.textFields["serverNameField"]
        guard firstServerName.waitForExistence(timeout: 15) else {
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: 1,
                userInfo: [
                    NSLocalizedDescriptionKey:
                        "Expected Add Your First Server on the fresh isolated simulator; refusing to modify any pre-existing account or server."
                ]
            )
        }
        let serverName = "Sensor E2E Local API"
        try replaceText(in: firstServerName, with: serverName)
        firstServerName.typeText("\n")
        let firstServerURL = app.textFields["serverURLField"]
        guard firstServerURL.waitForExistence(timeout: 5),
              firstServerURL.waitForKeyboardFocus() == .completed else {
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: 2,
                userInfo: [NSLocalizedDescriptionKey: "Next did not focus the first-server URL field."]
            )
        }
        firstServerURL.typeText(credentials.apiURL.absoluteString)
        guard firstServerName.value as? String == serverName,
              firstServerURL.value as? String == credentials.apiURL.absoluteString else {
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: 20,
                userInfo: [NSLocalizedDescriptionKey: "The first-server form did not retain the expected name and URL."]
            )
        }
        let saveServer = app.buttons["saveServerButton"]
        guard saveServer.waitForExistence(timeout: 5), saveServer.isEnabled else {
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: 3,
                userInfo: [NSLocalizedDescriptionKey: "The local test API server could not be saved."]
            )
        }
        saveServer.tap()

        let loginButton = app.buttons["loginButton"]
        guard loginButton.waitForExistence(timeout: 15) else {
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: 4,
                userInfo: [
                    NSLocalizedDescriptionKey:
                        "Saving the local test server did not expose the production login screen."
                ]
            )
        }

        let localServer = app.buttons.matching(
            NSPredicate(format: "label CONTAINS %@", credentials.apiURL.absoluteString)
        ).firstMatch
        guard localServer.waitForExistence(timeout: 5) else {
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: 5,
                userInfo: [NSLocalizedDescriptionKey: "The login screen did not identify the isolated local API."]
            )
        }

        let username = app.textFields["usernameField"]
        let password = app.secureTextFields["passwordField"]
        XCTAssertTrue(username.waitForExistence(timeout: 5))
        try replaceText(in: username, with: credentials.username)
        try replaceText(in: password, with: credentials.password)
        loginButton.tap()
        guard app.buttons["tab.farm"].waitForExistence(timeout: 30) else {
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: 6,
                userInfo: [NSLocalizedDescriptionKey: "The production app did not reach the farm after sign-in."]
            )
        }
        try dismissNotificationPermissionPromptIfNeeded()
    }

    private func dismissNotificationPermissionPromptIfNeeded() throws {
        let springboard = XCUIApplication(bundleIdentifier: "com.apple.springboard")
        let alert = springboard.alerts.firstMatch
        guard alert.waitForExistence(timeout: 3) else { return }
        let denyButton = alert.buttons.allElementsBoundByIndex.first {
            $0.label.replacingOccurrences(of: "’", with: "'")
                .localizedCaseInsensitiveContains("Don't Allow")
        }
        guard let denyButton else {
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: 14,
                userInfo: [
                    NSLocalizedDescriptionKey:
                        "An unexpected system alert blocked the isolated production app."
                ]
            )
        }
        denyButton.tap()
    }

    private func verifyBackend(
        printer: Printer,
        sensorID: String,
        temperatureQuantity: String,
        temperatureValue: Double,
        fanID: String,
        reconnectTemperatureValue: Double?,
        app: XCUIApplication,
        credentials: Credentials,
        token: String
    ) async throws {
        let detailFarm = app.buttons["printer.detail.farm"]
        if detailFarm.exists {
            detailFarm.tap()
        } else {
            let farm = app.buttons["tab.farm"]
            guard farm.waitForExistence(timeout: 8) else {
                throw NSError(
                    domain: "PrinterSensorsLiveBackendUITests",
                    code: 19,
                    userInfo: [NSLocalizedDescriptionKey: "The Farm destination did not appear before selecting a printer."]
                )
            }
            farm.tap()
        }
        let card = app.buttons["farm-card-\(printer.id.uuidString)"]
        guard card.waitForExistence(timeout: 20) else {
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: 16,
                userInfo: [NSLocalizedDescriptionKey: "\(printer.name) must appear in the live farm."]
            )
        }
        card.tap()
        // Status no longer renders sensors; writable ones are read back from
        // the Control tab's Heat segment (idle-only; Tune has no sensors, #3540).
        // Read-only sensors and fans (no app controls, #3552) are verified via SignalR only.
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"]
        guard selector.waitForExistence(timeout: 8) else {
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: 18,
                userInfo: [NSLocalizedDescriptionKey: "The printer detail panel selector did not appear."]
            )
        }
        selector.buttons["Control"].tap()
        let heat = app.buttons["printer.controls.segment.heat"]
        XCTAssertTrue(heat.waitForExistence(timeout: 12), "\(printer.name) must expose the Heat segment.")
        heat.tap()
        let sensorIsWritable = reconnectTemperatureValue == nil
        let status = app.descendants(matching: .any)[
            "printer.controls.sensor.\(sensorID).\(temperatureQuantity).value"
        ]
        let observer = try await SignalRPrinterUpdateObserver.connect(
            baseURL: credentials.apiURL,
            token: token,
            printerID: printer.id
        )
        defer { observer.close() }
        let baselineValue = temperatureValue - 1
        if !sensorIsWritable {
            try await advanceMoonrakerTime(credentials)
        }
        let previousUpdateCount = observer.updateCount
        if reconnectTemperatureValue != nil {
            try await updateMoonrakerSensor(
                credentials,
                objectName: sensorID,
                temperature: baselineValue
            )
        } else {
            try await setSensorValue(
                credentials,
                token: token,
                printerID: printer.id,
                sensorID: sensorID,
                quantity: temperatureQuantity,
                value: baselineValue
            )
        }
        let initial = try observer.waitForUpdate(after: previousUpdateCount, timeout: 30) { event in
            guard let payload = try? Self.jsonObject(event.payload),
                  let sensors = payload["sensors"] as? [[String: Any]] else { return false }
            return event.target == "printerupdated"
                && Self.readingValue(sensors, sensorID: sensorID, quantity: temperatureQuantity) == baselineValue
        }
        let baselinePayload = try jsonObject(initial.payload)
        if sensorIsWritable {
            guard status.waitForExistence(timeout: 20) else {
                throw NSError(
                    domain: "PrinterSensorsLiveBackendUITests",
                    code: 17,
                    userInfo: [NSLocalizedDescriptionKey: "\(printer.name) must show its live \(sensorID) sensor."]
                )
            }
            assertFieldValueContains(status, text: baselineValue.formatted(), timeout: 20)
        }

        if !sensorIsWritable {
            try await advanceMoonrakerTime(credentials)
        }
        let temperatureUpdateCount = observer.updateCount
        if reconnectTemperatureValue != nil {
            try await updateMoonrakerSensor(credentials, objectName: sensorID, temperature: temperatureValue)
        } else {
            try await setSensorValue(
                credentials,
                token: token,
                printerID: printer.id,
                sensorID: sensorID,
                quantity: temperatureQuantity,
                value: temperatureValue
            )
        }

        let updatedEvent = try observer.waitForUpdate(after: temperatureUpdateCount, timeout: 30) { event in
            guard let payload = try? Self.jsonObject(event.payload),
                  let sensors = payload["sensors"] as? [[String: Any]] else { return false }
            return event.target == "printerupdated"
                && Self.readingValue(sensors, sensorID: sensorID, quantity: temperatureQuantity) == temperatureValue
        }
        let updatedPayload = try jsonObject(updatedEvent.payload)
        XCTAssertEqual(updatedEvent.target, "printerupdated")
        try assertSensorOnlyChange(from: baselinePayload, to: updatedPayload, testEmulator: sensorIsWritable)
        if sensorIsWritable {
            assertFieldValueContains(status, text: temperatureValue.formatted(), timeout: 20)
            attachScreenshot(named: "\(printer.name) live Heat sensor readout")
        }

        let updatedSensors = try XCTUnwrap(updatedPayload["sensors"] as? [[String: Any]])
        let fanValue = try XCTUnwrap(Self.readingValue(updatedSensors, sensorID: fanID, quantity: "FanSpeed"))
        // Fans have no app controls (#3552), so drive the fan through the same
        // backend sensor endpoint the removed stepper used.
        let expectedFanValue = Self.nextFanSpeed(after: fanValue)
        XCTAssertTrue((0...100).contains(expectedFanValue), "FanSpeed request \(expectedFanValue) must stay within 0–100.")
        XCTAssertNotEqual(expectedFanValue, fanValue, "FanSpeed request must change the reported fan value.")
        if !sensorIsWritable {
            try await advanceMoonrakerTime(credentials)
        }
        let fanUpdateCount = observer.updateCount
        try await setSensorValue(
            credentials,
            token: token,
            printerID: printer.id,
            sensorID: fanID,
            quantity: "FanSpeed",
            value: expectedFanValue
        )

        let fanEvent = try observer.waitForUpdate(after: fanUpdateCount, timeout: 30) { event in
            guard let payload = try? Self.jsonObject(event.payload),
                  let sensors = payload["sensors"] as? [[String: Any]] else { return false }
            return event.target == "printerupdated"
                && Self.readingValue(sensors, sensorID: fanID, quantity: "FanSpeed") == expectedFanValue
        }
        let fanPayload = try jsonObject(fanEvent.payload)
        try assertSensorOnlyChange(from: updatedPayload, to: fanPayload, testEmulator: sensorIsWritable)
        // Prove the Heat panel content is loaded before asserting fan controls are absent,
        // so absence cannot pass on an unloaded or read-only panel.
        let heatGroup = app.descendants(matching: .any)["printer.controls.heat-group"]
        XCTAssertTrue(heatGroup.waitForExistence(timeout: 12), "\(printer.name) must show the loaded Heat panel.")
        XCTAssertTrue(
            heatGroup.descendants(matching: .any)["printer.controls.hotend.target"].waitForExistence(timeout: 12),
            "\(printer.name) Heat panel must render its nozzle target before checking fan controls."
        )
        let fanControls = app.descendants(matching: .any)
        for suffix in ["value", "increase", "decrease"] {
            let id = "printer.controls.sensor.\(fanID).FanSpeed.\(suffix)"
            XCTAssertFalse(fanControls[id].exists, "\(id) must not render: fans have no app controls (#3552)")
        }
        attachScreenshot(named: "\(printer.name) live fan update without fan controls")

        var controlRequest = URLRequest(url: credentials.controlURL.appending(path: "/restart-api"))
        controlRequest.httpMethod = "POST"
        controlRequest.setValue("application/json", forHTTPHeaderField: "Content-Type")
        if let reconnectTemperatureValue {
            controlRequest.httpBody = try JSONSerialization.data(withJSONObject: [
                "moonrakerSensor": [
                    "objectName": sensorID,
                    "temperature": reconnectTemperatureValue,
                ],
            ])
        } else {
            controlRequest.httpBody = Data("{}".utf8)
        }
        let (controlData, controlResponse) = try await URLSession.shared.data(for: controlRequest)
        try assertSuccess(controlResponse, data: controlData, operation: "API reconnect/resync")
        let controlResult = try XCTUnwrap(try JSONSerialization.jsonObject(with: controlData) as? [String: Any])
        XCTAssertEqual(controlResult["restarted"] as? Bool, true)
        if reconnectTemperatureValue != nil {
            XCTAssertEqual(controlResult["moonrakerSensorUpdated"] as? Bool, true)
        }

        let reconnectObserver = try await SignalRPrinterUpdateObserver.connect(
            baseURL: credentials.apiURL,
            token: token,
            printerID: printer.id
        )
        defer { reconnectObserver.close() }
        let expectedReconnectSensorValue = reconnectTemperatureValue ?? 0
        let reconnectEvent = try reconnectObserver.waitForUpdate(after: 0, timeout: 30) { event in
            guard let payload = try? Self.jsonObject(event.payload),
                  let sensors = payload["sensors"] as? [[String: Any]] else { return false }
            return event.target == "printerupdated"
                && Self.readingValue(sensors, sensorID: sensorID, quantity: temperatureQuantity)
                    == expectedReconnectSensorValue
        }
        let reconnectPayload = try jsonObject(reconnectEvent.payload)
        XCTAssertEqual(reconnectEvent.target, "printerupdated")
        XCTAssertFalse(
            try XCTUnwrap(reconnectPayload["sensors"] as? [[String: Any]]).isEmpty,
            "The backend must replay its live sensor snapshot after the API reconnects."
        )

        let connectionStatus = app.buttons["connection-status-bar"]
        assertLabelContains(connectionStatus, text: "Connected", timeout: 45)
        if sensorIsWritable {
            assertFieldValue(status, anyOf: ["Off", "0"], timeout: 30)
        }
        attachScreenshot(named: "\(printer.name) reconnect resync")
    }

    // The fixture clock is frozen. Moonraker rejects deltas at or before the last event time.
    private func advanceMoonrakerTime(_ credentials: Credentials) async throws {
        var request = URLRequest(url: credentials.controlURL.appending(path: "/advance-moonraker-time"))
        request.httpMethod = "POST"
        let (data, response) = try await URLSession.shared.data(for: request)
        try assertSuccess(response, data: data, operation: "Moonraker virtual clock advance")
        XCTAssertEqual(try jsonObject(data)["advanced"] as? Bool, true)
    }

    private func updateMoonrakerSensor(
        _ credentials: Credentials,
        objectName: String,
        temperature: Double
    ) async throws {
        var request = URLRequest(url: credentials.controlURL.appending(path: "/moonraker-sensor"))
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try JSONSerialization.data(withJSONObject: [
            "objectName": objectName,
            "temperature": temperature,
        ])
        let (data, response) = try await URLSession.shared.data(for: request)
        try assertSuccess(response, data: data, operation: "Moonraker sensor mutation")
        XCTAssertEqual(try jsonObject(data)["updated"] as? Bool, true)
    }

    /// Next whole-percent FanSpeed (step 1, 0–100) that differs from `current`, even when fractional.
    static func nextFanSpeed(after current: Double) -> Double {
        current >= 100 ? 99 : min(100, max(0, current.rounded(.down) + 1))
    }

    private func setSensorValue(
        _ credentials: Credentials,
        token: String,
        printerID: UUID,
        sensorID: String,
        quantity: String,
        value: Double
    ) async throws {
        let body: [String: Any] = ["quantity": quantity, "value": value]
        // apiRequest uses URL.appending(path:), which percent-encodes this raw path once.
        let path = "/api/printers/\(printerID)/sensors/\(sensorID)"
        _ = try await apiRequest(credentials, token: token, path: path, method: "POST", body: body)
    }

    private func assertLabelContains(_ element: XCUIElement, text: String, timeout: TimeInterval) {
        let expectation = XCTNSPredicateExpectation(
            predicate: NSPredicate(format: "label CONTAINS %@", text),
            object: element
        )
        XCTAssertEqual(XCTWaiter().wait(for: [expectation], timeout: timeout), .completed)
    }

    /// The sensor `.value` element is the tap-to-edit target field (#3547): its label is the
    /// fixed spoken name, so the live reading is its value (the current target placeholder).
    private func assertFieldValueContains(_ element: XCUIElement, text: String, timeout: TimeInterval) {
        assertFieldValue(element, anyOf: [text], timeout: timeout)
    }

    private func assertFieldValue(_ element: XCUIElement, anyOf texts: [String], timeout: TimeInterval) {
        let predicate = NSCompoundPredicate(orPredicateWithSubpredicates: texts.flatMap { text in
            [NSPredicate(format: "value CONTAINS %@", text), NSPredicate(format: "placeholderValue CONTAINS %@", text)]
        })
        let expectation = XCTNSPredicateExpectation(predicate: predicate, object: element)
        XCTAssertEqual(XCTWaiter().wait(for: [expectation], timeout: timeout), .completed,
                       "\(element.identifier) value \(String(describing: element.value)) must contain one of \(texts)")
    }

    private func attachScreenshot(named name: String) {
        let screenshot = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        screenshot.name = name
        screenshot.lifetime = .keepAlways
        add(screenshot)
    }

    private func apiRequest(
        _ credentials: Credentials,
        token: String,
        path: String,
        method: String,
        body: [String: Any]? = nil
    ) async throws -> Data {
        var request = URLRequest(url: credentials.apiURL.appending(path: path))
        request.httpMethod = method
        request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        if let body {
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.httpBody = try JSONSerialization.data(withJSONObject: body)
        }
        let (data, response) = try await URLSession.shared.data(for: request)
        try assertSuccess(response, data: data, operation: "\(method) \(path)")
        return data
    }

    private func replaceText(in field: XCUIElement, with value: String) throws {
        guard field.tapAndWaitForKeyboardFocus() == .completed else {
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: 15,
                userInfo: [NSLocalizedDescriptionKey: "No keyboard focus on \(field.identifier) after three taps."]
            )
        }
        if let current = field.value as? String, current != field.placeholderValue {
            field.typeText(
                String(
                    repeating: XCUIKeyboardKey.delete.rawValue,
                    count: current.count + 10
                )
            )
        }
        field.typeText(value)
    }

    private func assertSuccess(_ response: URLResponse, data: Data, operation: String) throws {
        let httpResponse = try XCTUnwrap(response as? HTTPURLResponse, "\(operation) must return an HTTP response.")
        guard (200..<300).contains(httpResponse.statusCode) else {
            let responseBody = String(data: data, encoding: .utf8) ?? "<non-UTF8 response body>"
            throw NSError(
                domain: "PrinterSensorsLiveBackendUITests",
                code: httpResponse.statusCode,
                userInfo: [
                    NSLocalizedDescriptionKey:
                        "\(operation) returned HTTP \(httpResponse.statusCode): \(responseBody)"
                ]
            )
        }
    }

    private func jsonObject(_ data: Data) throws -> [String: Any] {
        try XCTUnwrap(try JSONSerialization.jsonObject(with: data) as? [String: Any])
    }

    private func assertSensorOnlyChange(
        from previous: [String: Any], to current: [String: Any], testEmulator: Bool,
        file: StaticString = #filePath, line: UInt = #line
    ) throws {
        var sensorFields: Set<String> = ["sensors", "updatedAt", "timestamp", "serverTime"]
        if testEmulator {
            // Each TestEmulator poll remeasures both heaters, even at a constant temperature.
            for (sensorID, prefix) in [("nozzle", "hotend"), ("bed", "bed")] {
                let key = "\(prefix)ObservedAtUtc"
                func observation(_ payload: [String: Any]) throws -> Date {
                    let sensors = try XCTUnwrap(payload["sensors"] as? [[String: Any]])
                    let sensor = try XCTUnwrap(sensors.first { $0["id"] as? String == sensorID })
                    let measured = try XCTUnwrap(Self.readingValue(sensors, sensorID: sensorID, quantity: "Temperature"))
                    XCTAssertEqual(payload["\(prefix)Temp"] as? Double, measured, file: file, line: line)
                    let stamp = try XCTUnwrap(payload[key] as? String)
                    XCTAssertEqual(sensor["lastUpdated"] as? String, stamp, key, file: file, line: line)
                    return try Date(stamp, strategy: Date.ISO8601FormatStyle(includingFractionalSeconds: stamp.contains(".")))
                }
                let before = try observation(previous)
                let after = try observation(current)
                XCTAssertGreaterThanOrEqual(after, before, key, file: file, line: line)
                sensorFields.insert(key)
            }
        }
        for key in Set(previous.keys).union(current.keys).subtracting(sensorFields).sorted() {
            XCTAssertEqual(
                try previous[key].map(canonicalJSON), try current[key].map(canonicalJSON),
                "Sensor-only printerupdated changed \(key).", file: file, line: line
            )
        }
    }

    private func canonicalJSON(_ value: Any) throws -> Data {
        try JSONSerialization.data(withJSONObject: value, options: [.sortedKeys, .fragmentsAllowed])
    }

    nonisolated private static func jsonObject(_ data: Data) throws -> [String: Any] {
        try XCTUnwrap(try JSONSerialization.jsonObject(with: data) as? [String: Any])
    }

    nonisolated private static func readingValue(
        _ sensors: [[String: Any]],
        sensorID: String,
        quantity: String
    ) -> Double? {
        guard let sensor = sensors.first(where: { $0["id"] as? String == sensorID }),
              let readings = sensor["readings"] as? [[String: Any]],
              let reading = readings.first(where: { $0["quantity"] as? String == quantity }) else {
            return nil
        }
        if let value = reading["value"] as? NSNumber {
            return value.doubleValue
        }
        if let value = reading["value"] as? [String: Any] {
            return (value["number"] as? NSNumber)?.doubleValue
        }
        return nil
    }
}

private final class SignalRPrinterUpdateObserver: @unchecked Sendable {
    private static let subscriptionID = "sensor-e2e-subscribe"
    private let condition = NSCondition()
    private let socket: URLSessionWebSocketTask
    private var receiveTask: Task<Void, Never>?
    private var updates: [LivePrinterHubUpdate] = []
    private var receiveError: Error?

    private init(socket: URLSessionWebSocketTask) {
        self.socket = socket
    }

    var updateCount: Int {
        condition.lock()
        defer { condition.unlock() }
        return updates.count
    }

    static func connect(baseURL: URL, token: String, printerID: UUID) async throws -> SignalRPrinterUpdateObserver {
        var negotiateURL = baseURL.appending(path: "/hubs/printers/negotiate")
        var components = URLComponents(url: negotiateURL, resolvingAgainstBaseURL: false)!
        components.queryItems = [URLQueryItem(name: "negotiateVersion", value: "1")]
        negotiateURL = try XCTUnwrap(components.url)
        var request = URLRequest(url: negotiateURL)
        request.httpMethod = "POST"
        request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        let (data, response) = try await URLSession.shared.data(for: request)
        guard let http = response as? HTTPURLResponse, (200..<300).contains(http.statusCode) else {
            throw NSError(domain: "SignalRPrinterUpdateObserver", code: 2, userInfo: [
                NSLocalizedDescriptionKey: "SignalR negotiate did not return a successful HTTP response."
            ])
        }
        let negotiated = try JSONDecoder().decode(NegotiateResponse.self, from: data)
        var socketComponents = URLComponents(url: baseURL, resolvingAgainstBaseURL: false)!
        socketComponents.scheme = socketComponents.scheme == "https" ? "wss" : "ws"
        socketComponents.path = "/hubs/printers"
        socketComponents.queryItems = [URLQueryItem(name: "id", value: negotiated.connectionToken)]
        var socketRequest = URLRequest(url: try XCTUnwrap(socketComponents.url))
        socketRequest.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        let socket = URLSession.shared.webSocketTask(with: socketRequest)
        socket.resume()
        let observer = SignalRPrinterUpdateObserver(socket: socket)
        do {
            try await observer.subscribe(printerID)
        } catch {
            observer.close()
            throw error
        }
        observer.receiveTask = Task.detached { [weak observer] in
            await observer?.receiveUpdates()
        }
        return observer
    }

    private func subscribe(_ printerID: UUID) async throws {
        let timeout = Task {
            try await Task.sleep(for: .seconds(30))
            socket.cancel(with: .goingAway, reason: nil)
        }
        defer { timeout.cancel() }
        try await socket.send(.string("{\"protocol\":\"json\",\"version\":1}\u{001e}"))
        let handshake = try await receiveFrames()
        guard handshake.first?.isEmpty == true else { throw HubError.handshakeFailed }
        for frame in handshake.dropFirst() { try record(frame) }
        let subscription = try JSONSerialization.data(withJSONObject: [
            "type": 1,
            "invocationId": Self.subscriptionID,
            "target": "SubscribeToPrinterAsync",
            "arguments": [printerID.uuidString],
        ])
        try await socket.send(.string(String(decoding: subscription, as: UTF8.self) + "\u{001e}"))
        // The hub replays cached status before completing the invocation. Keep that
        // replay for reconnect, but do not start mutations until group membership is confirmed.
        var subscribed = false
        while !subscribed {
            for frame in try await receiveFrames() {
                if frame["type"] as? Int == 3, frame["invocationId"] as? String == Self.subscriptionID {
                    guard frame["error"] == nil else { throw HubError.subscriptionFailed }
                    subscribed = true
                } else {
                    try record(frame)
                }
            }
        }
    }

    func waitForUpdate(
        after index: Int,
        timeout: TimeInterval,
        matching predicate: (LivePrinterHubUpdate) -> Bool
    ) throws -> LivePrinterHubUpdate {
        condition.lock()
        defer { condition.unlock() }
        let deadline = Date().addingTimeInterval(timeout)
        while true {
            if let receiveError { throw receiveError }
            if updates.count > index,
               let update = updates[index...].first(where: predicate) {
                return update
            }
            guard condition.wait(until: deadline) else {
                throw HubError.updateTimedOut(received: updates.count - index)
            }
        }
    }

    func close() {
        receiveTask?.cancel()
        socket.cancel(with: .normalClosure, reason: nil)
    }

    private func receiveUpdates() async {
        do {
            while !Task.isCancelled {
                for frame in try await receiveFrames() { try record(frame) }
            }
        } catch {
            condition.withLock {
                receiveError = error
                condition.broadcast()
            }
        }
    }

    private enum HubError: Error {
        case handshakeFailed, subscriptionFailed, invalidFrame, closed
        case updateTimedOut(received: Int)
        case transport(Int)
    }

    private func receiveFrames() async throws -> [[String: Any]] {
        let text: String
        let message: URLSessionWebSocketTask.Message
        do {
            message = try await socket.receive()
        } catch {
            // A URLSession error can include the connection token in its request URL.
            throw HubError.transport((error as NSError).code)
        }
        switch message {
        case .string(let value): text = value
        case .data(let data): text = String(decoding: data, as: UTF8.self)
        @unknown default: throw HubError.invalidFrame
        }
        return try text.split(separator: "\u{001e}").map { frame in
            guard let message = try JSONSerialization.jsonObject(with: Data(frame.utf8)) as? [String: Any] else {
                throw HubError.invalidFrame
            }
            return message
        }
    }

    private func record(_ message: [String: Any]) throws {
        if message["type"] as? Int == 7 { throw HubError.closed }
        guard message["target"] as? String == "printerupdated" else { return }
        guard let arguments = message["arguments"] as? [[String: Any]],
              let payload = arguments.first else { throw HubError.invalidFrame }
        let data = try JSONSerialization.data(withJSONObject: payload)
        condition.lock()
        defer { condition.unlock() }
        updates.append(.init(target: "printerupdated", payload: data))
        condition.broadcast()
    }

    private struct NegotiateResponse: Decodable {
        let connectionToken: String
    }
}

/// #3548: gated controls are hidden or disabled with no rendered explanation.
@MainActor
func assertNoLockoutText(
    in app: XCUIApplication, _ context: String,
    file: StaticString = #filePath, line: UInt = #line
) {
    let fragments = [
        "Another printer operation", "Controls are", "locked while", "Command in progress",
        "Command pending", "Unavailable while", "while a print", "while printing",
        "Printer is offline", "Requires Queue.Start"
    ]
    for fragment in fragments {
        let match = app.staticTexts.matching(NSPredicate(format: "label CONTAINS %@", fragment)).firstMatch
        XCTAssertFalse(match.exists, "\(context): rendered lockout text \"\(match.exists ? match.label : fragment)\"", file: file, line: line)
    }
}
