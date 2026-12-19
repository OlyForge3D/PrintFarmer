import XCTest
import SwiftUI
import KeychainSwift
@testable import PrintFarmer

@MainActor
final class JobDetailViewModelTests: XCTestCase {

    private var mockJobService: MockJobService!
    private var viewModel: JobDetailViewModel!
    private let testJobId = UUID(uuidString: "770e8400-e29b-41d4-a716-446655440002")!

    override func setUp() async throws {
        try await super.setUp()
        mockJobService = MockJobService()
        viewModel = JobDetailViewModel(jobId: testJobId)
        viewModel.configure(jobService: mockJobService)
    }

    override func tearDown() async throws {
        viewModel = nil
        mockJobService = nil
        try await super.tearDown()
    }

    // MARK: - Initial State

    func testInitialState() {
        XCTAssertNil(viewModel.job)
        XCTAssertFalse(viewModel.isLoading)
        XCTAssertNil(viewModel.errorMessage)
        XCTAssertFalse(viewModel.isPerformingAction)
        XCTAssertNil(viewModel.actionError)
        XCTAssertFalse(viewModel.showCancelConfirmation)
        XCTAssertEqual(viewModel.jobId, testJobId)
    }

    // MARK: - Load Job

    func testLoadJobSuccess() async throws {
        let job = try TestData.decodePrintJob()
        mockJobService.jobToReturn = job

        await viewModel.loadJob()

        XCTAssertNotNil(viewModel.job)
        XCTAssertEqual(mockJobService.getJobCalledWith, testJobId)
        XCTAssertFalse(viewModel.isLoading)
        XCTAssertNil(viewModel.errorMessage)
    }

    func testLoadJobSetsError() async {
        mockJobService.errorToThrow = NetworkError.notFound

        await viewModel.loadJob()

        XCTAssertNil(viewModel.job)
        XCTAssertNotNil(viewModel.errorMessage)
        XCTAssertFalse(viewModel.isLoading)
    }

    func testLoadWithoutConfigureDoesNotCrash() async {
        let unconfigured = JobDetailViewModel(jobId: testJobId)
        await unconfigured.loadJob()
        XCTAssertFalse(unconfigured.isLoading)
    }

    // MARK: - Dispatch

    func testDispatchJobCallsService() async throws {
        let job = try TestData.decodePrintJob()
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        await viewModel.dispatchJob()

        XCTAssertEqual(mockJobService.dispatchCalledWith, testJobId)
        XCTAssertFalse(viewModel.isPerformingAction)
    }

    func testDispatchJobSetsActionError() async {
        mockJobService.jobToReturn = try? TestData.decodePrintJob()
        await viewModel.loadJob()
        mockJobService.actionErrorToThrow = NetworkError.serverError(500)

        await viewModel.dispatchJob()

        XCTAssertNotNil(viewModel.actionError)
        XCTAssertFalse(viewModel.isPerformingAction)
    }

    func testDispatchReloadsJobOnSuccess() async throws {
        let job = try TestData.decodePrintJob()
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        await viewModel.dispatchJob()

        XCTAssertEqual(mockJobService.getJobCalledWith, testJobId)
    }

    func testDispatchUnknownShowsReconciliationNotice() async throws {
        let job = try TestData.decodePrintJob()
        mockJobService.jobToReturn = job
        await viewModel.loadJob()
        mockJobService.dispatchResultToReturn = .reconciliation(
            dispatchResponse(
                outcome: .unknown,
                detail: "Reconciliation required."
            )
        )

        await viewModel.dispatchJob()

        XCTAssertEqual(
            viewModel.actionNotice,
            "Reconciliation required."
        )
        XCTAssertNil(viewModel.actionError)
    }

    func testDispatchRejectedShowsTypedConflict() async throws {
        let job = try TestData.decodePrintJob()
        mockJobService.jobToReturn = job
        await viewModel.loadJob()
        mockJobService.dispatchResultToReturn = .rejected(
            dispatchResponse(
                outcome: .rejected,
                detail: "Printer busy."
            )
        )

        await viewModel.dispatchJob()

        XCTAssertEqual(viewModel.actionError, "Printer busy.")
        XCTAssertNil(viewModel.actionNotice)
    }

    // MARK: - Cancel

    func testCancelJobCallsService() async throws {
        let job = try TestData.decodePrintJob()
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        await viewModel.cancelJob()

        XCTAssertEqual(mockJobService.cancelCalledWith, testJobId)
    }

