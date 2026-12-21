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
        XCTAssertFalse(noNFC.isSelected)
        noNFC.tap()

        more.tap()
        XCTAssertTrue(noNFC.waitForExistence(timeout: 5))
        XCTAssertEqual(noNFC.label, "Selected: No NFC")
        XCTAssertTrue(noNFC.isSelected, "#4256: the active No NFC row must expose the selected trait")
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
        XCTAssertFalse(abs.isSelected)
        abs.tap()

        more.tap()
        XCTAssertTrue(abs.waitForExistence(timeout: 5), "The active material must keep its identifier")
        XCTAssertEqual(abs.label, "Selected: ABS", "The active material must be marked in text")
        XCTAssertTrue(abs.isSelected, "#4256: the active material row must expose the selected trait")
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
        let all = app.buttons["inventory.filter.all"]
        assertChip(all, selected: true, "All")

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
        XCTAssertFalse((rows + [noNFC]).contains(where: \.isSelected), "No More choice is active yet")
        assertSilentSeparator(between: rows[rows.count - 1], and: noNFC)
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
        // #4256: at this size only a checkmark shows the active row, so it must
        // also carry the selected trait for VoiceOver.
        XCTAssertTrue(abs.isSelected, "The active ABS row must expose the selected trait")
        XCTAssertFalse(rows[1].isSelected || noNFC.isSelected, "Only the active row is selected")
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
        assertChip(pla, selected: true, "PLA")
        assertChip(all, selected: false, "All")
        attachInventoryScreen("4165-chip-default-selected")
        revealInFilters(pla, in: filters)
        pla.tap()
        XCTAssertTrue(absWhite.waitForExistence(timeout: 5), "Deselecting PLA must restore ABS White")
        XCTAssertEqual(app.buttons.matching(identifier: "inventory.filter.material.PLA").count, 1)
        XCTAssertEqual(pla.label, "PLA")
        assertChip(pla, selected: false, "PLA")
        assertChip(all, selected: true, "All")
        attachInventoryScreen("4165-chip-default-deselected")
    }

    /// #4256: a filter chip shows its state only by colour, so it also exposes
    /// the selected trait and a spoken value.
    private func assertChip(_ chip: XCUIElement, selected: Bool, _ name: String) {
        XCTAssertEqual(chip.isSelected, selected, "The \(name) chip must expose its selected trait")
        XCTAssertEqual(
            chip.value as? String, selected ? "Selected" : "Not selected",
            "The \(name) chip must expose its state as a value"
        )
    }

    /// #4256: the divider between the materials and No NFC is one hairline that
    /// exposes no label, value or identifier, so VoiceOver has nothing on it to
    /// announce. Whether focus stops there is native behaviour XCTest cannot see.
    private func assertSilentSeparator(between above: XCUIElement, and below: XCUIElement) {
        let gap = CGRect(
            x: below.frame.minX, y: above.frame.maxY,
            width: below.frame.width, height: below.frame.minY - above.frame.maxY
        ).insetBy(dx: -1, dy: -1)
        guard let tree = try? app.snapshot() else {
            XCTFail("The open More menu must yield an accessibility snapshot")
            return
        }
        var pending = [tree]
        var separators: [XCUIElementSnapshot] = []
        while let element = pending.popLast() {
            pending += element.children
            if element.frame.height <= 2, gap.contains(element.frame) { separators.append(element) }
        }
        XCTAssertEqual(separators.count, 1, "One divider must sit between \(above.frame) and \(below.frame)")
        for separator in separators {
            XCTAssertEqual(separator.elementType, .other)
            XCTAssertTrue(separator.label.isEmpty && separator.identifier.isEmpty, "\(separator)")
            XCTAssertNil(separator.value as? String, "The divider must expose no value")
        }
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
        assertSilentSeparator(between: rows[rows.count - 1], and: noNFC)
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
        XCTAssertTrue(targetRow.isSelected, "#4256: the active row must expose the selected trait")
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
    /// records that point with the frames it avoided. Candidates sit 4 pt inside
    /// the window's side edges: a compact menu leaves only a 16 pt gutter, so a
    /// fixed fraction of the width fell inside the rows' margin on the 402 pt
    /// iPhone 17 (H4165D-05).
    private func dismissMoreOutside(avoiding elements: [XCUIElement], record name: String) {
        let frames = elements.filter(\.exists).map(\.frame)
        let edge = 4 / app.windows.firstMatch.frame.width
        let candidates = [
            CGVector(dx: edge, dy: 0.5), CGVector(dx: 1 - edge, dy: 0.5),
            CGVector(dx: edge, dy: 0.3), CGVector(dx: 1 - edge, dy: 0.3),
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
