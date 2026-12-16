import Foundation

// MARK: - Demo SignalR Service

/// Simulates real-time printer updates without a WebSocket connection.
/// Uses Task.sleep timers to emit progress updates every few seconds.
final class DemoSignalRService: SignalRServiceProtocol, @unchecked Sendable {
    private let coordinator = SignalRHubCoordinator(label: "com.printfarmer.demo.signalr.hubs")
    private let connectionStateHub: SignalRConnectionStateHub
    private let printerUpdateHub: SignalREventHub<PrinterStatusUpdate>
    private let jobQueueUpdateHub: SignalREventHub<JobQueueUpdate>
    private let attentionChangedHub: SignalREventHub<AttentionChangedEvent>
    private let taskInvalidationHub: SignalREventHub<ShiftTaskInvalidation>
    private let filamentCoverageChangedHub: SignalREventHub<FilamentCoverageChangedEvent>
    private let queueEventHub: SignalREventHub<QueueEvent>
    private let camerasUpdatedHub: SignalREventHub<CamerasUpdatedEvent>
    private let simulatesProgress: Bool
    private var simulationTask: Task<Void, Never>?

    init(simulatesProgress: Bool = true) {
        self.connectionStateHub = SignalRConnectionStateHub(coordinator: coordinator)
        self.printerUpdateHub = SignalREventHub<PrinterStatusUpdate>(coordinator: coordinator)
        self.jobQueueUpdateHub = SignalREventHub<JobQueueUpdate>(coordinator: coordinator)
        self.attentionChangedHub = SignalREventHub<AttentionChangedEvent>(coordinator: coordinator)
        self.taskInvalidationHub = SignalREventHub<ShiftTaskInvalidation>(coordinator: coordinator)
        self.filamentCoverageChangedHub = SignalREventHub<FilamentCoverageChangedEvent>(coordinator: coordinator)
        self.queueEventHub = SignalREventHub<QueueEvent>(coordinator: coordinator)
        self.camerasUpdatedHub = SignalREventHub<CamerasUpdatedEvent>(coordinator: coordinator)
        self.simulatesProgress = simulatesProgress
    }

    var connectionState: SignalRConnectionState { connectionStateHub.snapshot() }

    func connect() async throws {
        startDemoSession { _ in
            try? await Task.sleep(nanoseconds: 5_000_000_000)
            return !Task.isCancelled
        }
    }

    func disconnect() async {
        simulationTask?.cancel()
        simulationTask = nil
        connectionStateHub.setStateSync(.disconnected)
    }

    @discardableResult
    func onConnectionStateChanged(
        _ handler: @escaping @Sendable (SignalRConnectionState) -> Void
    ) -> (initial: SignalRConnectionState, subscription: SignalRSubscription) {
        connectionStateHub.subscribe(handler)
    }

    @discardableResult
    func onPrinterUpdated(_ handler: @escaping @Sendable (PrinterStatusUpdate) -> Void) -> SignalRSubscription {
        printerUpdateHub.subscribe(handler)
    }

    @discardableResult
    func onJobQueueUpdated(_ handler: @escaping @Sendable (JobQueueUpdate) -> Void) -> SignalRSubscription {
        jobQueueUpdateHub.subscribe(handler)
    }

    @discardableResult
    func onQueueEvent(_ handler: @escaping @Sendable (QueueEvent) -> Void) -> SignalRSubscription {
        queueEventHub.subscribe(handler)
    }

    @discardableResult
    func onCamerasUpdated(_ handler: @escaping @Sendable (CamerasUpdatedEvent) -> Void) -> SignalRSubscription {
        camerasUpdatedHub.subscribe(handler)
    }

    @discardableResult
    func onAttentionChanged(_ handler: @escaping @Sendable (AttentionChangedEvent) -> Void) -> SignalRSubscription {
        attentionChangedHub.subscribe(handler)
    }

    @discardableResult
    func onFilamentCoverageChanged(
        _ handler: @escaping @Sendable (FilamentCoverageChangedEvent) -> Void
    ) -> SignalRSubscription {
        filamentCoverageChangedHub.subscribe(handler)
    }

