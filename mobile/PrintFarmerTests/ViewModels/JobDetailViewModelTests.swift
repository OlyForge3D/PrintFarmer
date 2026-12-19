import XCTest
import os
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

    func testFailedRefreshDoesNotLeavePrintingActionsAvailable() async throws {
        mockJobService.jobToReturn = try TestData.decodePrintJob(from: TestJSON.printJob)
        await viewModel.loadJob()
        XCTAssertTrue(viewModel.canPause)

        mockJobService.errorToThrow = NetworkError.notFound
        await viewModel.loadJob()

        XCTAssertFalse(viewModel.hasAnyAction)
        XCTAssertNotNil(viewModel.errorMessage)
    }

    func testRetainedJobCannotSendPrintControlsDuringOrdinaryRefresh() async throws {
        for status in ["Printing", "Paused", "Starting"] {
            let service = MockJobService()
            viewModel.configure(jobService: service)
            viewModel.job = try TestData.decodePrintJob(from: TestJSON.printJob
                .replacingOccurrences(of: "\"Printing\"", with: "\"\(status)\""))
            let read = AsyncBarrier()
            defer { read.close() }
            let queued = try TestData.decodePrintJob(from: TestJSON.printJob
                .replacingOccurrences(of: "\"Printing\"", with: "\"Queued\""))
            service.getHandler = { _ in
                await read.arriveAndWait()
                return queued
            }
            // A regressed command must not start another suspended GET.
            service.actionErrorToThrow = NetworkError.notFound
            let refresh = Task { await viewModel.loadJob() }
            await read.waitUntilArrived()
            XCTAssertTrue(viewModel.isLoading)
            XCTAssertNotNil(viewModel.job)
            await viewModel.pauseJob()
            await viewModel.resumeJob()
            await viewModel.abortJob()
            XCTAssertNil(service.pauseCalledWith, status)
            XCTAssertNil(service.resumeCalledWith, status)
            XCTAssertNil(service.abortCalledWith, status)
            XCTAssertTrue(viewModel.printControls.feedback.isEmpty)
            read.release()
            await refresh.value
            XCTAssertTrue(viewModel.canDispatch)
            await viewModel.abortJob()
            XCTAssertNil(service.abortCalledWith, "The refreshed waiting job is no longer abortable")
        }
    }

    func testCancelledReturnCannotAuthorizeCachedJobOrConfirmation() async throws {
        for status in ["Queued", "Assigned", "Printing", "Paused", "Starting"] {
            let job = try TestData.decodePrintJob(from: TestJSON.printJob
                .replacingOccurrences(of: "\"Printing\"", with: "\"\(status)\""))
            let service = MockJobService()
            viewModel.configure(jobService: service)
            viewModel.job = job
            viewModel.showCancelConfirmation = viewModel.canCancel
            let read = AsyncBarrier()
            defer { read.close() }
            service.getHandler = { _ in
                await read.arriveAndWait()
                return job
            }
            let refresh = Task { await viewModel.loadJob() }
            await read.waitUntilArrived()
            XCTAssertFalse(viewModel.showCancelConfirmation)
            refresh.cancel()
            read.release()
            await refresh.value
            XCTAssertFalse(viewModel.isLoading)
            service.actionErrorToThrow = NetworkError.notFound
            if viewModel.canDispatch { await viewModel.dispatchJob() }
            if viewModel.canCancel { await viewModel.cancelJob() }
            await viewModel.pauseJob()
            await viewModel.resumeJob()
            await viewModel.abortJob()
            XCTAssertNil(service.dispatchCalledWith)
            XCTAssertNil(service.cancelCalledWith)
            XCTAssertNil(service.pauseCalledWith)
            XCTAssertNil(service.resumeCalledWith)
            XCTAssertNil(service.abortCalledWith)
            await viewModel.loadJob()
            if viewModel.canDispatch {
                await viewModel.dispatchJob()
                XCTAssertEqual(service.dispatchCalledWith, testJobId)
            }
            if viewModel.canCancel {
                await viewModel.cancelJob()
                XCTAssertEqual(service.cancelCalledWith, testJobId)
            }
            service.getHandler = nil
            service.jobToReturn = try TestData.decodePrintJob()
            await viewModel.loadJob()
            service.dispatchCalledWith = nil
            service.cancelCalledWith = nil
            await viewModel.dispatchJob()
            await viewModel.cancelJob()
            XCTAssertNil(service.dispatchCalledWith)
            XCTAssertNil(service.cancelCalledWith)
        }
    }

    func testCancelledAcceptedControlReadCannotRestoreRepeatAction() async throws {
        for status in ["Printing", "Paused"] {
            let job = try TestData.decodePrintJob(from: TestJSON.printJob
                .replacingOccurrences(of: "\"Printing\"", with: "\"\(status)\""))
            let service = MockJobService()
            viewModel.configure(jobService: service)
            viewModel.job = job
            let command = AsyncBarrier()
            let followUp = AsyncBarrier()
            defer { command.close(); followUp.close() }
            service.beforePause = { await command.arriveAndWait() }
            service.beforeResume = { await command.arriveAndWait() }
            service.getHandler = { _ in
                await followUp.arriveAndWait()
                return job
            }
            let accepted = Task {
                if status == "Printing" { await viewModel.pauseJob() } else { await viewModel.resumeJob() }
            }
            await command.waitUntilArrived()
            XCTAssertTrue(viewModel.canSend(.abort(testJobId)), "Abort may overlap the in-flight \(status) command")
            command.release()
            await followUp.waitUntilArrived()
            XCTAssertFalse(viewModel.canSend(.abort(testJobId)), "Abort waits for the accepted command's read")
            accepted.cancel()
            followUp.release()
            await accepted.value
            XCTAssertFalse(viewModel.isLoading)
            service.pauseCalledWith = nil
            service.resumeCalledWith = nil
            service.actionErrorToThrow = NetworkError.notFound
            await viewModel.pauseJob()
            await viewModel.resumeJob()
            await viewModel.abortJob()
            XCTAssertNil(service.pauseCalledWith)
            XCTAssertNil(service.resumeCalledWith)
            XCTAssertNil(service.abortCalledWith, "A cancelled read cannot confirm the job Abort would target")
            XCTAssertEqual(viewModel.printControls.feedback.map(\.accepted), [true])
            service.getHandler = nil
            service.jobToReturn = job
            await viewModel.loadJob()
            XCTAssertTrue(viewModel.canSend(.abort(testJobId)))
            await viewModel.abortJob()
            XCTAssertEqual(service.abortCalledWith, testJobId)
        }
    }

    func testAcceptedAbortOverlappingPauseWaitsForCurrentRead() async throws {
        let job = try TestData.decodePrintJob()
        viewModel.job = job
        let pause = AsyncBarrier()
        let abortRead = AsyncBarrier()
        let pauseRead = AsyncBarrier()
        defer { pause.close(); abortRead.close(); pauseRead.close() }
        let reads = OSAllocatedUnfairLock(initialState: 0)
        mockJobService.beforePause = { await pause.arriveAndWait() }
        mockJobService.getHandler = { _ in
            let read = reads.withLock { count in
                count += 1
                return count
            }
            await (read == 1 ? abortRead : pauseRead).arriveAndWait()
            return job
        }
        let command = Task { await viewModel.pauseJob() }
        await pause.waitUntilArrived()
        XCTAssertTrue(viewModel.canSend(.abort(testJobId)))
        let abort = Task { await viewModel.abortJob() }
        await abortRead.waitUntilArrived()
        XCTAssertEqual(mockJobService.abortCalledWith, testJobId)
        XCTAssertEqual(viewModel.printControls.pendingKinds, [.pause])
        XCTAssertEqual(viewModel.printControls.feedback.map(\.accepted), [true])
        XCTAssertFalse(viewModel.canSend(.abort(testJobId)), "An accepted Abort cannot repeat while Pause is pending")
        mockJobService.abortCalledWith = nil
        // A regressed probe is rejected, so it cannot start another parked GET.
        mockJobService.actionErrorToThrow = NetworkError.notFound
        await viewModel.abortJob()
        XCTAssertNil(mockJobService.abortCalledWith)
        mockJobService.actionErrorToThrow = nil

        pause.release()
        await pauseRead.waitUntilArrived()
        XCTAssertEqual(viewModel.printControls.feedback.map(\.kind), [.abort(testJobId), .pause])
        abortRead.release()
        await abort.value
        XCTAssertFalse(viewModel.canSend(.abort(testJobId)), "The superseded Abort read cannot restore authority")
        mockJobService.actionErrorToThrow = NetworkError.notFound
        await viewModel.abortJob()
        XCTAssertNil(mockJobService.abortCalledWith)
        pauseRead.release()
        await command.value
        XCTAssertTrue(viewModel.canSend(.abort(testJobId)))
        await viewModel.abortJob()
        XCTAssertEqual(mockJobService.abortCalledWith, testJobId)
    }

    func testPostControlAndReturnReadsRestoreAbortOnlyFromLatestRead() async throws {
        for followUpFirst in [true, false] {
            let job = try TestData.decodePrintJob()
            let service = MockJobService()
            viewModel.configure(jobService: service)
            viewModel.job = job
            let followUp = AsyncBarrier()
            let returning = AsyncBarrier()
            defer { followUp.close(); returning.close() }
            service.getHandler = { _ in
                await followUp.arriveAndWait()
                return job
            }
            let command = Task { await viewModel.pauseJob() }
            await followUp.waitUntilArrived()
            service.getHandler = { _ in
                await returning.arriveAndWait()
                return job
            }
            let refresh = Task { await viewModel.loadJob() }
            await returning.waitUntilArrived()
            XCTAssertFalse(viewModel.canSend(.abort(testJobId)))
            if followUpFirst {
                followUp.release()
                await command.value
                XCTAssertFalse(viewModel.canSend(.abort(testJobId)), "The superseded follow-up cannot restore Abort")
                returning.release()
                await refresh.value
            } else {
                returning.release()
                await refresh.value
                XCTAssertTrue(viewModel.canSend(.abort(testJobId)))
                followUp.release()
                await command.value
            }
            XCTAssertTrue(viewModel.canSend(.abort(testJobId)), "follow-up first: \(followUpFirst)")
            XCTAssertNil(service.abortCalledWith)
            await viewModel.abortJob()
            XCTAssertEqual(service.abortCalledWith, testJobId)
        }
    }

    func testReturnRefreshKeepsAbortForPendingPauseOnly() async throws {
        let job = try TestData.decodePrintJob()
        viewModel.job = job
        let pause = AsyncBarrier()
        let read = AsyncBarrier()
        defer { pause.close(); read.close() }
        mockJobService.beforePause = { await pause.arriveAndWait() }
        let command = Task { await viewModel.pauseJob() }
        await pause.waitUntilArrived()
        mockJobService.getHandler = { _ in
            await read.arriveAndWait()
            return job
        }
        let refresh = Task { await viewModel.loadJob() }
        await read.waitUntilArrived()
        mockJobService.actionErrorToThrow = NetworkError.serverError(502)
        await viewModel.abortJob()
        XCTAssertEqual(mockJobService.abortCalledWith, testJobId)
        XCTAssertEqual(viewModel.printControls.pendingKinds, [.pause])
        pause.release()
        await command.value
        mockJobService.abortCalledWith = nil
        await viewModel.abortJob()
        XCTAssertNil(mockJobService.abortCalledWith)
        XCTAssertEqual(viewModel.printControls.feedback.map(\.kind), [.abort(testJobId), .pause])
        read.release()
        await refresh.value
        await viewModel.abortJob()
        XCTAssertEqual(mockJobService.abortCalledWith, testJobId)
    }

    func testFailedPostControlRefreshRetainsAbortWarningButNotWaitingEdits() async throws {
        let api = MockAPIClient()
        viewModel.configure(jobService: JobService(apiClient: api.apiClient))
        viewModel.job = try TestData.decodePrintJob()
        let path = "/api/job-queue/\(testJobId)"
        api.stubResponses([
            "\(path)/abort-print": (200, """
                {"success":true,"status":"accepted","code":"accepted","jobId":"\(testJobId)",
                 "warningCode":"start_in_progress","printerName":"Workshop"}
                """),
            path: (500, "{}")
        ])
        await viewModel.abortJob()
        XCTAssertTrue(viewModel.canAbort)
        XCTAssertTrue(try XCTUnwrap(viewModel.printControls.feedback.first).hasStartWarning)
        XCTAssertNotNil(viewModel.errorMessage)
        XCTAssertEqual(api.capturedRequests.map(\.httpMethod), ["POST", "GET"])
        XCTAssertFalse(viewModel.canSend(.abort(testJobId)))
        await viewModel.abortJob()
        XCTAssertEqual(api.capturedRequests.map(\.httpMethod), ["POST", "GET"],
                       "A failed follow-up cannot authorize another Abort")
        XCTAssertTrue(try XCTUnwrap(viewModel.printControls.feedback.first).hasStartWarning)

        await viewModel.loadJob()
        XCTAssertNil(viewModel.job, "A later failed tab refresh cannot reuse an old command response")
        XCTAssertFalse(viewModel.hasAnyAction)

        viewModel.job = try TestData.decodePrintJob(from: TestJSON.printJobQueued)
        XCTAssertTrue(viewModel.canDispatch)
        await viewModel.loadJob()
        XCTAssertNil(viewModel.job)
        XCTAssertFalse(viewModel.hasAnyAction)
    }

    func testLoadWithoutConfigureDoesNotCrash() async {
        let unconfigured = JobDetailViewModel(jobId: testJobId)
        await unconfigured.loadJob()
        XCTAssertFalse(unconfigured.isLoading)
    }

    // MARK: - Dispatch

    private func waitingJob() throws -> PrintJob {
        try TestData.decodePrintJob(from: TestJSON.printJob
            .replacingOccurrences(of: "\"Printing\"", with: "\"Queued\""))
    }

    func testDispatchJobCallsService() async throws {
        let job = try waitingJob()
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        await viewModel.dispatchJob()

        XCTAssertEqual(mockJobService.dispatchCalledWith, testJobId)
        XCTAssertFalse(viewModel.isPerformingAction)
    }

    func testDispatchJobSetsActionError() async {
        mockJobService.jobToReturn = try? waitingJob()
        await viewModel.loadJob()
        mockJobService.actionErrorToThrow = NetworkError.serverError(500)

        await viewModel.dispatchJob()

        XCTAssertNotNil(viewModel.actionError)
        XCTAssertFalse(viewModel.isPerformingAction)
    }

    func testDispatchReloadsJobOnSuccess() async throws {
        let job = try waitingJob()
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        await viewModel.dispatchJob()

        XCTAssertEqual(mockJobService.getJobCalledWith, testJobId)
    }

    func testDispatchUnknownShowsReconciliationNotice() async throws {
        let job = try waitingJob()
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
        let job = try waitingJob()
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
        let job = try waitingJob()
        mockJobService.jobToReturn = job
        await viewModel.loadJob()

        await viewModel.cancelJob()

        XCTAssertEqual(mockJobService.cancelCalledWith, testJobId)
    }

    func testCancelJobSetsActionError() async {
        mockJobService.jobToReturn = try? waitingJob()
        await viewModel.loadJob()
        mockJobService.actionErrorToThrow = NetworkError.serverError(500)

        await viewModel.cancelJob()

        XCTAssertNotNil(viewModel.actionError)
    }

    func testCancelJobStaleRevisionReloadsAndRequiresReconfirmation() async throws {
        mockJobService.jobToReturn = try waitingJob()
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

    func testRejectedPauseExpiresJobRetainedOnlyForAnInFlightCommand() async throws {
        mockJobService.jobToReturn = try TestData.decodePrintJob()
        await viewModel.loadJob()
        let barrier = AsyncBarrier()
        defer { barrier.close() }
        mockJobService.beforePause = { await barrier.arriveAndWait() }
        let pause = Task { await viewModel.pauseJob() }
        await barrier.waitUntilArrived()
        mockJobService.errorToThrow = NetworkError.notFound
        await viewModel.loadJob()
        XCTAssertTrue(viewModel.canAbort)
        XCTAssertNotNil(viewModel.errorMessage)
        mockJobService.actionErrorToThrow = NetworkError.serverError(502)
        barrier.release()
        await pause.value
        XCTAssertNil(viewModel.job)
        XCTAssertFalse(viewModel.hasAnyAction)
        XCTAssertEqual(viewModel.printControls.feedback.map(\.accepted), [false])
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
