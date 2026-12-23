import XCTest

#if DEBUG
extension PrinterDetailPanelsUITests.Issue3259MockupTestBase {
    /// swipeUp() carries momentum, so it can scroll a tall row beneath a pinned
    /// section heading or past the floating Scan action. Drag `element` between
    /// `heading` and `bottom` without momentum, only when it can fit there.
    func settle(
        _ element: XCUIElement,
        below heading: XCUIElement,
        above bottom: CGFloat,
        in list: XCUIElement
    ) {
        // A scroll view absorbs the first few points of a drag before it pans, so
        // measure each drag and add the shortfall to the next one.
        var shortfall: CGFloat = 0
        for _ in 0..<4 {
            let top = heading.frame.maxY
            let frame = element.frame
            guard frame.height <= bottom - top - 8 else { return }
            let delta: CGFloat
            if frame.minY < top {
                delta = top - frame.minY + 4
            } else if frame.maxY > bottom {
                delta = bottom - frame.maxY - 4
            } else {
                return
            }
            let requested = abs(delta) + shortfall
            let start = list.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
            let end = start.withOffset(CGVector(dx: 0, dy: delta < 0 ? -requested : requested))
            start.press(forDuration: 0.05, thenDragTo: end, withVelocity: .slow, thenHoldForDuration: 0.3)
            shortfall = max(0, requested - abs(element.frame.minY - frame.minY))
        }
    }
}

/// At accessibility sizes the Recent failures Retry action ran off screen and
/// made the failed row taller than the space between the pinned heading and Scan,
/// so no scroll position could show the whole failed job.
@MainActor
final class QueueRecentFailuresAccessibilityUITests: PrinterDetailPanelsUITests.Issue3259MockupTestBase {
    override var contentSizeCategory: String {
        "UICTContentSizeCategoryAccessibilityXXXL"
    }

    func testFailedJobRowAndRetryFitAtLargestTextSize() {
        let queue = shellDestinationButton(tabIdentifier: "tab.queue", timeout: 8)
        XCTAssertTrue(queue.exists)
        queue.tap()
        let queueList = app.descendants(matching: .any)["jobList.root"]
        XCTAssertTrue(queueList.waitForExistence(timeout: 8))
        let heading = queueList.descendants(matching: .any)["jobList.section.recent-failures"]
        for _ in 0..<24 where !heading.isHittable {
            queueList.swipeUp()
        }
        XCTAssertTrue(heading.isHittable, "Recent failures must be reachable in the shared queue.")

        let jobID = "30000000-0003-0000-0000-000000000009"
        let failedJob = queueList.buttons["job.row.\(jobID)"]
        let retry = queueList.buttons["job.retry.\(jobID)"]
        let scan = app.buttons["navigation.scan"]
        for _ in 0..<12 {
            if failedJob.isHittable, failedJob.frame.maxY <= scan.frame.minY - 8 {
                break
            }
            queueList.swipeUp()
        }
        XCTAssertTrue(failedJob.waitForExistence(timeout: 5))
        XCTAssertTrue(retry.waitForExistence(timeout: 5))
        let window = app.windows.firstMatch.frame
        let bottom = scan.frame.minY - 8
        XCTAssertLessThanOrEqual(
            failedJob.frame.height,
            bottom - heading.frame.maxY,
            "The failed row must fit between the pinned heading and Scan. "
                + "Row: \(failedJob.frame), heading: \(heading.frame), Scan: \(scan.frame)."
        )

        XCTAssertLessThanOrEqual(
            retry.frame.maxX,
            window.maxX,
            "Retry must stay on screen. Retry: \(retry.frame), window: \(window)."
        )
        XCTAssertFalse(retry.frame.intersects(failedJob.frame), "Retry must not cover the failed job details.")

        settle(failedJob, below: heading, above: bottom, in: queueList)
        attachScreen("largest-queue-recent-failure-row")
        XCTAssertGreaterThanOrEqual(
            failedJob.frame.minY,
            heading.frame.maxY,
            "The failed row must be fully visible below the pinned heading. Row: \(failedJob.frame), heading: \(heading.frame)."
        )
        XCTAssertLessThanOrEqual(failedJob.frame.maxY, bottom, "The failed row must sit above Scan.")
        XCTAssertTrue(failedJob.isHittable)

        settle(retry, below: heading, above: bottom, in: queueList)
        attachScreen("largest-queue-recent-failure-retry")
        XCTAssertTrue(retry.isHittable, "Retry must stay reachable with the failed job.")
        XCTAssertGreaterThanOrEqual(retry.frame.minY, heading.frame.maxY, "Retry must be fully visible below the heading.")
        XCTAssertLessThanOrEqual(retry.frame.maxY, bottom, "Retry must be fully visible above Scan. Retry: \(retry.frame).")
        XCTAssertLessThanOrEqual(retry.frame.maxX, window.maxX, "Retry must stay on screen.")
    }
}
#endif
