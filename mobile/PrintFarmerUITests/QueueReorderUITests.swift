import XCTest

/// Native Queue drag-to-reorder coverage (issues #3254, #4034).
///
/// These tests previously lived in `HarvestUITests`, which #4056 deleted with
/// the printed-parts surfaces even though Queue reordering still ships. They
/// run the hermetic `--uitesting-queue-reorder` scenario seeded by
/// `UITestBootstrap`: alpha, beta and gamma share one high-priority printer
/// group, while single-row priority and printer boundaries must stay fixed.
@MainActor
final class QueueReorderUITests: QueueUITestBase {
    override var waitsForNavigationReadiness: Bool { true }

    private let alphaIdentifier = "job.row.32340000-0000-0000-0000-000000000003"
    private let betaIdentifier = "job.row.32340000-0000-0000-0000-000000000004"
    private let gammaIdentifier = "job.row.32340000-0000-0000-0000-000000000007"
    private let assignedIdentifier = "job.row.32340000-0000-0000-0000-000000000002"
    private let priorityBoundaryIdentifier = "job.row.32340000-0000-0000-0000-000000000005"
    private let printerBoundaryIdentifier = "job.row.32340000-0000-0000-0000-000000000006"
    private let printingIdentifier = "job.row.32340000-0000-0000-0000-000000000001"

