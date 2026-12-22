import XCTest
@testable import PrintFarmer

private enum AutoDispatchTestError: Error {
    case generic
}

/// Tests for AutoDispatchViewModel: loading status, marking ready, skipping, toggling enabled state,
/// and error handling.
@MainActor
final class AutoDispatchViewModelTests: XCTestCase {

    private var mockAutoDispatchService: MockAutoDispatchService!
    private var viewModel: AutoDispatchViewModel!
    private let testPrinterId = UUID()

    override func setUp() async throws {
        try await super.setUp()
        mockAutoDispatchService = MockAutoDispatchService()
        viewModel = AutoDispatchViewModel()
        viewModel.configure(autoDispatchService: mockAutoDispatchService)
    }

    override func tearDown() async throws {
        viewModel = nil
        mockAutoDispatchService = nil
        try await super.tearDown()
    }

    // MARK: - Initial State

    func testInitialState() {
        XCTAssertNil(viewModel.status)
        XCTAssertNil(viewModel.readyResult)
        XCTAssertFalse(viewModel.isLoading)
        XCTAssertNil(viewModel.error)
    }

    // MARK: - Load Status Success

    func testLoadStatusPopulatesData() async {
        let status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 3,
            state: "ready"
        )
        mockAutoDispatchService.statusToReturn = status

        await viewModel.loadStatus(printerId: testPrinterId)

