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

        // ABS is a More menu material on both device families. #4165 keeps its
        // identifier on iOS 27.2, so query it strictly on both sides of selection.
        let abs = app.buttons["inventory.filter.material.ABS"]
        XCTAssertTrue(abs.waitForExistence(timeout: 5), "Overflow materials must remain available")
        XCTAssertEqual(abs.label, "ABS")
        abs.tap()

        more.tap()
        XCTAssertTrue(abs.waitForExistence(timeout: 5), "The active material must keep its identifier")
        XCTAssertEqual(abs.label, "Selected: ABS", "The active material must be marked in text")
        XCTAssertEqual(app.buttons.matching(identifier: "inventory.filter.material.ABS").count, 1)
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

    /// #4165: an overflow material keeps one stable identifier on both sides of
    /// selection, filters the real inventory, and stays in order ahead of No NFC.
    func testInventoryMoreMaterialKeepsIdentifierAcrossSelection() {
        let more = openInventoryFilters()
        let plaBlack = app.descendants(matching: .any)["inventory.spool.1"]
        let absWhite = app.descendants(matching: .any)["inventory.spool.6"]
        XCTAssertTrue(plaBlack.waitForExistence(timeout: 8), "The unfiltered inventory starts with PLA Black")
        XCTAssertEqual(more.value as? String ?? "", "")
        let filters = app.descendants(matching: .any)["inventory.filters"]
        XCTAssertTrue(filters.exists, "The filter row must render")

        // PLA and PETG keep direct chips at this size on every width.
        XCTAssertTrue(app.buttons["inventory.filter.material.PLA"].exists, "PLA keeps its chip at the default size")
        XCTAssertTrue(app.buttons["inventory.filter.material.PETG"].exists, "PETG keeps its chip at the default size")
        attachInventoryScreen("4165-chips-default")
        let overflow = ["ABS", "ASA", "TPU"]
        let rows = overflow.map { app.buttons["inventory.filter.material.\($0)"] }
        let noNFC = app.buttons["inventory.filter.no-nfc"]
        revealInFilters(more, in: filters)
        more.tap()
        XCTAssertTrue(rows[0].waitForExistence(timeout: 5), "ABS must open in More with its identifier")
        for (material, row) in zip(overflow, rows) {
            XCTAssertTrue(row.exists, "\(material) must keep its identifier in More")
            XCTAssertEqual(app.buttons.matching(identifier: "inventory.filter.material.\(material)").count, 1)
            XCTAssertEqual(row.label, material)
        }
        XCTAssertTrue(noNFC.exists, "No NFC must stay in More")
        let order = (rows + [noNFC]).map(\.frame.minY)
        XCTAssertEqual(order, order.sorted(), "Materials must stay in order ahead of No NFC: \(order)")
        attachInventoryScreen("4165-more-default-open")

        let abs = rows[0]
        waitUntilHittable(abs)
        abs.tap()
        XCTAssertTrue(noNFC.waitForNonExistence(timeout: 5), "Choosing ABS must close More")
        XCTAssertEqual(more.value as? String, "A material filter is active")
        XCTAssertTrue(absWhite.waitForExistence(timeout: 5), "ABS White must remain after filtering")
        XCTAssertTrue(plaBlack.waitForNonExistence(timeout: 5), "PLA Black must be filtered out")

        revealInFilters(more, in: filters)
        more.tap()
        XCTAssertTrue(abs.waitForExistence(timeout: 5), "The selected ABS row must keep its identifier")
        XCTAssertEqual(app.buttons.matching(identifier: "inventory.filter.material.ABS").count, 1)
        XCTAssertEqual(abs.label, "ABS")
        attachInventoryScreen("4165-more-default-selected")
        waitUntilHittable(abs)
        abs.tap()
        XCTAssertTrue(noNFC.waitForNonExistence(timeout: 5), "Deselecting ABS must close More")
        XCTAssertEqual(more.value as? String ?? "", "")
        XCTAssertTrue(plaBlack.waitForExistence(timeout: 5), "Deselecting ABS must restore PLA Black")
        XCTAssertTrue(absWhite.waitForExistence(timeout: 5), "ABS White must be back before choosing PLA")

        // A direct chip also keeps one identifier on both sides of selection.
        let pla = app.buttons["inventory.filter.material.PLA"]
        revealInFilters(pla, in: filters)
        pla.tap()
        XCTAssertTrue(absWhite.waitForNonExistence(timeout: 5), "Choosing PLA must filter out ABS White")
        XCTAssertTrue(plaBlack.exists, "PLA Black must remain after choosing PLA")
        XCTAssertEqual(app.buttons.matching(identifier: "inventory.filter.material.PLA").count, 1)
        XCTAssertEqual(pla.label, "PLA")
        XCTAssertEqual(more.value as? String ?? "", "", "A direct chip must not mark More active")
        attachInventoryScreen("4165-chip-default-selected")
        revealInFilters(pla, in: filters)
        pla.tap()
        XCTAssertTrue(absWhite.waitForExistence(timeout: 5), "Deselecting PLA must restore ABS White")
        XCTAssertEqual(app.buttons.matching(identifier: "inventory.filter.material.PLA").count, 1)
        XCTAssertEqual(pla.label, "PLA")
        attachInventoryScreen("4165-chip-default-deselected")
    }

    /// #4165: at XXXL, the first size that moves PETG behind More on compact
    /// width, every More choice keeps its identifier across selection.
    func testInventoryMoreChoicesKeepIdentifiersAtExtraLargeText() {
        verifyMoreChoices(contentSize: "UICTContentSizeCategoryXXXL", capture: "extra-large", selectedPrefix: "")
    }

    /// #4165: at the largest text size every More choice stays reachable by its
    /// identifier by scrolling the menu. #4199 marks the selected choice in its title there.
    func testInventoryMoreChoicesReachableAtLargestText() {
        verifyMoreChoices(
            contentSize: "UICTContentSizeCategoryAccessibilityXXXL", capture: "largest", selectedPrefix: "Selected: "
        )
    }

    /// Reaches every More choice by its identifier without choosing No NFC, then
    /// filters the real inventory by one overflow material and clears it again.
    private func verifyMoreChoices(contentSize: String, capture: String, selectedPrefix: String) {
        relaunchAppForTest(additionalArguments: ["-UIPreferredContentSizeCategoryName", contentSize])
        let more = openInventoryFilters()
        let filters = app.descendants(matching: .any)["inventory.filters"]
        XCTAssertTrue(filters.exists, "The filter row must render")
        // Compact width moves PETG behind More from XXXL up; regular width keeps its chip.
        let sizeClass = app.windows.firstMatch.horizontalSizeClass
        XCTAssertNotEqual(sizeClass, .unspecified, "The window must report its width class")
        let petgIsChip = sizeClass == .regular
        XCTAssertEqual(
            app.buttons["inventory.filter.material.PETG"].exists, petgIsChip,
            "PETG must \(petgIsChip ? "keep its chip" : "move behind More") at \(contentSize) on \(sizeClass) width"
        )
        XCTAssertTrue(app.buttons["inventory.filter.material.PLA"].exists, "PLA keeps its chip at \(contentSize)")
        attachInventoryScreen("4165-chips-\(capture)")
        let overflow = petgIsChip ? ["ABS", "ASA", "TPU"] : ["ABS", "ASA", "PETG", "TPU"]
        let target = petgIsChip ? (material: "TPU", spool: 7) : (material: "PETG", spool: 3)
        let plaBlack = app.descendants(matching: .any)["inventory.spool.1"]
        let targetSpool = app.descendants(matching: .any)["inventory.spool.\(target.spool)"]
        XCTAssertTrue(plaBlack.waitForExistence(timeout: 8), "The unfiltered inventory starts with PLA Black")
        revealInFilters(more, in: filters)

        let rows = overflow.map { app.buttons["inventory.filter.material.\($0)"] }
        let noNFC = app.buttons["inventory.filter.no-nfc"]
        let choices = rows + [noNFC]
        more.tap()
        XCTAssertTrue(rows[0].waitForExistence(timeout: 5), "ABS must open in More with its identifier")
        attachInventoryScreen("4165-more-\(capture)-open")
        var previous: XCUIElement?
        for (index, row) in choices.enumerated() {
            let identifier = index < overflow.count
                ? "inventory.filter.material.\(overflow[index])" : "inventory.filter.no-nfc"
            XCTAssertTrue(revealInMoreMenu(row, using: choices), "\(identifier) must be reachable by scrolling More")
            XCTAssertEqual(app.buttons.matching(identifier: identifier).count, 1, identifier)
            XCTAssertEqual(row.label, index < overflow.count ? overflow[index] : "No NFC")
            if let previous {
                XCTAssertTrue(previous.exists, "The choice before \(identifier) must stay in More")
                XCTAssertLessThan(previous.frame.minY, row.frame.minY, "\(identifier) must keep its order")
            }
            previous = row
        }
        attachInventoryScreen("4165-more-\(capture)-last-choice")
        XCTAssertEqual(more.value as? String ?? "", "", "Reaching No NFC must not choose it")
        if noNFC.exists {
            // Dismiss outside the menu so No NFC is never used to close it.
            dismissMoreOutside(avoiding: choices + [more, filters], record: "4165-more-\(capture)-dismissal")
        }
        XCTAssertTrue(noNFC.waitForNonExistence(timeout: 5), "More must close without a choice")
        XCTAssertEqual(more.value as? String ?? "", "")
        XCTAssertEqual(more.label, "More spool filters")

        let targetRow = app.buttons["inventory.filter.material.\(target.material)"]
        revealInFilters(more, in: filters)
        more.tap()
        XCTAssertTrue(waitForMenu(choices), "More must reopen with its choices")
        XCTAssertTrue(revealInMoreMenu(targetRow, using: choices), "\(target.material) must be reachable in More")
        targetRow.tap()
        XCTAssertTrue(noNFC.waitForNonExistence(timeout: 5), "Choosing \(target.material) must close More")
        XCTAssertEqual(more.value as? String, "A material filter is active")
        XCTAssertTrue(targetSpool.waitForExistence(timeout: 5), "Spool \(target.spool) must remain after filtering")
        XCTAssertTrue(plaBlack.waitForNonExistence(timeout: 5), "PLA Black must be filtered out")
        attachInventoryScreen("4165-more-\(capture)-filtered")

        revealInFilters(more, in: filters)
        more.tap()
        XCTAssertTrue(waitForMenu(choices), "More must reopen with its choices")
        XCTAssertTrue(revealInMoreMenu(targetRow, using: choices), "The selected row must be reachable")
        XCTAssertTrue(targetRow.exists, "The selected \(target.material) row must keep its identifier")
        XCTAssertEqual(
            app.buttons.matching(identifier: "inventory.filter.material.\(target.material)").count, 1
        )
        XCTAssertEqual(targetRow.label, selectedPrefix + target.material)
        attachInventoryScreen("4165-more-\(capture)-selected")
        targetRow.tap()
        XCTAssertTrue(noNFC.waitForNonExistence(timeout: 5), "Deselecting must close More")
        XCTAssertEqual(more.value as? String ?? "", "")
        XCTAssertTrue(plaBlack.waitForExistence(timeout: 5), "Deselecting must restore PLA Black")
    }

    private func openInventoryFilters() -> XCUIElement {
        let filament = shellDestinationButton(tabIdentifier: "tab.filament", timeout: 8)
        XCTAssertTrue(filament.exists, "Filament must be reachable")
        filament.tap()
        let more = app.buttons["inventory.filter.more"]
        XCTAssertTrue(more.waitForExistence(timeout: 8), "The More filter must render")
        return more
    }

    /// The menu's open animation can briefly report its rows as not hittable.
    private func waitUntilHittable(_ element: XCUIElement) {
        let hittable = expectation(for: NSPredicate(format: "isHittable == true"), evaluatedWith: element)
        wait(for: [hittable], timeout: 5)
    }

    /// Drags the open More menu by one row from a drawn row until `target` is
    /// drawn inside the menu and hittable. Menu rows report unclipped frames:
    /// at the largest size No NFC lies below the menu's visible edge yet inside
    /// the window, so only the menu's clipping containers bound what is drawn.
    /// The drag starts on the drawn row nearest the side it moves toward, so it
    /// stays inside the menu. Each call records its checks under the target's
    /// identifier. These helpers check the frame before `isHittable`: for an
    /// element wholly off screen, XCTest 27.2 records an "activation point
    /// invalid" failure instead of returning false.
    private func revealInMoreMenu(_ target: XCUIElement, using rows: [XCUIElement]) -> Bool {
        let window = app.windows.firstMatch.frame
        var checks: [String] = []
        var record = "4165-more-reveal"
        func revealed() -> Bool {
            guard target.exists else {
                checks.append("target missing")
                return false
            }
            let frame = target.frame
            record = "4165-more-reveal-\(target.identifier)"
            guard let menu = menuViewport(of: target, in: window) else {
                checks.append("\(target.identifier) \(frame) has no menu container")
                return false
            }
            let drawn = menu.contains(frame) && target.isHittable
            checks.append("\(target.identifier) \(frame) in \(menu): \(drawn)")
            return drawn
        }
        func isDrawnHandle(_ row: XCUIElement) -> Bool {
            guard row.exists, let menu = menuViewport(of: row, in: window) else { return false }
            return menu.contains(CGPoint(x: row.frame.midX, y: row.frame.midY)) && row.isHittable
        }
        defer {
            let attachment = XCTAttachment(string: checks.joined(separator: "\n"))
            attachment.name = record
            attachment.lifetime = .keepAlways
            add(attachment)
        }
        for _ in 0..<8 {
            if revealed() { return true }
            let towardTop = target.exists && target.frame.maxY < window.midY
            guard let handle = (towardTop ? rows : rows.reversed()).first(where: isDrawnHandle) else { return false }
            let start = handle.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
            let offset = towardTop ? handle.frame.height : -handle.frame.height
            start.press(forDuration: 0.05, thenDragTo: start.withOffset(CGVector(dx: 0, dy: offset)))
        }
        return revealed()
    }

    /// The part of the window the open menu draws `row` in: the window clipped
    /// by every container that holds `row`. Nil when no container lies inside
    /// the window and is smaller than it, so the window alone never passes.
    private func menuViewport(of row: XCUIElement, in window: CGRect) -> CGRect? {
        let frames = app.otherElements.containing(.button, identifier: row.identifier)
            .allElementsBoundByIndex.map(\.frame)
        guard frames.contains(where: { $0 != window && window.contains($0) }) else { return nil }
        return frames.reduce(window) { $0.intersection($1) }
    }

    /// Scrolls the filter row toward `element` until it is wholly on screen and hittable.
    private func revealInFilters(_ element: XCUIElement, in filters: XCUIElement) {
        let window = app.windows.firstMatch.frame
        for _ in 0..<4 where !(window.contains(element.frame) && element.isHittable) {
            if element.frame.minX < window.minX { filters.swipeRight() } else { filters.swipeLeft() }
        }
        XCTAssertTrue(
            window.contains(element.frame) && element.isHittable,
            "\(element.identifier) must be reachable in the filter row: \(element.frame)"
        )
    }

    private func waitForMenu(_ choices: [XCUIElement]) -> Bool {
        let deadline = Date().addingTimeInterval(5)
        repeat {
            if choices.contains(where: \.exists) { return true }
            Thread.sleep(forTimeInterval: 0.1)
        } while Date() < deadline
        return false
    }

    /// Taps the first candidate point that lies outside every menu row, the
    /// More button and the filter row, so dismissal never picks a choice, and
    /// records that point with the frames it avoided.
    private func dismissMoreOutside(avoiding elements: [XCUIElement], record name: String) {
        let frames = elements.filter(\.exists).map(\.frame)
        let candidates = [
            CGVector(dx: 0.02, dy: 0.5), CGVector(dx: 0.98, dy: 0.5),
            CGVector(dx: 0.02, dy: 0.3), CGVector(dx: 0.98, dy: 0.3),
        ]
        let outside = candidates.map { app.coordinate(withNormalizedOffset: $0) }.first { point in
            !frames.contains { $0.insetBy(dx: -8, dy: -8).contains(point.screenPoint) }
        }
        let attachment = XCTAttachment(
            string: "point \(outside.map { "\($0.screenPoint)" } ?? "none")\navoided \(frames)"
        )
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
        guard let outside else {
            XCTFail("No dismissal point lies outside the open menu: \(frames)")
            return
        }
        outside.tap()
    }

    private func attachInventoryScreen(_ name: String) {
        let attachment = XCTAttachment(data: app.screenshot().pngRepresentation, uniformTypeIdentifier: "public.png")
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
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
            let petg = app.buttons["inventory.filter.material.PETG"]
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
