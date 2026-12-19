import XCTest

@MainActor
final class PrinterCardFailureUITests: PrintFarmerUITestCase {
    override var waitsForNavigationReadiness: Bool { true }
    override var additionalLaunchArguments: [String] {
        ["--uitesting-attention-actions"]
    }

    func testFailureAndAttentionArePartOfSingleCardLabel() {
        let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8)
        XCTAssertTrue(farm.exists)
        farm.tap()
        let card = app.buttons["farm-card-10000000-0001-0000-0000-000000000003"]
        XCTAssertTrue(card.waitForExistence(timeout: 8))
        let combined = NSPredicate(format: "label CONTAINS %@ AND label CONTAINS %@",
                                   "Failure suspected:", "1 attention items")
        expectation(for: combined, evaluatedWith: card)
        waitForExpectations(timeout: 8)
        XCTAssertTrue(card.label.contains("Failure suspected"))
        XCTAssertTrue(card.label.contains("The card remains usable when camera data cannot be decoded."))
        XCTAssertEqual(card.descendants(matching: .staticText).count, 0)
    }
}

/// UI tests for deterministic Farm list rendering and stable-ID printer navigation.
@MainActor
final class PrinterListUITests: PrintFarmerUITestCase {
    override var waitsForNavigationReadiness: Bool { true }
    private let printerID = "10000000-0001-0000-0000-000000000001"

    private func openFarm() {
        let farm = shellDestinationButton(
            tabIdentifier: "tab.farm",
            timeout: 8
        )
        XCTAssertTrue(farm.exists)
        farm.tap()
    }

    func testPrinterListDisplayed() {
        openFarm()
        XCTAssertTrue(
            app.staticTexts["navigation.title"].waitForExistence(timeout: 5)
                || app.navigationBars["Farm"].waitForExistence(timeout: 5)
        )

        let printerCard = app.buttons["farm-card-\(printerID)"]
        XCTAssertTrue(
            printerCard.waitForExistence(timeout: 5),
            "The deterministic UI-test fleet should expose its first printer card"
        )
        XCTAssertTrue(printerCard.label.contains("Prusa MK4 #1"))
        XCTAssertTrue(printerCard.label.contains("complete"))
        XCTAssertTrue(printerCard.label.contains("Nozzle"))
        XCTAssertTrue(printerCard.label.contains("Bed"))
        XCTAssertFalse(printerCard.label.lowercased().contains("homed"))
        XCTAssertFalse(printerCard.label.lowercased().contains("coverage"))
        XCTAssertEqual(printerCard.descendants(matching: .staticText).count, 0,
                       "The entire farm card is one VoiceOver element")
    }

