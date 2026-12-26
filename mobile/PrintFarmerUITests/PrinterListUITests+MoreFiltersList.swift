import XCTest

/// #4257: at accessibility sizes the Filament More filter opens a list in
/// place of its menu. These tests live in an extension so CI keeps selecting
/// them through `PrinterListUITests`.
extension PrinterListUITests {
    /// #4199, #4256, #4257: at the largest text size More opens a list whose
    /// rows toggle in place. Each active choice is marked in its visible, spoken
    /// title and exposes the selected trait, and Done closes the list.
    func testInventoryMoreListMarksActiveChoicesInTextAtLargestAccessibilitySize() {
        relaunchAppForTest(additionalArguments: [
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL",
        ])
        let more = openInventoryFilters()
        let filters = app.descendants(matching: .any)["inventory.filters"]
        let choices = moreChoices().rows
        let noNFC = choices[choices.count - 1]
        let abs = choices[0]
        revealInFilters(more, in: filters)
        more.tap()

        XCTAssertTrue(revealInMoreList(noNFC, in: choices), "No NFC must be reachable in the More list")
        XCTAssertEqual(noNFC.label, "No NFC")
        XCTAssertFalse(noNFC.isSelected)
        noNFC.tap()
        assertLabel(noNFC, becomes: "Selected: No NFC", "Choosing No NFC must mark it in text, in place")
        XCTAssertTrue(noNFC.isSelected, "#4256: the active No NFC row must expose the selected trait")
        XCTAssertEqual(
            app.buttons.matching(identifier: "inventory.filter.no-nfc").count, 1,
            "The No NFC choice keeps exactly one accessibility identifier"
        )
        attachMoreListScreenshot("No NFC selected")

        // ABS is behind More on both device families. #4165 keeps its identifier
        // on both sides of selection.
        XCTAssertTrue(revealInMoreList(abs, in: choices), "Overflow materials must remain available")
        XCTAssertEqual(abs.label, "ABS")
        XCTAssertFalse(abs.isSelected)
        abs.tap()
        assertLabel(abs, becomes: "Selected: ABS", "The active material must be marked in text")
        XCTAssertTrue(abs.isSelected, "#4256: the active material row must expose the selected trait")
        XCTAssertEqual(app.buttons.matching(identifier: "inventory.filter.material.ABS").count, 1)
        XCTAssertTrue(revealInMoreList(noNFC, in: choices), "No NFC must stay reachable with two active rows")
        XCTAssertEqual(noNFC.label, "Selected: No NFC")
        attachMoreListScreenshot("ABS and No NFC selected")
        closeMoreList()
        XCTAssertEqual(more.label, "More spool filters, including no NFC")
        XCTAssertEqual(more.value as? String, "A material filter is active")

        revealInFilters(more, in: filters)
        more.tap()
        XCTAssertTrue(revealInMoreList(abs, in: choices), "The active material must stay in the reopened list")
        XCTAssertEqual(abs.label, "Selected: ABS")
        XCTAssertTrue(abs.isSelected)
        closeMoreList()
    }

    private func attachMoreListScreenshot(_ state: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = "Issue 4257 More list AX5 \(state)"
        attachment.lifetime = .keepAlways
        add(attachment)
    }

    /// #4257: at the largest text size every More choice is reachable in the
    /// list, wholly shown between its title and pinned Done, before and after
    /// the tallest rows are active. The iPad run covers the popover.
    func testInventoryMoreChoicesReachableAtLargestText() {
        verifyMoreList(orientation: .portrait, capture: "largest")
    }

    /// #4257: landscape leaves the list the least height on iPhone.
    func testInventoryMoreChoicesReachableAtLargestTextInLandscape() {
        verifyMoreList(orientation: .landscapeLeft, capture: "largest-landscape")
    }

