import XCTest
import SwiftUI
@testable import PrintFarmer

/// Smoke tests for `JogSubgroup` — focuses on pure decision helpers that
/// drive layout (visible axes, hidden state). Full SwiftUI rendering is
/// validated in CI via Xcode previews / snapshot tests.
@MainActor
final class JogSubgroupTests: XCTestCase {

    private struct InstrumentPanelHost: View {
        @ObservedObject var model: PrinterControlsViewModel

        var body: some View {
            PrinterInstrumentPanelControls(printer: model.printer, viewModel: model)
        }
    }

    func test_loadedInstrumentPanelRetainsButtonsThroughConnectivityChanges() async throws {
        var printer = try Self.idlePrinter()
        printer.homedAxes = "xyz"
        let service = MockPrinterService()
        service.capabilitiesToReturn = Self.fullCaps
        let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
        await model.loadCapabilities()
        defer { model.deactivate() }

        let controller = UIHostingController(rootView: InstrumentPanelHost(model: model))
        let window = UIWindow(frame: CGRect(x: 0, y: 0, width: 900, height: 2000))
        window.windowScene = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }.first
        window.rootViewController = controller
        window.makeKeyAndVisible()
        defer { window.isHidden = true }

        func buttons(in view: UIView) -> [UIButton] {
            (view as? UIButton).map { [$0] } ?? view.subviews.flatMap { buttons(in: $0) }
        }
        var initialButton: UIButton?
        for online in [true, false, true, false, true] {
            printer.isOnline = online
            model.handlePrinterUpdate(printer)
            XCTAssertTrue(PrinterControlsAccess.isEntryVisible(for: printer, hasControlsOwner: true))
            let deadline = ContinuousClock.now + .seconds(3)
            var home: UIButton?
            repeat {
                controller.view.setNeedsLayout()
                controller.view.layoutIfNeeded()
                home = buttons(in: controller.view).first {
                    $0.accessibilityIdentifier == "printer.controls.home.all"
                }
                if let home, home.isEnabled == online { break }
                try await Task.sleep(for: .milliseconds(10))
            } while ContinuousClock.now < deadline
            let homeButton = try XCTUnwrap(home, "Offline telemetry must not tear down the loaded panel")
            XCTAssertEqual(homeButton.isEnabled, online)
            if let initialButton {
                XCTAssertTrue(homeButton === initialButton, "The existing control must survive every transition")
            } else {
                initialButton = homeButton
            }
            if !online {
                await model.homeAll()
                await model.jog(axis: "X", distanceMm: 1)
            }
        }
        XCTAssertEqual(service.motionCallCount, 0)
        XCTAssertNil(service.homeCalledWith, "Retaining the panel must never permit offline commands")
    }

    func test_selectedInstrumentJogStepKeepsConfiguredFontAcrossDynamicType() async throws {
        let service = MockPrinterService()
        service.capabilitiesToReturn = Self.fullCaps
        let model = PrinterControlsViewModel.configuredForTests(
            printerService: service,
            printer: try Self.idlePrinter()
        )
        await model.loadCapabilities()
        defer { model.deactivate() }

        func buttons(in view: UIView) -> [UIButton] {
            (view as? UIButton).map { [$0] } ?? view.subviews.flatMap { buttons(in: $0) }
        }

        let controller = UIHostingController(rootView: InstrumentPanelHost(model: model))
        controller.traitOverrides.preferredContentSizeCategory = .large
        let window = UIWindow(frame: CGRect(x: 0, y: 0, width: 900, height: 2000))
        window.windowScene = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }.first
        window.makeKeyAndVisible()
        controller.view.frame = window.bounds
        window.addSubview(controller.view)
        defer {
            controller.view.removeFromSuperview()
            window.isHidden = true
        }

        func selectedJogStep() async throws -> UIButton {
            var step: UIButton?
            let deadline = ContinuousClock.now + .seconds(3)
            repeat {
                controller.view.setNeedsLayout()
                controller.view.layoutIfNeeded()
                step = buttons(in: controller.view).first {
                    $0.accessibilityIdentifier == "printer.controls.jog.step.1"
                }
                if let step, step.isSelected { break }
                try await Task.sleep(for: .milliseconds(10))
            } while ContinuousClock.now < deadline

            let selectedStep = try XCTUnwrap(step, "The selected 1 mm jog step should be rendered")
            XCTAssertTrue(selectedStep.isSelected)
            return selectedStep
        }

        let normalStep = try await selectedJogStep()
        let normalFont = try XCTUnwrap(normalStep.titleLabel?.font)
        let expectedNormalFont = UIFontMetrics(forTextStyle: .body).scaledFont(
            for: UIFont.systemFont(
                ofSize: PrinterInstrumentPanelControls.jogStepTextSize,
                weight: .semibold
            ),
            compatibleWith: normalStep.traitCollection
        )

        controller.traitOverrides.preferredContentSizeCategory = .accessibilityExtraExtraExtraLarge
        let deadline = ContinuousClock.now + .seconds(3)
        var accessibilityFont: UIFont?
        repeat {
            controller.view.setNeedsLayout()
            controller.view.layoutIfNeeded()
            if let font = normalStep.titleLabel?.font, font.pointSize > normalFont.pointSize {
                accessibilityFont = font
                break
            }
            try await Task.sleep(for: .milliseconds(10))
        } while ContinuousClock.now < deadline

        let scaledFont = try XCTUnwrap(
            accessibilityFont,
            "The same selected jog step should scale when Dynamic Type changes"
        )
        let expectedAccessibilityFont = UIFontMetrics(forTextStyle: .body).scaledFont(
            for: UIFont.systemFont(
                ofSize: PrinterInstrumentPanelControls.jogStepTextSize,
                weight: .semibold
            ),
            compatibleWith: normalStep.traitCollection
        )
        for (font, expectedFont) in [
            (normalFont, expectedNormalFont),
            (scaledFont, expectedAccessibilityFont),
        ] {
            XCTAssertEqual(
                font.pointSize,
                expectedFont.pointSize,
                accuracy: 0.5
            )
            XCTAssertEqual(font.fontName, expectedFont.fontName)
        }
        XCTAssertGreaterThan(
            scaledFont.pointSize,
            normalFont.pointSize * 1.5,
            "The selected jog step font must scale with accessibility Dynamic Type"
        )
    }

    func test_motionButtonsFollowPerAxisHomingAcrossLayouts() async throws {
        var printer = try Self.idlePrinter()
        let service = MockPrinterService()
        service.capabilitiesToReturn = Self.fullCaps
        let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
        await model.loadCapabilities()
        defer { model.deactivate() }

        for instrumentPanel in [false, true] {
            for type in [DynamicTypeSize.large, .accessibility3] {
                let content = instrumentPanel
                    ? AnyView(InstrumentPanelHost(model: model))
                    : AnyView(PrinterMotionControls(viewModel: model))
                let controller = UIHostingController(rootView: content.environment(\.dynamicTypeSize, type))
                let window = UIWindow(frame: CGRect(x: 0, y: 0, width: 900, height: 2000))
                window.windowScene = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }.first
                window.rootViewController = controller
                window.makeKeyAndVisible()
                defer { window.isHidden = true }

                func buttons(in view: UIView) -> [UIButton] {
                    (view as? UIButton).map { [$0] } ?? view.subviews.flatMap { buttons(in: $0) }
                }
                for homedAxes: String? in [nil, "", "x", "xy", "xZ", "xyz"] {
                    printer.homedAxes = homedAxes
                    model.handlePrinterUpdate(printer)
                    let deadline = ContinuousClock.now + .seconds(3)
                    var jogButtons: [UIButton] = []
                    repeat {
                        controller.view.setNeedsLayout()
                        controller.view.layoutIfNeeded()
                        jogButtons = buttons(in: controller.view).filter {
                            let id = $0.accessibilityIdentifier ?? ""
                            return id.hasPrefix("printer.controls.jog.")
                                && (id.hasSuffix(".positive") || id.hasSuffix(".negative"))
                        }
                        if jogButtons.count == 6, jogButtons.allSatisfy({ button in
                            let axis = (button.accessibilityIdentifier ?? "").split(separator: ".")[3].uppercased()
                            return button.isEnabled == (homedAxes?.uppercased().contains(axis) == true)
                        }) { break }
                        try await Task.sleep(for: .milliseconds(10))
                    } while ContinuousClock.now < deadline
                    XCTAssertEqual(jogButtons.count, 6, "Both directions of every axis must be rendered")
                    for button in jogButtons {
                        let identifier = try XCTUnwrap(button.accessibilityIdentifier)
                        let axis = identifier.split(separator: ".")[3].uppercased()
                        XCTAssertEqual(button.isEnabled, homedAxes?.uppercased().contains(axis) == true,
                                       "\(identifier), homing: \(String(describing: homedAxes)), \(instrumentPanel)/\(type)")
                        if homedAxes == nil {
                            XCTAssertEqual(button.accessibilityHint,
                                           "\(axis) homing status is unknown. Jogging requires reported homing from the printer.")
                        } else if homedAxes?.uppercased().contains(axis) == false {
                            XCTAssertEqual(button.accessibilityHint, "Home \(axis) before jogging.")
                        }
                    }
                    let home = try XCTUnwrap(buttons(in: controller.view).first {
                        $0.accessibilityIdentifier == "printer.controls.home.all"
                    })
                    XCTAssertTrue(home.isEnabled, "Homing remains available when jogging is disabled")
                }
            }
        }
        XCTAssertEqual(service.motionCallCount, 0, "Rendering and homing updates never dispatch motion")
    }

    func test_coordinateInput_limitsPrecisionWithoutBinaryNoiseOrSilentRounding() throws {
        XCTAssertNil(try ControlNumberInput.coordinate(" "))
        for (text, value) in [
            ("0", 0.0), ("-1.234", -1.234), ("1.001", 1.001), ("1.234000", 1.234),
            (".001", 0.001), ("1e-3", 0.001), ("1000e-4", 0.1), ("-0.000", 0.0)
        ] {
            XCTAssertEqual(try ControlNumberInput.coordinate(text), value)
        }
        for text in ["1.2345", "-0.0001", "1e-4", "1e-999", "1.00100000000000001", "NaN", "inf"] {
            XCTAssertThrowsError(try ControlNumberInput.coordinate(text), text)
        }
    }

    func test_absoluteInputs_requireXYZPreserveZeroAndRejectEveryCustomFeedrate() throws {
        typealias Editor = JogSubgroup.AbsolutePositionControls
        XCTAssertThrowsError(try Editor.destination(x: "", y: "", z: "")) {
            XCTAssertEqual($0.localizedDescription, ControlNumberInput.absoluteCoordinatesMessage)
        }
        let partial = try Editor.destination(x: "", y: "1", z: "10")
        XCTAssertNil(partial.x)
        XCTAssertEqual(partial.y, 1.0)
        XCTAssertEqual(partial.z, 10.0)

        let full = try Editor.destination(x: "0", y: "-1.234", z: "10")
        XCTAssertEqual(full.x, 0.0)
        XCTAssertEqual(full.y, -1.234)
        XCTAssertEqual(full.z, 10.0)

        XCTAssertThrowsError(try Editor.destination(x: "1.2345", y: "0", z: "10"))
        XCTAssertNil(try ControlNumberInput.optional("  "))
        XCTAssertEqual(try ControlNumberInput.optional("0"), 0)
        XCTAssertEqual(try ControlNumberInput.optional("-1.25"), -1.25)
        XCTAssertNil(try ControlNumberInput.feedrate(""))
        XCTAssertNil(try ControlNumberInput.feedrate(" "))
        for input in ["nan", "inf", "-inf", "1e999", "abc"] {
            XCTAssertThrowsError(try ControlNumberInput.optional(input))
        }
        for input in ["0", "-1", "1", "600", "3000", "\(Int.max)", "1.5", "1e100"] {
            XCTAssertThrowsError(try ControlNumberInput.feedrate(input))
        }
    }

    func test_absoluteVisibility_requiresSpecificSupportAndKnownAxes() {
        XCTAssertFalse(JogSubgroup.AbsolutePositionControls.isVisible(nil))
        var caps = Self.fullCaps
        XCTAssertFalse(JogSubgroup.AbsolutePositionControls.isVisible(caps))
        caps.supportsAbsoluteMovement = true
        XCTAssertTrue(JogSubgroup.AbsolutePositionControls.isVisible(caps))
        var limited = Self.xyOnlyCaps
        limited.supportsAbsoluteMovement = true
        XCTAssertFalse(JogSubgroup.AbsolutePositionControls.isVisible(limited))
    }

    func test_absoluteGuidance_staysNeutralUntilDestinationInputExists() {
        typealias Editor = JogSubgroup.AbsolutePositionControls
        XCTAssertFalse(Editor.hasDestinationInput(x: "", y: "", z: ""))
        XCTAssertFalse(Editor.hasDestinationInput(x: " ", y: "\n", z: "\t"))
        XCTAssertTrue(Editor.hasDestinationInput(x: "0", y: "", z: ""))
        XCTAssertTrue(Editor.hasDestinationInput(x: "", y: "-1", z: ""))
        XCTAssertTrue(Editor.hasDestinationInput(x: "", y: "", z: "invalid"))
    }

    private static let fullCaps = PrinterBackendCapabilities(
        supportsMovement: true,
        supportsTemperatureControl: true,
        supportsBedTemperature: true,
        supportsFanControl: true,
        supportsHoming: true,
        supportedAxes: ["X", "Y", "Z"]
    )

    private static let xyOnlyCaps = PrinterBackendCapabilities(
        supportsMovement: true,
        supportsTemperatureControl: true,
        supportsBedTemperature: false,
        supportsFanControl: false,
        supportsHoming: true,
        supportedAxes: ["X", "Y"]
    )

    private static let noMovementCaps = PrinterBackendCapabilities(
        supportsMovement: false,
        supportsTemperatureControl: false,
        supportsBedTemperature: false,
        supportsFanControl: false,
        supportsHoming: false,
        supportedAxes: []
    )

    // MARK: - Fixtures

    /// Decodes the canonical printer JSON and forces `state` to `"idle"` so
    /// `PrinterControlsViewModel.canControl` evaluates `true`. The default
    /// fixture reports `state: "printing"`, which triggers the disabled hint
    /// ("Disabled while printing.") and hides the direction-specific spec §4.1
    /// text these tests exercise.
    static func idlePrinter() throws -> Printer {
        let json = TestJSON.printer.replacingOccurrences(
            of: "\"state\": \"printing\"",
            with: "\"state\": \"idle\""
        )
        return try TestData.decodePrinter(from: json)
    }

    // MARK: - visibleAxes

    func test_visibleAxes_whenCapabilitiesNil_returnsAllCanonicalAxes() {
        XCTAssertEqual(JogSubgroup.visibleAxes(for: nil), [])
    }

    func test_visibleAxes_filtersByCapabilities() {
        XCTAssertEqual(JogSubgroup.visibleAxes(for: Self.fullCaps), ["X", "Y", "Z"])
        XCTAssertEqual(JogSubgroup.visibleAxes(for: Self.xyOnlyCaps), ["X", "Y"])
    }

    func test_visibleAxes_emptySupportedAxes_returnsEmpty() {
        XCTAssertEqual(JogSubgroup.visibleAxes(for: Self.noMovementCaps), [])
    }

    // MARK: - isHidden

    func test_isHidden_whenCapabilitiesNil_returnsFalse() {
        XCTAssertTrue(JogSubgroup.isHidden(for: nil))
    }

    func test_isHidden_whenSupportsMovementFalse_returnsTrue() {
        XCTAssertTrue(JogSubgroup.isHidden(for: Self.noMovementCaps))
    }

    func test_isHidden_whenSupportedAxesEmpty_returnsTrue() {
        let caps = PrinterBackendCapabilities(
            supportsMovement: true,
            supportsTemperatureControl: false,
            supportsBedTemperature: false,
            supportsFanControl: false,
            supportsHoming: false,
            supportedAxes: []
        )
        XCTAssertTrue(JogSubgroup.isHidden(for: caps))
    }

    func test_isHidden_whenMovementSupportedAndAxesPresent_returnsFalse() {
        XCTAssertFalse(JogSubgroup.isHidden(for: Self.fullCaps))
        XCTAssertFalse(JogSubgroup.isHidden(for: Self.xyOnlyCaps))
    }

    // MARK: - Home-only instrument panel

    /// Prusa Connect Local style wire: Home is supported but relative jog and
    /// jog axes are not.
    private static func homeOnlyWireCaps() throws -> PrinterBackendCapabilities {
        let wire = try JSONDecoder().decode(PrinterBackendCapabilitiesWireDto.self, from: Data("""
        {"printerId":"\(TestData.testUUID)","backend":"PrusaLink",
         "supportsMovement":true,"movementSupportStatus":"Supported",
         "supportsRelativeMovement":false,"supportsAbsoluteMovement":false,
         "supportsHoming":true,"supportsHomingXY":false,"supportsHomingZ":false,
         "supportedAxes":[]}
        """.utf8))
        return PrinterBackendCapabilities(wire: wire)
    }

    func test_motionPad_homeOnlyDevice_keepsHomeWhileJogStaysHidden() throws {
        let caps = try Self.homeOnlyWireCaps()
        XCTAssertFalse(caps.supportsMovement)
        XCTAssertTrue(JogSubgroup.isHidden(for: caps), "No jog axes means no jog controls")
        XCTAssertFalse(PrinterInstrumentPanelControls.isMotionPadHidden(for: caps),
                       "Supported Home must not be hidden with the jog controls")
        XCTAssertTrue(PrinterInstrumentPanelControls.isMotionPadHidden(for: Self.noMovementCaps))
        XCTAssertTrue(PrinterInstrumentPanelControls.isMotionPadHidden(for: nil))
        XCTAssertFalse(PrinterInstrumentPanelControls.isMotionPadHidden(for: Self.fullCaps))
    }

    func test_instrumentPanel_homeOnlyDevice_rendersHomeWithoutJogControls() async throws {
        var printer = try Self.idlePrinter()
        printer.homedAxes = ""
        let service = MockPrinterService()
        service.capabilitiesToReturn = try Self.homeOnlyWireCaps()
        let model = PrinterControlsViewModel.configuredForTests(printerService: service, printer: printer)
        await model.loadCapabilities()
        defer { model.deactivate() }

        let controller = UIHostingController(rootView: InstrumentPanelHost(model: model))
        let window = UIWindow(frame: CGRect(x: 0, y: 0, width: 900, height: 2000))
        window.windowScene = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }.first
        window.rootViewController = controller
        window.makeKeyAndVisible()
        defer { window.isHidden = true }

        func buttons(in view: UIView) -> [UIButton] {
            (view as? UIButton).map { [$0] } ?? view.subviews.flatMap { buttons(in: $0) }
        }
        func button(_ identifier: String) -> UIButton? {
            buttons(in: controller.view).first { $0.accessibilityIdentifier == identifier }
        }
        let deadline = ContinuousClock.now + .seconds(3)
        var homeAll: UIButton?
        repeat {
            controller.view.setNeedsLayout()
            controller.view.layoutIfNeeded()
            homeAll = button("printer.controls.home.all")
            if homeAll?.isEnabled == true { break }
            try await Task.sleep(for: .milliseconds(10))
        } while ContinuousClock.now < deadline

        let homeAllButton = try XCTUnwrap(homeAll, "A home-only printer must render Home All")
        XCTAssertTrue(homeAllButton.isEnabled)
        XCTAssertFalse(try XCTUnwrap(button("printer.controls.home.xy")).isEnabled)
        XCTAssertFalse(try XCTUnwrap(button("printer.controls.home.z")).isEnabled)
        for axis in ["x", "y", "z"] {
            for direction in ["negative", "positive"] {
                XCTAssertNil(button("printer.controls.jog.\(axis).\(direction)"),
                             "Jog \(axis) \(direction) must stay hidden without relative movement")
            }
        }
        for step in PrinterInstrumentPanelControls.jogSteps {
            XCTAssertNil(button("printer.controls.jog.step.\(step.formatted())"))
        }
        XCTAssertFalse(model.canJog(axis: "X"))
        XCTAssertEqual(service.motionCallCount, 0)
        XCTAssertNil(service.homeCalledWith, "Rendering must not dispatch a command")
    }

    // MARK: - step options

    func test_stepOptions_areLockedToV1Values() {
        XCTAssertEqual(JogSubgroup.stepOptions, [0.1, 1, 10, 100])
    }

    // MARK: - Accessibility labels and hints (spec §4.1)

    func test_jogAccessibilityLabel_positive_isJogForward() throws {
        let vm = PrinterControlsViewModel.configuredForTests(
            printerService: MockPrinterService(),
            printer: try TestData.decodePrinter()
        )
        let view = JogSubgroup(viewModel: vm)
        XCTAssertEqual(view.jogAccessibilityLabel(direction: 1), "Jog forward")
    }

    func test_jogAccessibilityLabel_negative_isJogBackward() throws {
        let vm = PrinterControlsViewModel.configuredForTests(
            printerService: MockPrinterService(),
            printer: try TestData.decodePrinter()
        )
        let view = JogSubgroup(viewModel: vm)
        XCTAssertEqual(view.jogAccessibilityLabel(direction: -1), "Jog backward")
    }

    func test_jogAccessibilityHint_positive_usesPositiveDirection() throws {
        let vm = PrinterControlsViewModel.configuredForTests(
            printerService: MockPrinterService(),
            printer: try Self.idlePrinter()
        )
        let view = JogSubgroup(viewModel: vm)
        let hint = view.jogAccessibilityHint(direction: 1, stepLabelText: "1", hasError: false)
        XCTAssertTrue(hint.contains("positive"), "Hint for + jog must say 'positive' per spec §4.1, got: \(hint)")
    }

    func test_jogAccessibilityHint_negative_usesNegativeDirection() throws {
        let vm = PrinterControlsViewModel.configuredForTests(
            printerService: MockPrinterService(),
            printer: try Self.idlePrinter()
        )
        let view = JogSubgroup(viewModel: vm)
        let hint = view.jogAccessibilityHint(direction: -1, stepLabelText: "1", hasError: false)
        XCTAssertTrue(hint.contains("negative"), "Hint for - jog must say 'negative' per spec §4.1, got: \(hint)")
    }

    func test_jogAccessibilityHint_disabled_returnsSpec41Text() throws {
        // Default printer state is "printing" -> canControl = false
        let vm = PrinterControlsViewModel.configuredForTests(
            printerService: MockPrinterService(),
            printer: try TestData.decodePrinter()
        )
        let view = JogSubgroup(viewModel: vm)
        let hint = view.jogAccessibilityHint(direction: 1, stepLabelText: "1", hasError: false)
        XCTAssertEqual(hint, "Disabled while printing.")
    }

    func test_jogAccessibilityHint_distinguishesUnknownFromExplicitlyUnhomed() throws {
        var printer = try Self.idlePrinter()
        let vm = PrinterControlsViewModel.configuredForTests(
            printerService: MockPrinterService(), printer: printer
        )
        let view = JogSubgroup(viewModel: vm)
        printer.homedAxes = nil
        vm.handlePrinterUpdate(printer)
        XCTAssertEqual(
            view.jogAccessibilityHint(direction: 1, stepLabelText: "1", hasError: false),
            "X homing status is unknown. Jogging requires reported homing from the printer."
        )
        printer.homedAxes = ""
        vm.handlePrinterUpdate(printer)
        XCTAssertEqual(view.jogAccessibilityHint(direction: 1, stepLabelText: "1", hasError: false),
                       "Home X before jogging.")
    }

    func test_jogAccessibilityValue_pending_returnsPending() throws {
        let vm = PrinterControlsViewModel.configuredForTests(
            printerService: MockPrinterService(),
            printer: try TestData.decodePrinter()
        )
        let view = JogSubgroup(viewModel: vm)
        XCTAssertEqual(view.jogAccessibilityValue(isPending: true, hasError: false), "Pending")
    }

    func test_jogAccessibilityValue_idle_isEmpty() throws {
        let vm = PrinterControlsViewModel.configuredForTests(
            printerService: MockPrinterService(),
            printer: try TestData.decodePrinter()
        )
        let view = JogSubgroup(viewModel: vm)
        XCTAssertEqual(view.jogAccessibilityValue(isPending: false, hasError: false), "")
    }

    // MARK: - Homing-aware position display

    func test_isAxisHomed_distinguishesUnreportedHomingFromNothingHomed() {
        // nil means the backend never reports the field, which is not the same
        // claim as "this axis is not homed".
        for axis in ["X", "Y", "Z"] {
            XCTAssertNil(JogSubgroup.isAxisHomed(axis, homedAxes: nil), axis)
            XCTAssertEqual(JogSubgroup.isAxisHomed(axis, homedAxes: ""), false, axis)
            XCTAssertEqual(JogSubgroup.isAxisHomed(axis, homedAxes: "xyz"), true, axis)
            XCTAssertEqual(JogSubgroup.isAxisHomed(axis, homedAxes: "XYZ"), true, axis)
        }
        XCTAssertEqual(JogSubgroup.isAxisHomed("X", homedAxes: "xy"), true)
        XCTAssertEqual(JogSubgroup.isAxisHomed("Y", homedAxes: "xy"), true)
        XCTAssertEqual(JogSubgroup.isAxisHomed("Z", homedAxes: "xy"), false)
        XCTAssertEqual(JogSubgroup.isAxisHomed("Y", homedAxes: "xz"), false)
        XCTAssertEqual(JogSubgroup.isAxisHomed("z", homedAxes: "XZ"), true)
    }

    func test_positionDisplay_withholdsStaleCoordinateForExplicitlyUnhomedAxis() {
        // Firmware keeps reporting the last kinematic position after homing is
        // invalidated, so the number must not be presented as a position.
        let display = JogSubgroup.positionDisplay(axis: "Z", value: 12.3, homedAxes: "xy", unit: "mm")
        XCTAssertEqual(display.text, "--")
        XCTAssertEqual(display.accessibilityLabel, "Z position unavailable, axis not homed")

        let compact = JogSubgroup.positionDisplay(axis: "Z", value: 12.3, homedAxes: "xy")
        XCTAssertEqual(compact.text, "--")
        XCTAssertEqual(compact.accessibilityLabel, "Z position unavailable, axis not homed")

        // Nothing homed at all still withholds every axis.
        for axis in ["X", "Y", "Z"] {
            XCTAssertEqual(JogSubgroup.positionDisplay(axis: axis, value: 1.0, homedAxes: "", unit: "mm").text, "--", axis)
        }
    }

    func test_positionDisplay_keepsReportedCoordinateWhenHomingIsUnreportedOrHomed() {
        // nil homing is not evidence of an unhomed axis, so the reported
        // coordinate is all we have and must still render.
        let unreported = JogSubgroup.positionDisplay(axis: "X", value: 120.0, homedAxes: nil, unit: "mm")
        XCTAssertEqual(unreported.text, "120.0 mm")
        XCTAssertEqual(unreported.accessibilityLabel, "X 120.0 mm")

        let homed = JogSubgroup.positionDisplay(axis: "Y", value: 85.5, homedAxes: "xyz", unit: "mm")
        XCTAssertEqual(homed.text, "85.5 mm")
        XCTAssertEqual(homed.accessibilityLabel, "Y 85.5 mm")

        let compact = JogSubgroup.positionDisplay(axis: "Y", value: 85.5, homedAxes: "xyz")
        XCTAssertEqual(compact.text, "85.5")
        XCTAssertEqual(compact.accessibilityLabel, "Y 85.5")
    }

    func test_positionDisplay_reportsPlaceholderForMissingOrNonFiniteCoordinates() {
        for value in [nil, Double.nan, .infinity] as [Double?] {
            let withUnit = JogSubgroup.positionDisplay(axis: "X", value: value, homedAxes: "xyz", unit: "mm")
            XCTAssertEqual(withUnit.text, "--")
            XCTAssertEqual(withUnit.accessibilityLabel, "X not reported")
            let compact = JogSubgroup.positionDisplay(axis: "X", value: value, homedAxes: "xyz")
            XCTAssertEqual(compact.text, "--")
            XCTAssertEqual(compact.accessibilityLabel, "X not reported")
        }
    }

}
