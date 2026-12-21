import XCTest

/// UI tests for the login → dashboard flow.
///
/// These tests verify the login screen appears, accepts input, and transitions
/// to the dashboard on successful authentication.
///
/// ## Launch mode
/// Unlike the operator-shell UI tests, these run in the **unauthenticated**
/// bootstrap (`--uitesting-unauthenticated`) so `RootView` renders
/// `LoginView` deterministically. The onboarding /
/// local-network-permission gates are cleared via the volatile
/// `NSArgumentDomain` overrides below — they apply only to this launched
/// process and are never written to the persistent `UserDefaults.standard`
/// plist. The demo `ServiceContainer` keeps the sign-in path off the real
/// network.
@MainActor
final class LoginFlowUITests: PrintFarmerUITestCase {

    override var navigationAlertDismissals: [String: String] {
        // A simulator with a stored credential shows "Update Password?"
        // instead of "Save Password?"; both decline with "Not Now".
        ["Save Password?": "Not Now", "Update Password?": "Not Now"]
    }
    override var retryUnchangedNavigationAlertDismissal: Bool { true }

    override var additionalLaunchArguments: [String] {
        [
            // Literal must match UITestBootstrap.unauthenticatedLaunchArgument
            // (pinned by UITestBootstrapTests). UI test targets run
            // out-of-process and cannot import the app module.
            "--uitesting-unauthenticated",
            // Argument-domain overrides for the two @AppStorage gates in
            // RootView so the unauthenticated app lands on LoginView instead
            // of Onboarding / LocalNetworkPermission.
            // These are ephemeral and do not persist to UserDefaults.standard.
            "-hasSeenOnboarding", "YES",
            "-hasCompletedNetworkPermission", "YES",
            // Force demo mode off deterministically: DemoMode.shared reads
            // this key from UserDefaults.standard at init, and if a prior
            // simulator run left it true, DemoAuthService.restoreSession would
            // silently re-authenticate and hide LoginView. Argument-domain
            // overrides are volatile (init reads it but its didSet does not
            // fire during initialization, so nothing is written back).
            "-isDemoModeActive", "NO"
        ]
    }

    // MARK: - iOS 27 Contrast

    private func relaunchCatalogRoot(_ state: String, appearance: String, contentSize: String = "L") {
        app.launchArguments = [
            "--uitesting", "--uitesting-catalog-root", "--uitesting-catalog-root-\(state)",
        ] + additionalLaunchArguments + [
            "-pf_theme_mode", appearance,
            "-UIPreferredContentSizeCategoryName", "UICTContentSizeCategory\(contentSize)",
            "-AppleLanguages", "(en)", "-AppleLocale", "en_US",
        ]
        relaunchAppForTest(additionalArguments: [])
        XCUIDevice.shared.orientation = .portrait
    }

    /// #4251: the optional amber warning row must clear 4.5:1 on its own fill.
    func testCertificateTrustWarningTextMeetsContrastFloor() throws {
        continueAfterFailure = true
        for appearance in ["dark", "light"] {
            relaunchCatalogRoot("certificate", appearance: appearance)
            XCTAssertTrue(app.staticTexts["certificateTrustEndpointText"].waitForExistence(timeout: 15))
            // The optional warning row sits below the fold on iPhone.
            let warning = app.staticTexts["This synthetic certificate is for UI testing only."]
            for _ in 0..<6 where !(warning.exists && warning.isHittable) {
                app.descendants(matching: .any)["certificateTrustSheet"].firstMatch.swipeUp()
            }
            XCTAssertTrue(warning.wait(for: \.isHittable, toEqual: true, timeout: 5), appearance)
            let result = try measureRenderedTextContrast(
                of: warning, in: app, name: "certificate-warning-\(appearance)"
            )
            XCTAssertGreaterThanOrEqual(result.ratio, 4.5, appearance)
            XCTAssertFalse(result.auditIssues.contains { $0.contains(": This synthetic") }, "\(result.auditIssues)")
        }
    }

