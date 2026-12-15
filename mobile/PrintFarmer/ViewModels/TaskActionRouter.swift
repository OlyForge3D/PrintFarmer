import Foundation
import Observation

/// Injected side-effect seam for `TaskActionRouter`. Production wires these to
/// the shared `AppRouter`, `ServiceContainer`, and the checklist view model;
/// tests inject controlled closures with explicit barriers so ordering,
/// authority, and refresh counts are deterministic (no sleeps / polling).
///
/// All members are invoked from the `@MainActor`-isolated router.
struct TaskActionRoutingEnvironment {
    /// Waits for an outgoing task-action presentation to dismiss before the
    /// router applies its replacement destination.
    var awaitPresentationDismissal: @MainActor () async -> Void
    /// Applies the guided-swap destination (tab + navigation path) via the
    /// shared router.
    var navigateToSwap: @MainActor (_ printerID: UUID) -> Void
    /// A monotonic token identifying the current server/authority. A change
    /// mid-handoff (server switch / teardown) aborts destination application.
    var authoritySnapshot: @MainActor () -> Int

    init(
        awaitPresentationDismissal: @escaping @MainActor () async -> Void,
        navigateToSwap: @escaping @MainActor (_ printerID: UUID) -> Void,
        authoritySnapshot: @escaping @MainActor () -> Int
    ) {
        self.awaitPresentationDismissal = awaitPresentationDismissal
        self.navigateToSwap = navigateToSwap
        self.authoritySnapshot = authoritySnapshot
    }
}

/// Coordinates the typed handoff from an actionable #782 checklist row to the
/// guided-swap (#710) and maintenance flows (#788).
///
/// Guarantees:
/// * **No title parsing** — destinations come only from `TaskActionRouteResolver`.
/// * **Dismiss-before-destination** — an outgoing task-action presentation is
///   dismissed before its replacement destination is applied (#726).
/// * **Idempotent, newest-wins** — a monotonic generation supersedes any
///   in-flight handoff, so repeated taps or a newer action present exactly one
///   destination.
/// * **Server-switch safe** — an authority change mid-handoff aborts
///   application, so an old-server destination is never applied to a new server.
/// * **Zero domain mutations** — the router only presents destinations.
/// * **Fail-safe on the row** — any resolution or dependency failure surfaces a
///   task-scoped, retryable error without navigating.
@MainActor
@Observable
final class TaskActionRouter {
    struct MaintenancePresentation: Identifiable, Equatable {
        let taskID: String
        let printerID: UUID
        let alertID: UUID?
        let componentID: String?
        let toolheadID: String?
        var id: String { taskID }
    }

    struct RowError: Identifiable, Equatable {
        let id: UUID
        let taskID: String
        let error: TaskActionRouteError
        var message: String { error.message }
    }

    /// The active maintenance handoff sheet, if any.
    private(set) var maintenancePresentation: MaintenancePresentation?
    /// Per-task retryable routing errors keyed by task id.
    private(set) var rowErrors: [String: RowError] = [:]
    /// The task whose handoff is currently in-flight (drives the row spinner
    /// and blocks duplicate concurrent taps of the same row).
    private(set) var routingTaskID: String?

    @ObservationIgnored private var environment: TaskActionRoutingEnvironment?
    @ObservationIgnored private var generation: UInt64 = 0

    func configure(environment: TaskActionRoutingEnvironment) {
        self.environment = environment
    }

    func rowError(for taskID: String) -> RowError? {
        rowErrors[taskID]
    }

    func isRouting(taskID: String) -> Bool {
        routingTaskID == taskID
    }

    /// Resolves the task to a typed destination and performs the coordinated,
    /// sheet-safe handoff. Safe to call repeatedly for the same row: the
    /// generation guard collapses concurrent/duplicate activations to a single
    /// destination.
    func activate(task: ShiftTask, capabilities: TaskActionCapabilities) async {
        guard let environment else { return }

        rowErrors.removeValue(forKey: task.id)

        let destination: TaskActionDestination
        switch TaskActionRouteResolver.destination(for: task, capabilities: capabilities) {
        case .success(let resolved):
            destination = resolved
        case .failure(let error):
            setRowError(taskID: task.id, error: error)
            return
        }

        // Advance authority: newest activation wins. Any in-flight handoff
        // (older generation) is superseded and aborts at the guards below.
        generation &+= 1
        let gen = generation
        let authority = environment.authoritySnapshot()
        routingTaskID = task.id

        // A superseded destination must never linger behind the newest one.
        maintenancePresentation = nil

        // Allow SwiftUI to observe the cleared task-action presentation before
        // applying its replacement destination (#726).
        await environment.awaitPresentationDismissal()
        guard isCurrent(gen: gen, authority: authority, environment: environment) else { return }

        switch destination {
        case .filamentSwap(let printerID):
            environment.navigateToSwap(printerID)
            finishRouting(gen: gen)

        case .maintenance(let printerID, let alertID, let componentID, let toolheadID):
            maintenancePresentation = MaintenancePresentation(
                taskID: task.id,
                printerID: printerID,
                alertID: alertID,
                componentID: componentID,
                toolheadID: toolheadID
            )
            finishRouting(gen: gen)
        }
    }

    func maintenanceSheetDismissed() {
        maintenancePresentation = nil
        routingTaskID = nil
    }

    func dismissRowError(taskID: String) {
        rowErrors.removeValue(forKey: taskID)
    }

    /// Server switch / teardown: invalidate any in-flight handoff so a stale
    /// destination cannot be applied to a new server, and clear presentations.
    func invalidate() {
        generation &+= 1
        maintenancePresentation = nil
        routingTaskID = nil
    }

    // MARK: - Guards

    private func isCurrent(
        gen: UInt64,
        authority: Int,
        environment: TaskActionRoutingEnvironment
    ) -> Bool {
        gen == generation && authority == environment.authoritySnapshot()
    }

    private func finishRouting(gen: UInt64) {
        guard gen == generation else { return }
        routingTaskID = nil
    }

    private func setRowError(taskID: String, error: TaskActionRouteError) {
        rowErrors[taskID] = RowError(id: UUID(), taskID: taskID, error: error)
        if routingTaskID == taskID {
            routingTaskID = nil
        }
    }
}
