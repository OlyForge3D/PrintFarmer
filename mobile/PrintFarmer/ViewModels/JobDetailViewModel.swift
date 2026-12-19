import Foundation
import SwiftUI

/// Print-control arrangement on Job Detail. Each case renders Abort at most once.
enum JobPrintControlLayout: Equatable {
    case none
    case pauseAndAbort
    case resumeAndAbort
    case pauseOnly
    case resumeOnly
    case abortOnly
}

@MainActor @Observable
final class JobDetailViewModel {
    var job: PrintJob?
    var isLoading = false
    var errorMessage: String?
    private(set) var printControls = PrintControlState<JobPrintControlKind>()
    private var isPerformingQueueAction = false
    var isPerformingAction: Bool { isPerformingQueueAction || !printControls.pendingKinds.isEmpty }
    var actionError: String?
    var actionNotice: String?
    var showCancelConfirmation = false
    var isViewActive = true {
        didSet {
            if !isViewActive { invalidatePrintControls() }
        }
    }

    let jobId: UUID
    private var jobService: (any JobServiceProtocol)?
    private var sessionGeneration = 0
    private var loadGeneration = 0

    init(jobId: UUID) {
        self.jobId = jobId
    }

    func configure(jobService: any JobServiceProtocol) {
        if let previous = self.jobService, (previous as AnyObject) !== (jobService as AnyObject) {
            invalidatePrintControls()
            job = nil
            showCancelConfirmation = false
        }
        self.jobService = jobService
    }

    private func invalidatePrintControls() {
        sessionGeneration += 1
        loadGeneration += 1
        isLoading = false
        printControls = PrintControlState()
    }

    func loadJob() async {
        guard let jobService, isViewActive else { return }
        // Concurrent commands can finish and start refreshes in either order.
        loadGeneration += 1
        let generation = loadGeneration
        isLoading = true
        errorMessage = nil

        do {
            let result = try await jobService.get(id: jobId)
            guard generation == loadGeneration else { return }
            job = result
        } catch {
            guard generation == loadGeneration else { return }
            errorMessage = error.localizedDescription
        }

        isLoading = false
    }

    // MARK: - Actions

    func dispatchJob() async {
        guard isViewActive else { return }
        guard let jobService,
              let reviewedRowVersion = job?.rowVersion,
              !reviewedRowVersion.isEmpty else {
            actionError = "Refresh and review this job before confirming the action."
            return
        }
        isPerformingQueueAction = true
        actionError = nil
        actionNotice = nil

        do {
            let result = try await jobService.dispatch(
                id: jobId,
                reviewedRowVersion: reviewedRowVersion
            )
            switch result {
            case .accepted:
                await loadJob()
            case .reconciliation(let response):
                await loadJob()
                actionNotice =
                    response.dispatchResult?.errorDetail
                    ?? "The dispatch outcome is being reconciled. Do not dispatch again."
            case .rejected(let response):
                await loadJob()
                actionError =
                    response.dispatchResult?.errorDetail
                    ?? "The printer rejected the dispatch."
            }
        } catch {
            if isStaleRevision(error) {
                await loadJob()
                actionError =
                    "This job changed after you reviewed it. Review the refreshed details and confirm again."
            } else {
                actionError = error.localizedDescription
            }
        }

        isPerformingQueueAction = false
    }

    func cancelJob() async {
        await performAction {
            try await $0.cancel(
                id: self.jobId,
                reviewedRowVersion: $1
            )
        }
        #if os(iOS)
        UINotificationFeedbackGenerator().notificationOccurred(.warning)
        #endif
    }

    func abortJob() async {
        await performPrintControl(.abort(jobId)) { try await $0.abort(id: jobId) }
        #if os(iOS)
        UINotificationFeedbackGenerator().notificationOccurred(.warning)
        #endif
    }

    func pauseJob() async {
        await performPrintControl(.pause) { try await $0.pause(id: jobId) }
    }

    func resumeJob() async {
        await performPrintControl(.resume) { try await $0.resume(id: jobId) }
    }

    // MARK: - Computed

    var canDispatch: Bool {
        job?.status == .queued
    }

    var canCancel: Bool {
        guard let status = job?.status else { return false }
        return [.queued, .assigned].contains(status)
    }

    var canAbort: Bool {
        guard let status = job?.status else { return false }
        return [.printing, .starting, .paused].contains(status)
    }

    var canPause: Bool {
        job?.status == .printing
    }

    var canResume: Bool {
        job?.status == .paused
    }

    /// The single arrangement of print controls the action section renders.
    /// Deriving every row from one value keeps Abort from appearing in both
    /// a paired row and a standalone fallback (issue #4138).
    var printControlLayout: JobPrintControlLayout {
        switch (canPause, canResume, canAbort) {
        case (true, _, true): return .pauseAndAbort
        case (_, true, true): return .resumeAndAbort
        case (true, _, false): return .pauseOnly
        case (_, true, false): return .resumeOnly
        case (false, false, true): return .abortOnly
        case (false, false, false): return .none
        }
    }

    /// Whether the job detail action section has any control to render.
    var hasAnyAction: Bool {
        canDispatch || canPause || canResume || canAbort || canCancel
    }

    var isActive: Bool {
        guard let status = job?.status else { return false }
        return [.printing, .starting, .paused, .assigned].contains(status)
    }

    // MARK: - Private

    private func performPrintControl(
        _ kind: JobPrintControlKind,
        _ action: (any JobServiceProtocol) async throws -> CommandResult
    ) async {
        guard isViewActive, let jobService, let job, job.id == jobId,
              printControls.begin(kind) else { return }
        let generation = sessionGeneration
        let result: Result<CommandResult, Error>
        do {
            result = .success(try await action(jobService))
        } catch {
            result = .failure(error)
        }
        guard generation == sessionGeneration else { return }
        let feedback = PrintControlFeedback(kind, result: result)
        printControls.record(feedback)
        printControls.finish(kind)
        if feedback.accepted { await loadJob() }
    }

    private func performAction(
        _ action: @escaping (any JobServiceProtocol, String) async throws -> Void
    ) async {
        guard isViewActive else { return }
        guard let jobService,
              let reviewedRowVersion = job?.rowVersion,
              !reviewedRowVersion.isEmpty else {
            actionError = "Refresh and review this job before confirming the action."
            return
        }
        isPerformingQueueAction = true
        actionError = nil

        do {
            try await action(jobService, reviewedRowVersion)
            guard isViewActive else { return }
            await loadJob()
        } catch {
            guard isViewActive else { return }
            if isStaleRevision(error) {
                await loadJob()
                actionError =
                    "This job changed after you reviewed it. Review the refreshed details and confirm again."
            } else {
                actionError = error.localizedDescription
            }
        }

        guard isViewActive else { return }
        isPerformingQueueAction = false
    }

    private func isStaleRevision(_ error: Error) -> Bool {
        guard let networkError = error as? NetworkError else { return false }
        switch networkError {
        case .preconditionFailed, .preconditionRequired:
            return true
        case .clientError(let code, _):
            return code == 412 || code == 428
        default:
            return false
        }
    }
}
