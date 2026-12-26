import XCTest
import SwiftUI
@testable import PrintFarmer

@MainActor
final class FarmCardGridTests: XCTestCase {

    /// Pixel-aligned card heights from the Farm fixture at 3x: printing, ready and
    /// failure-suspected cards, whose fractional sum exercises LazyVGrid's rounding.
    private let heights: [CGFloat] = [
        328.0 / 3, 328.0 / 3, 80, 346.0 / 3, 80, 328.0 / 3, 80, 80, 80, 80, 328.0 / 3, 80
    ]

    /// Compares against the `LazyVGrid` columns the live and cached Farm used before #4416,
    /// written exactly as they were, including the live Farm's default column spacing.
    func test_gridMatchesThePreviousLazyGridGeometry() async throws {
        let cases: [(name: String, metrics: FarmCardGridMetrics, legacy: [GridItem], width: CGFloat)] = [
            ("live phone", FarmCardGridMetrics(minimumColumnWidth: nil, rowSpacing: 12),
             [GridItem(.flexible())], 370),
            ("live iPad", FarmCardGridMetrics(minimumColumnWidth: 300, rowSpacing: 12),
             [GridItem(.adaptive(minimum: 300))], 680),
            ("wide live iPad", FarmCardGridMetrics(minimumColumnWidth: 300, rowSpacing: 12),
             [GridItem(.adaptive(minimum: 300))], 1000),
            ("landscape live iPad", FarmCardGridMetrics(minimumColumnWidth: 300, rowSpacing: 12),
             [GridItem(.adaptive(minimum: 300))], 1024),
            ("cached phone", FarmCardGridMetrics(minimumColumnWidth: nil, columnSpacing: 16, rowSpacing: 16),
             [GridItem(.flexible())], 370),
            ("cached iPad", FarmCardGridMetrics(minimumColumnWidth: 320, columnSpacing: 16, rowSpacing: 16),
             [GridItem(.adaptive(minimum: 320), spacing: 16)], 680),
            ("landscape cached iPad", FarmCardGridMetrics(minimumColumnWidth: 320, columnSpacing: 16, rowSpacing: 16),
             [GridItem(.adaptive(minimum: 320), spacing: 16)], 1024)
        ]
        for testCase in cases {
            let eager = try await layout(.eager(testCase.metrics), width: testCase.width)
            let lazy = try await layout(
                .lazy(testCase.legacy, rowSpacing: testCase.metrics.rowSpacing), width: testCase.width
            )
            XCTAssertEqual(eager.cards.count, heights.count, testCase.name)
            XCTAssertEqual(Set(eager.cards.keys), Set(lazy.cards.keys), testCase.name)
            XCTAssertEqual(eager.gridHeight, lazy.gridHeight, accuracy: 0.01, "\(testCase.name) scroll extent")
            for (index, frame) in eager.cards {
                guard let lazyFrame = lazy.cards[index] else { continue }
                XCTAssertEqual(frame.minX, lazyFrame.minX, accuracy: 0.01, "\(testCase.name) card \(index)")
                XCTAssertEqual(frame.minY, lazyFrame.minY, accuracy: 0.01, "\(testCase.name) card \(index)")
                XCTAssertEqual(frame.width, lazyFrame.width, accuracy: 0.01, "\(testCase.name) card \(index)")
                XCTAssertEqual(frame.height, lazyFrame.height, accuracy: 0.01, "\(testCase.name) card \(index)")
            }
        }
    }

    /// #4416: cards realized lazily after the first render can stay out of the accessibility
    /// tree, so every fleet size builds every card, including ones outside the viewport.
    func test_largeFleetBuildsEveryCardOutsideTheViewport() async throws {
        let metrics = FarmCardGridMetrics(minimumColumnWidth: nil, rowSpacing: 12)
        let eager = try await layout(.eager(metrics), width: 370, count: 120, viewportHeight: 300)
        let lazy = try await layout(
            .lazy([GridItem(.flexible())], rowSpacing: 12), width: 370, count: 120, viewportHeight: 300
        )
        XCTAssertEqual(eager.cards.count, 120)
        XCTAssertLessThan(lazy.cards.count, 120, "The reference LazyVGrid realizes cards lazily")
    }

