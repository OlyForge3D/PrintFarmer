import XCTest

/// Wires `EdgeContrastRemeasure` to a live app: audits, element frames and
/// momentum-free drags of the scrolling content. It makes no decisions.
@MainActor
final class XCUIEdgeContrastSurface: EdgeContrastSurface {
    let screen: CGRect
    private let app: XCUIApplication
    private let list: XCUIElement
    private let types: XCUIAccessibilityAuditType
    private var elements: [String: XCUIElement] = [:]

    init(app: XCUIApplication, list: XCUIElement, types: XCUIAccessibilityAuditType) {
        self.app = app
        self.list = list
        self.types = types
        screen = app.frame
    }

    func top() -> CGFloat {
        let content = list.exists ? list.frame : screen
        return app.navigationBars.allElementsBoundByIndex.map(\.frame)
            .filter { $0.maxX > content.minX && $0.minX < content.maxX && $0.minY < content.midY }
            .map(\.maxY).max() ?? screen.minY
    }

    func audit(contrastOnly: Bool) throws -> [EdgeAuditFinding] {
        var findings: [EdgeAuditFinding] = []
        try app.performAccessibilityAudit(for: contrastOnly ? .contrast : types) { issue in
            let element = issue.element
            let key = element.map(Self.key) ?? "no element #\(findings.count)"
            if let element { self.elements[key] = element }
            let name = element.map(Self.name) ?? "unknown element"
            findings.append(EdgeAuditFinding(
                key: key, name: name, frame: element?.frame, isContrast: issue.auditType == .contrast,
                summary: "\(issue.compactDescription) (\(issue.detailedDescription)): \(name) \(element?.frame ?? .null)"
            ))
            return true
        }
        return findings
    }

    func frame(of key: String) -> CGRect? {
        elements[key].flatMap(liveFrame)
    }

    func scroll(_ key: String, by delta: CGFloat) -> CGFloat {
        guard let element = elements[key], element.exists, list.exists else { return 0 }
        return dragContent(list, moving: element, by: delta)
    }

    /// Not unique: elements of one type with the same identifier and label get
    /// one key, and `EdgeContrastRemeasure` fails every issue on them.
    private static func key(_ element: XCUIElement) -> String {
        "\(element.elementType.rawValue)|\(element.identifier)|\(element.label)"
    }

    private static func name(_ element: XCUIElement) -> String {
        element.identifier.isEmpty ? "'\(element.label)'" : "'\(element.label)' (\(element.identifier))"
    }
}

/// Drags `list` without momentum until `element` has moved `delta` points,
/// adding what the scroll view absorbed to the next drag, and returns the
/// move, measured each time once the element has settled.
///
/// The drags are slow because the scroll view keeps the pan's last velocity
/// at lift and glides on above about 250 pt/s: `.slow` (250) lifted at
/// 177-269 pt/s and glided up to 131 pt (#4277). If `element` leaves the
/// accessibility tree the drags stop and the move before that is returned, so
/// the caller finds no frame instead of a frame query failing the test.
@MainActor
@discardableResult
func dragContent(_ list: XCUIElement, moving element: XCUIElement, by delta: CGFloat) -> CGFloat {
    guard let start = settledFrame(element)?.minY else { return 0 }
    var position = start
    var shortfall: CGFloat = 0
    for _ in 0..<4 {
        let remaining = delta - (position - start)
        guard abs(remaining) >= 1 else { break }
        let requested = remaining + (remaining < 0 ? -shortfall : shortfall)
        let from = list.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
        from.press(
            forDuration: 0.05, thenDragTo: from.withOffset(CGVector(dx: 0, dy: requested)),
            withVelocity: XCUIGestureVelocity(rawValue: 100), thenHoldForDuration: 0.3
        )
        guard let now = settledFrame(element)?.minY else { break }
        shortfall = max(0, abs(requested) - abs(now - position))
        position = now
    }
    return position - start
}

/// `element`'s frame once two reads 0.2 s apart agree within half a point, or
/// the last read if it is still moving after 3 s; nil once it has left the
/// accessibility tree.
@MainActor
func settledFrame(_ element: XCUIElement) -> CGRect? {
    guard var last = liveFrame(element) else { return nil }
    for _ in 0..<15 {
        Thread.sleep(forTimeInterval: 0.2)
        guard let now = liveFrame(element) else { return nil }
        if abs(now.minY - last.minY) < 0.5 { return now }
        last = now
    }
    return last
}

/// `element`'s frame from one snapshot, or nil once it has left the
/// accessibility tree. Reading `exists` and then `frame` queries twice, and
/// the second query fails the test if the element left in between.
@MainActor
private func liveFrame(_ element: XCUIElement) -> CGRect? {
    (try? element.snapshot())?.frame
}

extension XCTestCase {
    /// Fails every issue `edgeAwareAccessibilityAudit` returns.
    @MainActor
    func assertEdgeAwareAccessibilityAudit(
        _ app: XCUIApplication,
        for types: XCUIAccessibilityAuditType = .all,
        scrolling list: XCUIElement,
        file: StaticString = #filePath,
        line: UInt = #line
    ) throws {
        let outcome = try edgeAwareAccessibilityAudit(app, for: types, scrolling: list)
        for failure in outcome.failures {
            XCTFail(failure, file: file, line: line)
        }
    }

    /// Audits `app` as `performAccessibilityAudit(for:)` does, except that a
    /// contrast issue on an element not fully in view is measured again with
    /// the element dragged fully into view in `list` (see
    /// `EdgeContrastRemeasure`). Logs and attaches every re-measure and returns
    /// every failure instead of raising it.
    @MainActor
    func edgeAwareAccessibilityAudit(
        _ app: XCUIApplication,
        for types: XCUIAccessibilityAuditType = .all,
        scrolling list: XCUIElement
    ) throws -> EdgeAwareAuditOutcome {
        let outcome = try EdgeContrastRemeasure.audit(XCUIEdgeContrastSurface(app: app, list: list, types: types))
        if !outcome.remeasurements.isEmpty {
            let log = outcome.remeasurements.map(\.description).joined(separator: "\n")
            print("Edge contrast re-measurements:\n\(log)")
            let attachment = XCTAttachment(string: log)
            attachment.name = "edge-contrast-remeasure"
            attachment.lifetime = .keepAlways
            add(attachment)
        }
        return outcome
    }
}
