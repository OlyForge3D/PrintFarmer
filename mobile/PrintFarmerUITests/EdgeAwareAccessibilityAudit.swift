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
        guard let element = elements[key], element.exists else { return nil }
        return element.frame
    }

    func scroll(_ key: String, by delta: CGFloat) -> CGFloat {
        guard let element = elements[key], element.exists, list.exists else { return 0 }
        return dragContent(list, moving: element, by: delta)
    }

    private static func key(_ element: XCUIElement) -> String {
        "\(element.elementType.rawValue)|\(element.identifier)|\(element.label)"
    }

    private static func name(_ element: XCUIElement) -> String {
        element.identifier.isEmpty ? "'\(element.label)'" : "'\(element.label)' (\(element.identifier))"
    }
}

/// Drags `list` without momentum until `element` has moved `delta` points,
/// adding what the scroll view absorbed to the next drag. Returns the move.
@MainActor
@discardableResult
func dragContent(_ list: XCUIElement, moving element: XCUIElement, by delta: CGFloat) -> CGFloat {
    let start = element.frame.minY
    var shortfall: CGFloat = 0
    for _ in 0..<4 {
        let remaining = delta - (element.frame.minY - start)
        guard abs(remaining) >= 1 else { break }
        let requested = remaining + (remaining < 0 ? -shortfall : shortfall)
        let before = element.frame.minY
        let from = list.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
        from.press(
            forDuration: 0.05, thenDragTo: from.withOffset(CGVector(dx: 0, dy: requested)),
            withVelocity: .slow, thenHoldForDuration: 0.3
        )
        shortfall = max(0, abs(requested) - abs(element.frame.minY - before))
    }
    return element.frame.minY - start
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
