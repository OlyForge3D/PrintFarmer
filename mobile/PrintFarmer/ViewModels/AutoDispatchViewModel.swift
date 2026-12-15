import Foundation
import os

/// Printer status identifies neither the occupying job nor a failed start.
/// Observe only the job returned by Ready, never the next queue head.
@MainActor @Observable
final class ReadyDispatchFollowUp {
    struct Baseline: Sendable {
        let attemptID: UUID?
        let number: Int

        init?(_ job: PrintJob) {
            if let result = job.dispatchResult {
                guard let id = result.attemptId, let number = result.attemptNumber, number > 0,
                      result.jobRevision == job.rowVersion else { return nil }
                self.attemptID = id
                self.number = number
            } else {
                attemptID = nil
                number = 0
            }
        }
    }

    // The server projects the latest attempt against the *current* row
    // revision, even after unrelated edits. Capture the sequence before Ready.
    static func baseline(for status: AutoDispatchStatus, using jobs: (any JobServiceProtocol)?) async throws -> Baseline? {
        guard let jobs, status.nextJobKind != "FilamentCalibration",
              let id = status.nextJobId, let revision = status.nextJobETag, !revision.isEmpty else { return nil }
        let job: PrintJob
        do {
            job = try await jobs.get(id: id)
        } catch NetworkError.unauthorized {
            throw NetworkError.unauthorized
        } catch NetworkError.staleServerResponse {
            throw NetworkError.staleServerResponse
        } catch {
            // Queue.Read is not a prerequisite for Ready. Without a baseline
            // we can only correlate if a later read still sees the reviewed row.
            Logger(subsystem: "com.printfarmer.ios", category: "ReadyDispatch")
                .warning("Could not establish the previous dispatch attempt.")
            return nil
        }
        guard job.id == id, job.rowVersion == revision,
              job.assignedPrinterId == nil || job.assignedPrinterId == status.printerId else {
            throw BedClearAcknowledgementError.stale(code: "job_changed", detail: nil)
        }
        return Baseline(job)
    }

    nonisolated static let unconfirmed = "PrintFarmer couldn't confirm whether the print started. Check the printer before trying again."
    private(set) var pendingMessage: String?
    private(set) var warning: String?
    private var observationID: UUID?
    private let sleep: @Sendable (Duration) async throws -> Void

    init(sleep: @escaping @Sendable (Duration) async throws -> Void = { try await Task.sleep(for: $0) }) {
        self.sleep = sleep
    }

    func reset() {
        observationID = nil
        pendingMessage = nil
        warning = nil
    }

    func observe(
        _ result: AutoDispatchReadyResult,
        reviewed: AutoDispatchStatus,
        baseline: Baseline?,
        jobService: (any JobServiceProtocol)?
    ) async {
        reset()
        guard !Task.isCancelled else { return }
        guard result.dispatchInitiated, result.status.printerId == reviewed.printerId,
              let job = result.nextJob, reviewed.nextJobId == nil || reviewed.nextJobId == job.id,
              let revision = job.jobETag, !revision.isEmpty,
              reviewed.nextJobETag == nil || reviewed.nextJobETag == revision,
              let jobService else {
            warning = Self.unconfirmed
            return
        }

        let id = UUID()
        observationID = id
        let name = result.status.printerName.trimmingCharacters(in: .whitespacesAndNewlines)
        pendingMessage = name.isEmpty
            ? "Print sent; waiting for the printer to confirm it started."
            : "Print sent to \(name); waiting for the printer to confirm it started."

        let outcome: String?
        do {
            outcome = try await withThrowingTaskGroup(of: String?.self) { group in
                defer { group.cancelAll() }
                group.addTask {
                    try await Task.sleep(for: .seconds(60))
                    return Self.unconfirmed
                }
                group.addTask {
                    try await self.poll(
                        id: id, job: job, revision: revision, printerID: reviewed.printerId,
                        baseline: baseline, jobService: jobService
                    )
                }
                return try await group.next() ?? Self.unconfirmed
            }
        } catch NetworkError.forbidden {
            outcome = "You don't have permission to check this job. Check the printer before trying again."
        } catch {
            outcome = Self.unconfirmed
        }
        guard observationID == id else { return }
        reset()
        if !Task.isCancelled { warning = outcome }
    }

