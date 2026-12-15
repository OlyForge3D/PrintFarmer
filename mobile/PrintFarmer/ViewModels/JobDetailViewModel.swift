import Foundation
import SwiftUI

@MainActor @Observable
final class JobDetailViewModel {
    var job: PrintJob?
    var isLoading = false
    var errorMessage: String?
    var isPerformingAction = false
    var actionError: String?
    var actionNotice: String?
    var showCancelConfirmation = false
    var isViewActive = true

    let jobId: UUID
    private var jobService: (any JobServiceProtocol)?
    @ObservationIgnored private var loadGeneration = 0

    init(jobId: UUID) {
        self.jobId = jobId
    }

    func configure(jobService: any JobServiceProtocol) {
        self.jobService = jobService
    }

    func loadJob() async {
        guard let jobService, isViewActive else { return }
        loadGeneration &+= 1
        let generation = loadGeneration
        isLoading = true
        errorMessage = nil
        defer {
            if generation == loadGeneration { isLoading = false }
        }

        do {
            let result = try await jobService.get(id: jobId)
            guard isViewActive, generation == loadGeneration, !Task.isCancelled else { return }
            job = result
        } catch {
            guard isViewActive, generation == loadGeneration, !Task.isCancelled else { return }
            job = nil
            errorMessage = error.localizedDescription
        }
    }

    // MARK: - Actions

    func dispatchJob() async {
        guard isViewActive, !isLoading, !isPerformingAction else { return }
        guard let jobService,
              let reviewedRowVersion = job?.rowVersion,
              !reviewedRowVersion.isEmpty else {
            actionError = "Refresh and review this job before confirming the action."
            return
        }
        isPerformingAction = true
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

        isPerformingAction = false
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
        await performAction {
            try await $0.abort(
                id: self.jobId,
                reviewedRowVersion: $1
            )
        }
        #if os(iOS)
        UINotificationFeedbackGenerator().notificationOccurred(.warning)
        #endif
    }

    func pauseJob() async {
        await performAction {
            try await $0.pause(
                id: self.jobId,
                reviewedRowVersion: $1
            )
        }
    }

    func resumeJob() async {
        await performAction {
            try await $0.resume(
                id: self.jobId,
                reviewedRowVersion: $1
            )
        }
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

    /// Whether the job detail action section has any control to render.
    var hasAnyAction: Bool {
        canDispatch || canPause || canResume || canAbort || canCancel
    }

    var isActive: Bool {
        guard let status = job?.status else { return false }
        return [.printing, .starting, .paused, .assigned].contains(status)
    }

    // MARK: - Private

    private func performAction(
        _ action: @escaping (any JobServiceProtocol, String) async throws -> Void
    ) async {
        guard isViewActive, !isLoading, !isPerformingAction else { return }
        guard let jobService,
              let reviewedRowVersion = job?.rowVersion,
              !reviewedRowVersion.isEmpty else {
            actionError = "Refresh and review this job before confirming the action."
            return
        }
        isPerformingAction = true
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
        isPerformingAction = false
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
