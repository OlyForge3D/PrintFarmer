import Foundation
@testable import PrintFarmer

final class MockJobService: JobServiceProtocol, @unchecked Sendable {
    var queueOverviewsToReturn: [QueueOverview] = []
    var queuedJobResponsesToReturn: [QueuedPrintJobResponse] = []
    var queuedJobListMayHaveMore = false
    var jobToReturn: PrintJob?
    var getHandler: (@Sendable (UUID) async throws -> PrintJob)?
    var errorToThrow: Error?
    var actionErrorToThrow: Error?
    var dispatchResultToReturn: JobDispatchResult?
    var beforePause: (@Sendable () async -> Void)?
    var beforeResume: (@Sendable () async -> Void)?
    var beforeAbort: (@Sendable () async -> Void)?

    // Call tracking
    var listJobsCalled = false
    var listAllJobsCalled = false
    var listPrinterQueueCalledWith: UUID?
    var getJobCalledWith: UUID?
    var createCalledWith: CreatePrintJobRequest?
    var updateCalledWith: (id: UUID, request: UpdatePrintJobRequest)?
    var deleteCalledWith: UUID?
    var cancelCalledWith: UUID?
    var dispatchCalledWith: UUID?
    var dispatchReviewedRowVersion: String?
    var rerunCalledWith: (id: UUID, reviewedRowVersion: String)?
    var abortCalledWith: UUID?
    var pauseCalledWith: UUID?
    var resumeCalledWith: UUID?
    var moveQueuedJobCalledWith: (
        id: UUID,
        reviewedRowVersion: String,
        neighbor: QueuePositionNeighbor
    )?
    var moveQueuedJobResponseToReturn: MoveQueuedJobResponse?
    var beforeMoveQueuedJob: (@Sendable () async -> Void)?
    private(set) var listAllJobsCallCount = 0

    // Dispatch (issue #712)
    var candidatesToReturn: [DispatchCandidate] = []
    var getCandidatesCalledWith: UUID?
    var dispatchToCalledWith: (jobId: UUID, printerId: UUID)?

    func list() async throws -> [QueueOverview] {
        listJobsCalled = true
        if let error = errorToThrow { throw error }
        return queueOverviewsToReturn
    }

    func listAllJobs() async throws -> QueuedPrintJobPage {
        listAllJobsCalled = true
        listAllJobsCallCount += 1
        if let error = errorToThrow { throw error }
        let jobs = queuedJobResponsesByLoad.isEmpty
            ? queuedJobResponsesToReturn
            : queuedJobResponsesByLoad.removeFirst()
        return QueuedPrintJobPage(jobs: jobs, mayHaveMore: queuedJobListMayHaveMore)
    }

    var queuedJobResponsesByLoad: [[QueuedPrintJobResponse]] = []

    func moveQueuedJob(
        id: UUID,
        reviewedRowVersion: String,
        neighbor: QueuePositionNeighbor
    ) async throws -> MoveQueuedJobResponse {
        moveQueuedJobCalledWith = (id, reviewedRowVersion, neighbor)
        if let beforeMoveQueuedJob { await beforeMoveQueuedJob() }
        if let error = actionErrorToThrow ?? errorToThrow { throw error }
        return moveQueuedJobResponseToReturn
            ?? MoveQueuedJobResponse(id: id.uuidString, rowVersion: reviewedRowVersion)
    }

    func listPrinterQueue(printerId: UUID) async throws -> [QueuedPrintJobResponse] {
        listPrinterQueueCalledWith = printerId
        if let error = errorToThrow { throw error }
        return queuedJobResponsesToReturn
    }

    func get(id: UUID) async throws -> PrintJob {
        getJobCalledWith = id
        if let getHandler { return try await getHandler(id) }
        if let error = errorToThrow { throw error }
        guard let job = jobToReturn else { throw NetworkError.notFound }
        return job
    }

    func create(_ request: CreatePrintJobRequest) async throws -> PrintJob {
        createCalledWith = request
        if let error = errorToThrow { throw error }
        guard let job = jobToReturn else { throw NetworkError.notFound }
        return job
    }

    func update(
        id: UUID,
        _ request: UpdatePrintJobRequest,
        reviewedRowVersion: String
    ) async throws -> PrintJob {
        updateCalledWith = (id, request)
        if let error = errorToThrow { throw error }
        guard let job = jobToReturn else { throw NetworkError.notFound }
        return job
    }