    /// #4257: rows toggle in place, so a choice that leaves no matching spool
    /// keeps the list open, and so does undoing it from the empty state.
    func testInventoryMoreListStaysOpenWhenAChoiceEmptiesTheInventory() {
        relaunchAppForTest(additionalArguments: [
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL",
        ])
        let more = openInventoryFilters()
        let filters = app.descendants(matching: .any)["inventory.filters"]
        let choices = moreChoices().rows
        let loaded = app.buttons["inventory.filter.loaded"]
        // No ASA spool is loaded in the demo inventory.
        let asa = choices[1]
        let noMatches = app.staticTexts["No Matching Spools"]
        revealInFilters(loaded, in: filters)
        loaded.tap()
        revealInFilters(more, in: filters)
        more.tap()
        XCTAssertTrue(revealInMoreList(asa, in: choices), "ASA must be reachable in the More list")
        asa.tap()
        assertLabel(asa, becomes: "Selected: ASA", "ASA must toggle in place")
        assertMoreListStaysOpen("Emptying the inventory must not close the list")
        asa.tap()
        assertLabel(asa, becomes: "ASA", "ASA must toggle back in place")
        assertMoreListStaysOpen("Refilling the inventory must not close the list")
        asa.tap()
        assertLabel(asa, becomes: "Selected: ASA", "ASA must toggle in place again")
        closeMoreList()
        XCTAssertTrue(noMatches.waitForExistence(timeout: 5), "Loaded ASA spools must match none")

        revealInFilters(more, in: filters)
        more.tap()
        XCTAssertTrue(revealInMoreList(asa, in: choices), "ASA must be reachable from the empty state")
        asa.tap()
        assertLabel(asa, becomes: "ASA", "Clearing ASA from the empty state must keep the list open")
        assertMoreListStaysOpen("Leaving the empty state must not close the list")
        closeMoreList()
        XCTAssertTrue(noMatches.waitForNonExistence(timeout: 5), "Clearing ASA must restore the loaded spools")
    }

    /// Opens the More list at the largest text size in `orientation` and
    /// reaches every choice with none active and with the target material and
    /// No NFC active, whose two-line titles make the tallest rows. Rows toggle
    /// in place, so the list stays open until Done.
    private func verifyMoreList(orientation: UIDeviceOrientation, capture: String) {
        relaunchAppForTest(additionalArguments: [
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL",
        ])
        // A teardown block, not defer: a failure stops the test without unwinding.
        addTeardownBlock { XCUIDevice.shared.orientation = .portrait }
        XCUIDevice.shared.orientation = orientation
        let more = openInventoryFilters()
        let filters = app.descendants(matching: .any)["inventory.filters"]
        XCTAssertTrue(filters.exists, "The filter row must render")
        let (materials, choices) = moreChoices()
        let petgIsChip = !materials.contains("PETG")
        XCTAssertEqual(
            app.buttons["inventory.filter.material.PETG"].exists, petgIsChip,
            "PETG must \(petgIsChip ? "keep its chip" : "move behind More") at the largest size"
        )
        let target = petgIsChip ? "TPU" : "PETG"
        let targetRow = choices[materials.firstIndex(of: target) ?? 0]
        let noNFC = choices[choices.count - 1]
        attachInventoryScreen("4257-chips-\(capture)")

        revealInFilters(more, in: filters)
        more.tap()
        XCTAssertTrue(moreList.waitForExistence(timeout: 5), "More must open a list at the largest size")
        attachInventoryScreen("4257-more-\(capture)-open")
        assertEveryChoiceReachable(choices, labels: materials + ["No NFC"])
        assertNoNFCSetApart(from: choices[choices.count - 2], noNFC: noNFC)
        attachInventoryScreen("4257-more-\(capture)-last-choice")

        XCTAssertTrue(revealInMoreList(targetRow, in: choices), "\(target) must be reachable in the list")
        targetRow.tap()
        assertLabel(targetRow, becomes: "Selected: \(target)", "\(target) must toggle in place")
        XCTAssertTrue(targetRow.isSelected, "#4256: the active row must expose the selected trait")
        XCTAssertTrue(revealInMoreList(noNFC, in: choices), "No NFC must be reachable in the list")
        noNFC.tap()
        assertLabel(noNFC, becomes: "Selected: No NFC", "No NFC must toggle in place")
        assertEveryChoiceReachable(
            choices, labels: materials.map { $0 == target ? "Selected: \($0)" : $0 } + ["Selected: No NFC"]
        )
        attachInventoryScreen("4257-more-\(capture)-selected")
        closeMoreList()
        XCTAssertEqual(more.value as? String, "A material filter is active")
        XCTAssertEqual(more.label, "More spool filters, including no NFC")

        revealInFilters(more, in: filters)
        more.tap()
        XCTAssertTrue(revealInMoreList(targetRow, in: choices), "The active row must be reachable")
        targetRow.tap()
        assertLabel(targetRow, becomes: target, "\(target) must clear in place")
        XCTAssertTrue(revealInMoreList(noNFC, in: choices), "The active No NFC row must be reachable")
        noNFC.tap()
        assertLabel(noNFC, becomes: "No NFC", "No NFC must clear in place")
        closeMoreList()
        XCTAssertEqual(more.value as? String ?? "", "")
        XCTAssertEqual(more.label, "More spool filters")
    }