    private func poll(
        id: UUID, job: AutoDispatchNextJob, revision: String, printerID: UUID, baseline: Baseline?,
        jobService: any JobServiceProtocol
    ) async throws -> String? {
        var prior = baseline
        var attemptID: UUID?
        for seconds in [2, 4, 6, 8, 10, 10, 12] {
            try await sleep(.seconds(seconds))
            guard observationID == id, !Task.isCancelled else { throw CancellationError() }
            let current: PrintJob
            do {
                current = try await jobService.get(id: job.id)
            } catch let error as NetworkError {
                switch error {
                case .noConnection, .timeout, .serverUnreachable, .serverError(500...599), .serverErrorMessage(500...599, _):
                    continue
                case .transportError(let cause) where
                    [URLError.Code.cannotConnectToHost, .cannotFindHost, .dnsLookupFailed].contains(cause.code):
                    continue
                default: throw error
                }
            }
            guard observationID == id, !Task.isCancelled else { throw CancellationError() }
            guard current.id == job.id,
                  current.assignedPrinterId == nil || current.assignedPrinterId == printerID,
                  let currentRevision = current.rowVersion, !currentRevision.isEmpty else {
                return Self.unconfirmed
            }
            // A hand-off can precede claim commit. The reviewed revision may
            // still show a previous attempt, including its failure.
            if currentRevision == revision {
                if prior == nil { prior = Baseline(current) }
                continue
            }
            guard let attempt = current.dispatchResult, let latestID = attempt.attemptId else { continue }
            guard let prior else { return Self.unconfirmed }
            if latestID == prior.attemptID { continue }
            guard let number = attempt.attemptNumber, number > 0, number - 1 == prior.number,
                  current.assignedPrinterId == printerID, attempt.jobRevision == currentRevision,
                  attemptID == nil || attemptID == latestID else { return Self.unconfirmed }
            attemptID = latestID
            if attempt.requiresReconciliation { continue }
            // A hand-off has no submission ID. Even N+1 could be a competing
            // operator's claim, so describe the job, never ownership of a start.
            let name = job.name.trimmingCharacters(in: .whitespacesAndNewlines)
            let subject = name.isEmpty ? "this job" : name
            if current.status == .cancelled { return "The job was cancelled: \(subject)." }
            switch attempt.outcome {
            case .failedBeforeStart, .rejected:
                let detail = attempt.errorDetail?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                let reason = detail.isEmpty ? "The print didn't start. Check the printer and queue." : detail
                return "Latest attempt for \(subject): \(reason)"
            case .operatorRecovered:
                return Self.unconfirmed
            case .unknown, .inProgress:
                continue
            case .accepted:
                switch current.status {
                case .printing, .paused, .completed: return nil
                case .failed: return "Latest attempt for \(subject): The print failed. Check the printer and queue."
                default: continue
                }
            }
        }
        return Self.unconfirmed
    }
}

@MainActor @Observable
final class AutoDispatchViewModel {
    var status: AutoDispatchStatus?
    var readyResult: AutoDispatchReadyResult?
    var filamentChallenge: AutoDispatchReadyResult?
    let followUp: ReadyDispatchFollowUp
    var dispatchMessage: String? { followUp.pendingMessage ?? acceptedMessage }
    private var acceptedMessage: String?
    var isLoading = false
    var isMarkingReady = false
    var isSkipping = false
    var error: String?
    var isViewActive = true {
        didSet {
            if !isViewActive { invalidateReadyFlow() }
        }
    }

    private var generation = UUID()
    private var autoDispatchService: (any AutoDispatchServiceProtocol)?
    private var jobService: (any JobServiceProtocol)?

    init(followUp: ReadyDispatchFollowUp = ReadyDispatchFollowUp()) {
        self.followUp = followUp
    }

    func configure(autoDispatchService: any AutoDispatchServiceProtocol, jobService: (any JobServiceProtocol)? = nil) {
        invalidateReadyFlow()
        self.autoDispatchService = autoDispatchService
        self.jobService = jobService
    }

    private func invalidateReadyFlow() {
        generation = UUID()
        followUp.reset()
        status = nil
        readyResult = nil
        acceptedMessage = nil
        filamentChallenge = nil
        isMarkingReady = false
        isLoading = false
        error = nil
    }

