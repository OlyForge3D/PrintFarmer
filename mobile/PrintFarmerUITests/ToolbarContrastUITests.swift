import XCTest

/// iOS 27 toolbar contrast and fit (#4218, #4224, catalog 05-scan). Kept out of
/// ScanStationUITests so the XCUI shard that runs Scan stays inside its budget.
@MainActor
final class ToolbarContrastUITests: ScanInteractionTestCase {
    /// Catalog 05-scan: the full native audit (as the catalog runs it) changes
    /// text size live; Scan's rows must not be left over the wrong fill.
    func testScanSheetPassesNativeContrastAuditAcrossTextSizeRoundTrip() throws {
        relaunchAppForTest(additionalArguments: [
            "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
            "-pf_theme_mode", "dark", "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL",
            "-AppleLanguages", "(en)", "-AppleLocale", "en_US",
        ])
        XCUIDevice.shared.orientation = .portrait
        try spoolTap(app.buttons["navigation.scan"])
        try spoolRequire(app.buttons["scan.nfc"])
        var issues: [String] = []
        try app.performAccessibilityAudit(for: .all) { issue in
            if issue.auditType == .contrast {
                issues.append("\(issue.compactDescription): \(issue.element?.label ?? "unavailable")")
            }
            return true
        }
        XCTAssertEqual(issues, [])
    }

    /// #4218, #4224: at AX3 and AX5 the opaque bar actions and inline titles fit.
    func testOpaqueBarActionsFitAtAccessibilitySizes() throws {
        continueAfterFailure = true
        let base = app.launchArguments
        let sites: [(name: String, arguments: [String], open: String, bar: String, buttons: [String])] = [
            ("link-nfc-tag", [
                "--uitesting-add-spool-lifecycle", "--uitesting-sheet-lifecycle", "--uitesting-add-spool-unlinked-nfc"
            ], "scan.nfc", "Link NFC Tag", ["Cancel", "Create spool"]),
            ("map-barcode", ["--uitesting-scan-code", "4006381333931"], "scan.primary", "Map Barcode", []),
        ]
        for size in ["AccessibilityXL", "AccessibilityXXXL"] {
            for site in sites {
                app.launchArguments = base
                relaunchAppForTest(additionalArguments: [
                    "--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots",
                    "-pf_theme_mode", "light",
                    "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategory\(size)",
                ] + site.arguments)
                XCUIDevice.shared.orientation = .portrait
                try spoolTap(app.buttons["navigation.scan"])
                // Accessibility sizes push later Scan rows below the fold.
                let entry = app.buttons[site.open]
                for _ in 0..<6 where !(entry.exists && entry.isHittable) {
                    app.swipeUp()
                }
                try spoolTap(entry)
                let bar = app.navigationBars[site.bar]
                try spoolRequire(bar)
                assertNavigationBarFits(
                    bar, title: site.bar, buttons: site.buttons, in: app, name: "\(site.name)-\(size)"
                )
                if site.name == "map-barcode" {
                    // The sole inline Skip (#4165) continues into Barcode Intake, whose title is now inline (#4224).
                    let skips = app.buttons.matching(identifier: "mapBarcode.skip")
                    XCTAssertFalse(bar.buttons["Skip"].exists, "\(size): Skip must leave the bar for the inline Skip")
                    XCTAssertEqual(skips.count, 1, "\(size): exactly one inline Skip")
                    try spoolTap(skips.firstMatch)
                    let intake = app.navigationBars["Barcode Intake"]
                    try spoolRequire(intake)
                    assertNavigationBarFits(
                        intake, title: "Barcode Intake", buttons: ["Done with barcode intake"], in: app,
                        name: "barcode-intake-\(size)"
                    )
                }
            }
        }
    }