    private var moreList: XCUIElement {
        app.descendants(matching: .any)["inventory.filter.more.list"]
    }

    /// The More choices in list order: the materials without a chip, then No
    /// NFC. From XXXL up, compact width keeps only PLA's chip and regular width
    /// keeps PLA's and PETG's. Pass these elements to `revealInMoreList`, which
    /// finds its target among them by identity.
    private func moreChoices() -> (materials: [String], rows: [XCUIElement]) {
        let sizeClass = app.windows.firstMatch.horizontalSizeClass
        XCTAssertNotEqual(sizeClass, .unspecified, "The window must report its width class")
        let materials = sizeClass == .regular ? ["ABS", "ASA", "TPU"] : ["ABS", "ASA", "PETG", "TPU"]
        let rows = materials.map { app.buttons["inventory.filter.material.\($0)"] }
        return (materials, rows + [app.buttons["inventory.filter.no-nfc"]])
    }

    /// The part of the open More list that shows its rows: below the list's
    /// navigation bar and above the opaque footer that pins Done.
    private func moreListViewport() -> CGRect? {
        let bar = app.navigationBars["More Filters"]
        let footer = app.descendants(matching: .any)["inventory.filter.more.footer"]
        guard moreList.exists, bar.exists, footer.exists else { return nil }
        let list = moreList.frame.intersection(app.windows.firstMatch.frame)
        let top = max(list.minY, bar.frame.maxY)
        let bottom = min(list.maxY, footer.frame.minY)
        guard bottom > top else { return nil }
        return CGRect(x: list.minX, y: top, width: list.width, height: bottom - top)
    }

    /// Scrolls the open More list until `target` is wholly shown in its
    /// viewport and hittable. `choices` is the list order, which sets the
    /// direction while `target` is not yet in the hierarchy. Each drag starts
    /// at the middle of the viewport, moves slowly and holds before release,
    /// so the list moves by the drag alone. A drag that starts just under the
    /// bar, over a row scrolled beneath it, can move the landscape sheet
    /// instead of the list on iOS 27.2. The frame is checked before
    /// `isHittable`, which records a failure for an element wholly off screen
    /// on XCTest 27.2.
    private func revealInMoreList(_ target: XCUIElement, in choices: [XCUIElement]) -> Bool {
        guard let index = choices.firstIndex(where: { $0 === target }) else {
            XCTFail("The target must be one of the More choices")
            return false
        }
        XCTAssertTrue(moreList.waitForExistence(timeout: 5), "The More list must be open")
        var checks: [String] = []
        defer {
            let attachment = XCTAttachment(string: checks.joined(separator: "\n"))
            attachment.name = "4257-more-list-reveal-\(index)"
            attachment.lifetime = .keepAlways
            add(attachment)
        }
        for _ in 0..<10 {
            guard let viewport = moreListViewport() else {
                checks.append("no viewport")
                return false
            }
            if target.exists {
                let frame = target.frame
                let shown = viewport.contains(frame) && target.isHittable
                checks.append("\(frame) in \(viewport): \(shown)")
                if shown { return true }
            } else {
                checks.append("absent; viewport \(viewport)")
            }
            let towardEnd: Bool
            let stroke = viewport.height * 0.45
            var distance = stroke
            if target.exists {
                let frame = target.frame
                towardEnd = frame.midY > viewport.midY
                let needed = towardEnd ? frame.maxY - viewport.maxY : viewport.minY - frame.minY
                distance = min(max(needed + 8, 24), stroke)
            } else {
                let present = choices.indices.filter { choices[$0].exists }
                towardEnd = (present.max() ?? -1) < index
            }
            let origin = app.coordinate(withNormalizedOffset: .zero)
            let start = origin.withOffset(CGVector(dx: viewport.midX, dy: viewport.midY))
            let end = start.withOffset(CGVector(dx: 0, dy: towardEnd ? -distance : distance))
            start.press(forDuration: 0.05, thenDragTo: end, withVelocity: .slow, thenHoldForDuration: 0.3)
        }
        return false
    }