    func delete(id: UUID, reviewedRowVersion: String) async throws {
        deleteCalledWith = id
        if let error = actionErrorToThrow ?? errorToThrow { throw error }
    }

    func cancel(id: UUID, reviewedRowVersion: String) async throws {
        cancelCalledWith = id
        if let error = actionErrorToThrow ?? errorToThrow { throw error }
    }

    func dispatch(
        id: UUID,
        reviewedRowVersion: String
    ) async throws -> JobDispatchResult {
        dispatchCalledWith = id
        dispatchReviewedRowVersion = reviewedRowVersion
        if let error = actionErrorToThrow ?? errorToThrow { throw error }
        if let dispatchResultToReturn {
            return dispatchResultToReturn
        }
        return .accepted(
            DispatchJobResponse(
                id: id.uuidString,
                rowVersion: reviewedRowVersion,
                status: PrintJobStatus.printing.rawValue,
                dispatchResult: DispatchAttemptResult(
                    attemptId: UUID(),
                    attemptNumber: 1,
                    outcome: .accepted,
                    errorCode: nil,
                    errorDetail: nil,
                    isRetryable: false,
                    requiresReconciliation: false,
                    jobRevision: reviewedRowVersion,
                    dispatchStateRevision: nil
                )
            )
        )
    }

    func rerun(id: UUID, reviewedRowVersion: String) async throws {
        rerunCalledWith = (id, reviewedRowVersion)
        if let error = actionErrorToThrow ?? errorToThrow { throw error }
    }

    func abort(id: UUID) async throws -> CommandResult {
        abortCalledWith = id
        if let beforeAbort { await beforeAbort() }
        if let error = actionErrorToThrow ?? errorToThrow { throw error }
        return CommandResult(success: true, message: nil)
    }

    func pause(id: UUID) async throws -> CommandResult {
        pauseCalledWith = id
        if let beforePause { await beforePause() }
        if let error = actionErrorToThrow ?? errorToThrow { throw error }
        return CommandResult(success: true, message: nil)
    }

    func resume(id: UUID) async throws -> CommandResult {
        resumeCalledWith = id
        if let beforeResume { await beforeResume() }
        if let error = actionErrorToThrow ?? errorToThrow { throw error }
        return CommandResult(success: true, message: nil)
    }

    func acknowledgeBedClearAndStart(
        job: PrintJob,
        printerId: UUID,
        dispatchStateETag: String,
        idempotencyKey: String
    ) async throws -> AcknowledgeBedClearResponse {
        if let error = errorToThrow { throw error }
        return AcknowledgeBedClearResponse(
            message: "accepted",
            jobETag: job.rowVersion,
            dispatchStateETag: dispatchStateETag,
            error: nil,
            detail: nil
        )
    }

    func getCandidates(jobId: UUID) async throws -> [DispatchCandidate] {
        getCandidatesCalledWith = jobId
        if let error = errorToThrow { throw error }
        return candidatesToReturn
    }

    func dispatchTo(jobId: UUID, printerId: UUID) async throws {
        dispatchToCalledWith = (jobId, printerId)
        if let error = errorToThrow { throw error }
    }

    func reset() {
        queueOverviewsToReturn = []
        queuedJobResponsesToReturn = []
        queuedJobListMayHaveMore = false
        queuedJobResponsesByLoad = []
        jobToReturn = nil
        errorToThrow = nil
        actionErrorToThrow = nil
        dispatchResultToReturn = nil
        beforePause = nil
        beforeResume = nil
        beforeAbort = nil
        listJobsCalled = false
        listAllJobsCalled = false
        listPrinterQueueCalledWith = nil
        getJobCalledWith = nil
        createCalledWith = nil
        updateCalledWith = nil
        deleteCalledWith = nil
        cancelCalledWith = nil
        dispatchCalledWith = nil
        rerunCalledWith = nil
        abortCalledWith = nil
        pauseCalledWith = nil
        resumeCalledWith = nil
        moveQueuedJobCalledWith = nil
        moveQueuedJobResponseToReturn = nil
        beforeMoveQueuedJob = nil
        listAllJobsCallCount = 0
        candidatesToReturn = []
        getCandidatesCalledWith = nil
        dispatchToCalledWith = nil
    }
}
