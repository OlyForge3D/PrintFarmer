import SwiftUI
import UIKit
import XCTest
import CryptoKit
import ImageIO
import KeychainSwift
import UniformTypeIdentifiers
@testable import PrintFarmer

@MainActor
final class ThemeColorsTests: XCTestCase {
    private let minimumTextContrast = 4.5

    func test_statusTextColorsMeetContrastFloorInBothAppearances() {
        assertContrast(Color.pfError, against: Color.pfBackground, style: .light)
        assertContrast(Color.pfError, against: Color.pfBackground, style: .dark)
        assertContrast(Color.pfWarning, against: Color.pfBackground, style: .light)
        assertContrast(Color.pfWarning, against: Color.pfBackground, style: .dark)
    }

    func test_primaryButtonWhiteLabelMeetsContrastFloorInBothAppearances() {
        assertContrast(Color.pfButtonPrimaryText, against: Color.pfButtonPrimary, style: .light)
        assertContrast(Color.pfButtonPrimaryText, against: Color.pfButtonPrimary, style: .dark)
    }

    func test_whiteLabelStatusFillsMeetContrastFloor() {
        assertContrast(.white, against: Color.pfErrorFill, style: .light)
        assertContrast(.white, against: Color.pfErrorFill, style: .dark)
        assertContrast(.white, against: Color.pfWarningFill, style: .light)
        assertContrast(.white, against: Color.pfWarningFill, style: .dark)
    }

    func test_errorForegroundAndFillTokensPreserveTheirDistinctRoles() {
        assertColor(Color.pfError, equals: "#dc2626", style: .light)
        assertColor(Color.pfError, equals: "#f87171", style: .dark)
        assertColor(Color.pfErrorFill, equals: "#dc2626", style: .light)
        assertColor(Color.pfErrorFill, equals: "#dc2626", style: .dark)
    }

    func test_brandSideValuesArePreserved() {
        assertColor(Color.pfError, equals: "#dc2626", style: .light)
        assertColor(Color.pfWarning, equals: "#d97706", style: .dark)
    }