    func loadStatus(printerId: UUID) async {
        guard let autoDispatchService, isViewActive else { return }
        let generation = self.generation
        isLoading = true
        defer { if self.generation == generation { isLoading = false } }
        error = nil

        do {
            let refreshed = try await autoDispatchService.getStatus(printerId: printerId)
            guard self.generation == generation, !Task.isCancelled else { return }
            guard refreshed.printerId == printerId else { throw NetworkError.invalidResponse }
            status = refreshed
        } catch {
            guard self.generation == generation, !Task.isCancelled else { return }
            self.error = error.localizedDescription
        }
    }

    func markReady(printerId: UUID) async {
        guard let status, status.printerId == printerId else { return }
        await submitReady(reviewed: status, challenge: nil)
    }

    func confirmFilamentOverride(printerId: UUID) async {
        guard let challenge = filamentChallenge, challenge.status.printerId == printerId else { return }
        await submitReady(reviewed: challenge.status, challenge: challenge)
    }

    private func submitReady(reviewed: AutoDispatchStatus, challenge: AutoDispatchReadyResult?) async {
        guard isViewActive, !Task.isCancelled, let autoDispatchService, !isMarkingReady else { return }
        let generation = self.generation
        isMarkingReady = true
        defer { if self.generation == generation { isMarkingReady = false } }
        followUp.reset()
        acceptedMessage = nil
        readyResult = nil
        error = nil
        let baseline: ReadyDispatchFollowUp.Baseline?
        let result: AutoDispatchReadyResult
        do {
            baseline = try await ReadyDispatchFollowUp.baseline(for: reviewed, using: jobService)
            guard self.generation == generation, !Task.isCancelled else { return }
            if let challenge {
                result = try await autoDispatchService.confirmFilamentOverride(challenge: challenge)
            } else {
                result = try await autoDispatchService.markReady(status: reviewed)
            }
        } catch {
            guard self.generation == generation, !Task.isCancelled else { return }
            if let acknowledgement = error as? BedClearAcknowledgementError, acknowledgement.requiresReview {
                await loadStatus(printerId: reviewed.printerId)
                guard self.generation == generation, !Task.isCancelled else { return }
            }
            self.error = error.localizedDescription
            return
        }

        guard self.generation == generation, !Task.isCancelled else { return }
        guard result.status.printerId == reviewed.printerId else {
            error = NetworkError.invalidResponse.localizedDescription
            return
        }
        readyResult = result
        status = result.status

        if !result.dispatchInitiated &&
            (result.requiresFilamentOverride ||
                result.filamentCheckChanged) {
            filamentChallenge = result
            return
        }

        filamentChallenge = nil
        guard result.dispatchInitiated else {
            error = result.filamentCheck?.message ??
                "The server did not initiate dispatch."
            return
        }

        if result.dispatchReconciliationPending {
            await followUp.observe(result, reviewed: reviewed, baseline: baseline, jobService: jobService)
            guard self.generation == generation else { return }
            readyResult = nil
        } else if result.dispatchOutcome == "Accepted" {
            acceptedMessage = "Dispatch accepted by the printer."
            try? await Task.sleep(for: .seconds(2))
        } else {
            error = ReadyDispatchFollowUp.unconfirmed
            return
        }
        guard self.generation == generation, !Task.isCancelled else { return }
        await loadStatus(printerId: reviewed.printerId)
        guard self.generation == generation, !Task.isCancelled else { return }
        if let warning = followUp.warning { error = warning }
    }

    func skip(printerId: UUID) async {
        guard let autoDispatchService else {
            isSkipping = false
            return
        }
        // isSkipping is set synchronously by the caller before this Task starts
        error = nil
        do {
            guard let reviewedStatus = status else {
                throw NetworkError.invalidResponse
            }
            status = try await autoDispatchService.skip(status: reviewedStatus)
        } catch {
            self.error = error.localizedDescription
        }
        isSkipping = false
    }

    func toggleEnabled(printerId: UUID) async {
        guard let autoDispatchService,
              let reviewedStatus = status else { return }
        do {
            status = try await autoDispatchService.setEnabled(
                status: reviewedStatus,
                request: SetAutoDispatchEnabledRequest(
                    enabled: !reviewedStatus.enabled
                )
            )
        } catch {
            self.error = error.localizedDescription
        }
    }

    // MARK: - Computed

    var isEnabled: Bool? { status?.enabled }
    var currentState: String? { status?.state }

    var parsedState: AutoDispatchState? {
        guard let stateStr = status?.state else { return nil }
        return AutoDispatchState(rawValue: stateStr)
    }
}