    func testInventoryMoreFiltersHasMinimumTouchTarget() {
        let filament = shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8)
        XCTAssertTrue(filament.exists)
        filament.tap()
        let moreFilters = app.buttons["inventory.filter.more"]
        XCTAssertTrue(moreFilters.waitForExistence(timeout: 8))
        XCTAssertGreaterThanOrEqual(moreFilters.frame.width, 44)
        XCTAssertGreaterThanOrEqual(moreFilters.frame.height, 44)
    }

    /// #4199: iOS 27.2 drops More menu item images at AX5, so the active
    /// choices must be marked in their visible, spoken titles instead.
    func testInventoryMoreMenuMarksActiveChoicesInTextAtLargestAccessibilitySize() {
        relaunchAppForTest(additionalArguments: [
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL",
        ])
        let filament = shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8)
        XCTAssertTrue(filament.exists)
        filament.tap()
        let more = app.buttons["inventory.filter.more"]
        XCTAssertTrue(more.waitForExistence(timeout: 8))
        let filters = app.descendants(matching: .any)["inventory.filters"]
        for _ in 0..<3 where more.frame.maxX > filters.frame.maxX {
            filters.swipeLeft()
        }
        XCTAssertTrue(more.isHittable)
        more.tap()

        let noNFC = app.buttons["inventory.filter.no-nfc"]
        XCTAssertTrue(noNFC.waitForExistence(timeout: 5))
        XCTAssertEqual(noNFC.label, "No NFC")
        noNFC.tap()

        more.tap()
        XCTAssertTrue(noNFC.waitForExistence(timeout: 5))
        XCTAssertEqual(noNFC.label, "Selected: No NFC")
        XCTAssertEqual(
            app.buttons.matching(identifier: "inventory.filter.no-nfc").count, 1,
            "The No NFC choice keeps exactly one accessibility identifier"
        )
        attachMoreMenuScreenshot("No NFC selected")

        // ABS is a More menu material on both device families. iOS 27.2 may
        // omit identifiers inside the menu's Section, so fall back to the label.
        let abs = app.buttons.matching(
            NSPredicate(format: "identifier == %@ OR (identifier == '' AND label == %@)",
                        "inventory.filter.material.ABS", "ABS")
        ).firstMatch
        XCTAssertTrue(abs.waitForExistence(timeout: 5), "Overflow materials must remain available")
        abs.tap()

        more.tap()
        let selectedABS = app.buttons.matching(
            NSPredicate(format: "(identifier == %@ OR identifier == '') AND label == %@",
                        "inventory.filter.material.ABS", "Selected: ABS")
        ).firstMatch
        XCTAssertTrue(selectedABS.waitForExistence(timeout: 5), "The active material must be marked in text")
        XCTAssertEqual(noNFC.label, "Selected: No NFC")
        attachMoreMenuScreenshot("ABS and No NFC selected")
    }

    private func attachMoreMenuScreenshot(_ state: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = "Issue 4199 More menu AX5 \(state)"
        attachment.lifetime = .keepAlways
        add(attachment)
    }

    func testTapPrinterNavigatesToDetail() {
        openFarm()
        let printerCard = app.buttons["farm-card-\(printerID)"]
        XCTAssertTrue(printerCard.waitForExistence(timeout: 5))
        printerCard.tap()

        // Query broadly rather than `.scrollViews[...]`: issue #2522
        // restructured the detail root from a single `ScrollView` into the
        // Status/Controls paged host, which can change which concrete
        // element type this identifier bubbles up to.
        let detail = app.descendants(matching: .any)["printer.detail.root.\(printerID)"]
        XCTAssertTrue(
            detail.waitForExistence(timeout: 8),
            "Tapping the stable printer card should open that printer's detail"
        )

        let destination = app.staticTexts["printer.detail.destination.\(printerID)"]
        // Wait rather than a synchronous exists check — on iPad the
        // NavigationSplitView detail column can take longer to fully mount
        // this nested destination text than the parent ScrollView container.
        XCTAssertTrue(destination.waitForExistence(timeout: 5))
        XCTAssertEqual(destination.label, "Prusa MK4 #1, printer detail")
    }

    func testSearchFieldExists() {
        openFarm()
        let searchButton = app.buttons["farm.search"]
        XCTAssertTrue(
            searchButton.waitForExistence(timeout: 5),
            "Farm should expose search from the toolbar"
        )
        // Resolve from hierarchy snapshots, not `.firstMatch`: First Match fetches
        // and logs element by element in one app main-run-loop block, reaching
        // this field last (after the keyboard once it is up), which exposed it
        // to the 20s watchdog (#4102). `.element` fails on duplicates.
        let searchFields = app.searchFields
        XCTAssertEqual(
            searchFields.count, 0,
            "Farm search should stay collapsed until requested"
        )
        searchButton.tap()

        let searchField = searchFields.element
        XCTAssertTrue(
            searchField.waitForExistence(timeout: 5),
            "Farm should expose printer search when the deterministic fleet is loaded"
        )
        XCTAssertEqual(searchFields.count, 1, "Farm should reveal exactly one search field")
        searchField.tap()
        searchField.typeText("Prusa")
        XCTAssertTrue(app.buttons["farm-card-\(printerID)"].exists)
    }
}

/// Regression coverage for #3550: the Farm root title must share the leading
/// inset of the Queue and Filament root titles instead of bleeding off-screen.
@MainActor
class RootTitleAlignmentUITests: PrintFarmerUITestCase {
    override var waitsForNavigationReadiness: Bool { true }

    /// Whether the Farm chip row is expected to overflow a compact window.
    var expectsFarmChipOverflow: Bool { false }

    /// Element that proves which Farm root mounted (live list vs fallback shell).
    var farmRootIdentifier: String { "farm.filter.All" }