    func testCancelJobSetsActionError() async {
        mockJobService.jobToReturn = try? TestData.decodePrintJob()
        await viewModel.loadJob()
        mockJobService.actionErrorToThrow = NetworkError.serverError(500)

        await viewModel.cancelJob()

        XCTAssertNotNil(viewModel.actionError)
    }

    func testCancelJobStaleRevisionReloadsAndRequiresReconfirmation() async throws {
        mockJobService.jobToReturn = try TestData.decodePrintJob()
        await viewModel.loadJob()
        mockJobService.actionErrorToThrow = NetworkError.preconditionRequired(nil)

        await viewModel.cancelJob()

        XCTAssertEqual(
            viewModel.actionError,
            "This job changed after you reviewed it. Review the refreshed details and confirm again."
        )
    }

    // MARK: - Abort

    func testAbortJobCallsService() async throws {
        let job = try TestData.decodePrintJob()
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        await viewModel.abortJob()

        XCTAssertEqual(mockJobService.abortCalledWith, testJobId)
        XCTAssertEqual(viewModel.printControls.feedback.map(\.message),
                       ["Abort request accepted for the printer. Check the printer to confirm."])
    }

    func testAcceptedAbortWarnsForRespondingPrinterDespiteStaleAssignmentWithoutReplay() async throws {
        let api = MockAPIClient()
        viewModel.configure(jobService: JobService(apiClient: api.apiClient))
        viewModel.job = try TestData.decodePrintJob()
        let path = "/api/job-queue/\(testJobId)"
        for (code, expected) in [
            ("start_in_progress", "Workshop accepted Abort, but a print may still start. Check the printer."),
            ("other_warning", "Abort request accepted for Workshop. Check the printer to confirm.")
        ] {
            api.reset()
            api.stubResponses([
                "\(path)/abort-print": (200, """
                    {"success":true,"status":"accepted","code":"accepted","jobId":"\(testJobId)",
                     "warningCode":"\(code)","printerName":"Workshop","message":"Prusa MK4 accepted Cancel, but a print may still start. Check the printer."}
                    """),
                path: (200, TestJSON.printJob)
            ])
            XCTAssertEqual(viewModel.job?.assignedPrinterName, "Prusa MK4")
            await viewModel.abortJob()
            XCTAssertEqual(api.capturedRequests.filter { $0.httpMethod == "GET" }.compactMap { $0.url?.path }, [path])
            let feedback = try XCTUnwrap(viewModel.printControls.feedback.first)
            XCTAssertTrue(feedback.accepted)
            XCTAssertEqual(feedback.hasStartWarning, code == "start_in_progress")
            XCTAssertEqual(viewModel.printControls.feedback.map(\.message), [expected])
            XCTAssertEqual(api.capturedRequests.filter { $0.httpMethod == "POST" }.compactMap { $0.url?.path },
                           ["\(path)/abort-print"])
        }
    }

    func testAbortWarningDoesNotGuessFromCachedAssignmentWhenRespondingNameIsUnavailable() {
        for name: String? in [nil, "  ", UUID().uuidString] {
            let response = CommandResult(success: true, message: nil, warningCode: "start_in_progress", printerName: name)
            let feedback = PrintControlFeedback(JobPrintControlKind.abort(testJobId), result: .success(response))
            XCTAssertEqual(feedback.message, "The printer accepted Abort, but a print may still start. Check the printer.")
        }
    }

