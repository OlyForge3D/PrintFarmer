import CoreGraphics
import XCTest

/// #4277: which contrast issues the edge-aware audit re-measures, and that
/// every issue either fails or is measured clean fully in view. Frames are the
/// iPhone 15 landscape Settings rows the audit reported.
@MainActor
final class EdgeContrastRemeasureTests: XCTestCase {
    private let screen = CGRect(x: 0, y: 0, width: 852, height: 393)
    private let top: CGFloat = 78
    private let account = CGRect(x: 75, y: 369.67, width: 702, height: 40.33)
    private let appearance = CGRect(x: 75, y: 98, width: 702, height: 40.33)

    // MARK: Classifier

    func test_contrastIssuePastTheScreenEdgeIsRemeasured() {
        XCTAssertEqual(reason(account), .pastScreenEdge)
        XCTAssertEqual(reason(CGRect(x: 800, y: 98, width: 100, height: 40)), .pastScreenEdge)
    }

    func test_contrastIssueInTheBottomSafeAreaBandIsRemeasured() {
        XCTAssertEqual(reason(CGRect(x: 75, y: 330, width: 702, height: 40)), .bottomBand)
    }

    func test_contrastIssueUnderTheNavigationBarIsRemeasured() {
        XCTAssertEqual(reason(CGRect(x: 75, y: 39, width: 702, height: 40.33)), .underTopBar)
    }

    func test_onlyContrastIssuesAreRemeasured() {
        XCTAssertNil(EdgeContrastRemeasure.reason(isContrast: false, frame: account, screen: screen, top: top))
    }

    func test_contrastIssueFullyInViewStands() {
        XCTAssertNil(reason(appearance))
        XCTAssertNil(reason(CGRect(x: 75, y: 300, width: 702, height: 59)))
        XCTAssertNil(reason(CGRect(x: 75, y: top, width: 702, height: 40)))
    }

    func test_contrastIssueWithoutAFrameStands() {
        XCTAssertNil(reason(.zero))
        XCTAssertNil(reason(.null))
        XCTAssertNil(reason(nil))
    }

    func test_scrollDeltaBringsTheElementFullyIntoView() throws {
        let delta = try XCTUnwrap(EdgeContrastRemeasure.scrollDelta(for: account, screen: screen, top: top))
        XCTAssertEqual(delta, 393 - 34 - 8 - account.maxY, accuracy: 0.001)
        XCTAssertTrue(EdgeContrastRemeasure.isFullyInView(account.offsetBy(dx: 0, dy: delta), screen: screen, top: top))
        XCTAssertFalse(EdgeContrastRemeasure.isFullyInView(account, screen: screen, top: top))
        let underBar = CGRect(x: 75, y: 39, width: 702, height: 40.33)
        let down = try XCTUnwrap(EdgeContrastRemeasure.scrollDelta(for: underBar, screen: screen, top: top))
        XCTAssertEqual(down, top + 8 - underBar.minY, accuracy: 0.001)
        XCTAssertFalse(EdgeContrastRemeasure.isFullyInView(underBar, screen: screen, top: top))
        XCTAssertTrue(EdgeContrastRemeasure.isFullyInView(underBar.offsetBy(dx: 0, dy: down), screen: screen, top: top))
    }

    func test_elementTallerThanTheRoomCannotBeBroughtIntoView() {
        XCTAssertNil(EdgeContrastRemeasure.scrollDelta(for: CGRect(x: 75, y: 200, width: 702, height: 300), screen: screen, top: top))
    }

    // MARK: Audit

    /// The observed run: Account straddles the bottom edge; while it is in
    /// view, Appearance passes under the navigation bar and is reported too.
    /// Both are measured clean fully in view, so nothing fails.
    func test_edgeArtifactsAreEachMeasuredCleanFullyInView() throws {
        let outcome = try EdgeContrastRemeasure.audit(settings())

        XCTAssertEqual(outcome.failures, [])
        XCTAssertEqual(outcome.remeasurements.map(\.element), ["Account", "Appearance"])
        let accountRecord = try XCTUnwrap(outcome.remeasurements.first)
        XCTAssertEqual(accountRecord.reason, .pastScreenEdge)
        XCTAssertEqual(accountRecord.inViewFrame?.minY ?? 0, 310.67, accuracy: 0.001)
        XCTAssertEqual(accountRecord.restoredFrame?.minY ?? 0, account.minY, accuracy: 0.001)
        XCTAssertEqual(accountRecord.others.count, 1)
        let other = try XCTUnwrap(accountRecord.others.first)
        XCTAssertTrue(other.contains("Appearance") && other.hasSuffix("re-measured separately"), other)
        let appearanceRecord = try XCTUnwrap(outcome.remeasurements.dropFirst().first)
        XCTAssertEqual(appearanceRecord.reason, .underTopBar)
        XCTAssertEqual(appearanceRecord.foundWhileRemeasuring, "Account")
        XCTAssertEqual(appearanceRecord.startFrame, appearance)
        XCTAssertEqual(appearanceRecord.inViewFrame, appearance)
        XCTAssertEqual(appearanceRecord.reproduced, [])
        XCTAssertTrue(appearanceRecord.others.contains { $0.contains("Account") && $0.contains("already measured clean fully in view") })
    }

