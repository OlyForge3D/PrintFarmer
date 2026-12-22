import XCTest

/// Decides whether an inline measurement correction is visible, and polls that decision on
/// loaded runners (#4317). Free of XCUI queries so `UIWaitBudgetTests` covers it without
/// launching the app.
enum CorrectionVisibility {
    /// What one keyboard query established. A failed query proves nothing: treating it as
    /// absent would measure against the form's bottom, which runs behind an iPhone keyboard.
    enum Keyboard: Equatable {
        case top(CGFloat)
        case absent
        case unobserved
    }

    struct Geometry: Equatable, CustomStringConvertible {
        var rowBottom: CGFloat
        var formBottom: CGFloat
        var keyboard: Keyboard

        var description: String {
            let keyboardText = switch keyboard {
            case let .top(top): "keyboard top \(top)"
            case .absent: "keyboard absent"
            case .unobserved: "keyboard query failed"
            }
            return "row bottom \(rowBottom), form bottom \(formBottom), \(keyboardText)"
        }
    }

    struct PollResult {
        var passed: Bool
        var evaluations: Int
        var elapsed: TimeInterval
    }

    /// The row, which includes its correction, must end above both the form's bottom (an iPad
    /// sheet shortened for the keyboard ends above it) and the keyboard. Nil when undecidable.
    static func isVisible(_ geometry: Geometry) -> Bool? {
        let visibleBottom: CGFloat
        switch geometry.keyboard {
        case let .top(top): visibleBottom = min(geometry.formBottom, top)
        case .absent: visibleBottom = geometry.formBottom
        case .unobserved: return nil
        }
        return geometry.rowBottom <= visibleBottom + 1
    }

    /// Re-evaluates until true or the budget ends. An evaluation begun before the deadline
    /// is finished and decides the result; none starts after it. XCTWaiter abandoned the
    /// in-flight evaluation on loaded runners, failing before any geometry was read (#4317),
    /// so one evaluation can overrun the budget by up to XCTest's own query timeout.
    static func poll(
        budget: TimeInterval,
        interval: TimeInterval = 0.25,
        now: () -> TimeInterval = { ProcessInfo.processInfo.systemUptime },
        pause: (TimeInterval) -> Void = { RunLoop.current.run(until: Date().addingTimeInterval($0)) },
        _ condition: () -> Bool
    ) -> PollResult {
        let start = now()
        let deadline = start + budget
        var evaluations = 0
        while true {
            evaluations += 1
            if condition() { return PollResult(passed: true, evaluations: evaluations, elapsed: now() - start) }
            let remaining = deadline - now()
            if remaining > 0 { pause(min(interval, remaining)) }
            if now() >= deadline { return PollResult(passed: false, evaluations: evaluations, elapsed: now() - start) }
        }
    }
}

extension UIWaitBudgetTests {
    func testCorrectionVisibilityFinishesTheEvaluationRunningAtTheDeadline() {
        var clock: TimeInterval = 0
        var evaluations = 0
        let result = CorrectionVisibility.poll(budget: 5, now: { clock }, pause: { clock += $0 }) {
            evaluations += 1
            clock += 7
            return true
        }
        XCTAssertTrue(result.passed, "A slow evaluation that observes the correction must count.")
        XCTAssertEqual(evaluations, 1)
    }

    func testCorrectionVisibilityStartsNoEvaluationAfterTheDeadline() {
        var clock: TimeInterval = 0
        var evaluations = 0
        let result = CorrectionVisibility.poll(budget: 5, now: { clock }, pause: { clock += $0 }) {
            evaluations += 1
            clock += 4.9
            return evaluations > 1
        }
        XCTAssertFalse(result.passed, "A reveal after the budget must not pass.")
        XCTAssertEqual(evaluations, 1)
    }

    func testCorrectionVisibilityRejectsObscuredOrUnmeasuredCorrections() {
        func geometry(_ row: CGFloat, _ keyboard: CorrectionVisibility.Keyboard) -> CorrectionVisibility.Geometry {
            CorrectionVisibility.Geometry(rowBottom: row, formBottom: 874, keyboard: keyboard)
        }
        XCTAssertEqual(CorrectionVisibility.isVisible(geometry(557, .top(589))), true)
        XCTAssertEqual(CorrectionVisibility.isVisible(geometry(590, .top(589))), true)
        XCTAssertEqual(CorrectionVisibility.isVisible(geometry(600, .top(589))), false,
                       "A correction behind the keyboard is hidden.")
        XCTAssertEqual(CorrectionVisibility.isVisible(geometry(600, .absent)), true)
        XCTAssertEqual(CorrectionVisibility.isVisible(
            CorrectionVisibility.Geometry(rowBottom: 900, formBottom: 816, keyboard: .absent)), false,
                       "A correction below a shortened iPad sheet is hidden.")
        XCTAssertNil(CorrectionVisibility.isVisible(geometry(600, .unobserved)),
                     "A failed keyboard query must not fall back to the form's bottom.")

        var clock: TimeInterval = 0
        let unmeasured = CorrectionVisibility.poll(budget: 5, now: { clock }, pause: { clock += $0 }) {
            CorrectionVisibility.isVisible(geometry(600, .unobserved)) == true
        }
        XCTAssertFalse(unmeasured.passed, "An obscured correction whose keyboard query keeps failing must fail.")
    }
}