    /// #4160: at ordinary text sizes Scan's Done and the server editor's Cancel
    /// sit in the navigation bar. Host each real view under the product's root
    /// modifiers (PFarmApp: `.tint(Color.pfAccent)` and the theme's colour
    /// scheme) in a window filling the actual scene. The label must render a
    /// supported population of solid glyph pixels in adaptive pfTextPrimary,
    /// and that colour must clear the floor against the control's own fill,
    /// which must be the opaque adaptive pfBackgroundTertiary capsule rather
    /// than glass, on a target of at least 44 × 44 pt (#4160 successor). On
    /// each side the fill ends 1 pt and the pfBorderLight edge 0 pt inside the
    /// measured frame, within a device pixel, so it is the drawn capsule; in
    /// light mode only that edge tells the capsule from a grouped background.
    /// The two failures are reported separately: a label drawn in another
    /// colour is a missing adaptive colour even where that colour happens to
    /// pass. This is a hosted render, not the presented sheet; the catalog
    /// audit covers that.
    func test_dismissToolbarLabelsMeetContrastFloorUnderProductTint() async throws {
        let suite = "ThemeColorsToolbar-\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(suite, isDirectory: true)
        addTeardownBlock {
            UserDefaults(suiteName: suite)?.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: root)
        }
        let registry = ServerRegistry(userDefaults: defaults, migrateLegacyServerURL: false)
        // Scan refreshes capabilities on appear; the mock session keeps it in-process.
        let api = MockAPIClient()
        api.requestHandler = { request in (TestData.httpResponse(url: request.url, statusCode: 404), Data()) }
        let services = ServiceContainer(
            baseURL: TestData.testBaseURL,
            serverRegistry: registry,
            credentialsStore: ServerCredentialsStore(keychain: KeychainSwift(keyPrefix: suite)),
            userDefaultsBox: AuthServiceUserDefaultsBox(defaults),
            farmSnapshotRootURL: root,
            synchronizeOfflineQueueOnStartup: false,
            apiClientFactory: { url, generation, _, _, _ in
                APIClient(baseURL: url, session: api.urlSession, serverGeneration: generation, authenticated: nil)
            },
            signalRServiceFactory: { _, _ in MockSignalRService() }
        )
        for style in [UIUserInterfaceStyle.light, .dark] {
            try await assertToolbarLabelContrast(
                "Done", style: style,
                ScanFlowView().environment(AppRouter()).environment(services)
            )
            let editor = ServerManagementViewModel(registry: registry)
            try await assertToolbarLabelContrast(
                "Cancel", style: style,
                NavigationStack { ServerEditorView(viewModel: editor, mode: .add) }
            )
            #if DEBUG
            // #4218: a confirming action shares the opaque fill beside its dismiss.
            let review = try XCTUnwrap(UITestBootstrap.catalogOfflineWriteReview(in: [
                "--uitesting", "--uitesting-catalog-root", "--uitesting-catalog-root-offline-review",
            ]))
            for label in ["Cancel", "Retry as New"] {
                try await assertToolbarLabelContrast(
                    label, style: style,
                    OfflineWriteReviewSheet(review: review, onCancel: {}, onRetryAsNew: {})
                )
            }
            #endif
        }
    }

    /// #4218: the opaque control owns its disabled state. A disabled dismiss or
    /// confirm action draws legible pfTextSecondary ink on its own fill, is
    /// exposed as not enabled and ignores activation; once enabled it acts.
    func test_opaqueToolbarActionsHonourEnabledState() async throws {
        final class Taps { var labels: [String] = [] }
        for isEnabled in [false, true] {
            for style in [UIUserInterfaceStyle.light, .dark] {
                let taps = Taps()
                let probe = NavigationStack {
                    List { Text("Probe") }
                        .navigationTitle("Probe")
                        .navigationBarTitleDisplayMode(.inline)
                        .opaqueDismissToolbarItem("Skip", isEnabled: isEnabled) { taps.labels.append("Skip") }
                        .opaqueConfirmToolbarItem("Create spool", placement: .primaryAction, isEnabled: isEnabled) {
                            taps.labels.append("Create spool")
                        }
                }
                for label in ["Skip", "Create spool"] {
                    try await assertToolbarLabelContrast(
                        label, style: style, probe, ink: isEnabled ? .pfTextPrimary : .pfTextSecondary
                    ) { window in
                        let button = try XCTUnwrap(VisibleText.elements(in: window).first {
                            $0.accessibilityLabel == label && $0.accessibilityTraits.contains(.button)
                        }, label)
                        XCTAssertEqual(button.accessibilityTraits.contains(.notEnabled), !isEnabled, label)
                        _ = button.accessibilityActivate()
                    }
                    XCTAssertEqual(taps.labels, isEnabled ? [label] : [], "\(label) enabled: \(isEnabled)")
                    taps.labels.removeAll()
                }
            }
        }
    }

    /// One render of the whole window and the pixels 6 pt inside the control,
    /// so its glass rim and shadow are read as neither fill nor text.
    private struct ToolbarRender: Equatable {
        let control: CGRect
        let pixels: CGRect
        let crop: [UInt8]
        let edges: [DrawnEdge]
        let candidates: [ToolbarCandidate]
        let png: Data
        let scale: CGFloat

        static func == (lhs: Self, rhs: Self) -> Bool {
            lhs.control == rhs.control && lhs.pixels == rhs.pixels && lhs.crop == rhs.crop && lhs.edges == rhs.edges
        }
    }

    /// Solid pixels within this many 8-bit steps of a colour count as that colour.
    /// A label needs at least 24 pt² of them across 16 pt; native catalog labels
    /// show about 120 pt² across 37–50 pt, stray edge matches at most about 1 pt².
    private let solidTolerance = 6
    private let minimumLabelArea: CGFloat = 24
    private let minimumLabelSpan = 16.0
    /// The product's 1 pt inner edge, and how far past the frame to search.
    private let edgeWidth = 1.0
    private let edgeSearch: CGFloat = 4

    private func assertToolbarLabelContrast<Content: View>(
        _ label: String,
        style: UIUserInterfaceStyle,
        _ content: Content,
        ink: Color = .pfTextPrimary,
        whileRendered: ((UIWindow) throws -> Void)? = nil,
        file: StaticString = #filePath,
        line: UInt = #line
    ) async throws {
        let mode = style == .dark ? "dark" : "light"
        let host = UIHostingController(
            rootView: content
                .tint(Color.pfAccent)
                .preferredColorScheme(style == .dark ? .dark : .light)
                // The toolbar buttons exist only below accessibility sizes.
                .dynamicTypeSize(.large)
        )
        let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
        let scene = try XCTUnwrap(scenes.first { $0.activationState == .foregroundActive } ?? scenes.first, file: file, line: line)
        let previousKey = scene.keyWindow
        let window = UIWindow(windowScene: scene)
        window.frame = scene.coordinateSpace.bounds
        window.overrideUserInterfaceStyle = style
        window.rootViewController = host
        window.makeKeyAndVisible()
        defer {
            window.isHidden = true
            window.rootViewController = nil
            window.windowScene = nil
            previousKey?.makeKey()
        }

        // Reacquire the control for every sample and judge only a render that
        // two consecutive samples agree on, never a transition.
        let ownFill = rgb8(Color.pfBackgroundTertiary, style: style)
        let edgeColour = rgb8(Color.pfBorderLight, style: style)
        var previous: ToolbarRender?
        var stable: ToolbarRender?
        let deadline = Date().addingTimeInterval(10)
        while stable == nil, Date() < deadline {
            let next = toolbarRender(label, in: window, fill: ownFill, edge: edgeColour)
            if let next, next == previous {
                stable = next
            } else {
                previous = next
                try await Task.sleep(for: .milliseconds(50))
            }
        }
        let render = try XCTUnwrap(
            stable, "\(label) never rendered stably in the \(mode) navigation bar", file: file, line: line
        )
        let reading = labelReading(render, expected: rgb8(ink, style: style))
        try whileRendered?(window)
        try attach(render, reading, label: label, mode: mode, window: window)

        XCTAssertGreaterThanOrEqual(
            reading.fillShare, 0.2, "\(label) has no uniform \(mode) fill to measure against", file: file, line: line
        )
        XCTAssertLessThanOrEqual(
            distance(reading.fill, ownFill),
            solidTolerance,
            "\(label) must sit on its own opaque \(hex(ownFill)) fill in \(mode) mode, not \(hex(reading.fill))",
            file: file,
            line: line
        )
        XCTAssertGreaterThanOrEqual(
            render.control.width, 44, "\(label) target width in \(mode) mode: \(render.control)", file: file, line: line
        )
        XCTAssertGreaterThanOrEqual(
            render.control.height, 44, "\(label) target height in \(mode) mode: \(render.control)", file: file, line: line
        )
        // The measured frame must be the drawn capsule, not a wrapper, smaller
        // element or matching background: fill and edge end where it places them.
        // Pixel-to-point conversion carries floating-point noise at exactly one pixel.
        let onePixel = 1 / Double(render.scale) + 1e-9
        for edge in render.edges {
            let fillEnd = edge.fill.map { "\($0) pt" } ?? "nowhere within \(edgeSearch) pt"
            let edgeEnd = edge.edge.map { "\($0) pt" } ?? "not found"
            XCTAssertTrue(
                edge.fill.map { abs($0 - edgeWidth) <= onePixel } == true && edge.edge.map { abs($0) <= onePixel } == true,
                "\(label) \(edge.side) side in \(mode) mode: own \(hex(ownFill)) fill ends \(fillEnd) and \(hex(edgeColour)) "
                    + "edge \(edgeEnd) inside \(render.control); expected \(edgeWidth) and 0 pt within \(onePixel) pt",
                file: file, line: line
            )
        }
        let other = reading.other.map { "\(hex($0.color)) (\($0.count) px) at \($0.ratio):1" } ?? "none"
        let supported = reading.population >= reading.minimumPopulation && reading.spanPoints >= minimumLabelSpan
        XCTAssertTrue(
            supported,
            "\(label) is not drawn in its expected ink in \(mode) mode: \(reading.population) solid "
                + "\(hex(reading.expected)) pixels over \(reading.spanPoints) pt on \(hex(reading.fill)); "
                + "the most common other colour is \(other)",
            file: file,
            line: line
        )
        if supported, let mean = reading.mean, let ratio = reading.ratio {
            XCTAssertGreaterThanOrEqual(
                ratio,
                minimumTextContrast,
                "\(label) measures pfTextPrimary \(hex(mean)) on \(hex(reading.fill)) at \(ratio):1 in \(mode) mode",
                file: file,
                line: line
            )
        }
    }

    /// Every element labelled `label` with the button trait, in window coordinates.
    private func toolbarCandidates(_ label: String, in window: UIWindow) -> [ToolbarCandidate] {
        guard let screen = window.windowScene?.screen.coordinateSpace else { return [] }
        let elements = VisibleText.elements(in: window)
        let bars = elements.compactMap { $0 as? UINavigationBar }.map { $0.convert($0.bounds, to: window) }
        return elements
            .filter { $0.accessibilityLabel == label && $0.accessibilityTraits.contains(.button) }
            .map { element in
                let frame = window.convert(element.accessibilityFrame, from: screen)
                return ToolbarCandidate(
                    type: String(describing: type(of: element)),
                    frame: frame,
                    inBar: bars.contains { $0.contains(CGPoint(x: frame.midX, y: frame.midY)) }
                )
            }
    }

    /// The largest navigation-bar candidate, in window coordinates.
    private func toolbarControlFrame(_ candidates: [ToolbarCandidate]) -> CGRect? {
        candidates
            .filter { $0.inBar && $0.frame.width >= 24 && $0.frame.height >= 24 }
            .map(\.frame)
            .max { $0.width * $0.height < $1.width * $1.height }
    }

    private func toolbarRender(
        _ label: String,
        in window: UIWindow,
        fill: SIMD3<Int>,
        edge: SIMD3<Int>
    ) -> ToolbarRender? {
        let candidates = toolbarCandidates(label, in: window)
        guard let control = toolbarControlFrame(candidates) else { return nil }
        let inner = control.insetBy(dx: 6, dy: 6)
        let format = UIGraphicsImageRendererFormat(for: window.traitCollection)
        format.preferredRange = .standard
        var drawn = false
        let image = UIGraphicsImageRenderer(bounds: window.bounds, format: format).image { _ in
            drawn = window.drawHierarchy(in: window.bounds, afterScreenUpdates: true)
        }
        let scale = format.scale
        let pixels = CGRect(
            x: inner.minX * scale, y: inner.minY * scale, width: inner.width * scale, height: inner.height * scale
        ).integral
        // Measure and attach the same 8-bit sRGB pixels.
        guard drawn, !inner.isEmpty, window.bounds.contains(inner), let source = image.cgImage,
              CGRect(x: 0, y: 0, width: source.width, height: source.height).contains(pixels),
              let space = CGColorSpace(name: CGColorSpace.sRGB),
              let context = CGContext(
                  data: nil, width: source.width, height: source.height, bitsPerComponent: 8,
                  bytesPerRow: source.width * 4, space: space, bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue
              ) else { return nil }
        context.draw(source, in: CGRect(x: 0, y: 0, width: source.width, height: source.height))
        let png = NSMutableData()
        guard let bitmap = context.makeImage(), let data = context.data,
              let destination = CGImageDestinationCreateWithData(png, UTType.png.identifier as CFString, 1, nil)
        else { return nil }
        CGImageDestinationAddImage(destination, bitmap, nil)
        guard CGImageDestinationFinalize(destination) else { return nil }
        let bytes = UnsafeBufferPointer(
            start: data.assumingMemoryBound(to: UInt8.self), count: source.width * source.height * 4
        )
        var crop: [UInt8] = []
        for row in Int(pixels.minY)..<Int(pixels.maxY) {
            let start = (row * source.width + Int(pixels.minX)) * 4
            crop += bytes[start..<(start + Int(pixels.width) * 4)]
        }
        let edges = drawnEdges(of: control, crop: pixels, scale: scale, colours: (fill, edge)) { x, y in
            guard x >= 0, y >= 0, x < source.width, y < source.height else { return nil }
            let offset = (y * source.width + x) * 4
            return SIMD3(Int(bytes[offset]), Int(bytes[offset + 1]), Int(bytes[offset + 2]))
        }
        return ToolbarRender(
            control: control, pixels: pixels, crop: crop, edges: edges, candidates: candidates, png: png as Data, scale: scale
        )
    }

    private struct LabelReading {
        let expected: SIMD3<Int>
        let fill: SIMD3<Int>
        let fillShare: Double
        let population: Int
        let minimumPopulation: Int
        let spanPoints: Double
        let mean: SIMD3<Int>?
        let ratio: Double?
        let other: OtherColor?
    }

    private struct OtherColor {
        let color: SIMD3<Int>
        let count: Int
        let ratio: Double
    }

    /// The control's dominant fill, and the solid pixels within `solidTolerance`
    /// of the expected label colour; a stray edge or glyph cannot reach the floor.
    private func labelReading(_ render: ToolbarRender, expected: SIMD3<Int>) -> LabelReading {
        let width = Int(render.pixels.width)
        var counts: [SIMD3<Int>: Int] = [:]
        for offset in stride(from: 0, to: render.crop.count, by: 4) {
            let pixel = SIMD3(Int(render.crop[offset]), Int(render.crop[offset + 1]), Int(render.crop[offset + 2]))
            counts[pixel, default: 0] += 1
        }
        let total = max(render.crop.count / 4, 1)
        // Order ties by colour too, so equal renders always give equal readings.
        func ranksBelow(_ lhs: (key: SIMD3<Int>, value: Int), _ rhs: (key: SIMD3<Int>, value: Int)) -> Bool {
            lhs.value != rhs.value ? lhs.value < rhs.value
                : [lhs.key.x, lhs.key.y, lhs.key.z].lexicographicallyPrecedes([rhs.key.x, rhs.key.y, rhs.key.z])
        }
        let fill = counts.max(by: ranksBelow)?.key ?? .zero
        var population = 0
        var sum = SIMD3<Int>.zero
        var columns: (min: Int, max: Int) = (.max, .min)
        for offset in stride(from: 0, to: render.crop.count, by: 4) {
            let pixel = SIMD3(Int(render.crop[offset]), Int(render.crop[offset + 1]), Int(render.crop[offset + 2]))
            guard distance(pixel, expected) <= solidTolerance else { continue }
            population += 1
            sum &+= pixel
            let column = (offset / 4) % width
            columns = (min(columns.min, column), max(columns.max, column))
        }
        let other = counts
            .filter { distance($0.key, fill) > solidTolerance && distance($0.key, expected) > solidTolerance }
            .max(by: ranksBelow)
        let mean = population == 0 ? nil : SIMD3(
            Int((Double(sum.x) / Double(population)).rounded()),
            Int((Double(sum.y) / Double(population)).rounded()),
            Int((Double(sum.z) / Double(population)).rounded())
        )
        return LabelReading(
            expected: expected,
            fill: fill,
            fillShare: Double(counts[fill] ?? 0) / Double(total),
            population: population,
            minimumPopulation: Int((minimumLabelArea * render.scale * render.scale).rounded(.up)),
            spanPoints: population == 0 ? 0 : Double(columns.max - columns.min + 1) / Double(render.scale),
            mean: mean,
            ratio: mean.map { contrast($0, on: fill) },
            other: other.map { OtherColor(color: $0.key, count: $0.value, ratio: contrast($0.key, on: fill)) }
        )
    }

    /// Attaches the exact PNG measured and a receipt an independent checker can
    /// recompute from it, before any assertion can stop the test.
    private func attach(
        _ render: ToolbarRender,
        _ reading: LabelReading,
        label: String,
        mode: String,
        window: UIWindow
    ) throws {
        let image = XCTAttachment(data: render.png, uniformTypeIdentifier: "public.png")
        image.name = "toolbar-\(label)-\(mode)"
        image.lifetime = .keepAlways
        add(image)
        func rect(_ value: CGRect) -> [Double] {
            [value.minX, value.minY, value.width, value.height].map { Double($0) }
        }
        func color(_ value: SIMD3<Int>) -> [Int] { [value.x, value.y, value.z] }
        let receipt: [String: Any] = [
            "label": label,
            "appearance": mode,
            "hosted": true,
            "runtime": UIDevice.current.systemVersion,
            "idiom": UIDevice.current.userInterfaceIdiom == .pad ? "pad" : "phone",
            "device": ProcessInfo.processInfo.environment["SIMULATOR_MODEL_IDENTIFIER"] ?? "unknown",
            "scale": Double(render.scale),
            "sceneBounds": window.windowScene.map { rect($0.coordinateSpace.bounds) as Any } ?? NSNull(),
            "windowBounds": rect(window.bounds),
            "controlPoints": rect(render.control),
            // Every labelled button found, so the selected frame can be told from a wrapper.
            "candidates": render.candidates.map { ["type": $0.type, "frame": rect($0.frame), "inBar": $0.inBar] as [String: Any] },
            "edges": render.edges.map { edge -> Any in
                ["side": edge.side, "fillPoints": edge.fill.map { $0 as Any } ?? NSNull(), "edgePoints": edge.edge.map { $0 as Any } ?? NSNull()]
                    as [String: Any]
            },
            "expectedEdge": color(rgb8(Color.pfBorderLight, style: mode == "dark" ? .dark : .light)),
            "edgeWidthPoints": edgeWidth,
            "edgeSearchPoints": Double(edgeSearch),
            "cropPixels": rect(render.pixels),
            "tolerance": solidTolerance,
            "fill": color(reading.fill),
            "expectedFill": color(rgb8(Color.pfBackgroundTertiary, style: mode == "dark" ? .dark : .light)),
            "fillShare": reading.fillShare,
            "expected": color(reading.expected),
            "population": reading.population,
            "minimumPopulation": reading.minimumPopulation,
            "spanPoints": reading.spanPoints,
            "minimumSpanPoints": minimumLabelSpan,
            "mean": reading.mean.map { color($0) as Any } ?? NSNull(),
            "ratio": reading.ratio.map { $0 as Any } ?? NSNull(),
            "minimumRatio": minimumTextContrast,
            "other": reading.other.map { other -> Any in
                ["color": color(other.color), "count": other.count, "ratio": other.ratio] as [String: Any]
            } ?? NSNull(),
            // The measured crop's RGB bytes, which the attached PNG must reproduce exactly.
            "cropSha256": sha256(Data(render.crop.enumerated().filter { $0.offset % 4 != 3 }.map(\.element))),
            "pngSha256": sha256(render.png),
        ]
        let data = try JSONSerialization.data(withJSONObject: receipt, options: [.sortedKeys])
        let attachment = XCTAttachment(data: data, uniformTypeIdentifier: "public.json")
        attachment.name = "toolbar-\(label)-\(mode)-receipt"
        attachment.lifetime = .keepAlways
        add(attachment)
    }

    private func sha256(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }

    private func distance(_ lhs: SIMD3<Int>, _ rhs: SIMD3<Int>) -> Int {
        let delta = lhs &- rhs
        return max(abs(delta.x), abs(delta.y), abs(delta.z))
    }

    private func hex(_ value: SIMD3<Int>) -> String {
        String(format: "#%02x%02x%02x", value.x, value.y, value.z)
    }

    private func rgb8(_ color: Color, style: UIUserInterfaceStyle) -> SIMD3<Int> {
        let value = components(for: color, style: style)
        return SIMD3(Int((value.red * 255).rounded()), Int((value.green * 255).rounded()), Int((value.blue * 255).rounded()))
    }

    /// WCAG contrast of two rendered 8-bit sRGB pixels.
    private func contrast(_ foreground: SIMD3<Int>, on background: SIMD3<Int>) -> Double {
        func color(_ pixel: SIMD3<Int>) -> Color {
            Color(.sRGB, red: Double(pixel.x) / 255, green: Double(pixel.y) / 255, blue: Double(pixel.z) / 255)
        }
        return contrastRatio(
            foreground: components(for: color(foreground), style: .light),
            background: components(for: color(background), style: .light)
        )
    }

    private func assertContrast(
        _ foreground: Color,
        against background: Color,
        style: UIUserInterfaceStyle,
        file: StaticString = #filePath,
        line: UInt = #line
    ) {
        let ratio = contrastRatio(
            foreground: components(for: foreground, style: style),
            background: components(for: background, style: style)
        )

        XCTAssertGreaterThanOrEqual(
            ratio,
            minimumTextContrast,
            "Expected \(ratio):1 contrast in \(style == .dark ? "dark" : "light") mode",
            file: file,
            line: line
        )
    }

    private func assertColor(
        _ color: Color,
        equals hex: String,
        style: UIUserInterfaceStyle,
        file: StaticString = #filePath,
        line: UInt = #line
    ) {
        let actual = components(for: color, style: style)
        let expected = components(for: Color(hex: hex), style: style)

        XCTAssertEqual(actual.red, expected.red, accuracy: 0.0001, file: file, line: line)
        XCTAssertEqual(actual.green, expected.green, accuracy: 0.0001, file: file, line: line)
        XCTAssertEqual(actual.blue, expected.blue, accuracy: 0.0001, file: file, line: line)
    }

    private func components(
        for color: Color,
        style: UIUserInterfaceStyle
    ) -> (red: CGFloat, green: CGFloat, blue: CGFloat) {
        let resolved = UIColor(color).resolvedColor(
            with: UITraitCollection(userInterfaceStyle: style)
        )
        var red: CGFloat = 0
        var green: CGFloat = 0
        var blue: CGFloat = 0
        var alpha: CGFloat = 0

        XCTAssertTrue(resolved.getRed(&red, green: &green, blue: &blue, alpha: &alpha))
        return (red, green, blue)
    }

    private func contrastRatio(
        foreground: (red: CGFloat, green: CGFloat, blue: CGFloat),
        background: (red: CGFloat, green: CGFloat, blue: CGFloat)
    ) -> Double {
        let foregroundLuminance = relativeLuminance(foreground)
        let backgroundLuminance = relativeLuminance(background)
        let lighter = max(foregroundLuminance, backgroundLuminance)
        let darker = min(foregroundLuminance, backgroundLuminance)
        return (lighter + 0.05) / (darker + 0.05)
    }

    private func relativeLuminance(
        _ color: (red: CGFloat, green: CGFloat, blue: CGFloat)
    ) -> Double {
        0.2126 * linearized(color.red)
            + 0.7152 * linearized(color.green)
            + 0.0722 * linearized(color.blue)
    }

    private func linearized(_ component: CGFloat) -> Double {
        let value = Double(component)
        return value <= 0.04045
            ? value / 12.92
            : pow((value + 0.055) / 1.055, 2.4)
    }
}