    /// #4218: Review & Retry's Cancel uses the opaque toolbar dismiss control.
    func testOfflineReviewCancelMeetsContrastFloor() throws {
        continueAfterFailure = true
        for appearance in ["dark", "light"] {
            relaunchCatalogRoot("offline-review", appearance: appearance)
            let cancel = app.buttons["offlineQueue.review.cancel"]
            XCTAssertTrue(cancel.waitForExistence(timeout: 15))
            let result = try measureRenderedTextContrast(
                of: cancel, in: app, inset: 6, name: "offline-review-cancel-\(appearance)"
            )
            XCTAssertGreaterThanOrEqual(result.ratio, 4.5, appearance)
            XCTAssertFalse(result.auditIssues.contains { $0.contains(": Cancel ") }, "\(result.auditIssues)")
        }
    }

    /// #4218, #4224: at AX3 and AX5 the Review & Retry actions and the inline
    /// Certificate Trust title fit their bars.
    func testRootSheetBarsFitAtAccessibilitySizes() throws {
        continueAfterFailure = true
        for size in ["AccessibilityXL", "AccessibilityXXXL"] {
            relaunchCatalogRoot("offline-review", appearance: "light", contentSize: size)
            let review = app.navigationBars["Review & Retry"]
            XCTAssertTrue(review.waitForExistence(timeout: 15))
            assertNavigationBarFits(
                review, title: "Review & Retry", buttons: ["Cancel", "Retry as New"], in: app,
                name: "offline-review-\(size)"
            )
            relaunchCatalogRoot("certificate", appearance: "light", contentSize: size)
            let certificate = app.navigationBars["Verify Server"]
            XCTAssertTrue(certificate.waitForExistence(timeout: 15))
            assertNavigationBarFits(
                certificate, title: "Verify Server", buttons: ["certificateTrustCancelToolbarButton"], in: app,
                name: "certificate-\(size)"
            )
        }
    }

    /// #4224: the native audit's live text-size round trip must not move the
    /// Certificate Trust content, or the audit measures text over the wrong fill.
    func testCertificateTrustRestoresContentAfterLiveTextSizeChanges() throws {
        relaunchCatalogRoot("certificate", appearance: "dark")
        let endpoint = app.staticTexts["certificateTrustEndpointText"].firstMatch
        XCTAssertTrue(endpoint.waitForExistence(timeout: 15))
        let before = endpoint.frame
        try app.performAccessibilityAudit(for: .dynamicType) { _ in true }
        XCTAssertTrue(
            endpoint.wait(for: \.frame, toEqual: before, timeout: 5),
            "Endpoint moved from \(before) to \(endpoint.frame)"
        )
    }

    // MARK: - Login Screen Presence

    func testLoginScreenAppears() {
        // The login screen should be the first screen for unauthenticated users
        let loginView = app.otherElements["loginView"]
            .waitForExistence(timeout: 5)
        // If the app uses a different identifier, adjust accordingly.
        // Fallback: check for known login UI elements
        let serverField = app.textFields["serverURLField"]
        let usernameField = app.textFields["usernameField"]
        let passwordField = app.secureTextFields["passwordField"]

        // At least one login element should be visible
        let hasLoginUI = serverField.exists || usernameField.exists || passwordField.exists || loginView
        XCTAssertTrue(hasLoginUI, "Login screen should appear on first launch in test mode")
    }

    // MARK: - Form Interaction

    func testCanTypeInLoginFields() {
        let usernameField = app.textFields["usernameField"]
        XCTAssertTrue(usernameField.waitForExistence(timeout: 5))

        assertKeyboardFocus(on: usernameField)
        typeTextAndAwaitAcceptance(
            "admin",
            in: usernameField,
            expectedValue: { String($0) }
        )
        XCTAssertEqual(usernameField.value as? String, "admin")

        let passwordField = app.secureTextFields["passwordField"]
        XCTAssertTrue(passwordField.waitForExistence(timeout: 3))
        assertKeyboardFocus(on: passwordField)
        typeTextAndAwaitAcceptance(
            "password123",
            in: passwordField,
            expectedValue: { String(repeating: "•", count: $0.count) }
        )
        XCTAssertEqual(passwordField.value as? String, "•••••••••••")
    }

    // MARK: - Login to Operator Shell Transition