    /// Reveals each choice in order and checks its single identifier, title and order.
    private func assertEveryChoiceReachable(_ choices: [XCUIElement], labels: [String]) {
        var previous: XCUIElement?
        for (row, label) in zip(choices, labels) {
            guard revealInMoreList(row, in: choices) else {
                XCTFail("\(label) must be reachable in the More list")
                continue
            }
            XCTAssertEqual(app.buttons.matching(identifier: row.identifier).count, 1, row.identifier)
            XCTAssertEqual(row.label, label)
            if let previous, previous.exists {
                XCTAssertLessThan(previous.frame.minY, row.frame.minY, "\(label) must keep its order")
            }
            previous = row
        }
    }

    /// #4256, #4257: No NFC is its own group after the materials. The gap
    /// between the groups exposes nothing for VoiceOver to announce.
    private func assertNoNFCSetApart(from lastMaterial: XCUIElement, noNFC: XCUIElement) {
        XCTAssertTrue(lastMaterial.exists && noNFC.exists, "The last material must sit just above No NFC")
        guard lastMaterial.exists, noNFC.exists else { return }
        let gap = CGRect(
            x: noNFC.frame.minX, y: lastMaterial.frame.maxY,
            width: noNFC.frame.width, height: noNFC.frame.minY - lastMaterial.frame.maxY
        )
        XCTAssertGreaterThanOrEqual(gap.height, 16, "No NFC must sit in its own group: \(gap)")
        guard let tree = try? app.snapshot() else {
            XCTFail("The open More list must yield an accessibility snapshot")
            return
        }
        var pending = [tree]
        while let element = pending.popLast() {
            pending += element.children
            guard gap.insetBy(dx: -1, dy: -1).contains(element.frame) else { continue }
            XCTAssertTrue(element.label.isEmpty && element.identifier.isEmpty, "\(element)")
            XCTAssertNil(element.value as? String, "The gap between the groups must expose no value")
        }
    }

    private func assertLabel(_ element: XCUIElement, becomes label: String, _ message: String) {
        let changed = XCTNSPredicateExpectation(predicate: NSPredicate(format: "label == %@", label), object: element)
        _ = XCTWaiter().wait(for: [changed], timeout: 5)
        XCTAssertEqual(element.exists ? element.label : "<absent>", label, message)
    }

    /// Checks the list stays in the hierarchy throughout a toggle's animation,
    /// so it was neither dismissed nor dismissed and shown again.
    private func assertMoreListStaysOpen(_ message: String) {
        let deadline = Date().addingTimeInterval(1.5)
        repeat {
            guard moreList.exists else {
                XCTFail(message)
                return
            }
            Thread.sleep(forTimeInterval: 0.05)
        } while Date() < deadline
    }

    /// Closes the More list with its pinned Done.
    private func closeMoreList() {
        let done = app.buttons["inventory.filter.more.done"]
        XCTAssertTrue(done.waitForExistence(timeout: 5), "The More list must offer Done")
        XCTAssertTrue(done.isHittable, "Done must stay on screen while the list scrolls")
        done.tap()
        XCTAssertTrue(moreList.waitForNonExistence(timeout: 5), "Done must close the More list")
    }
}