    func testFarmTitleSharesQueueAndFilamentLeadingInset() {
        let window = app.windows.firstMatch.frame
        let farm = titleFrame(tab: "tab.farm", title: "Farm")
        let farmRoot = app.descendants(matching: .any)[farmRootIdentifier]
        XCTAssertTrue(farmRoot.waitForExistence(timeout: 8), "Farm must mount \(farmRootIdentifier)")
        if farmRootIdentifier == "farm.filter.All" {
            verifyFarmChipRow(window: window, title: farm)
        }
        let queue = titleFrame(tab: "tab.queue", title: "Queue")
        let filament = titleFrame(tab: "tab.filament", title: "Filament")
        let titles = [("Farm", farm), ("Queue", queue), ("Filament", filament)]

        for (name, title) in titles {
            XCTAssertEqual(title.inNavigationBar, farm.inNavigationBar, "\(name) must use the same title display as Farm")
            XCTAssertGreaterThanOrEqual(
                title.frame.minX - window.minX, 8,
                "\(name) title must keep a standard leading margin; frame=\(title.frame) window=\(window)"
            )
            XCTAssertLessThanOrEqual(
                title.frame.maxX, window.maxX,
                "\(name) title must not be clipped; frame=\(title.frame) window=\(window)"
            )
        }
        // Compact draws a leading-aligned header; regular width uses the
        // system inline navigation bar title, which is centered.
        let anchor: (CGRect) -> CGFloat = farm.inNavigationBar ? { $0.midX } : { $0.minX }
        XCTAssertEqual(anchor(farm.frame), anchor(queue.frame), accuracy: 1, "Farm=\(farm.frame) Queue=\(queue.frame)")
        XCTAssertEqual(anchor(farm.frame), anchor(filament.frame), accuracy: 1, "Farm=\(farm.frame) Filament=\(filament.frame)")
        XCTAssertEqual(farm.frame.minY, queue.frame.minY, accuracy: 1, "Farm and Queue titles share a display mode")
        XCTAssertEqual(farm.frame.minY, filament.frame.minY, accuracy: 1, "Farm and Filament titles share a display mode")
    }

    private func verifyFarmChipRow(window: CGRect, title: (frame: CGRect, inNavigationBar: Bool)) {
        let filters = app.descendants(matching: .any)["farm.filters"]
        let first = app.buttons["farm.filter.All"]
        let filterButtons = app.buttons.matching(
            NSPredicate(format: "identifier BEGINSWITH %@", "farm.filter.")
        )
        XCTAssertTrue(first.waitForExistence(timeout: 5), "Farm filter chips must render")
        XCTAssertGreaterThan(filterButtons.count, 1, "Farm filter chips must render")
        let last = filterButtons.element(boundBy: filterButtons.count - 1)
        XCTAssertTrue(last.exists, "The final Farm filter chip must render")

        if expectsFarmChipOverflow && !title.inNavigationBar {
            XCTAssertGreaterThan(
                last.frame.maxX, window.maxX,
                "Fixture must overflow the chip row; last=\(last.frame) window=\(window)"
            )
            // Scroll affordance: the row bleeds to the screen edges (XCUI frames
            // ignore clipping, so assert the clipping row itself), letting the
            // first off-screen chip peek in instead of ending at the inset.
            XCTAssertEqual(filters.frame.minX, window.minX, accuracy: 0.5,
                           "Chip row must bleed to the leading edge; row=\(filters.frame)")
            XCTAssertEqual(filters.frame.maxX, window.maxX, accuracy: 0.5,
                           "Chip row must bleed to the trailing edge; row=\(filters.frame)")
            XCTAssertLessThan(
                last.frame.minX, window.maxX,
                "Next chip must peek in at the trailing edge; last=\(last.frame) window=\(window)"
            )
        }
        if !title.inNavigationBar {
            XCTAssertEqual(first.frame.minX, title.frame.minX, accuracy: 1,
                           "Resting chips share the title inset; first=\(first.frame) title=\(title.frame)")
        }
        // The farm.filters container is only exposed to XCUI in compact width.
        let bounded = title.inNavigationBar ? [first, last] : [filters, app.staticTexts["navigation.title"]]
        for element in bounded {
            XCTAssertGreaterThanOrEqual(element.frame.minX, window.minX - 0.5, "\(element.frame) left of \(window)")
            XCTAssertLessThanOrEqual(element.frame.maxX, window.maxX + 0.5, "\(element.frame) right of \(window)")
        }

        if expectsFarmChipOverflow && !title.inNavigationBar {
            filters.swipeLeft()
            let scrolled = XCTAttachment(screenshot: app.screenshot())
            scrolled.name = "root-title-farm-chips-scrolled"
            scrolled.lifetime = .keepAlways
            add(scrolled)
            XCTAssertLessThan(first.frame.minX, window.minX + 16,
                              "Scrolled chips must pass under the inset to the screen edge; first=\(first.frame)")
            XCTAssertLessThanOrEqual(filters.frame.maxX, window.maxX + 0.5, "Scrolling must not widen the root")
            filters.swipeRight()
        }
    }