    func testNavigationAdapterUsesLoginDismissalPolicy() {
        let alert = ShellNode(.alert, label: "Save Password?", children: [
            ShellNode(.button, label: "Not Now"),
            ShellNode(.button, label: "Save")
        ])
        // iOS 26.5 presents the same prompt as a sheet in the app's own tree (#3032).
        let sheet = ShellNode(.sheet, label: "Save Password?", children: [
            ShellNode(.button, label: "Not Now"),
            ShellNode(.button, label: "Save")
        ])
        let update = ShellNode(.sheet, label: "Update Password?", children: [
            ShellNode(.button, label: "Not Now"),
            ShellNode(.button, label: "Update Password")
        ])
        let unknown = ShellNode(.alert, label: "Allow access?", children: [
            ShellNode(.button, label: "Not Now")
        ])
        let ready = ShellObservation(ShellNode(.application, children: [
            ShellNode(.tabBar, children: [ShellNode(.button, identifier: "tab.farm")])
        ]))
        let loading = ShellObservation(ShellNode(.application))
        let embedded = ShellObservation(ShellNode(.application, children: [alert]))
        let embeddedUnknown = ShellObservation(ShellNode(.application, children: [unknown]))
        let embeddedSheet = ShellObservation(
            ShellNode(.application, children: [sheet]),
            interruptionSheetTitles: Set(navigationAlertDismissals.keys)
        )
        let scenarios: [(String, [ShellNode?], [ShellObservation], Bool, String, Int)] = [
            ("no interruption", [nil], [ready], true, "none", 0),
            ("separate alert root", [alert, nil], [loading, ready], true, "none", 1),
            ("late alert", [nil, alert, nil], [loading, loading, ready], true, "none", 1),
            ("application-only alert", [nil, nil], [embedded, ready], true, "none", 1),
            ("separate sheet root", [sheet, nil], [loading, ready], true, "none", 1),
            ("late sheet", [nil, sheet, nil], [loading, loading, ready], true, "none", 1),
            ("application-only sheet", [nil, nil], [embeddedSheet, ready], true, "none", 1),
            ("update password sheet", [update, nil], [loading, ready], true, "none", 1),
            ("unknown alert", [nil], [embeddedUnknown], true, "interruption rejected by dismissal allowlist", 0),
            ("non-hittable dismissal", [alert], [ready], false, "interruption dismissal is not hittable", 0),
            ("unchanged retry", [alert, alert, nil], [loading, loading, ready], true, "none", 2),
            ("persistent alert", [alert], [ready], true, "interruption did not disappear after dismissal", 2),
            ("changed alert", [alert, nil], [loading, embeddedUnknown], true, "interruption changed after dismissal", 1),
            ("reappearing alert", [alert, nil, alert], [loading, loading, ready], true,
             "interruption reappeared after disappearance", 1)
        ]
        for (name, interruptions, applications, hittable, failure, expectedTaps) in scenarios {
            var clock: TimeInterval = 0
            let budget = UIWaitBudget(timeout: 60, now: { clock })
            var index = -1
            var taps: [String] = []
            let driver = ShellNavigationDriver(
                observeInterruption: { titles in
                    XCTAssertEqual(titles, ["Save Password?", "Update Password?"], name)
                    index = min(index + 1, interruptions.count - 1)
                    let interruption = interruptions[index]
                    XCTAssertTrue(interruption == nil || titles.contains(interruption!.label), name)
                    return interruption
                },
                observeApplication: { applications[index] },
                reveal: { _ in XCTFail("Unexpected sidebar reveal: \(name)"); return false },
                leadingEdge: { _ in XCTFail("Unexpected sidebar gesture: \(name)"); return false },
                isDismissalHittable: { _, button in
                    XCTAssertEqual(button.label, "Not Now", name)
                    return hittable
                },
                tapDismissal: { _, button in taps.append(button.label); return true }
            )
            let result = waitForObservedShell(budget: budget, driver: driver, pause: { clock += 0.2 }) {
                $0.isLaunchReady ? true : nil
            }
            XCTAssertEqual(result == true, failure == "none", "\(name): \(budget.shellDiagnostic)")
            XCTAssertEqual(taps, Array(repeating: "Not Now", count: expectedTaps), name)
            XCTAssertLessThan(clock, 4, "\(name) must not consume the navigation or test allowance")
            XCTAssertEqual(budget.shellFailure, failure, name)
        }
    }