    /// Remember Code's section headers and actions must pass contrast in light
    /// appearance at the default size: the system list-header grey did not, and
    /// neither did the app accent the untinted actions inherited (#4319).
    func testRememberCodeHeadersAndActionsMeetContrastInLightAppearance() throws {
        // Report every control, not only the first failure.
        continueAfterFailure = true
        // Remember Code needs the demo intake service, which the App Store
        // screenshot fixture replaces. The fault makes Add Spool offer Retry.
        relaunchAppForTest(additionalArguments: [
            "-pf_theme_mode", "light",
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL",
            "--uitesting-scan-code", "X0022Z40I1",
            "--uitesting-scan-intake-fault", "alias-save-unreachable",
        ])
        XCUIDevice.shared.orientation = .portrait
        try spoolTap(app.buttons["navigation.scan"])
        try spoolTap(app.buttons["scan.primary"])
        try spoolRequire(app.navigationBars["Remember Code"])
        try assertHeaderPassesContrastAudit("Choose Existing Filament")
        let list = app.collectionViews["mapBarcode.list"]
        let showCreate = app.buttons["mapBarcode.showCreate"]
        for _ in 0..<4 where !(showCreate.exists && showCreate.isHittable) {
            app.swipeUp()
        }
        try assertActionMeetsContrastFloor(showCreate, text: "Create New Filament", name: "create-new-filament", icon: true)
        try spoolTap(showCreate)
        try assertHeaderPassesContrastAudit("New Filament")

        // Picker rows pair a primary-colour title with the tinted value; measure the value.
        let material = app.buttons["mapBarcode.material"]
        try assertActionMeetsContrastFloor(material.staticTexts["Select…"], text: "Select…", name: "material-value")
        try assertActionMeetsContrastFloor(
            app.buttons["Vendor, None"].staticTexts["None"], text: "None", name: "vendor-value"
        )
        try spoolTap(material)
        try spoolTap(app.buttons["PLA"].firstMatch)
        let filamentName = app.textFields["Filament Name"]
        try spoolTap(filamentName)
        filamentName.typeText("Contrast check\n")
        let create = app.buttons["mapBarcode.create"]
        for _ in 0..<4 where !create.isHittable { list.swipeUp() }
        XCTAssertTrue(create.isEnabled, "Create is measured enabled")
        try assertActionMeetsContrastFloor(create, text: "Create and Add Spool", name: "create", icon: true)
        let chooseExisting = app.buttons["Choose Existing Instead"]
        for _ in 0..<4 where !chooseExisting.isHittable { list.swipeUp() }
        try assertActionMeetsContrastFloor(chooseExisting, text: "Choose Existing Instead", name: "choose-existing-instead")

        try spoolTap(chooseExisting)
        for (picker, option) in [
            ("mapBarcode.selectMaterial", "PLA"),
            ("mapBarcode.selectVendor", "Prusa Research"),
            ("mapBarcode.selectFilament", "Prusament PLA (#1)"),
        ] {
            try spoolTap(app.buttons[picker])
            try spoolTap(app.buttons[option].firstMatch)
        }
        let addSpool = app.buttons["mapBarcode.addSpool"]
        for _ in 0..<3 where !addSpool.isHittable { list.swipeUp() }
        try assertActionMeetsContrastFloor(addSpool, text: "Add Spool", name: "add-spool", icon: true)
        try spoolTap(addSpool)
        let retry = app.buttons["mapBarcode.retry"]
        // Retry can appear above the viewport; reveal it before the hittable check.
        XCTAssertTrue(retry.waitForExistence(timeout: 10), "Retry appears after the alias-save fault")
        for _ in 0..<4 where !retry.isHittable { list.swipeDown() }
        try assertActionMeetsContrastFloor(retry, text: "Retry", name: "retry", icon: true)
    }

    /// The rendered glyphs clear 4.5:1 and the native audit reports neither the
    /// control nor its visible text. A Label's icon in a list row ignores the
    /// button tint, and the text measurement can't see it, so it is checked
    /// separately against the 3:1 non-text floor.
    private func assertActionMeetsContrastFloor(
        _ element: XCUIElement, text: String, name: String, icon: Bool = false,
        file: StaticString = #filePath, line: UInt = #line
    ) throws {
        try spoolRequire(element)
        let result = try measureRenderedTextContrast(of: element, in: app, name: "remember-code-\(name)-light")
        XCTAssertGreaterThanOrEqual(result.ratio, 4.5, "\(name) rendered contrast", file: file, line: line)
        let labels = Set([element.label, text])
        XCTAssertFalse(
            result.auditIssues.contains { issue in labels.contains { issue.contains(": \($0) {{") } },
            "\(name): \(result.auditIssues)", file: file, line: line
        )
        if icon {
            let image = element.images.firstMatch
            try spoolRequire(image)
            let glyph = try measureRenderedTextContrast(of: image, in: app, name: "remember-code-\(name)-icon-light")
            XCTAssertGreaterThanOrEqual(glyph.ratio, 3, "\(name) icon contrast", file: file, line: line)
        }
    }

