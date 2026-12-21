import CoreGraphics

/// Re-measures contrast issues reported on elements that are not fully in view
/// (#4277). A section header's accessibility frame is its whole row, so when
/// the row runs past the screen edge, into the bottom safe-area band or under
/// the navigation bar, the audit samples off-screen pixels, the home indicator
/// or the bar rather than only the app's text. Every issue gets one outcome:
/// it fails as reported, or its element is measured again fully in view and
/// fails if the issue reproduces there. Issues seen during a re-measure get the
/// same rule; nothing is set aside.
enum EdgeContrastRemeasure {
    enum Reason: String, Equatable {
        case pastScreenEdge = "extends past the screen edge"
        case bottomBand = "intersects the bottom safe-area band"
        case underTopBar = "is under the navigation bar"
    }

    /// The tallest bottom safe-area inset of a supported device: the home
    /// indicator's band on a portrait iPhone. Shorter bands fit inside it.
    static let bottomBandHeight: CGFloat = 34
    /// Re-measures one audit may make before every remaining one fails.
    static let maximumRemeasures = 24

    /// Why a contrast issue on an element with `frame` must be re-measured, or
    /// nil when the reported issue stands. Only contrast issues qualify, and an
    /// element without a frame cannot be re-measured, so its issue stands.
    /// `top` is the bottom edge of the navigation bar above the content.
    static func reason(isContrast: Bool, frame: CGRect?, screen: CGRect, top: CGFloat) -> Reason? {
        guard isContrast, let frame, !frame.isNull, !frame.isEmpty else { return nil }
        if !screen.contains(frame) { return .pastScreenEdge }
        if frame.maxY > screen.maxY - bottomBandHeight { return .bottomBand }
        if frame.minY < top { return .underTopBar }
        return nil
    }

    /// Whether `frame` is fully in view: inside the screen, below `top` and
    /// clear of the bottom safe-area band.
    static func isFullyInView(_ frame: CGRect, screen: CGRect, top: CGFloat) -> Bool {
        guard !frame.isNull, !frame.isEmpty else { return false }
        return frame.minX >= screen.minX && frame.maxX <= screen.maxX
            && frame.minY >= max(top, screen.minY)
            && frame.maxY <= screen.maxY - bottomBandHeight
    }

    /// The vertical distance that brings `frame` fully into view with `margin`
    /// to spare, or nil when the room between `top` and the band is too short.
    static func scrollDelta(for frame: CGRect, screen: CGRect, top: CGFloat, margin: CGFloat = 8) -> CGFloat? {
        let upper = max(top, screen.minY) + margin
        let lower = screen.maxY - bottomBandHeight - margin
        guard frame.height <= lower - upper else { return nil }
        if frame.maxY > lower { return lower - frame.maxY }
        if frame.minY < upper { return upper - frame.minY }
        return 0
    }
}

/// One issue an accessibility audit reported. `key` identifies its element.
struct EdgeAuditFinding: Equatable {
    let key: String
    let name: String
    let frame: CGRect?
    let isContrast: Bool
    let summary: String
}

/// The screen under audit, as the re-measure needs it.
@MainActor
protocol EdgeContrastSurface {
    var screen: CGRect { get }
    /// The bottom edge of the navigation bar above the scrolling content.
    func top() -> CGFloat
    /// Every issue an audit reports now; `contrastOnly` limits it to contrast.
    func audit(contrastOnly: Bool) throws -> [EdgeAuditFinding]
    /// The current frame of the element a finding identified, if it is present.
    func frame(of key: String) -> CGRect?
    /// Drags the content without momentum so that element moves `delta`
    /// points; returns how far it moved.
    func scroll(_ key: String, by delta: CGFloat) -> CGFloat
}

/// One element measured again fully in view.
struct EdgeContrastRemeasurement: CustomStringConvertible {
    let element: String
    let key: String
    let reason: EdgeContrastRemeasure.Reason
    /// The element whose re-measure found this issue; nil for the first audit.
    let foundWhileRemeasuring: String?
    var reported: [String]
    var startFrame: CGRect?
    var top: CGFloat?
    var inViewFrame: CGRect?
    var restoredFrame: CGRect?
    var reproduced: [String] = []
    /// Each issue on another element while this one was in view, with its outcome.
    var others: [String] = []
    var failure: String?

    var description: String {
        let origin = foundWhileRemeasuring.map { "found while re-measuring \($0)" } ?? "found by the audit"
        var lines = ["\(element) \(reason.rawValue) (\(origin)); reported: \(reported.joined(separator: " | "))"]
        lines.append("  from \(startFrame.map { "\($0)" } ?? "nowhere") below a bar ending at \(top.map { "\($0)" } ?? "?")"
            + "; in view at \(inViewFrame.map { "\($0)" } ?? "never"); "
            + (reproduced.isEmpty ? "no contrast issue there" : "reproduced: \(reproduced.joined(separator: " | "))"))
        lines += others.map { "  other issue while in view: \($0)" }
        lines.append("  restored to \(restoredFrame.map { "\($0)" } ?? "not restored")")
        if let failure { lines.append("  FAILS: \(failure)") }
        return lines.joined(separator: "\n")
    }
}