    func testLoginTransitionsToOperatorShell() {
        let loginButton = app.buttons["loginButton"]
        XCTAssertTrue(loginButton.waitForExistence(timeout: 5))

        let usernameField = app.textFields["usernameField"]
        XCTAssertTrue(usernameField.waitForExistence(timeout: 3))
        assertKeyboardFocus(on: usernameField)
        typeTextAndAwaitAcceptance(
            "admin",
            in: usernameField,
            expectedValue: { String($0) }
        )

        let passwordField = app.secureTextFields["passwordField"]
        XCTAssertTrue(passwordField.waitForExistence(timeout: 3))
        assertKeyboardFocus(on: passwordField)
        typeTextAndAwaitAcceptance(
            "password",
            in: passwordField,
            expectedValue: { String(repeating: "•", count: $0.count) }
        )

        XCTAssertTrue(loginButton.isEnabled)
        loginButton.tap()

        waitForAuthenticatedShell()
        let attention = shellDestinationButton(
            tabIdentifier: "tab.farm",
            timeout: 10
        )
        XCTAssertTrue(
            attention.exists,
            "Successful authentication should present tab.farm on iPhone or sidebar.farm on iPad"
        )
    }

    private func assertKeyboardFocus(
        on field: XCUIElement,
        file: StaticString = #filePath,
        line: UInt = #line
    ) {
        XCTAssertEqual(
            field.tapAndWaitForKeyboardFocus(),
            .completed,
            "Tapping the field should retain keyboard focus within three attempts",
            file: file,
            line: line
        )
    }

    private func typeTextAndAwaitAcceptance(
        _ text: String,
        in field: XCUIElement,
        expectedValue: (Substring) -> String,
        file: StaticString = #filePath,
        line: UInt = #line
    ) {
        for offset in text.indices {
            let nextOffset = text.index(after: offset)
            let previousPrefix = text[..<offset]
            let acceptedPrefix = text[..<nextOffset]
            let previousValue = previousPrefix.isEmpty
                ? field.value as? String
                : expectedValue(previousPrefix)
            let acceptedValue = expectedValue(acceptedPrefix)
            var result: XCTWaiter.Result = .timedOut
            var attempts = 0

            repeat {
                attempts += 1
                field.typeText(String(text[offset]))
                result = waitForAcceptedValue(acceptedValue, in: field, timeout: 3)
                if result == .completed {
                    break
                }

                let observedValue = field.value as? String
                if observedValue == acceptedValue {
                    result = .completed
                    break
                }

                guard observedValue == previousValue else {
                    XCTFail(
                        "Expected text value \(acceptedValue), but observed \(observedValue ?? "<non-string>")",
                        file: file,
                        line: line
                    )
                    return
                }

                assertKeyboardFocus(on: field, file: file, line: line)
            } while attempts < 3

            XCTAssertEqual(
                result,
                .completed,
                "The focused field should accept the complete text prefix within \(attempts) observed attempts",
                file: file,
                line: line
            )
            if result != .completed {
                return
            }
        }
    }

    private func waitForAcceptedValue(
        _ value: String,
        in field: XCUIElement,
        timeout: TimeInterval
    ) -> XCTWaiter.Result {
        let accepted = XCTNSPredicateExpectation(
            predicate: NSPredicate(
                format: "value == %@",
                value
            ),
            object: field
        )
        return XCTWaiter.wait(for: [accepted], timeout: timeout)
    }
}

@MainActor
final class OnboardingAdvancesToLoginUITests: PrintFarmerUITestCase {
    override var additionalLaunchArguments: [String] {
        [
            "--uitesting-unauthenticated",
            "--uitesting-network-permission-complete",
            "-isDemoModeActive", "NO"
        ]
    }

    /// The retired Advanced Printer Controls opt-in prompt no longer sits
    /// between onboarding and sign-in.
    func testSkippingOnboardingAdvancesDirectlyToLogin() {
        let skip = app.buttons["Skip"]
        XCTAssertTrue(skip.waitForExistence(timeout: 8))
        skip.tap()

        XCTAssertTrue(
            app.textFields["usernameField"].waitForExistence(timeout: 8),
            "Completing onboarding should continue straight to login when network permission is already complete"
        )
    }
}
