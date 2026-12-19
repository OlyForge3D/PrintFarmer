import XCTest

/// N3552-01 (#3561): pushing printer detail must not leave a blank band above
/// its "‹ Farm" header. The detail header replaces the root header in place, so
/// both sit directly below the top safe area on iPhone (compact header) and
/// at the root navigation bar's position on iPad.
@MainActor
final class PrinterDetailHeaderUITests: PrinterDetailPanelsUITests.Issue3259MockupTestBase {
    override var waitsForNavigationReadiness: Bool { true }
    override var additionalLaunchArguments: [String] {
        ["-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL"]
    }

    func testIdleDetailHeaderStartsWhereRootHeaderStarts() {
        let farm = shellDestinationButton(tabIdentifier: "tab.farm", timeout: 8)
        XCTAssertTrue(farm.exists, "The Farm destination must be reachable")
        farm.tap()

        let compactTitle = app.staticTexts["navigation.title"]
        let rootBar = app.navigationBars["Farm"]
        // Poll both shapes so neither size class pays the other's timeout.
        var isCompact: Bool?
        let deadline = Date().addingTimeInterval(8)
        while isCompact == nil && Date() < deadline {
            if compactTitle.exists {
                isCompact = true
            } else if rootBar.exists {
                isCompact = false
            } else {
                RunLoop.current.run(until: Date().addingTimeInterval(0.2))
            }
        }
        guard let isCompact else {
            XCTFail("The Farm root must show its compact header or navigation bar")
            return
        }
        attach("root")
        // Compact header: 52pt, title centered. Regular: the root nav bar's top.
        let rootAnchor = isCompact ? compactTitle.frame.midY - 26 : rootBar.frame.minY

        let card = app.buttons
            .matching(NSPredicate(format: "identifier BEGINSWITH %@", "farm-card-"))
            .firstMatch
        XCTAssertTrue(card.waitForExistence(timeout: 8), "The deterministic fleet must expose a printer card")
        card.tap()

        let back = app.buttons["printer.detail.farm"]
        XCTAssertTrue(back.waitForExistence(timeout: 8))
        XCTAssertEqual(back.label, "‹ Farm")
        let identity = app.otherElements["printer.detail.identity"]
        XCTAssertTrue(identity.waitForExistence(timeout: 8))
        attach("detail")

        // Detail header: 48pt with the 44pt back button centered (top + 2).
        let detailAnchor = back.frame.minY - 2
        XCTAssertEqual(
            detailAnchor, rootAnchor, accuracy: 4,
            "No blank band may sit above ‹ Farm: back=\(back.frame) rootAnchor=\(rootAnchor)"
        )
        XCTAssertLessThanOrEqual(back.frame.maxY, identity.frame.minY + 1, "The header must stay above the printer identity")
    }