    func testQueueReorderDragUpdatesTheRenderedQueueWithinOneGroup() throws {
        launchQueueReorderScenario()
        openQueueDestination()

        let alpha = app.buttons[alphaIdentifier]
        let beta = app.buttons[betaIdentifier]
        let gamma = app.buttons[gammaIdentifier]
        for row in [alpha, beta, gamma] {
            XCTAssertTrue(row.waitForExistence(timeout: 8))
        }
        XCTAssertTrue(app.buttons[assignedIdentifier].exists,
                      "Assigned work remains visible outside the reorder group.")

        let alphaHandle = reorderHandle(for: "Queue reorder alpha.gcode")
        let gammaHandle = reorderHandle(for: "Queue reorder gamma.gcode")
        XCTAssertTrue(alphaHandle.waitForExistence(timeout: 5),
                      "Eligible queued rows should expose the drag-to-reorder control.")
        XCTAssertTrue(gammaHandle.exists)
        XCTAssertTrue(gammaHandle.isHittable)
        let originalAlphaY = alpha.frame.minY
        let source = alphaHandle.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
        let destination = beta.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5))
        source.press(
            forDuration: 1,
            thenDragTo: destination,
            withVelocity: .slow,
            thenHoldForDuration: 0.5
        )
        let reordered = XCTNSPredicateExpectation(
            predicate: NSPredicate { _, _ in
                beta.frame.minY < alpha.frame.minY && alpha.frame.minY > originalAlphaY + 10
            },
            object: nil
        )
        let result = XCTWaiter.wait(for: [reordered], timeout: 5)
        if result != .completed {
            recordReorderState(
                named: "Queue drag order after alpha→beta",
                rows: [alpha, beta, gamma],
                originalAlphaY: originalAlphaY
            )
        }
        XCTAssertEqual(result, .completed,
                       "Dragging alpha down within its group should move it below beta.")

        if app.frame.width > 600 {
            let priorityBoundary = app.buttons[priorityBoundaryIdentifier]
            let printerBoundary = app.buttons[printerBoundaryIdentifier]
            XCTAssertTrue(priorityBoundary.waitForExistence(timeout: 5))
            XCTAssertTrue(printerBoundary.waitForExistence(timeout: 5))
            XCTAssertTrue(priorityBoundary.isHittable)
            XCTAssertTrue(printerBoundary.isHittable)

            let currentGroupOrder = {
                [alpha, beta, gamma]
                    .sorted { $0.frame.minY < $1.frame.minY }
                    .map(\.identifier)
            }
            let reorderedGroup = currentGroupOrder()
            alphaHandle.coordinate(
                withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5)
            ).press(
                forDuration: 1,
                thenDragTo: priorityBoundary.coordinate(
                    withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5)
                ),
                withVelocity: .slow,
                thenHoldForDuration: 0.5
            )
            XCTAssertEqual(currentGroupOrder(), reorderedGroup,
                           "Dragging to another priority group must not reorder this group.")

            alphaHandle.coordinate(
                withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5)
            ).press(
                forDuration: 1,
                thenDragTo: printerBoundary.coordinate(
                    withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5)
                ),
                withVelocity: .slow,
                thenHoldForDuration: 0.5
            )
            XCTAssertEqual(currentGroupOrder(), reorderedGroup,
                           "Dragging to another printer group must not reorder this group.")
        }
    }

    func testQueueAccessibilityReorderControlsRespectEligibility() {
        launchQueueReorderScenario()
        openQueueDestination()

        let alphaHandle = reorderHandle(for: "Queue reorder alpha.gcode")
        let betaHandle = reorderHandle(for: "Queue reorder beta.gcode")
        XCTAssertTrue(alphaHandle.waitForExistence(timeout: 8))
        XCTAssertTrue(betaHandle.exists)
        XCTAssertFalse(reorderHandle(for: "Queue pinned assigned.gcode").exists,
                       "Assigned jobs must not expose drag-to-reorder controls.")

        let priorityBoundaryHandle = reorderHandle(for: "Queue priority boundary.gcode")
        let printerBoundaryHandle = reorderHandle(for: "Queue printer boundary.gcode")
        let priorityBoundary = app.buttons[priorityBoundaryIdentifier]
        let printerBoundary = app.buttons[printerBoundaryIdentifier]
        for _ in 0..<3 where !priorityBoundary.isHittable || !printerBoundary.isHittable {
            app.swipeUp()
        }
        XCTAssertTrue(priorityBoundary.exists)
        XCTAssertTrue(printerBoundary.exists)
        XCTAssertTrue(
            priorityBoundary.isHittable,
            "The priority-boundary row must be visible before checking reorder eligibility."
        )
        XCTAssertTrue(
            printerBoundary.isHittable,
            "The printer-boundary row must be visible before checking reorder eligibility."
        )
        XCTAssertFalse(priorityBoundaryHandle.exists,
                       "A single-row priority group must not expose a reorder handle.")
        XCTAssertFalse(printerBoundaryHandle.exists,
                       "A single-row printer group must not expose a reorder handle.")

        let printing = app.buttons[printingIdentifier]
        for _ in 0..<8 where !printing.isHittable {
            app.swipeDown()
        }
        XCTAssertTrue(printing.waitForExistence(timeout: 5))
        XCTAssertTrue(printing.isHittable, "The Printing row must remain reachable in the combined Queue.")
        XCTAssertFalse(reorderHandle(for: "Queue pinned printing.gcode").exists,
                       "Printing jobs must not expose native reorder controls.")
    }

    private func launchQueueReorderScenario() {
        relaunchAppForTest(additionalArguments: ["--uitesting-queue-reorder"])
    }

    private func reorderHandle(for jobName: String) -> XCUIElement {
        // In split view SwiftUI promotes the root identifier onto the List itself.
        app.descendants(matching: .any)["jobList.root"].buttons.matching(
            NSPredicate(format: "label CONTAINS %@ AND label CONTAINS %@", "Reorder", jobName)
        ).firstMatch
    }

    /// Preserves the rendered order and a screenshot when the drag does not
    /// settle, so a CI failure can be diagnosed from its first attempt.
    private func recordReorderState(named name: String, rows: [XCUIElement], originalAlphaY: CGFloat) {
        let frames = rows
            .map { "\($0.identifier) minY=\($0.frame.minY) exists=\($0.exists)" }
            .joined(separator: "\n")
        let text = XCTAttachment(string: "originalAlphaY=\(originalAlphaY)\n\(frames)")
        text.name = "\(name) frames"
        text.lifetime = .keepAlways
        add(text)
        let screenshot = XCTAttachment(screenshot: app.screenshot())
        screenshot.name = name
        screenshot.lifetime = .keepAlways
        add(screenshot)
    }
}