        XCTAssertNotNil(viewModel.status)
        XCTAssertEqual(viewModel.status?.printerId, testPrinterId)
        XCTAssertEqual(viewModel.status?.enabled, true)
        XCTAssertEqual(viewModel.status?.state, "ready")
        XCTAssertEqual(viewModel.status?.queueDepth, 3)
        XCTAssertFalse(viewModel.isLoading)
        XCTAssertNil(viewModel.error)
        XCTAssertEqual(mockAutoDispatchService.getStatusCalledWith, testPrinterId)
    }

    func testLoadStatusSetsLoadingState() async {
        let status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 0,
            state: "ready"
        )
        mockAutoDispatchService.statusToReturn = status

        let task = Task {
            await viewModel.loadStatus(printerId: testPrinterId)
        }

        try? await Task.sleep(nanoseconds: 10_000_000)

        await task.value
        XCTAssertFalse(viewModel.isLoading)
    }

    // MARK: - Load Status Error

    func testLoadStatusHandlesError() async {
        mockAutoDispatchService.errorToThrow = AutoDispatchTestError.generic

        await viewModel.loadStatus(printerId: testPrinterId)

        XCTAssertNil(viewModel.status)
        XCTAssertNotNil(viewModel.error)
        XCTAssertFalse(viewModel.isLoading)
    }

    func testLoadStatusClearsPreviousError() async {
        mockAutoDispatchService.errorToThrow = AutoDispatchTestError.generic
        await viewModel.loadStatus(printerId: testPrinterId)
        XCTAssertNotNil(viewModel.error)

        mockAutoDispatchService.errorToThrow = nil
        mockAutoDispatchService.statusToReturn = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: false,
            queueDepth: 0,
            state: "idle"
        )

        await viewModel.loadStatus(printerId: testPrinterId)

        XCTAssertNil(viewModel.error)
    }

    // MARK: - Mark Ready

    func testMarkReadyUpdatesReadyResult() async {
        let readyResult = AutoDispatchReadyResult(
            status: AutoDispatchStatus(
                printerId: testPrinterId,
                enabled: true,
                queueDepth: 2,
                state: "ready"
            ),
            nextJob: AutoDispatchNextJob(
                id: UUID(),
                name: "test_print.gcode",
                estimatedFilamentUsageG: 50.5,
                requiredMaterialType: nil,
                estimatedPrintTime: "01:00:00"
            ),
            filamentCheck: FilamentCheckResult(
                sufficient: true,
                remainingWeightG: 100.0,
                requiredWeightG: 50.5,
                loadedMaterial: nil,
                requiredMaterial: nil,
                materialMismatch: false,
                message: nil
            ),
            dispatchInitiated: true,
            dispatchOutcome: "Accepted"
        )
        mockAutoDispatchService.readyResultToReturn = readyResult
        mockAutoDispatchService.statusToReturn = readyResult.status
        viewModel.status = readyResult.status

        await viewModel.markReady(printerId: testPrinterId)

        XCTAssertNotNil(viewModel.readyResult)
        XCTAssertNotNil(viewModel.readyResult?.nextJob?.id)
        XCTAssertEqual(viewModel.readyResult?.filamentCheck?.sufficient, true)
        XCTAssertNotNil(viewModel.status)
        XCTAssertEqual(viewModel.status?.state, "ready")
        XCTAssertNil(viewModel.error)
        XCTAssertEqual(mockAutoDispatchService.markReadyCalledWith, testPrinterId)
    }

    func testMarkReadyFilamentChallengeDoesNotOptimisticallyReportReady() async {
        let jobId = UUID()
        let pendingStatus = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "PendingReady",
            dispatchStateETag: "dispatch-v1",
            nextJobId: jobId,
            nextJobName: "Standard print",
            nextJobETag: "job-v1",
            nextJobKind: "Standard"
        )
        let challenge = AutoDispatchReadyResult(
            status: pendingStatus,
            nextJob: AutoDispatchNextJob(
                id: jobId,
                name: "Standard print",
                estimatedFilamentUsageG: 100,
                requiredMaterialType: "PETG",
                estimatedPrintTime: "01:00:00",
                jobKind: "Standard",
                jobETag: "job-v1"
            ),
            filamentCheck: FilamentCheckResult(
                outcome: "Incompatible",
                sufficient: false,
                remainingWeightG: 500,
                requiredWeightG: 100,
                loadedMaterial: "PLA",
                requiredMaterial: "PETG",
                materialMismatch: true,
                message: "Material mismatch: loaded PLA, job requires PETG"
            ),
            requiresFilamentOverride: true,
            filamentCheckETag: "filament-v1"
        )
        mockAutoDispatchService.readyResultToReturn = challenge
        mockAutoDispatchService.statusToReturn = pendingStatus
        viewModel.status = pendingStatus

        await viewModel.markReady(printerId: testPrinterId)

        XCTAssertEqual(viewModel.status?.state, "PendingReady")
        XCTAssertEqual(
            viewModel.filamentChallenge?.filamentCheck?.message,
            "Material mismatch: loaded PLA, job requires PETG"
        )
        XCTAssertNil(viewModel.dispatchMessage)
    }

    func testConfirmFilamentOverrideUsesAuthoritativeReconciliationResult() async throws {
        let barrier = AsyncBarrier()
        defer { barrier.close() }
        let jobs = MockJobService()
        let confirmed = try observedJob(outcome: "Accepted", status: "Printing")
        let prior = try priorFailure()
        let reads = ScriptedCanonicalResult<PrintJob>([.value(prior), .value(prior), .value(confirmed)])
        jobs.getHandler = { _ in try await reads.next() }
        viewModel = AutoDispatchViewModel(followUp: ReadyDispatchFollowUp { _ in await barrier.arriveAndWait() })
        viewModel.configure(autoDispatchService: mockAutoDispatchService, jobService: jobs)
        let pendingStatus = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "PendingReady",
            dispatchStateETag: "dispatch-v1",
            nextJobId: confirmed.id,
            nextJobETag: "before"
        )
        let challenge = AutoDispatchReadyResult(
            status: pendingStatus,
            nextJob: nil,
            filamentCheck: FilamentCheckResult(
                outcome: "Unknown",
                sufficient: false,
                remainingWeightG: nil,
                requiredWeightG: 100,
                loadedMaterial: nil,
                requiredMaterial: "PETG",
                materialMismatch: false,
                message: "No spool is assigned to the printer."
            ),
            requiresFilamentOverride: true,
            filamentCheckETag: "filament-v1"
        )
        mockAutoDispatchService.readyResultToReturn = challenge
        mockAutoDispatchService.statusToReturn = pendingStatus
        viewModel.status = pendingStatus
        await viewModel.markReady(printerId: testPrinterId)
        var pending = pendingResult(status: pendingStatus)
        pending.filamentOverrideApplied = true
        pending.dispatchOutcome = "Unknown"
        mockAutoDispatchService.readyResultToReturn = pending
        mockAutoDispatchService.statusToReturn?.state = "Printing"

        let task = Task { await viewModel.confirmFilamentOverride(printerId: testPrinterId) }
        await barrier.waitUntilArrived()

        XCTAssertTrue(mockAutoDispatchService.confirmFilamentOverrideCalled)
        XCTAssertNil(viewModel.filamentChallenge)
        XCTAssertEqual(viewModel.dispatchMessage, "Print sent; waiting for the printer to confirm it started.")
        barrier.release()
        await task.value
        XCTAssertEqual(jobs.getJobCalledWith, confirmed.id)
        XCTAssertNil(viewModel.dispatchMessage)
        XCTAssertNil(viewModel.error)
        XCTAssertEqual(viewModel.status?.state, "Printing")
    }

    func testHandOffIgnoresOldAttemptAndReportsDelayedUploadFailure() async throws {
        let old = UUID()
        let active = UUID()
        let script = ScriptedCanonicalResult<PrintJob>([
            .value(try priorFailure(attempt: old)),
            .value(try priorFailure(attempt: old, revision: "edited")),
            .value(try observedJob(attempt: active, outcome: "InProgress", status: "Starting")),
            .value(try observedJob(attempt: active, outcome: "FailedBeforeStart", status: "Assigned", detail: "Upload failed."))
        ])
        configurePending(script)
        await viewModel.markReady(printerId: testPrinterId)
        let count = await script.callCount
        XCTAssertEqual(count, 4)
        XCTAssertEqual(viewModel.error, "Latest attempt for Bracket: Upload failed.")
        XCTAssertNil(viewModel.dispatchMessage)
        XCTAssertFalse(viewModel.isMarkingReady)
        XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 1)
    }

    func testPreClaimLossAndCompetingAttemptReportOnlyTheJobsLatestOutcome() async throws {
        // 202 without a claim ID: a competing operator can own the next attempt.
        let reads = ScriptedCanonicalResult<PrintJob>([
            .value(try priorFailure()),
            .failure(.forced("Host unavailable")),
            .failure(.forced("Temporary outage")),
            .value(try observedJob(outcome: "FailedBeforeStart", status: "Assigned", detail: "Printer rejected the start."))
        ])
        let jobs = MockJobService()
        jobs.getHandler = { _ in
            do { return try await reads.next() }
            catch ShiftTaskProofError.forced("Host unavailable") {
                throw NetworkError.transportError(URLError(.cannotConnectToHost))
            }
            catch is ShiftTaskProofError { throw NetworkError.serverError(503) }
        }
        configurePending(jobs: jobs)
        await viewModel.markReady(printerId: testPrinterId)
        XCTAssertEqual(viewModel.error, "Latest attempt for Bracket: Printer rejected the start.")
        XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 1)
        XCTAssertNil(viewModel.dispatchMessage)
    }

    func testOccupiedReadyCannotSubmitAndLaterExplicitReviewCanStageCalibration() async throws {
        let detail = PrinterDetailViewModel(printerId: testPrinterId)
        detail.configureAutoDispatch(mockAutoDispatchService)
        var statuses = ["Starting", "Printing", "Paused"].map {
            AutoDispatchStatus(printerId: testPrinterId, enabled: true, queueDepth: 0, state: $0, dispatchStateETag: "occupied")
        }
        var calibration = AutoDispatchStatus(
            printerId: testPrinterId, enabled: true, queueDepth: 1, state: "Printing",
            dispatchStateETag: "occupied", nextJobId: jobID, nextJobETag: "review",
            nextJobKind: "FilamentCalibration", nextJobPrinterConfigRevision: 5
        )
        statuses.append(calibration)
        for occupied in statuses {
            mockAutoDispatchService.statusToReturn = occupied
            mockAutoDispatchService.readyResultToReturn = AutoDispatchReadyResult(
                status: occupied, nextJob: nil, filamentCheck: nil
            )
            let handled = await detail.prepareReadyConfirmation()
            XCTAssertTrue(handled)
            XCTAssertTrue(try XCTUnwrap(detail.actionError).contains("active job"))
            XCTAssertFalse(detail.showNFCReadyConfirmation)
            XCTAssertNil(detail.reviewedReadyStatus)
            XCTAssertFalse(detail.readyBlocksStart)
            await detail.markPrinterReady()
            XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 0)
            detail.actionError = nil
        }
        calibration.state = "PendingReady"
        calibration.dispatchStateETag = "eligible"
        mockAutoDispatchService.statusToReturn = calibration
        await detail.prepareReadyConfirmation()
        XCTAssertTrue(detail.showNFCReadyConfirmation)
        XCTAssertNil(detail.actionError)
        XCTAssertEqual(detail.reviewedReadyStatus?.dispatchStateETag, "eligible")
        XCTAssertEqual(detail.reviewedReadyStatus?.nextJobId, jobID)
        detail.dismissReadyConfirmation()
        XCTAssertNil(detail.reviewedReadyStatus)
        XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 0)
    }

    func testLateOccupiedReadyDoesNotReportAnErrorAfterCancellationOrReplacement() async throws {
        for replace in [false, true] {
            let detail = PrinterDetailViewModel(printerId: testPrinterId)
            let api = MockAPIClient()
            let started = expectation(description: "In-flight status read")
            let gate = AsyncBarrier()
            defer { gate.close() }
            let data = try JSONEncoder().encode(AutoDispatchStatus(
                printerId: testPrinterId, enabled: true, queueDepth: 0, state: "Paused"
            ))
            api.asyncRequestHandler = { request in
                started.fulfill()
                await gate.arriveAndWait()
                return (TestData.httpResponse(url: request.url, statusCode: 200), data)
            }
            detail.configureAutoDispatch(AutoDispatchService(apiClient: api.apiClient))
            let old = Task { await detail.prepareReadyConfirmation() }
            await fulfillment(of: [started], timeout: 2)
            if replace {
                detail.configureAutoDispatch(mockAutoDispatchService)
                mockAutoDispatchService.statusToReturn = AutoDispatchStatus(
                    printerId: testPrinterId, enabled: true, queueDepth: 0, state: "PendingReady"
                )
                await detail.prepareReadyConfirmation()
            } else {
                old.cancel()
            }
            gate.release()
            let handled = await old.value
            XCTAssertFalse(handled)
            XCTAssertNil(detail.actionError)
            XCTAssertEqual(detail.showNFCReadyConfirmation, replace)
            XCTAssertEqual(detail.reviewedReadyStatus?.state, replace ? "PendingReady" : nil)
            XCTAssertEqual(api.capturedRequests.map(\.httpMethod), ["GET"])
            XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 0)
        }
    }

    func testReadyBaselineFromReplacedServiceCannotStageAConfirmation() async throws {
        let jobs = MockJobService()
        let job = try priorFailure()
        let started = expectation(description: "Review the previous attempt")
        let gate = AsyncBarrier()
        defer { gate.close() }
        jobs.getHandler = { _ in
            started.fulfill()
            await gate.arriveAndWait()
            return job
        }
        configurePending(jobs: jobs)
        let detail = PrinterDetailViewModel(printerId: testPrinterId)
        detail.configureOperatorServices(jobService: jobs, maintenanceService: MockMaintenanceService())
        detail.configureAutoDispatch(mockAutoDispatchService)
        let prepare = Task { await detail.prepareReadyConfirmation() }
        await fulfillment(of: [started], timeout: 2)
        detail.configureOperatorServices(jobService: MockJobService(), maintenanceService: MockMaintenanceService())
        gate.release()
        let staged = await prepare.value
        XCTAssertFalse(staged)
        XCTAssertFalse(detail.showNFCReadyConfirmation)
        XCTAssertNil(detail.reviewedReadyStatus)
        XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 0)
    }

    func testReadyExcludesAnotherStartThroughRefreshForImmediateAndReconciledResults() async throws {
        enum Response: CaseIterable { case noDispatch, immediate, pending }
        var printer = try TestData.decodePrinter()
        printer.state = "idle"
        printer.isOnline = true
        let idle = printer
        let queued = try queuedJob(printer: idle.id)
        for response in Response.allCases {
            let previousSubmissions = mockAutoDispatchService.markReadyCallCount
            let service = MockPrinterService()
            let gate = AsyncBarrier()
            defer { gate.close() }
            let refresh = expectation(description: "Refresh following Ready: \(response)")
            service.getHandler = { _ in
                refresh.fulfill()
                await gate.arriveAndWait()
                throw NetworkError.noConnection
            }
            let jobs = MockJobService()
            jobs.queuedJobResponsesToReturn = [queued]
            let script = ScriptedCanonicalResult<PrintJob>([
                .value(try priorFailure(printer: idle.id)),
                .value(try observedJob(printer: idle.id, outcome: "Accepted", status: "Printing"))
            ])
            jobs.getHandler = { _ in try await script.next() }
            let detail = PrinterDetailViewModel(printerId: idle.id)
            detail.configure(printerService: service)
            detail.configureOperatorServices(jobService: jobs, maintenanceService: MockMaintenanceService())
            detail.configureAutoDispatch(mockAutoDispatchService)
            detail.printer = idle
            detail.assignedQueue = [queued]
            XCTAssertEqual(detail.nextQueuedJobs.first?.id, queued.id)
            let status = AutoDispatchStatus(printerId: idle.id, enabled: true, queueDepth: 2,
                                            state: "PendingReady", nextJobId: jobID, nextJobETag: "before")
            mockAutoDispatchService.statusToReturn = status
            if response == .noDispatch {
                mockAutoDispatchService.readyResultToReturn = AutoDispatchReadyResult(
                    status: AutoDispatchStatus(printerId: idle.id, enabled: true, queueDepth: 0, state: "None"),
                    nextJob: nil, filamentCheck: nil
                )
            } else {
                var result = pendingResult(status: status)
                result.dispatchReconciliationPending = response == .pending
                result.dispatchOutcome = response == .pending ? nil : "Accepted"
                mockAutoDispatchService.readyResultToReturn = result
            }
            await detail.prepareReadyConfirmation()
            let ready = Task { await detail.markPrinterReady() }
            await fulfillment(of: [refresh], timeout: 6)
            XCTAssertTrue(detail.readyBlocksStart)
            XCTAssertNil(detail.readyFollowUp.pendingMessage)
            XCTAssertNil(detail.readyFollowUp.warning)
            XCTAssertFalse(detail.isPerformingAction)
            await detail.startNextJob(queued)
            XCTAssertNil(jobs.dispatchCalledWith)
            XCTAssertEqual(detail.dispatchError, "Wait for the current printer action to finish before starting a job.")
            gate.release()
            await ready.value
            XCTAssertNotNil(detail.errorMessage)
            XCTAssertTrue(detail.readyBlocksStart)
            await detail.startNextJob(queued)
            XCTAssertNil(jobs.dispatchCalledWith, "A failed printer read cannot authorize Start against stale idle state")

            service.getHandler = { _ in idle }
            jobs.errorToThrow = NetworkError.timeout
            await detail.loadPrinter()
            XCTAssertTrue(detail.readyBlocksStart, "A retained queue head is not a refreshed head")
            jobs.errorToThrow = nil
            await detail.loadPrinter()
            XCTAssertFalse(detail.readyBlocksStart)
            XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, previousSubmissions + 1)
            detail.isViewActive = false
        }
    }

    func testReturningToPrinterRequiresAnAuthoritativeQueueBeforeStarting() async throws {
        var printer = try TestData.decodePrinter()
        printer.isOnline = true
        printer.state = "idle"
        let service = MockPrinterService()
        service.printerToReturn = printer
        let jobs = MockJobService()
        let reviewed = try queuedJob(printer: printer.id)
        jobs.queuedJobResponsesToReturn = [reviewed]
        let detail = PrinterDetailViewModel(printerId: printer.id)
        defer { detail.isViewActive = false }
        detail.configure(printerService: service)
        detail.configureOperatorServices(jobService: jobs, maintenanceService: MockMaintenanceService())
        await detail.loadPrinter()
        XCTAssertEqual(detail.nextQueuedJobs.first?.id, reviewed.id)
        jobs.errorToThrow = NetworkError.noConnection
        detail.refreshAfterTabReturn()
        XCTAssertTrue(detail.queueNeedsRefresh)
        await detail.waitForCanonicalLoadToBecomeIdle()
        XCTAssertTrue(detail.queueNeedsRefresh)
        await detail.startNextJob(reviewed)
        XCTAssertNil(jobs.dispatchCalledWith)

        jobs.errorToThrow = nil
        jobs.queuedJobResponsesToReturn = []
        await detail.loadPrinter()
        XCTAssertFalse(detail.queueNeedsRefresh)
        XCTAssertTrue(detail.nextQueuedJobs.isEmpty)
    }

    func testRetainedTabRefreshCannotBypassReadyOrDismissItsNotice() async throws {
        var printer = try TestData.decodePrinter()
        printer.isOnline = true
        printer.state = "idle"
        let queued = try queuedJob(printer: printer.id)
        let service = MockPrinterService()
        service.printerToReturn = printer
        let jobs = MockJobService()
        jobs.queuedJobResponsesToReturn = [queued]
        jobs.jobToReturn = try priorFailure(printer: printer.id)
        let status = AutoDispatchStatus(printerId: printer.id, enabled: true, queueDepth: 1,
                                        state: "PendingReady", nextJobId: jobID, nextJobETag: "before")
        mockAutoDispatchService.statusToReturn = status
        mockAutoDispatchService.readyResultToReturn = pendingResult(status: status)
        let detail = PrinterDetailViewModel(printerId: printer.id)
        defer { detail.isViewActive = false }
        detail.configure(printerService: service)
        detail.configureOperatorServices(jobService: jobs, maintenanceService: MockMaintenanceService())
        detail.configureAutoDispatch(mockAutoDispatchService)
        await detail.loadPrinter()
        await detail.prepareReadyConfirmation()

        let post = AsyncBarrier()
        defer { post.close() }
        let submitted = expectation(description: "Ready POST started")
        mockAutoDispatchService.beforeMarkReady = {
            submitted.fulfill()
            await post.arriveAndWait()
        }
        let observation = ShiftTaskResultGate<PrintJob>()
        let observing = expectation(description: "Confirmation read started")
        jobs.getHandler = { _ in
            observing.fulfill()
            return try await observation.wait()
        }
        let ready = Task { await detail.markPrinterReady() }
        await fulfillment(of: [submitted], timeout: 3)
        detail.refreshAfterTabReturn()
        await detail.waitForCanonicalLoadToBecomeIdle()
        XCTAssertTrue(detail.isSubmittingReady)
        await detail.startNextJob(queued)
        XCTAssertNil(jobs.dispatchCalledWith)

        post.release()
        await fulfillment(of: [observing], timeout: 6)
        let pending = try XCTUnwrap(detail.readyFollowUp.pendingMessage)
        detail.refreshAfterTabReturn()
        await detail.waitForCanonicalLoadToBecomeIdle()
        XCTAssertEqual(detail.readyFollowUp.pendingMessage, pending)
        XCTAssertTrue(detail.readyBlocksStart)
        await detail.startNextJob(queued)
        XCTAssertNil(jobs.dispatchCalledWith)

        jobs.errorToThrow = NetworkError.timeout
        let rejected = try observedJob(printer: printer.id, outcome: "Rejected", status: "Assigned")
        await observation.succeed(rejected)
        await ready.value
        let warning = try XCTUnwrap(detail.readyFollowUp.warning)
        detail.refreshAfterTabReturn()
        await detail.waitForCanonicalLoadToBecomeIdle()
        XCTAssertTrue(detail.readyBlocksStart)
        XCTAssertTrue(detail.queueNeedsRefresh)
        await detail.startNextJob(queued)
        XCTAssertNil(jobs.dispatchCalledWith)
        jobs.errorToThrow = nil
        detail.refreshAfterTabReturn()
        await detail.waitForCanonicalLoadToBecomeIdle()
        XCTAssertFalse(detail.readyBlocksStart)
        XCTAssertFalse(detail.queueNeedsRefresh)
        XCTAssertEqual(detail.readyFollowUp.warning, warning)
        XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 1)
    }

    func testRefreshWhileInterruptedReadyPostIsOutstandingCannotReleaseStart() async throws {
        let printer = try TestData.decodePrinter()
        let service = MockPrinterService()
        service.printerToReturn = printer
        let jobs = MockJobService()
        jobs.jobToReturn = try priorFailure(printer: printer.id)
        let status = AutoDispatchStatus(printerId: printer.id, enabled: true, queueDepth: 1,
                                        state: "PendingReady", nextJobId: jobID, nextJobETag: "before")
        mockAutoDispatchService.statusToReturn = status
        mockAutoDispatchService.readyResultToReturn = pendingResult(status: status)
        let gate = AsyncBarrier()
        defer { gate.close() }
        let submitted = expectation(description: "Ready POST started")
        mockAutoDispatchService.beforeMarkReady = {
            submitted.fulfill()
            await gate.arriveAndWait()
        }
        let detail = PrinterDetailViewModel(printerId: printer.id)
        detail.configure(printerService: service)
        detail.configureOperatorServices(jobService: jobs, maintenanceService: MockMaintenanceService())
        detail.configureAutoDispatch(mockAutoDispatchService)
        await detail.prepareReadyConfirmation()
        let ready = Task { await detail.markPrinterReady() }
        await fulfillment(of: [submitted], timeout: 3)
        ready.cancel()
        detail.isViewActive = false
        detail.isViewActive = true
        await detail.loadPrinter()
        XCTAssertTrue(detail.isSubmittingReady)
        XCTAssertTrue(detail.readyAwaitingQueue)
        XCTAssertFalse(detail.readyNeedsRefresh)
        let recovery = ShiftTaskResultGate<Printer>()
        let refreshing = expectation(description: "Refresh automatically after the late POST")
        service.getHandler = { _ in
            refreshing.fulfill()
            return try await recovery.wait()
        }
        gate.release()
        await ready.value
        await fulfillment(of: [refreshing], timeout: 3)
        XCTAssertFalse(detail.isPerformingAction)
        XCTAssertFalse(detail.isSubmittingReady)
        XCTAssertTrue(detail.readyBlocksStart, "A read before the POST returned is not fresh enough")
        await recovery.succeed(printer)
        await detail.waitForCanonicalLoadToBecomeIdle()
        XCTAssertFalse(detail.readyBlocksStart)
        XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 1)
        detail.isViewActive = false
    }

    func testLateReadyDoesNotRequestRecoveryAgainstReplacedServices() async throws {
        enum Replacement: CaseIterable { case printer, jobs, autoDispatch }
        let printer = try TestData.decodePrinter()
        let status = AutoDispatchStatus(printerId: printer.id, enabled: true, queueDepth: 1, state: "PendingReady")
        for replacement in Replacement.allCases {
            let detail = PrinterDetailViewModel(printerId: printer.id)
            let original = MockPrinterService()
            let jobs = MockJobService()
            let maintenance = MockMaintenanceService()
            let dispatch = MockAutoDispatchService()
            detail.configure(printerService: original)
            detail.configureOperatorServices(jobService: jobs, maintenanceService: maintenance)
            detail.configureAutoDispatch(dispatch)
            dispatch.statusToReturn = status
            dispatch.readyResultToReturn = pendingResult(status: status)
            let gate = AsyncBarrier()
            defer { gate.close() }
            let submitted = expectation(description: "Ready before replacing \(replacement)")
            dispatch.beforeMarkReady = {
                submitted.fulfill()
                await gate.arriveAndWait()
            }
            await detail.prepareReadyConfirmation()
            let ready = Task { await detail.markPrinterReady() }
            await fulfillment(of: [submitted], timeout: 3)
            let currentPrinter = replacement == .printer ? MockPrinterService() : original
            currentPrinter.printerToReturn = printer
            let currentJobs = replacement == .jobs ? MockJobService() : jobs
            let currentDispatch = replacement == .autoDispatch ? MockAutoDispatchService() : dispatch
            detail.configure(printerService: currentPrinter)
            detail.configureOperatorServices(jobService: currentJobs, maintenanceService: maintenance)
            detail.configureAutoDispatch(currentDispatch)
            gate.release()
            await ready.value
            await detail.waitForCanonicalLoadToBecomeIdle()
            XCTAssertEqual(original.getPrinterCallCount, 0, "\(replacement)")
            XCTAssertEqual(currentPrinter.getPrinterCallCount, 0, "\(replacement)")
            XCTAssertNil(jobs.listPrinterQueueCalledWith, "\(replacement)")
            XCTAssertNil(currentJobs.listPrinterQueueCalledWith, "\(replacement)")
            XCTAssertNil(detail.readyFollowUp.pendingMessage)
            XCTAssertTrue(detail.readyBlocksStart)
            XCTAssertTrue(detail.readyNeedsRefresh, "\(replacement)")
            XCTAssertFalse(detail.isLoading)

            await detail.loadPrinter()
            XCTAssertEqual(currentPrinter.getPrinterCallCount, 1, "\(replacement)")
            XCTAssertEqual(currentJobs.listPrinterQueueCalledWith, printer.id, "\(replacement)")
            XCTAssertFalse(detail.readyBlocksStart)
            XCTAssertEqual(dispatch.markReadyCallCount, 1)
            if replacement == .autoDispatch { XCTAssertEqual(currentDispatch.markReadyCallCount, 0) }
            detail.isViewActive = false
        }
    }

    func testPrepareReadyConfirmationRefusesOccupiedStatusAndAllowsLaterValidReview() async throws {
        // #4119: the server reports an occupying job in preference to Ready state.
        let printer = try TestData.decodePrinter()
        for state in ["Starting", "Printing", "Paused"] {
            let dispatch = MockAutoDispatchService()
            dispatch.statusToReturn = AutoDispatchStatus(
                printerId: printer.id, enabled: true, currentJobName: "Bracket", queueDepth: 0, state: state
            )
            let detail = PrinterDetailViewModel(printerId: printer.id)
            detail.configure(printerService: MockPrinterService())
            detail.configureOperatorServices(jobService: MockJobService(), maintenanceService: MockMaintenanceService())
            detail.configureAutoDispatch(dispatch)
            let handled = await detail.prepareReadyConfirmation()
            XCTAssertTrue(handled, "\(state): the intent is handled with feedback")
            XCTAssertFalse(detail.showNFCReadyConfirmation, state)
            XCTAssertNil(detail.reviewedReadyStatus, state)
            XCTAssertEqual(detail.actionError, PrinterDetailViewModel.readyOccupiedMessage, state)
            XCTAssertFalse(detail.readyBlocksStart, state)
            await detail.markPrinterReady()
            XCTAssertEqual(dispatch.markReadyCallCount, 0, "\(state): no command may be sent")

            detail.actionError = nil
            dispatch.statusToReturn = AutoDispatchStatus(
                printerId: printer.id, enabled: true, queueDepth: 1, state: "PendingReady"
            )
            let staged = await detail.prepareReadyConfirmation()
            XCTAssertTrue(staged, state)
            XCTAssertTrue(detail.showNFCReadyConfirmation, "\(state): a later valid intent can be reviewed")
            XCTAssertEqual(detail.reviewedReadyStatus?.state, "PendingReady")
            XCTAssertNil(detail.actionError)
            detail.isViewActive = false
        }
    }

    func testRejectedReadyPreservesErrorAndRefreshesWithoutResubmission() async throws {
        let printer = try TestData.decodePrinter()
        let service = MockPrinterService()
        service.printerToReturn = printer
        let jobs = MockJobService()
        let detail = PrinterDetailViewModel(printerId: printer.id)
        detail.configure(printerService: service)
        detail.configureOperatorServices(jobService: jobs, maintenanceService: MockMaintenanceService())
        detail.configureAutoDispatch(mockAutoDispatchService)
        mockAutoDispatchService.statusToReturn = AutoDispatchStatus(
            printerId: printer.id, enabled: true, queueDepth: 1, state: "PendingReady"
        )
        await detail.prepareReadyConfirmation()
        let rejection = BedClearAcknowledgementError.stale(code: "dispatch_revision_conflict", detail: nil)
        mockAutoDispatchService.errorToThrow = rejection
        jobs.errorToThrow = NetworkError.timeout
        await detail.markPrinterReady()
        await detail.waitForCanonicalLoadToBecomeIdle()
        XCTAssertEqual(service.getPrinterCallCount, 1)
        XCTAssertEqual(jobs.listPrinterQueueCalledWith, printer.id)
        XCTAssertEqual(detail.actionError, rejection.localizedDescription)
        XCTAssertNil(detail.readyFollowUp.pendingMessage)
        XCTAssertFalse(detail.isSubmittingReady)
        XCTAssertTrue(detail.readyNeedsRefresh)
        XCTAssertTrue(detail.readyAwaitingQueue)
        XCTAssertTrue(detail.readyBlocksStart)
        jobs.errorToThrow = nil
        await detail.loadPrinter()
        XCTAssertFalse(detail.readyBlocksStart)
        XCTAssertFalse(detail.readyAwaitingQueue)
        XCTAssertEqual(detail.actionError, rejection.localizedDescription)
        XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 1)
        detail.isViewActive = false
    }

    func testInterruptedReadyRequiresFreshPrinterAndQueueOnReturn() async throws {
        var printer = try TestData.decodePrinter()
        printer.isOnline = true
        printer.state = "idle"
        let queued = try queuedJob(printer: printer.id)
        let service = MockPrinterService()
        service.printerToReturn = printer
        let jobs = MockJobService()
        jobs.queuedJobResponsesToReturn = [queued]
        // A regressed Start must record the call without joining the gated reload.
        jobs.actionErrorToThrow = AutoDispatchTestError.generic
        let gate = ShiftTaskResultGate<PrintJob>()
        jobs.jobToReturn = try priorFailure(printer: printer.id)
        let status = AutoDispatchStatus(printerId: printer.id, enabled: true, queueDepth: 2,
                                        state: "PendingReady", nextJobId: jobID, nextJobETag: "before")
        mockAutoDispatchService.statusToReturn = status
        mockAutoDispatchService.readyResultToReturn = pendingResult(status: status)
        let detail = PrinterDetailViewModel(printerId: printer.id)
        detail.configure(printerService: service)
        detail.configureOperatorServices(jobService: jobs, maintenanceService: MockMaintenanceService())
        detail.configureAutoDispatch(mockAutoDispatchService)
        await detail.loadPrinter()
        await detail.prepareReadyConfirmation()
        let observing = expectation(description: "Follow-up job GET started")
        jobs.getHandler = { _ in
            observing.fulfill()
            return try await gate.wait()
        }
        let ready = Task { await detail.markPrinterReady() }
        await fulfillment(of: [observing], timeout: 6)
        XCTAssertNotNil(detail.readyFollowUp.pendingMessage)
        XCTAssertFalse(detail.readyNeedsRefresh)
        await detail.loadPrinter() // Unrelated pass before the interruption.
        XCTAssertTrue(detail.readyBlocksStart)
        ready.cancel()
        detail.isViewActive = false
        detail.isViewActive = true
        await gate.fail(.forced("Left during observation"))
        await ready.value
        XCTAssertNil(detail.readyFollowUp.pendingMessage)
        XCTAssertFalse(detail.isSubmittingReady)
        XCTAssertTrue(detail.readyAwaitingQueue)
        XCTAssertTrue(detail.readyNeedsRefresh)
        XCTAssertTrue(detail.isIdle)
        XCTAssertEqual(detail.nextQueuedJobs.first?.id, queued.id)

        service.errorToThrow = NetworkError.noConnection
        await detail.loadPrinter()
        XCTAssertTrue(detail.readyBlocksStart)
        await detail.startNextJob(queued)
        XCTAssertNil(jobs.dispatchCalledWith)
        service.errorToThrow = nil
        jobs.errorToThrow = NetworkError.timeout
        await detail.loadPrinter()
        XCTAssertTrue(detail.readyBlocksStart)
        await detail.startNextJob(queued)
        XCTAssertNil(jobs.dispatchCalledWith)
        jobs.errorToThrow = nil
        let recovering = expectation(description: "Recovery read started")
        let recovery = ShiftTaskResultGate<Printer>()
        service.getHandler = { _ in
            recovering.fulfill()
            return try await recovery.wait()
        }
        let reload = Task { await detail.loadPrinter() }
        await fulfillment(of: [recovering], timeout: 3)
        await detail.startNextJob(queued)
        XCTAssertNil(jobs.dispatchCalledWith)
        await recovery.succeed(printer)
        await reload.value
        XCTAssertFalse(detail.readyBlocksStart)
        XCTAssertNil(jobs.dispatchCalledWith)
        XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 1)
        detail.isViewActive = false
    }

    func testNewReviewedStartClearsPreviousReadyWarning() async throws {
        var printer = try TestData.decodePrinter()
        printer.isOnline = true
        printer.state = "idle"
        let service = MockPrinterService()
        service.printerToReturn = printer
        let jobs = MockJobService()
        let detail = PrinterDetailViewModel(printerId: printer.id)
        detail.configure(printerService: service)
        detail.configureOperatorServices(jobService: jobs, maintenanceService: MockMaintenanceService())
        detail.printer = printer
        let queued = try queuedJob(printer: printer.id)
        detail.assignedQueue = [queued]
        let status = AutoDispatchStatus(printerId: printer.id, enabled: true, queueDepth: 1, state: "PendingReady")
        await detail.readyFollowUp.observe(pendingResult(status: status), reviewed: status, baseline: nil, jobService: nil)
        XCTAssertEqual(detail.readyFollowUp.warning, ReadyDispatchFollowUp.unconfirmed)
        await detail.startNextJob(queued)
        XCTAssertEqual(jobs.dispatchCalledWith, try XCTUnwrap(queued.job.jobUUID))
        XCTAssertNil(detail.readyFollowUp.warning)
        detail.isViewActive = false
    }

    func testHandOffNeverFollowsAReplacementAttemptOrAnotherPrinter() async throws {
        let starting = try observedJob(outcome: "Unknown", status: "Starting")
        for replacement in [
            try observedJob(outcome: "Accepted", status: "Printing"),
            try observedJob(printer: UUID(), attempt: XCTUnwrap(starting.dispatchResult?.attemptId),
                            outcome: "Accepted", status: "Printing")
        ] {
            let script = ScriptedCanonicalResult<PrintJob>([.value(try priorFailure()), .value(starting), .value(replacement)])
            configurePending(script)
            await viewModel.markReady(printerId: testPrinterId)
            XCTAssertNil(viewModel.dispatchMessage)
            XCTAssertEqual(viewModel.error, ReadyDispatchFollowUp.unconfirmed)
        }
    }

    func testHandOffDoesNotAttributeALaterRetryOrAnUnverifiedFailureToReady() async throws {
        let failure = try observedJob(outcome: "FailedBeforeStart", status: "Assigned")
        let retry = try observedJob(number: 3, outcome: "Accepted", status: "Printing")
        for steps: [CanonicalLoadStep<PrintJob>] in [
            [.value(try priorFailure()), .value(retry)],
            [.failure(.forced("No baseline")), .value(failure)]
        ] {
            configurePending(ScriptedCanonicalResult(steps))
            await viewModel.markReady(printerId: testPrinterId)
            XCTAssertEqual(viewModel.error, ReadyDispatchFollowUp.unconfirmed)
            XCTAssertNil(viewModel.dispatchMessage)
        }
    }

    func testDeniedJobReadDoesNotPreventReadyOrImplyAStart() async {
        let jobs = MockJobService()
        jobs.errorToThrow = NetworkError.forbidden
        configurePending(jobs: jobs)
        await viewModel.markReady(printerId: testPrinterId)
        XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 1)
        XCTAssertEqual(viewModel.error, "You don't have permission to check this job. Check the printer before trying again.")
        XCTAssertNil(viewModel.dispatchMessage)
    }

    func testReadyDoesNotSubmitAfterJobOrSessionChangesDuringReview() async throws {
        let jobs = MockJobService()
        jobs.jobToReturn = try priorFailure(revision: "edited")
        configurePending(jobs: jobs)
        await viewModel.markReady(printerId: testPrinterId)
        XCTAssertEqual(viewModel.error, "The job changed after review. Refresh and confirm again.")
        for error in [NetworkError.unauthorized, .staleServerResponse] {
            jobs.errorToThrow = error
            await viewModel.markReady(printerId: testPrinterId)
            XCTAssertEqual(viewModel.error, error.localizedDescription)
        }
        XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 0)
    }

    func testPendingDispatchIsBoundedAndDoesNotTreatAcceptanceAloneAsPrinting() async throws {
        let starting = try observedJob(outcome: "Accepted", status: "Starting")
        let script = ScriptedCanonicalResult<PrintJob>(
            [.value(try priorFailure())] + Array(repeating: .value(starting), count: 8)
        )
        configurePending(script)
        await viewModel.markReady(printerId: testPrinterId)
        let count = await script.callCount
        XCTAssertEqual(count, 8, "One baseline and seven bounded follow-up reads")
        XCTAssertNil(viewModel.dispatchMessage)
        XCTAssertEqual(viewModel.error, ReadyDispatchFollowUp.unconfirmed)
        XCTAssertEqual(mockAutoDispatchService.markReadyCallCount, 1)
    }

    func testCancelledHandOffDoesNotPublishALateFailure() async throws {
        let gate = ShiftTaskResultGate<PrintJob>()
        let script = ScriptedCanonicalResult<PrintJob>([.value(try priorFailure()), .gated(gate)])
        configurePending(script)
        let task = Task { await viewModel.markReady(printerId: testPrinterId) }
        await script.waitForCallCount(2)
        XCTAssertEqual(viewModel.dispatchMessage, "Print sent to Workshop; waiting for the printer to confirm it started.")
        task.cancel()
        viewModel.isViewActive = false
        await gate.succeed(try observedJob(outcome: "FailedBeforeStart", status: "Assigned"))
        await task.value
        XCTAssertNil(viewModel.dispatchMessage)
        XCTAssertNil(viewModel.error)
        XCTAssertFalse(viewModel.isMarkingReady)
    }

    private let jobID = UUID()

    private func queuedJob(printer: UUID) throws -> QueuedPrintJobResponse {
        try TestData.decodeQueuedPrintJobResponse(from: TestJSON.queuedPrintJobResponseQueued
            .replacingOccurrences(of: "\"status\":", with: "\"assignedPrinterId\":\"\(printer)\",\"status\":"))
    }

    private func pendingResult(status: AutoDispatchStatus) -> AutoDispatchReadyResult {
        AutoDispatchReadyResult(
            status: status,
            nextJob: AutoDispatchNextJob(
                id: jobID, name: "Bracket", estimatedFilamentUsageG: nil,
                requiredMaterialType: nil, estimatedPrintTime: nil, jobETag: "before"
            ),
            filamentCheck: nil, dispatchInitiated: true, dispatchReconciliationPending: true
        )
    }

    private func configurePending(_ script: ScriptedCanonicalResult<PrintJob>) {
        let jobs = MockJobService()
        jobs.getHandler = { _ in try await script.next() }
        configurePending(jobs: jobs)
    }

    private func configurePending(jobs: MockJobService) {
        let status = AutoDispatchStatus(
            printerId: testPrinterId, printerName: "Workshop", enabled: true, queueDepth: 1,
            state: "PendingReady", nextJobId: jobID, nextJobETag: "before"
        )
        mockAutoDispatchService.statusToReturn = status
        mockAutoDispatchService.readyResultToReturn = pendingResult(status: status)
        viewModel = AutoDispatchViewModel(followUp: ReadyDispatchFollowUp { _ in })
        viewModel.configure(autoDispatchService: mockAutoDispatchService, jobService: jobs)
        viewModel.status = status
    }

    private func priorFailure(
        printer: UUID? = nil, attempt: UUID = UUID(), revision: String = "before"
    ) throws -> PrintJob {
        try observedJob(printer: printer, attempt: attempt, number: 1, revision: revision,
                        outcome: "FailedBeforeStart", status: "Assigned")
    }

    private func observedJob(
        printer: UUID? = nil, attempt: UUID = UUID(), number: Int = 2, revision: String = "after",
        outcome: String, status: String, detail: String = "Previous failure"
    ) throws -> PrintJob {
        try TestData.decodePrintJob(from: """
        {
          "id":"\(jobID)", "assignedPrinterId":"\(printer ?? testPrinterId)", "rowVersion":"\(revision)",
          "status":"\(status)", "priority":"Normal", "queuePosition":1, "gcodeFileName":"bracket.gcode",
          "copies":1, "remainingCopies":1, "completedCopies":0,
          "dispatchResult":{"attemptId":"\(attempt)", "attemptNumber":\(number),
            "outcome":"\(outcome)", "errorDetail":"\(detail)",
            "isRetryable":false, "requiresReconciliation":\(outcome == "Unknown"), "jobRevision":"\(revision)"}
        }
        """)
    }

    func testMarkReadyHandlesError() async {
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "PendingReady"
        )
        mockAutoDispatchService.errorToThrow = AutoDispatchTestError.generic

        await viewModel.markReady(printerId: testPrinterId)

        XCTAssertNil(viewModel.readyResult)
        XCTAssertNotNil(viewModel.error)
    }

    // MARK: - Skip Job

    func testSkipUpdatesStatus() async {
        let status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "idle"
        )
        mockAutoDispatchService.statusToReturn = status
        viewModel.status = status

        await viewModel.skip(printerId: testPrinterId)

        XCTAssertNotNil(viewModel.status)
        XCTAssertEqual(viewModel.status?.queueDepth, 1)
        XCTAssertNil(viewModel.error)
        XCTAssertEqual(mockAutoDispatchService.skipCalledWith, testPrinterId)
    }

    func testSkipHandlesError() async {
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "PendingReady"
        )
        mockAutoDispatchService.errorToThrow = AutoDispatchTestError.generic

        await viewModel.skip(printerId: testPrinterId)

        XCTAssertNotNil(viewModel.error)
    }

    func testStaleBedClearRefetchesAndRequiresReview() async {
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "PendingReady",
            dispatchStateETag: "dispatch-v1",
            nextJobETag: "job-v1"
        )
        mockAutoDispatchService.statusToReturn = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "PendingReady",
            dispatchStateETag: "dispatch-v2",
            nextJobETag: "job-v2"
        )
        mockAutoDispatchService.errorToThrow =
            BedClearAcknowledgementError.stale(
                code: "dispatch_revision_conflict",
                detail: "Review the refreshed job."
            )

        await viewModel.markReady(printerId: testPrinterId)

        XCTAssertEqual(mockAutoDispatchService.getStatusCalledWith, testPrinterId)
        XCTAssertEqual(viewModel.error, "Review the refreshed job.")
        XCTAssertFalse(viewModel.isMarkingReady)
    }

    // MARK: - Toggle Enabled

    func testToggleEnabledFromTrueToFalse() async {
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 2,
            state: "ready"
        )

        let newStatus = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: false,
            queueDepth: 2,
            state: "idle"
        )
        mockAutoDispatchService.statusToReturn = newStatus

        await viewModel.toggleEnabled(printerId: testPrinterId)

        XCTAssertNotNil(mockAutoDispatchService.setEnabledCalledWith)
        XCTAssertEqual(mockAutoDispatchService.setEnabledCalledWith?.printerId, testPrinterId)
        XCTAssertEqual(mockAutoDispatchService.setEnabledCalledWith?.request.enabled, false)
        XCTAssertEqual(viewModel.status?.enabled, false)
        XCTAssertNil(viewModel.error)
    }

    func testToggleEnabledFromFalseToTrue() async {
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: false,
            queueDepth: 0,
            state: "idle"
        )

        let newStatus = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 0,
            state: "idle"
        )
        mockAutoDispatchService.statusToReturn = newStatus

        await viewModel.toggleEnabled(printerId: testPrinterId)

        XCTAssertNotNil(mockAutoDispatchService.setEnabledCalledWith)
        XCTAssertEqual(mockAutoDispatchService.setEnabledCalledWith?.request.enabled, true)
        XCTAssertEqual(viewModel.status?.enabled, true)
        XCTAssertNil(viewModel.error)
    }

    func testToggleEnabledDoesNothingWhenStatusIsNil() async {
        viewModel.status = nil

        await viewModel.toggleEnabled(printerId: testPrinterId)

        XCTAssertNil(mockAutoDispatchService.setEnabledCalledWith)
        XCTAssertNil(viewModel.status)
    }

    func testToggleEnabledHandlesError() async {
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "ready"
        )
        mockAutoDispatchService.errorToThrow = AutoDispatchTestError.generic

        await viewModel.toggleEnabled(printerId: testPrinterId)

        XCTAssertNotNil(viewModel.error)
        XCTAssertEqual(viewModel.status?.enabled, true)
    }

    // MARK: - Computed Properties

    func testIsEnabledReturnsCorrectValue() {
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 2,
            state: "ready"
        )
        XCTAssertEqual(viewModel.isEnabled, true)

        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: false,
            queueDepth: 0,
            state: "idle"
        )
        XCTAssertEqual(viewModel.isEnabled, false)

        viewModel.status = nil
        XCTAssertNil(viewModel.isEnabled)
    }

    func testCurrentStateReturnsCorrectValue() {
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "printing"
        )
        XCTAssertEqual(viewModel.currentState, "printing")

        viewModel.status = nil
        XCTAssertNil(viewModel.currentState)
    }

    // MARK: - Parsed State Tests

    func testParsedStateReturnsPendingReady() {
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "PendingReady"
        )

        XCTAssertEqual(viewModel.parsedState, .pendingReady)
    }

    func testParsedStateReturnsReady() {
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "Ready"
        )

        XCTAssertEqual(viewModel.parsedState, .ready)
    }

    func testParsedStateReturnsNone() {
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: false,
            queueDepth: 0,
            state: "None"
        )

        XCTAssertEqual(viewModel.parsedState, AutoDispatchState.none)
    }

    func testParsedStateReturnsNilWhenNoStatus() {
        viewModel.status = nil

        XCTAssertNil(viewModel.parsedState)
    }

    func testMarkReadyFromPendingReadyTransitionsToReady() async {
        // Set up status in PendingReady state
        viewModel.status = AutoDispatchStatus(
            printerId: testPrinterId,
            enabled: true,
            queueDepth: 1,
            state: "PendingReady"
        )

        // Configure mock to return Ready state after markReady
        let readyResult = AutoDispatchReadyResult(
            status: AutoDispatchStatus(
                printerId: testPrinterId,
                enabled: true,
                queueDepth: 1,
                state: "Ready"
            ),
            nextJob: AutoDispatchNextJob(
                id: UUID(),
                name: "test_job.gcode",
                estimatedFilamentUsageG: 25.0,
                requiredMaterialType: nil,
                estimatedPrintTime: "00:30:00"
            ),
            filamentCheck: FilamentCheckResult(
                sufficient: true,
                remainingWeightG: 500.0,
                requiredWeightG: 25.0,
                loadedMaterial: nil,
                requiredMaterial: nil,
                materialMismatch: false,
                message: nil
            )
        )
        mockAutoDispatchService.readyResultToReturn = readyResult
        mockAutoDispatchService.statusToReturn = readyResult.status

        // Call markReady
        await viewModel.markReady(printerId: testPrinterId)

        // Verify transition to Ready state
        XCTAssertEqual(viewModel.status?.state, "Ready")
        XCTAssertEqual(viewModel.parsedState, .ready)
        XCTAssertNotNil(viewModel.readyResult)
    }

    func testCurrentStateReturnsNilWhenStatusIsNil() {
        viewModel.status = nil

        XCTAssertNil(viewModel.currentState)
    }

    // MARK: - Unconfigured Guard

    func testLoadStatusDoesNothingWhenUnconfigured() async {
        viewModel = AutoDispatchViewModel()

        await viewModel.loadStatus(printerId: testPrinterId)

        XCTAssertNil(viewModel.status)
        XCTAssertNil(mockAutoDispatchService.getStatusCalledWith)
    }
}