    func testStatusShowsModelAndTemperaturesWithSnapshotCamera() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-issue3496-camera-snapshot"
        ])
        let card = app.buttons["farm-card-10000000-0001-0000-0000-000000000001"]
        XCTAssertTrue(card.waitForExistence(timeout: 8))
        card.tap()

        let model = app.images["printer.detail.camera.media"]
        let switchMedia = app.buttons["printer.detail.media.switch"]
        XCTAssertTrue(model.waitForExistence(timeout: 8))
        XCTAssertTrue(switchMedia.waitForExistence(timeout: 8))
        XCTAssertEqual(model.label, "Current print preview")
        XCTAssertEqual(switchMedia.label, "Show camera")
        XCTAssertGreaterThanOrEqual(switchMedia.frame.height, 44)
        let status = app.descendants(matching: .any)["printer.detail.panel.status"]
        for label in ["Hotend, measured 215°C, target 215°C", "Bed, measured 60°C, target 60°C"] {
            XCTAssertTrue(status.descendants(matching: .any).matching(NSPredicate(format: "label == %@", label))
                .firstMatch.waitForExistence(timeout: 5), label)
        }
        attach("printing-model-and-temperatures")

        switchMedia.tap()
        let refresh = app.buttons["printer.detail.camera.refresh"]
        XCTAssertTrue(refresh.waitForExistence(timeout: 5))
        XCTAssertEqual(switchMedia.label, "Show model")
        refresh.tap()
        let selector = app.descendants(matching: .any)["printer.detail.panel.selector"].firstMatch
        selector.buttons["Control"].tap()
        XCTAssertTrue(app.descendants(matching: .any)["printer.detail.panel.control"].waitForExistence(timeout: 5))
        selector.buttons["Status"].tap()
        XCTAssertTrue(refresh.waitForExistence(timeout: 5), "The same job keeps the selected camera")
        XCTAssertEqual(switchMedia.label, "Show model")
        switchMedia.tap()
        XCTAssertTrue(model.waitForExistence(timeout: 5))
        XCTAssertEqual(model.label, "Current print preview")
        XCTAssertFalse(refresh.exists, "Snapshot controls belong to the camera, not to the model")
    }

    func testLandscapeSnapshotKeepsRunActionsAboveStatusPageEdge() {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
            "--uitesting-issue3496-camera-snapshot",
            "-cameraRotation-10000000-0001-0000-0000-000000000001", "0"
        ])
        let card = app.buttons["farm-card-10000000-0001-0000-0000-000000000001"]
        XCTAssertTrue(card.waitForExistence(timeout: 8))
        card.tap()
        let switchMedia = app.buttons["printer.detail.media.switch"]
        XCTAssertTrue(switchMedia.waitForExistence(timeout: 8))
        switchMedia.tap()
        let snapshot = app.images["Printer camera snapshot"]
        XCTAssertTrue(snapshot.waitForExistence(timeout: 8))
        XCTAssertGreaterThan(snapshot.frame.width, snapshot.frame.height)
        // XCUI subtracts fractional screen edges; a 44pt frame can read as 43.99999999999997.
        let minimumHeight: CGFloat = 44
        XCTAssertGreaterThanOrEqual(switchMedia.frame.height, minimumHeight - 4 * minimumHeight.ulp)
        let status = app.descendants(matching: .any)["printer.detail.panel.status"]
        for action in ["pause", "cancel"] {
            let button = status.buttons["printer.detail.control.\(action)"]
            XCTAssertTrue(button.waitForExistence(timeout: 5))
            XCTAssertTrue(button.isHittable, action)
            XCTAssertLessThanOrEqual(button.frame.maxY, status.frame.maxY + 1, action)
        }
        if UIDevice.current.userInterfaceIdiom == .phone {
            app.otherElements["printer.detail.identity"].swipeLeft()
            let queue = app.buttons["tab.queue"]
            XCTAssertTrue(queue.waitForExistence(timeout: 5))
            XCTAssertTrue(queue.isSelected)
            app.buttons["tab.farm"].tap()
            XCTAssertTrue(snapshot.waitForExistence(timeout: 5))
            XCTAssertEqual(switchMedia.label, "Show model")
        }
    }

    func testUnavailableModelCanBeRetriedOnStatusAtLargestTextSize() {
        app.launchArguments.removeAll {
            $0 == "-UIPreferredContentSizeCategoryName" || $0 == "UICTContentSizeCategoryL"
        }
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-issue3496-camera-snapshot",
            "--uitesting-retry-model-preview", "-pf_theme_mode", "dark",
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL"
        ])
        openFarmCard("10000000-0001-0000-0000-000000000001")
        XCTAssertTrue(
            app.descendants(matching: .any)["printer.detail.root.10000000-0001-0000-0000-000000000001"]
                .waitForExistence(timeout: 8),
            "The dock-aware Farm tap must reach the requested printer before checking its preview."
        )

        let retry = app.buttons["printer.detail.media.retry"]
        XCTAssertTrue(retry.waitForExistence(timeout: 8))
        XCTAssertEqual(retry.label, "Retry model preview")
        let title = app.staticTexts["printer.detail.camera.title"]
        XCTAssertEqual(title.label, "Camera")
        for id in ["printer.detail.camera.rotate", "printer.detail.camera.refresh"] {
            let control = app.buttons[id]
            XCTAssertTrue(control.isHittable)
            XCTAssertGreaterThanOrEqual(control.frame.minX, title.frame.maxX)
            // XCUI frame subtraction can report a 44pt edge as 43.99999999999994.
            XCTAssertGreaterThanOrEqual(control.frame.width + 1e-9, 44)
            XCTAssertGreaterThanOrEqual(control.frame.height + 1e-9, 44)
        }
        attach("largest-text-camera-header")
        let status = app.descendants(matching: .any)["printer.detail.panel.status"]
        for _ in 0..<4 where !retry.isHittable { status.swipeUp() }
        XCTAssertTrue(retry.isHittable)
        retry.tap()
        let model = app.images["printer.detail.camera.media"]
        XCTAssertTrue(model.waitForExistence(timeout: 8))
        XCTAssertEqual(model.label, "Current print preview")
        XCTAssertEqual(app.buttons["printer.detail.media.switch"].label, "Show camera")
        XCTAssertFalse(retry.exists)
    }

    private func attach(_ name: String) {
        let shot = XCTAttachment(screenshot: app.screenshot())
        shot.name = "Issue 3561 \(UIDevice.current.userInterfaceIdiom == .pad ? "iPad" : "iPhone") \(name)"
        shot.lifetime = .keepAlways
        add(shot)
    }
}