    func test_contrastFailureThatReproducesFullyInViewFails() throws {
        let surface = settings()
        surface.rows["Account"]?.failsContrast = true

        let outcome = try EdgeContrastRemeasure.audit(surface)

        XCTAssertEqual(outcome.remeasurements.first?.element, "Account")
        XCTAssertFalse(outcome.remeasurements.first?.reproduced.isEmpty ?? true)
        XCTAssertTrue(outcome.failures.contains { $0.hasPrefix("Account: contrast issue reproduces fully in view") }, "\(outcome.failures)")
    }

    func test_issueReportedFullyInViewDuringARemeasureFails() throws {
        let surface = settings()
        surface.rows["Theme"] = FakeList.Row(frame: CGRect(x: 75, y: 400, width: 702, height: 10), failsContrast: true)

        let outcome = try EdgeContrastRemeasure.audit(surface)

        XCTAssertEqual(outcome.failures.count, 1, "\(outcome.failures)")
        let failure = try XCTUnwrap(outcome.failures.first)
        XCTAssertTrue(failure.contains("Theme") && failure.hasSuffix("reported fully in view while re-measuring Account"), failure)
    }

    func test_nonContrastIssueFailsWherever() throws {
        let surface = settings()
        surface.rows["Account"]?.otherIssue = "Dynamic Type font sizes are unsupported"

        let outcome = try EdgeContrastRemeasure.audit(surface)

        XCTAssertTrue(outcome.failures.contains { $0.hasPrefix("Dynamic Type font sizes are unsupported: Account") }, "\(outcome.failures)")
    }

    func test_elementThatCannotFitInViewFails() throws {
        let surface = settings()
        surface.rows["Account"]?.frame.size.height = 300

        let outcome = try EdgeContrastRemeasure.audit(surface)

        XCTAssertEqual(outcome.failures, ["Account: cannot be brought fully into view to re-measure"])
    }

    func test_scrollThatFallsShortFails() throws {
        let surface = settings()
        surface.efficiency = 0.5

        let outcome = try EdgeContrastRemeasure.audit(surface)

        let expected = "Account: cannot be brought fully into view to re-measure (reached"
        XCTAssertTrue(outcome.failures.contains { $0.hasPrefix(expected) }, "\(outcome.failures)")
    }

    /// The live surface reports no frame once the row has left the
    /// accessibility tree during the drag; that must fail, not pass unmeasured.
    func test_elementThatLeavesTheTreeWhileScrollingFails() throws {
        let surface = settings()
        surface.vanishes = "Account"

        let outcome = try EdgeContrastRemeasure.audit(surface)

        XCTAssertEqual(outcome.failures, ["Account: cannot be brought fully into view to re-measure (reached nowhere)"])
    }

    /// H4277R2-01: "A twin" shares Account's type, identifier and label and
    /// really fails contrast. Treated as one element, Account would be measured
    /// clean in view while the twin is off screen, and the twin would then pass
    /// as already measured. Both must fail instead.
    func test_elementsSharingAnIdentityBothFail() throws {
        let surface = settings()
        surface.rows["A twin"] = FakeList.Row(
            frame: CGRect(x: 75, y: 0, width: 702, height: 40.33), failsContrast: true, key: "Account"
        )

        let outcome = try EdgeContrastRemeasure.audit(surface)

        let shared = EdgeContrastRemeasure.sharedIdentity
        XCTAssertEqual(outcome.failures, ["Contrast nearly passed: Account: \(shared)", "A twin: \(shared)"])
        XCTAssertEqual(outcome.remeasurements.map(\.inViewFrame), [nil], "Neither may be measured for the other")
    }

    /// The twin shares Account's identity but stays off screen until Theme's
    /// re-measure, after Account was measured clean. It must not pass as
    /// already measured, and Account's clean result can no longer stand.
    func test_elementSharingAMeasuredElementsIdentityRevokesItsCleanResult() throws {
        let surface = settings()
        surface.rows["Theme"] = FakeList.Row(frame: CGRect(x: 75, y: 410, width: 702, height: 40))
        surface.rows["Z twin"] = FakeList.Row(
            frame: CGRect(x: 75, y: 460, width: 702, height: 40.33), failsContrast: true, key: "Account"
        )

        let outcome = try EdgeContrastRemeasure.audit(surface)

        let shared = EdgeContrastRemeasure.sharedIdentity
        XCTAssertEqual(outcome.failures, [
            "Account: \(shared)", "Contrast nearly passed: Z twin: \(shared) (seen while re-measuring Theme)",
        ])
        XCTAssertEqual(outcome.remeasurements.map(\.element), ["Account", "Appearance", "Theme"])
    }