    private func titleFrame(tab: String, title: String) -> (frame: CGRect, inNavigationBar: Bool) {
        let destination = shellDestinationButton(tabIdentifier: tab, timeout: 8)
        XCTAssertTrue(destination.exists, "\(tab) must be reachable")
        destination.tap()

        let labelled = NSPredicate(format: "label == %@", title)
        let compactTitle = app.staticTexts.matching(identifier: "navigation.title")
            .matching(labelled).firstMatch
        let barTitle = app.navigationBars.staticTexts.matching(labelled).firstMatch
        // Poll both shapes so neither size class pays the other's timeout.
        var found: (XCUIElement, Bool)?
        let deadline = Date().addingTimeInterval(8)
        while found == nil && Date() < deadline {
            if compactTitle.exists {
                found = (compactTitle, false)
            } else if barTitle.exists {
                found = (barTitle, true)
            } else {
                RunLoop.current.run(until: Date().addingTimeInterval(0.2))
            }
        }
        guard let (element, inNavigationBar) = found else {
            XCTFail("\(title) title must render")
            return (.zero, false)
        }

        let shot = XCTAttachment(screenshot: app.screenshot())
        shot.name = "root-title-\(title.lowercased())"
        shot.lifetime = .keepAlways
        add(shot)
        return (element.frame, inNavigationBar)
    }
}

/// Larger (non-accessibility) text widens the Farm filter chips past the
/// compact width, which previously widened the whole root and shifted the title.
@MainActor
final class RootTitleAlignmentLargeTypeUITests: RootTitleAlignmentUITests {
    override var additionalLaunchArguments: [String] {
        ["-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryXXXL"]
    }

    override var expectsFarmChipOverflow: Bool { true }

    func testFilamentFilterChipsScrollOnOneLineAtLargeType() {
        let window = app.windows.firstMatch.frame
        let filament = shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8)
        XCTAssertTrue(filament.exists, "Filament must be reachable")
        filament.tap()

        let filters = app.descendants(matching: .any)["inventory.filters"]
        let first = app.buttons["inventory.filter.all"]
        let filterButtons = app.buttons.matching(
            NSPredicate(format: "identifier BEGINSWITH %@", "inventory.filter.")
        )
        XCTAssertTrue(first.waitForExistence(timeout: 8), "Filament filter chips must render")
        XCTAssertGreaterThan(filterButtons.count, 1, "Filament filter chips must render")
        let last = filterButtons.element(boundBy: filterButtons.count - 1)
        XCTAssertTrue(last.exists, "The final Filament filter chip must render")
        XCTAssertEqual(
            first.frame.midY,
            last.frame.midY,
            accuracy: 1,
            "Large-type Filament filters should stay on one row; first=\(first.frame) last=\(last.frame)"
        )
        XCTAssertGreaterThanOrEqual(filters.frame.minX, window.minX - 0.5)
        XCTAssertLessThanOrEqual(filters.frame.maxX, window.maxX + 0.5)

        if app.staticTexts["navigation.title"].exists {
            XCTAssertGreaterThan(
                last.frame.maxX,
                filters.frame.maxX,
                "The compact Filament chip row should scroll when its filters overflow"
            )
            XCTAssertLessThan(
                last.frame.minX,
                filters.frame.maxX,
                "The final Filament chip should peek into the compact viewport"
            )
            let firstMinX = first.frame.minX
            filters.swipeLeft()
            XCTAssertLessThan(
                first.frame.minX,
                firstMinX - 16,
                "Swiping the Filament filter row should scroll its chips"
            )
            let more = app.buttons["inventory.filter.more"]
            XCTAssertTrue(more.isHittable)
            more.tap()
            // iOS 27.2 omits accessibilityIdentifier on menu rows inside a Section;
            // the row keeps its accessible label, so fall back to the open menu's label.
            let petg = app.buttons.matching(
                NSPredicate(format: "identifier == %@ OR (identifier == '' AND label == %@)",
                            "inventory.filter.material.PETG", "PETG")
            ).firstMatch
            XCTAssertTrue(petg.waitForExistence(timeout: 5), "Overflow materials must remain available")
            petg.tap()
            XCTAssertEqual(more.value as? String, "A material filter is active")
        }
    }
}

/// The cold-offline launch mounts the DashboardView fallback NavigationStack,
/// whose Farm title must match Queue and Filament as well.
@MainActor
final class RootTitleAlignmentColdOfflineUITests: RootTitleAlignmentUITests {
    override var additionalLaunchArguments: [String] {
        ["--uitesting-cold-offline-shell"]
    }

    override var farmRootIdentifier: String { "cold-offline-shell" }
}