    @discardableResult
    func onTaskInvalidated(
        _ handler: @escaping @Sendable (ShiftTaskInvalidation) -> Void
    ) -> SignalRSubscription {
        taskInvalidationHub.subscribe(handler)
    }

    func onFallbackGroupsUpdated(_ handler: @escaping @Sendable (FallbackGroupsUpdatedEvent) -> Void) {
        // Demo mode never emits fallback-group invalidations; retain a no-op
        // to satisfy the SignalRServiceProtocol requirement added for #711.
        _ = handler
    }

    // MARK: - Simulation

    #if DEBUG
    func connectForTesting(ticks: Int) async {
        startDemoSession { $0 <= ticks }
        await simulationTask?.value
        // Drain queued hub deliveries before the test inspects its subscribers.
        coordinator.sync {}
    }
    #endif

    private func startDemoSession(waitForTick: @escaping @Sendable (Int) async -> Bool) {
        connectionStateHub.setStateSync(.connected)
        guard simulatesProgress else { return }
        simulationTask?.cancel()

        let printerHub = self.printerUpdateHub
        let jobQueueHub = self.jobQueueUpdateHub

        simulationTask = Task.detached { [weak self] in
            var printerProgress: [UUID: Double] = [
                DemoData.prusaMK4_1_ID: 67.3,
                DemoData.bambuX1C_ID: 23.1,
            ]
            var printerStates: [UUID: String] = [
                DemoData.prusaMK4_1_ID: "printing",
                DemoData.bambuX1C_ID: "printing",
            ]

            let printerConfigs: [UUID: (jobName: String, hotend: Double, bed: Double)] = [
                DemoData.prusaMK4_1_ID: ("phone_case_v3.gcode", 215.0, 60.0),
                DemoData.bambuX1C_ID: ("gear_housing_x4.gcode", 250.0, 80.0),
            ]

            var tick = 0
            while !Task.isCancelled, await waitForTick(tick + 1) {
                guard self != nil, !Task.isCancelled else { return }
                tick += 1

                for id in [DemoData.prusaMK4_1_ID, DemoData.bambuX1C_ID] {
                    guard printerStates[id] == "printing", var progress = printerProgress[id] else { continue }

                    progress = min(progress + Double.random(in: 0.3...0.7), 100.0)
                    printerProgress[id] = progress

                    if progress >= 100.0 {
                        printerStates[id] = "idle"
                        printerProgress[id] = nil
                    }

                    let config = printerConfigs[id]!
                    let state = printerStates[id] ?? "idle"
                    let tempVariation = Double.random(in: -0.5...0.5)
                    let isPrinting = state == "printing"

                    let update = PrinterStatusUpdate(
                        id: id, isOnline: true, state: state,
                        progress: printerProgress[id],
                        jobName: isPrinting ? config.jobName : nil,
                        fileName: nil, thumbnailUrl: nil, cameraStreamUrl: nil,
                        x: nil, y: nil, z: nil,
                        hotendTemp: isPrinting ? config.hotend + tempVariation : 25.0,
                        bedTemp: isPrinting ? config.bed + tempVariation * 0.3 : 23.0,
                        hotendTarget: isPrinting ? config.hotend : 0.0,
                        bedTarget: isPrinting ? config.bed : 0.0,
                        homedAxes: "xyz", spoolInfo: nil, mmuStatus: nil)
                    printerHub.deliver(update)
                }

                if tick % 6 == 0 {
                    let queueUpdate = JobQueueUpdate(
                        printerId: DemoData.prusaMK4_1_ID,
                        jobs: [
                            JobQueueUpdateEntry(
                                id: DemoData.job1ID, name: "phone_case_v3.gcode",
                                status: .printing, priority: .normal, queuedAt: Date().addingTimeInterval(-86400),
                                actualStartTime: Date().addingTimeInterval(-7200), actualEndTime: nil),
                        ])
                    jobQueueHub.deliver(queueUpdate)
                }
            }
        }
    }
}