    /// Appearance is first seen while Account is in view, 59 points up, and
    /// again while Theme is in view, 99 points up. It is still one element.
    func test_elementSeenAtAnotherScrollPositionKeepsItsIdentity() throws {
        let surface = settings()
        surface.rows["Theme"] = FakeList.Row(frame: CGRect(x: 75, y: 410, width: 702, height: 40))

        let outcome = try EdgeContrastRemeasure.audit(surface)

        XCTAssertEqual(outcome.failures, [])
        XCTAssertEqual(outcome.remeasurements.map(\.element), ["Account", "Appearance", "Theme"])
        let theme = try XCTUnwrap(outcome.remeasurements.last)
        XCTAssertTrue(theme.others.contains { $0.contains("Appearance") && $0.contains("already measured clean") }, "\(theme.others)")
    }

    func test_scrollThatIsNotRestoredFails() throws {
        let surface = settings()
        surface.restores = false

        let outcome = try EdgeContrastRemeasure.audit(surface)

        XCTAssertTrue(outcome.failures.contains { $0.hasPrefix("Account: scroll was not restored") }, "\(outcome.failures)")
    }

    func test_remeasureLimitFailsTheRemainingIssues() throws {
        let outcome = try EdgeContrastRemeasure.audit(settings(), limit: 1)

        XCTAssertEqual(outcome.failures, ["Appearance: not re-measured: the audit reached 1 re-measures"])
        XCTAssertEqual(try EdgeContrastRemeasure.audit(settings(), limit: 0).failures, ["Account: not re-measured: the audit reached 0 re-measures"])
    }

    // MARK: Helpers

    private func reason(_ frame: CGRect?) -> EdgeContrastRemeasure.Reason? {
        EdgeContrastRemeasure.reason(isContrast: true, frame: frame, screen: screen, top: top)
    }

    private func settings() -> FakeList {
        FakeList(screen: screen, top: top, rows: [
            "Appearance": FakeList.Row(frame: appearance),
            "Account": FakeList.Row(frame: account),
        ])
    }
}

/// A scrolling list whose audit reports a contrast issue on any row partly
/// outside the clear area (the edge artifact) and on any visible row that
/// really fails contrast.
@MainActor
private final class FakeList: EdgeContrastSurface {
    struct Row {
        var frame: CGRect
        var failsContrast = false
        var otherIssue: String?
        /// Another row's key, for a row whose type, identifier and label match it.
        var key: String?
    }

    let screen: CGRect
    let bar: CGFloat
    var rows: [String: Row]
    var offset: CGFloat = 0
    var efficiency: CGFloat = 1
    /// False for a list that stops responding after its first drag.
    var restores = true
    /// A row that leaves the accessibility tree on the first drag.
    var vanishes: String?
    private var dragged = false
    /// The row each key last named in an audit, as the live surface keeps
    /// the last element it was given for a key.
    private var named: [String: String] = [:]

    init(screen: CGRect, top: CGFloat, rows: [String: Row]) {
        self.screen = screen
        bar = top
        self.rows = rows
    }

    func top() -> CGFloat { bar }

    func audit(contrastOnly: Bool) throws -> [EdgeAuditFinding] {
        rows.keys.sorted().compactMap { name -> [EdgeAuditFinding]? in
            let key = rows[name]?.key ?? name
            guard let row = rows[name], !(dragged && key == vanishes), let frame = place(row), frame.intersects(screen) else {
                return nil
            }
            var findings: [EdgeAuditFinding] = []
            defer { if !findings.isEmpty { named[key] = name } }
            if !contrastOnly, let issue = row.otherIssue {
                findings.append(EdgeAuditFinding(key: key, name: name, frame: frame, isContrast: false, summary: "\(issue): \(name)"))
            }
            if row.failsContrast || !EdgeContrastRemeasure.isFullyInView(frame, screen: screen, top: bar) {
                findings.append(EdgeAuditFinding(key: key, name: name, frame: frame, isContrast: true, summary: "Contrast nearly passed: \(name)"))
            }
            return findings
        }.flatMap { $0 }
    }

    func frame(of key: String) -> CGRect? {
        guard !(dragged && key == vanishes) else { return nil }
        return rows[named[key] ?? key].flatMap(place)
    }

    private func place(_ row: Row) -> CGRect? {
        row.frame.offsetBy(dx: 0, dy: offset)
    }

    func scroll(_ key: String, by delta: CGFloat) -> CGFloat {
        defer { dragged = true }
        if !restores && dragged { return 0 }
        let moved = delta * efficiency
        offset += moved
        return moved
    }
}