    func testAbortDistinguishesRejectionFromUnknownAndHiddenWithoutReplay() async throws {
        let api = MockAPIClient()
        viewModel.configure(jobService: JobService(apiClient: api.apiClient))
        viewModel.job = try TestData.decodePrintJob()
        for (code, message) in [
            (200, "The abort request was rejected on Workshop. Check the printer before retrying."),
            (502, "The abort request was rejected on Workshop. Check the printer before retrying."),
            (503, "Couldn’t confirm abort on Workshop. Check the printer before retrying."),
            (404, "Couldn’t send the abort request to the printer. Refresh and check printer access.")
        ] {
            api.reset()
            api.stubResponse(json: #"{"success":false,"printerName":"Workshop","message":"Internal lease detail"}"#, statusCode: code)
            await viewModel.abortJob()
            XCTAssertEqual(viewModel.printControls.feedback.map(\.message), [message])
            XCTAssertEqual(api.capturedRequests.compactMap { $0.url?.path },
                           ["/api/job-queue/\(testJobId)/abort-print"])
        }
    }

    func testAbortWithNoResponseNeverGuessesTheCachedPrinterOrReplays() async throws {
        let api = MockAPIClient()
        viewModel.configure(jobService: JobService(apiClient: api.apiClient))
        viewModel.job = try TestData.decodePrintJob()
        api.stubError(.timedOut)
        await viewModel.abortJob()
        XCTAssertEqual(viewModel.printControls.feedback.map(\.message),
                       ["Couldn’t confirm abort on the printer. Check the printer before retrying."])
        XCTAssertEqual(api.capturedRequests.map(\.httpMethod), ["POST"])
    }

    func testActiveResumeDoesNotRequireAQueueRevision() async throws {
        mockJobService.jobToReturn = try TestData.decodePrintJob(from: TestJSON.printJob
            .replacingOccurrences(of: "\"Printing\"", with: "\"Paused\"")
            .replacingOccurrences(of: "\"rowVersion\": \"AQIDBQ==\"", with: "\"rowVersion\": null"))
        await viewModel.loadJob()
        XCTAssertNil(viewModel.job?.rowVersion)
        XCTAssertTrue(viewModel.canResume)
        await viewModel.resumeJob()
        XCTAssertEqual(mockJobService.resumeCalledWith, testJobId)
        XCTAssertEqual(viewModel.printControls.feedback.first?.message,
                       "Resume request accepted for the printer. Check the printer to confirm.")
    }

    func testActiveAbortDoesNotWaitForPause() async throws {
        mockJobService.jobToReturn = try TestData.decodePrintJob()
        await viewModel.loadJob()
        let barrier = AsyncBarrier()
        defer { barrier.close() }
        mockJobService.beforePause = { await barrier.arriveAndWait() }
        let pause = Task { await viewModel.pauseJob() }
        await barrier.waitUntilArrived()

        mockJobService.actionErrorToThrow = NetworkError.serverError(502)
        await viewModel.abortJob()
        XCTAssertEqual(mockJobService.abortCalledWith, testJobId)
        XCTAssertNil(mockJobService.cancelCalledWith)
        XCTAssertEqual(viewModel.printControls.pendingKinds, [.pause])
        XCTAssertTrue(viewModel.isPerformingAction)
        XCTAssertEqual(viewModel.printControls.feedback.first?.message,
                       "The abort request was rejected on the printer. Check the printer before retrying.")

        mockJobService.actionErrorToThrow = nil
        barrier.release()
        await pause.value
        XCTAssertEqual(viewModel.printControls.feedback.map(\.kind), [.abort(testJobId), .pause])
        XCTAssertEqual(viewModel.printControls.feedback.map(\.accepted), [false, true])
        XCTAssertTrue(viewModel.printControls.pendingKinds.isEmpty)
        XCTAssertFalse(viewModel.isPerformingAction)
    }

    func testControlReplyDoesNotRefreshJobOnReplacementServer() async throws {
        mockJobService.jobToReturn = try TestData.decodePrintJob()
        await viewModel.loadJob()
        let barrier = AsyncBarrier()
        defer { barrier.close() }
        mockJobService.beforePause = { await barrier.arriveAndWait() }
        let pause = Task { await viewModel.pauseJob() }
        await barrier.waitUntilArrived()
        let replacement = MockJobService()
        viewModel.configure(jobService: replacement)
        barrier.release()
        await pause.value

        XCTAssertNil(replacement.getJobCalledWith)
        XCTAssertNil(viewModel.job)
        XCTAssertTrue(viewModel.printControls.feedback.isEmpty)
    }

    // MARK: - Computed Properties

    func testCanDispatchTrueForQueuedJob() async throws {
        let job = try TestData.decodePrintJob(from: TestJSON.printJobQueued)
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        XCTAssertTrue(viewModel.canDispatch)
    }

    func testCanDispatchFalseForPrintingJob() async throws {
        let job = try TestData.decodePrintJob(from: TestJSON.printJob)
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        XCTAssertFalse(viewModel.canDispatch)
    }

    func testCanDispatchFalseWhenNoJob() {
        XCTAssertFalse(viewModel.canDispatch)
    }

    func testCanCancelTrueForQueuedJob() async throws {
        let job = try TestData.decodePrintJob(from: TestJSON.printJobQueued)
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        XCTAssertTrue(viewModel.canCancel)
    }

    func testCanCancelFalseForPrintingJob() async throws {
        let job = try TestData.decodePrintJob(from: TestJSON.printJob)
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        XCTAssertFalse(viewModel.canCancel)
    }

    func testCanAbortTrueForPrintingJob() async throws {
        let job = try TestData.decodePrintJob(from: TestJSON.printJob)
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        XCTAssertTrue(viewModel.canAbort)
    }

    func testCanAbortFalseForQueuedJob() async throws {
        let job = try TestData.decodePrintJob(from: TestJSON.printJobQueued)
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        XCTAssertFalse(viewModel.canAbort)
    }

    func testCanAbortFalseWhenNoJob() {
        XCTAssertFalse(viewModel.canAbort)
    }

    func testHasAnyActionFalseForCompletedJob() async throws {
        mockJobService.jobToReturn = try TestData.decodePrintJob(from: TestJSON.printJobCompleted)
        await viewModel.loadJob()

        XCTAssertEqual(viewModel.job?.status, .completed)
        XCTAssertFalse(viewModel.hasAnyAction)
    }

    func testHasAnyActionMatchesRenderableControlsForEveryStatus() async throws {
        let expected: [(PrintJobStatus, Bool)] = [
            (.queued, true), (.assigned, true), (.starting, true), (.printing, true),
            (.paused, true), (.completed, false), (.failed, false), (.cancelled, false),
        ]
        for (status, hasAction) in expected {
            let json = TestJSON.printJobQueued.replacingOccurrences(
                of: "\"status\": \"Queued\"", with: "\"status\": \"\(status.rawValue)\"")
            mockJobService.jobToReturn = try TestData.decodePrintJob(from: json)
            await viewModel.loadJob()

            XCTAssertEqual(viewModel.job?.status, status)
            XCTAssertEqual(viewModel.hasAnyAction, hasAction, "\(status.rawValue)")
        }
    }

    // MARK: - Print Control Layout (#4138)

    private func loadJob(status: PrintJobStatus) async throws {
        let json = TestJSON.printJobQueued.replacingOccurrences(
            of: "\"status\": \"Queued\"", with: "\"status\": \"\(status.rawValue)\"")
        mockJobService.jobToReturn = try TestData.decodePrintJob(from: json)
        await viewModel.loadJob()
        XCTAssertEqual(viewModel.job?.status, status)
    }

    func testPrintControlLayoutRendersOneAbortPerEligibleStatus() async throws {
        let expected: [(PrintJobStatus, JobPrintControlLayout)] = [
            (.queued, .none), (.assigned, .none), (.starting, .abortOnly),
            (.printing, .pauseAndAbort), (.paused, .resumeAndAbort),
            (.completed, .none), (.failed, .none), (.cancelled, .none),
        ]
        for (status, layout) in expected {
            try await loadJob(status: status)
            XCTAssertEqual(viewModel.printControlLayout, layout, status.rawValue)
        }
    }

    func testPrintControlLayoutIsNoneWithoutJob() {
        XCTAssertEqual(viewModel.printControlLayout, .none)
    }

    func testPrintControlLayoutKeepsSingleAbortWhileAbortIsPending() async throws {
        mockJobService.jobToReturn = try TestData.decodePrintJob()
        await viewModel.loadJob()
        XCTAssertEqual(viewModel.job?.status, .printing)
        let barrier = AsyncBarrier()
        defer { barrier.close() }
        mockJobService.beforeAbort = { await barrier.arriveAndWait() }
        let abort = Task { await viewModel.abortJob() }
        await barrier.waitUntilArrived()

        XCTAssertEqual(viewModel.printControls.pendingKinds, [.abort(testJobId)])
        XCTAssertEqual(viewModel.printControlLayout, .pauseAndAbort)

        barrier.release()
        await abort.value
        XCTAssertTrue(viewModel.printControls.pendingKinds.isEmpty)
        XCTAssertEqual(viewModel.printControlLayout, .pauseAndAbort)
    }

    func testPrintControlLayoutFollowsRefreshedStatus() async throws {
        try await loadJob(status: .printing)
        XCTAssertEqual(viewModel.printControlLayout, .pauseAndAbort)
        try await loadJob(status: .paused)
        XCTAssertEqual(viewModel.printControlLayout, .resumeAndAbort)
        try await loadJob(status: .printing)
        XCTAssertEqual(viewModel.printControlLayout, .pauseAndAbort)
        try await loadJob(status: .completed)
        XCTAssertEqual(viewModel.printControlLayout, .none)
    }

    func testHasAnyActionFalseWhenNoJob() {
        XCTAssertFalse(viewModel.hasAnyAction)
    }

    // MARK: - Rendered Job Detail actions (#4138)

    func testRenderedJobDetailShowsExactlyOneAbortPerEligibleStatus() async throws {
        let expected: [(PrintJobStatus, [String])] = [
            (.printing, ["Pause", "Abort"]),
            (.paused, ["Resume", "Abort"]),
            (.starting, ["Abort"]),
            (.queued, ["Start Print", "Cancel"]),
            (.assigned, ["Cancel"]),
            (.completed, []),
        ]
        for (status, labels) in expected {
            let rendered = try await renderedActionLabels(status: status)
            XCTAssertEqual(rendered, labels, status.rawValue)
        }
    }

    private func renderedActionLabels(status: PrintJobStatus) async throws -> [String] {
        let service = MockJobService()
        service.jobToReturn = try TestData.decodePrintJob(from: TestJSON.printJobQueued.replacingOccurrences(
            of: "\"status\": \"Queued\"", with: "\"status\": \"\(status.rawValue)\""))
        let suite = "JobDetailActions-\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(suite, isDirectory: true)
        defer {
            defaults.removePersistentDomain(forName: suite)
            try? FileManager.default.removeItem(at: root)
        }
        let services = ServiceContainer(
            serverRegistry: ServerRegistry(userDefaults: defaults, migrateLegacyServerURL: false),
            credentialsStore: ServerCredentialsStore(keychain: KeychainSwift(keyPrefix: suite)),
            userDefaultsBox: AuthServiceUserDefaultsBox(defaults),
            observeRegistry: false,
            farmSnapshotRootURL: root,
            synchronizeOfflineQueueOnStartup: false
        )
        services.jobService = service
        let host = UIHostingController(rootView: NavigationStack {
            JobDetailView(jobId: testJobId)
        }
        .environment(services)
        .transaction { $0.disablesAnimations = true })
        // Tall enough that the whole action section is laid out without scrolling.
        let window = UIWindow(frame: CGRect(x: 0, y: 0, width: 393, height: 4000))
        window.rootViewController = host
        window.isHidden = false
        defer { window.isHidden = true; window.rootViewController = nil }

        let actionLabels: Set<String> = ["Start Print", "Pause", "Resume", "Abort", "Cancel"]
        func labels() -> [String] {
            VisibleText.elements(in: host.view)
                .filter { $0.accessibilityTraits.contains(.button) }
                .compactMap(\.accessibilityLabel)
                .filter(actionLabels.contains)
        }
        let deadline = ContinuousClock.now + .seconds(5)
        while ContinuousClock.now < deadline {
            host.view.setNeedsLayout()
            host.view.layoutIfNeeded()
            if service.getJobCalledWith == testJobId,
               VisibleText.collect(in: host.view).contains(where: { $0.contains("Timeline") }) {
                break
            }
            try await Task.sleep(for: .milliseconds(10))
        }
        XCTAssertTrue(VisibleText.collect(in: host.view).contains { $0.contains("Timeline") },
                      "Job Detail must finish loading for \(status.rawValue)")
        return labels()
    }

    func testIsActiveTrueForPrintingJob() async throws {
        let job = try TestData.decodePrintJob(from: TestJSON.printJob)
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        XCTAssertTrue(viewModel.isActive)
    }

    func testIsActiveFalseForQueuedJob() async throws {
        let job = try TestData.decodePrintJob(from: TestJSON.printJobQueued)
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        XCTAssertFalse(viewModel.isActive)
    }

    func testIsActiveFalseWhenNoJob() {
        XCTAssertFalse(viewModel.isActive)
    }

    // MARK: - Action Without Configure

    func testDispatchWithoutConfigureDoesNotCrash() async {
        let unconfigured = JobDetailViewModel(jobId: testJobId)
        await unconfigured.dispatchJob()
        XCTAssertFalse(unconfigured.isPerformingAction)
    }

    func testCancelWithoutConfigureDoesNotCrash() async {
        let unconfigured = JobDetailViewModel(jobId: testJobId)
        await unconfigured.cancelJob()
        XCTAssertFalse(unconfigured.isPerformingAction)
    }

    private func dispatchResponse(
        outcome: DispatchAttemptOutcome,
        detail: String?
    ) -> DispatchJobResponse {
        DispatchJobResponse(
            id: testJobId.uuidString,
            rowVersion: "job-v2",
            status: "Starting",
            dispatchResult: DispatchAttemptResult(
                attemptId: UUID(),
                attemptNumber: 2,
                outcome: outcome,
                errorCode: outcome == .rejected ? "printer_busy" : nil,
                errorDetail: detail,
                isRetryable: false,
                requiresReconciliation: outcome == .unknown,
                jobRevision: "job-v2",
                dispatchStateRevision: "dispatch-v2"
            )
        )
    }
}
