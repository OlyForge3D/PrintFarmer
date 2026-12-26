import SwiftUI

/// Printer-card grid shared by the live and cached Farm.
///
/// SwiftUI lazy stacks can leave cards realized after the first render out of the
/// accessibility tree when realization races accessibility registration on a busy
/// device (#4416). The cards still draw, but VoiceOver and XCUITest cannot reach them,
/// even after scrolling away and back. Fleets below the web dashboard's virtualization
/// threshold therefore build every card eagerly, with the same geometry as the lazy
/// grid. Larger fleets stay lazy to bound per-card media requests.
struct FarmCardGrid<Content: View>: View {
    /// Mirrors `PRINTER_GRID_VIRTUALIZATION_THRESHOLD` in the web `PrinterCardGrid`.
    static var eagerCardLimit: Int { 60 }

    let cardCount: Int
    let metrics: FarmCardGridMetrics
    @ViewBuilder let content: () -> Content

    var body: some View {
        if cardCount < Self.eagerCardLimit {
            FarmCardGridLayout(metrics: metrics) { content() }
        } else {
            LazyVGrid(columns: metrics.gridItems, spacing: metrics.rowSpacing) { content() }
        }
    }
}

/// Column rules for `FarmCardGrid`, matching `LazyVGrid` with one flexible column or
/// with a single adaptive `GridItem`.
struct FarmCardGridMetrics: Equatable {
    /// SwiftUI's default `GridItem` spacing on iOS, kept explicit so both layouts agree.
    static let defaultColumnSpacing: CGFloat = 8

    /// `nil` lays out one flexible column; otherwise columns adapt to this minimum width.
    var minimumColumnWidth: CGFloat?
    var columnSpacing: CGFloat = Self.defaultColumnSpacing
    var rowSpacing: CGFloat

    var gridItems: [GridItem] {
        guard let minimumColumnWidth else { return [GridItem(.flexible())] }
        return [GridItem(.adaptive(minimum: minimumColumnWidth), spacing: columnSpacing)]
    }

    func columnCount(forWidth width: CGFloat) -> Int {
        guard let minimumColumnWidth, width.isFinite, width > 0 else { return 1 }
        let fitting = ((width + columnSpacing) / (minimumColumnWidth + columnSpacing)).rounded(.down)
        return max(1, Int(fitting))
    }

    func columnWidth(forWidth width: CGFloat, columns: Int) -> CGFloat {
        max(0, (width - columnSpacing * CGFloat(columns - 1)) / CGFloat(columns))
    }
}

/// Eager equivalent of `LazyVGrid`: rows take their tallest card, cards are centred in
/// their cells, and accessibility follows the data order.
private struct FarmCardGridLayout: Layout {
    let metrics: FarmCardGridMetrics

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let width = proposal.width
            ?? subviews.map { $0.sizeThatFits(.unspecified).width }.max()
            ?? 0
        let rows = rowHeights(width: width, subviews: subviews)
        let spacing = metrics.rowSpacing * CGFloat(max(0, rows.count - 1))
        // LazyVGrid reports whole-point heights; matching it keeps the Farm scroll extent unchanged.
        return CGSize(width: width, height: (rows.reduce(0, +) + spacing).rounded(.up))
    }

    func placeSubviews(
        in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()
    ) {
        let columns = metrics.columnCount(forWidth: bounds.width)
        let columnWidth = metrics.columnWidth(forWidth: bounds.width, columns: columns)
        let cellProposal = ProposedViewSize(width: columnWidth, height: nil)
        var rowMinY = bounds.minY
        for (row, height) in rowHeights(width: bounds.width, subviews: subviews).enumerated() {
            let start = row * columns
            for index in start..<min(start + columns, subviews.count) {
                let cellMinX = bounds.minX + CGFloat(index - start) * (columnWidth + metrics.columnSpacing)
                subviews[index].place(
                    at: CGPoint(x: cellMinX + columnWidth / 2, y: rowMinY + height / 2),
                    anchor: .center,
                    proposal: cellProposal
                )
            }
            rowMinY += height + metrics.rowSpacing
        }
    }

    private func rowHeights(width: CGFloat, subviews: Subviews) -> [CGFloat] {
        let columns = metrics.columnCount(forWidth: width)
        let cellProposal = ProposedViewSize(
            width: metrics.columnWidth(forWidth: width, columns: columns), height: nil
        )
        return stride(from: 0, to: subviews.count, by: columns).map { start in
            subviews[start..<min(start + columns, subviews.count)]
                .map { $0.sizeThatFits(cellProposal).height }
                .max() ?? 0
        }
    }
}
