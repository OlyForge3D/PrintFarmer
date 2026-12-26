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

    func test_eagerGridMatchesLazyGridGeometry() async throws {
        let cases: [(name: String, metrics: FarmCardGridMetrics, width: CGFloat)] = [
            ("phone", FarmCardGridMetrics(minimumColumnWidth: nil, rowSpacing: 12), 370),
            ("live iPad", FarmCardGridMetrics(minimumColumnWidth: 300, rowSpacing: 12), 680),
            ("wide live iPad", FarmCardGridMetrics(minimumColumnWidth: 300, rowSpacing: 12), 1000),
            ("cached iPad", FarmCardGridMetrics(minimumColumnWidth: 320, columnSpacing: 16, rowSpacing: 16), 680)
        ]
        for testCase in cases {
            let eager = try await layout(eager: true, metrics: testCase.metrics, width: testCase.width)
            let lazy = try await layout(eager: false, metrics: testCase.metrics, width: testCase.width)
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
    /// tree, so a small fleet must build every card even when it starts outside the viewport.
    func test_smallFleetBuildsCardsOutsideTheViewport() async throws {
        let metrics = FarmCardGridMetrics(minimumColumnWidth: nil, rowSpacing: 12)
        let eager = try await layout(eager: true, metrics: metrics, width: 370, count: 30, viewportHeight: 300)
        let lazy = try await layout(eager: false, metrics: metrics, width: 370, count: 30, viewportHeight: 300)
        XCTAssertEqual(eager.cards.count, 30)
        XCTAssertLessThan(lazy.cards.count, 30, "A large fleet keeps lazy realization")
    }

    /// Hosts the grid at the top of a vertical scroll view, as the Farm does.
    private func layout(
        eager: Bool,
        metrics: FarmCardGridMetrics,
        width: CGFloat,
        count: Int? = nil,
        viewportHeight: CGFloat = 4000
    ) async throws -> GridRecorder {
        let recorder = GridRecorder()
        let cardCount = count ?? heights.count
        let heights = heights
        let grid = FarmCardGrid(
            cardCount: eager ? cardCount : FarmCardGrid<EmptyView>.eagerCardLimit,
            metrics: metrics
        ) {
            ForEach(0..<cardCount, id: \.self) { index in
                Color.clear
                    .frame(maxWidth: index % 3 == 1 ? 150 : .infinity)
                    .frame(height: heights[index % heights.count])
                    .onGeometryChange(for: CGRect.self) { proxy in
                        proxy.frame(in: .named("farm.card.grid"))
                    } action: { frame in
                        recorder.cards[index] = frame
                    }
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

        var stableIterations = 0
        var lastCount = -1
        let deadline = ContinuousClock.now + .seconds(3)
        while ContinuousClock.now < deadline, stableIterations < 5 {
            host.view.setNeedsLayout()
            host.view.layoutIfNeeded()
            try await Task.sleep(for: .milliseconds(10))
            stableIterations = recorder.cards.count == lastCount && lastCount > 0 ? stableIterations + 1 : 0
            lastCount = recorder.cards.count
        }
        return recorder
    }
}

@MainActor
private final class GridRecorder {
    var cards: [Int: CGRect] = [:]
    var gridHeight: CGFloat = 0
}
