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

    /// Remember Code's section headers must pass the native contrast audit in
    /// light appearance at the default size, where the system list-header grey
    /// did not.
    func testRememberCodeHeadersMeetContrastInLightAppearance() throws {
        // Remember Code needs the demo intake service, which the App Store
        // screenshot fixture replaces.
        relaunchAppForTest(additionalArguments: [
            "-pf_theme_mode", "light",
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryL",
            "--uitesting-scan-code", "X0022Z40I1",
        ])
        XCUIDevice.shared.orientation = .portrait
        try spoolTap(app.buttons["navigation.scan"])
        try spoolTap(app.buttons["scan.primary"])
        try spoolRequire(app.navigationBars["Remember Code"])
        try assertHeaderPassesContrastAudit("Choose Existing Filament")
        let showCreate = app.buttons["mapBarcode.showCreate"]
        for _ in 0..<4 where !(showCreate.exists && showCreate.isHittable) {
            app.swipeUp()
        }
        try spoolTap(showCreate)
        try assertHeaderPassesContrastAudit("New Filament")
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