struct EdgeAwareAuditOutcome {
    var failures: [String] = []
    var remeasurements: [EdgeContrastRemeasurement] = []
}

extension EdgeContrastRemeasure {
    /// Audits `surface` and re-measures every qualifying contrast issue fully
    /// in view, one element at a time, restoring the scroll after each.
    @MainActor
    static func audit(_ surface: some EdgeContrastSurface, limit: Int = maximumRemeasures) throws -> EdgeAwareAuditOutcome {
        var outcome = EdgeAwareAuditOutcome()
        var pending: [EdgeContrastRemeasurement] = []
        var clean: [String: CGRect] = [:]
        var failed: Set<String> = []

        func queue(_ finding: EdgeAuditFinding, _ reason: Reason, foundWhile origin: String?) -> String {
            if let index = pending.firstIndex(where: { $0.key == finding.key }) {
                pending[index].reported.append(finding.summary)
                return "covered by its pending re-measure"
            }
            pending.append(EdgeContrastRemeasurement(
                element: finding.name, key: finding.key, reason: reason,
                foundWhileRemeasuring: origin, reported: [finding.summary]
            ))
            return "re-measured separately"
        }

        let top = surface.top()
        for finding in try surface.audit(contrastOnly: false) {
            if let why = Self.reason(isContrast: finding.isContrast, frame: finding.frame, screen: surface.screen, top: top) {
                _ = queue(finding, why, foundWhile: nil)
            } else {
                outcome.failures.append(finding.summary)
            }
        }

        while !pending.isEmpty {
            var record = pending.removeFirst()
            if outcome.remeasurements.count >= limit {
                record.failure = "not re-measured: the audit reached \(limit) re-measures"
            } else {
                let name = record.element
                try remeasure(&record, on: surface) { finding, inViewTop in
                    guard let why = Self.reason(
                        isContrast: finding.isContrast, frame: finding.frame, screen: surface.screen, top: inViewTop
                    ) else {
                        outcome.failures.append("\(finding.summary): reported fully in view while re-measuring \(name)")
                        return "fails: reported fully in view"
                    }
                    if let frame = clean[finding.key] { return "already measured clean fully in view at \(frame)" }
                    if failed.contains(finding.key) { return "already failing" }
                    return queue(finding, why, foundWhile: name)
                }
            }
            if let failure = record.failure {
                failed.insert(record.key)
                outcome.failures.append("\(record.element): \(failure)")
            } else if let inView = record.inViewFrame {
                clean[record.key] = inView
            }
            outcome.remeasurements.append(record)
        }
        return outcome
    }

    @MainActor
    private static func remeasure(
        _ record: inout EdgeContrastRemeasurement,
        on surface: some EdgeContrastSurface,
        other: (EdgeAuditFinding, CGFloat) -> String
    ) throws {
        let top = surface.top()
        record.top = top
        guard let start = surface.frame(of: record.key) else {
            record.failure = "is no longer on screen to re-measure"
            return
        }
        record.startFrame = start
        guard let delta = scrollDelta(for: start, screen: surface.screen, top: top) else {
            record.failure = "cannot be brought fully into view to re-measure"
            return
        }
        let moved = surface.scroll(record.key, by: delta)
        let inViewTop = surface.top()
        if let inView = surface.frame(of: record.key), isFullyInView(inView, screen: surface.screen, top: inViewTop) {
            record.inViewFrame = inView
            for finding in try surface.audit(contrastOnly: true) {
                if finding.key == record.key {
                    record.reproduced.append(finding.summary)
                } else {
                    record.others.append("\(finding.summary) -> \(other(finding, inViewTop))")
                }
            }
            if !record.reproduced.isEmpty {
                record.failure = "contrast issue reproduces fully in view: \(record.reproduced.joined(separator: " | "))"
            }
        } else {
            let reached = surface.frame(of: record.key).map { "\($0)" } ?? "nowhere"
            record.failure = "cannot be brought fully into view to re-measure (reached \(reached))"
        }
        _ = surface.scroll(record.key, by: -moved)
        record.restoredFrame = surface.frame(of: record.key)
        let restored = record.restoredFrame.map { abs($0.minY - start.minY) <= 2 } ?? false
        if record.failure == nil, !restored {
            record.failure = "scroll was not restored after re-measuring (now at \(record.restoredFrame.map { "\($0)" } ?? "nowhere"))"
        }
    }
}