    /// Building every card must not fetch job media for cards far outside the viewport.
    func test_cardsLoadJobMediaOnlyNearTheViewport() async throws {
        let printers = try (0..<40).map { _ in try Self.printingPrinter() }
        let thumbnails = RequestRecorder()
        let service = MockPrinterService()
        service.thumbnailHandler = { id, _ in
            thumbnails.record(id)
            throw NetworkError.notFound
        }
        let viewportHeight: CGFloat = 600
        let host = UIHostingController(
            rootView: ScrollView {
                FarmCardGrid(metrics: FarmCardGridMetrics(minimumColumnWidth: nil, rowSpacing: 12)) {
                    ForEach(printers) { PrinterCardView(printer: $0, printerService: service) }
                }
            }
            .frame(width: 370, height: viewportHeight)
            .transaction { $0.disablesAnimations = true }
        )
        let window = UIWindow(frame: CGRect(x: 0, y: 0, width: 370, height: viewportHeight))
        window.rootViewController = host
        window.isHidden = false
        defer { window.isHidden = true; window.rootViewController = nil }

        let requests = { thumbnails.ids.count + service.statusRequestedIDs.count }
        try await settle(host, until: { thumbnails.ids.contains(printers[0].id) }, observed: requests)
        let first = thumbnails.ids
        XCTAssertTrue(first.contains(printers[0].id), "Visible cards load their job thumbnail")
        XCTAssertFalse(first.contains(printers[39].id), "A card far below the viewport waits")
        XCTAssertLessThan(first.count, printers.count / 2, "Off-screen cards must not all fetch media")
        XCTAssertEqual(Set(service.statusRequestedIDs), first, "ETA polling follows the same cards")

        let scrollView = try XCTUnwrap(Self.scrollView(in: host.view))
        scrollView.setContentOffset(
            CGPoint(x: 0, y: scrollView.contentSize.height - scrollView.bounds.height), animated: false
        )
        try await settle(host, until: { thumbnails.ids.contains(printers[39].id) }, observed: requests)
        XCTAssertTrue(thumbnails.ids.contains(printers[39].id), "Scrolling near a card starts its media")
    }

    private enum GridKind {
        case eager(FarmCardGridMetrics)
        case lazy([GridItem], rowSpacing: CGFloat)
    }

    /// Hosts the grid at the top of a vertical scroll view, as the Farm does.
    private func layout(
        _ kind: GridKind,
        width: CGFloat,
        count: Int? = nil,
        viewportHeight: CGFloat = 4000
    ) async throws -> GridRecorder {
        let recorder = GridRecorder()
        let cardCount = count ?? heights.count
        let heights = heights
        let cards = ForEach(0..<cardCount, id: \.self) { index in
            Color.clear
                .frame(maxWidth: index % 3 == 1 ? 150 : .infinity)
                .frame(height: heights[index % heights.count])
                .onGeometryChange(for: CGRect.self) { proxy in
                    proxy.frame(in: .named("farm.card.grid"))
                } action: { frame in
                    recorder.cards[index] = frame
                }
        }
        let grid = Group {
            switch kind {
            case .eager(let metrics): FarmCardGrid(metrics: metrics) { cards }
            case .lazy(let columns, let rowSpacing): LazyVGrid(columns: columns, spacing: rowSpacing) { cards }
            }
        }
        .onGeometryChange(for: CGFloat.self) { proxy in
            proxy.size.height
        } action: { height in
            recorder.gridHeight = height
        }
        .coordinateSpace(.named("farm.card.grid"))

        let host = UIHostingController(
            rootView: ScrollView { grid }
                .frame(width: width, height: viewportHeight)
                .transaction { $0.disablesAnimations = true }
        )
        let window = UIWindow(frame: CGRect(x: 0, y: 0, width: width, height: viewportHeight))
        window.rootViewController = host
        window.isHidden = false
        defer { window.isHidden = true; window.rootViewController = nil }

        try await settle(host) { recorder.cards.count }
        return recorder
    }

    /// Lays the host out until `until` holds and `observed` stays unchanged and nonzero for
    /// several passes, or three seconds pass.
    private func settle(
        _ host: UIViewController,
        until condition: () -> Bool = { true },
        observed: () -> Int
    ) async throws {
        var stableIterations = 0
        var last = -1
        let deadline = ContinuousClock.now + .seconds(3)
        while ContinuousClock.now < deadline, stableIterations < 5 || !condition() {
            host.view.setNeedsLayout()
            host.view.layoutIfNeeded()
            try await Task.sleep(for: .milliseconds(20))
            let current = observed()
            stableIterations = current == last && current > 0 ? stableIterations + 1 : 0
            last = current
        }
    }

    private static func printingPrinter() throws -> Printer {
        let json = TestJSON.printer.replacingOccurrences(
            of: TestData.testUUID.uuidString.lowercased(), with: UUID().uuidString.lowercased()
        )
        return try TestData.decoder.decode(Printer.self, from: Data(json.utf8))
    }

    private static func scrollView(in view: UIView) -> UIScrollView? {
        if let scrollView = view as? UIScrollView { return scrollView }
        return view.subviews.lazy.compactMap { scrollView(in: $0) }.first
    }
}

@MainActor
private final class GridRecorder {
    var cards: [Int: CGRect] = [:]
    var gridHeight: CGFloat = 0
}

private final class RequestRecorder: @unchecked Sendable {
    private let lock = NSLock()
    private var recorded: Set<UUID> = []

    var ids: Set<UUID> { lock.withLock { recorded } }

    func record(_ id: UUID) {
        lock.withLock { _ = recorded.insert(id) }
    }
}