/// Where a control's own fill and its edge colour each end on one side, in
/// points inside its measured frame; nil where not found within the search.
private struct DrawnEdge: Equatable {
    let side: String
    let fill: Double?
    let edge: Double?
}

/// An element labelled as the control with the button trait, as found.
private struct ToolbarCandidate {
    let type: String
    let frame: CGRect
    let inBar: Bool
}

extension ThemeColorsTests {
    /// Follows the control's centre lines out from each side of the crop over its
    /// own fill, then its edge colour, and reports where each run ends.
    private func drawnEdges(
        of control: CGRect,
        crop: CGRect,
        scale: CGFloat,
        colours: (fill: SIMD3<Int>, edge: SIMD3<Int>),
        pixel: (Int, Int) -> SIMD3<Int>?
    ) -> [DrawnEdge] {
        let row = Int((control.midY * scale).rounded(.down))
        let column = Int((control.midX * scale).rounded(.down))
        let reach = Int((edgeSearch * scale).rounded(.up))
        func walk(_ side: String, from start: Int, step: Int, edge: CGFloat, _ sample: (Int) -> SIMD3<Int>?) -> DrawnEdge {
            let line = stride(from: start, through: Int((edge * scale).rounded()) + step * reach, by: step).map(sample)
            // The offset of the first pixel past a run of `colour`, if the run ends within the search.
            func end(of colour: SIMD3<Int>, from offset: Int) -> Int? {
                var offset = offset
                while offset < line.count, let value = line[offset], distance(value, colour) <= solidTolerance { offset += 1 }
                return offset < line.count ? offset : nil
            }
            // A run ends at the inner side of the first pixel past it.
            func inset(_ offset: Int) -> Double {
                let index = start + offset * step
                return Double(step) * (Double(edge) - Double(step < 0 ? index + 1 : index) / Double(scale))
            }
            guard let fillEnd = end(of: colours.fill, from: 0), fillEnd > 0 else {
                return DrawnEdge(side: side, fill: nil, edge: nil)
            }
            // One blended pixel may separate the fill from the solid edge.
            let solid = [fillEnd, fillEnd + 1].first { offset in
                offset < line.count && line[offset].map { distance($0, colours.edge) <= solidTolerance } == true
            }
            let edgeEnd = solid.flatMap { end(of: colours.edge, from: $0) }
            return DrawnEdge(side: side, fill: inset(fillEnd), edge: edgeEnd.map(inset))
        }
        return [
            walk("left", from: Int(crop.minX), step: -1, edge: control.minX) { pixel($0, row) },
            walk("right", from: Int(crop.maxX) - 1, step: 1, edge: control.maxX) { pixel($0, row) },
            walk("top", from: Int(crop.minY), step: -1, edge: control.minY) { pixel(column, $0) },
            walk("bottom", from: Int(crop.maxY) - 1, step: 1, edge: control.maxY) { pixel(column, $0) },
        ]
    }
}