    private func assertHeaderPassesContrastAudit(
        _ title: String, file: StaticString = #filePath, line: UInt = #line
    ) throws {
        let header = app.staticTexts.matching(NSPredicate(format: "label ==[c] %@", title)).firstMatch
        try spoolRequire(header)
        var issues: [String] = []
        try app.performAccessibilityAudit(for: .contrast) { issue in
            if issue.element?.label.caseInsensitiveCompare(title) == .orderedSame {
                issues.append(issue.compactDescription)
            }
            return true
        }
        XCTAssertEqual(issues, [], "\(title) header contrast", file: file, line: line)
    }

    /// #4218: ordinary-size cancellation labels on the iOS 27 toolbar must
    /// clear 4.5:1 against their rendered background, with no native finding.
    func testScanResultAndIntakeDismissLabelsMeetContrastFloor() throws {
        // Report every site and appearance, not only the first failure.
        continueAfterFailure = true
        let base = app.launchArguments
        let sites: [(name: String, arguments: [String], bar: String, labels: [String])] = [
            ("scan-not-found-done", ["--uitesting-scan-code", "printfarmer://spool/987654"], "Not Found", ["Done"]),
            ("scan-unrecognized-done", [
                "--uitesting-scan-code", "printfarmer://printer/00000000-0000-0000-0000-000000000001/ready"
            ], "Unrecognized", ["Done"]),
            ("map-barcode-skip", ["--uitesting-scan-code", "4006381333931"], "Map Barcode", ["Skip"]),
            ("remember-code-skip", ["--uitesting-scan-code", "X0022Z40I1"], "Remember Code", ["Skip"]),
            ("link-nfc-tag-cancel", [
                "--uitesting-add-spool-lifecycle", "--uitesting-sheet-lifecycle", "--uitesting-add-spool-unlinked-nfc"
            ], "Link NFC Tag", ["Cancel", "Create spool"]),
        ]
        for site in sites {
            for appearance in ["dark", "light"] {
                app.launchArguments = base
                // Remember Code needs the demo intake service, which the
                // App Store screenshot fixture replaces.
                let fixture = site.bar == "Remember Code"
                    ? [] : ["--uitesting-issue3259-visual-acceptance", "--uitesting-app-store-screenshots"]
                relaunchAppForTest(additionalArguments: fixture + [
                    "-pf_theme_mode", appearance,
                    "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL",
                ] + site.arguments)
                XCUIDevice.shared.orientation = .portrait
                try spoolTap(app.buttons["navigation.scan"])
                try spoolTap(app.buttons[site.bar == "Link NFC Tag" ? "scan.nfc" : "scan.primary"])
                for label in site.labels {
                    let button = app.navigationBars[site.bar].buttons[label]
                    try spoolRequire(button)
                    let name = site.labels.count == 1 ? site.name : "\(site.name)-\(label.lowercased().replacingOccurrences(of: " ", with: "-"))"
                    // Inset past the control's rim and shadow, as #4215 does.
                    let result = try measureRenderedTextContrast(
                        of: button, in: app, inset: 6, name: "\(name)-\(appearance)"
                    )
                    XCTAssertGreaterThanOrEqual(result.ratio, 4.5, "\(name) in \(appearance) mode")
                    XCTAssertFalse(
                        result.auditIssues.contains { $0.contains(": \(label) ") },
                        "\(name) in \(appearance) mode: \(result.auditIssues)"
                    )
                }
            }
        }
    }
}
