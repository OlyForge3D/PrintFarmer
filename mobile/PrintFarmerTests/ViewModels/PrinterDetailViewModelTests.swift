import XCTest
@testable import PrintFarmer

@MainActor
final class PrinterSensorLiveStateTests: XCTestCase {
    private struct Configuration: Decodable {
        let username: String
        let password: String
        let apiURL: URL
        let controlURL: URL
    }

    private struct LoginResponse: Decodable {
        let token: String
    }

    private struct UpdateResponse: Decodable {
        let updated: Bool
    }

    private var signalR: SignalRService?
    private var viewModel: PrinterDetailViewModel?
    private var stateObservers: [PrinterStateObserver] = []
    private var evidence: [String] = []

    override func tearDown() async throws {
        viewModel?.isViewActive = false
        await signalR?.disconnect()
        if !evidence.isEmpty {
            let attachment = XCTAttachment(string: evidence.joined(separator: "\n"))
            attachment.name = "Production app sensor-state delivery trace"
            attachment.lifetime = .keepAlways
            add(attachment)
        }
        stateObservers.removeAll()
        viewModel = nil
        signalR = nil
        try await super.tearDown()
    }

    func testProductionPrinterStateReceivesHumidityAndAvailabilityAcrossSignalRReconnect() async throws {
        let configurationURL = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("build/sensor-e2e-3419-config.json")
        guard FileManager.default.fileExists(atPath: configurationURL.path) else {
            throw XCTSkip("Run this integration test through scripts/run-live-sensor-e2e.py.")
        }
        let configuration = try JSONDecoder().decode(
            Configuration.self,
            from: Data(contentsOf: configurationURL)
        )
        let token = try await authenticate(configuration)
        let apiClient = APIClient(
            baseURL: configuration.apiURL,
            authenticated: AuthenticatedIdentity(accessToken: token, serverID: UUID())
        )
        let printerService = PrinterService(apiClient: apiClient)
        let printers = try await printerService.list()
        let printer = try XCTUnwrap(printers.first { $0.name == "Moonraker Sensor E2E" })

        let model = PrinterDetailViewModel(printerId: printer.id)
        viewModel = model
        model.configure(printerService: printerService)
        model.setSnapshotPollingAllowed(false)

        let hub = SignalRService(
            serverURL: configuration.apiURL,
            tokenProvider: { token }
        )
        signalR = hub
        model.configureSignalR(hub)
        try await hub.connect()
        await hub.replacePrinterSubscriptions([printer.id])
        await model.loadPrinter()

        let initialPrinter = try XCTUnwrap(model.printer)
        XCTAssertEqual(try XCTUnwrap(humidity(in: initialPrinter)), 42.0, accuracy: 0.001)
        XCTAssertTrue(sensor(in: initialPrinter)?.available == true)
        XCTAssertEqual(hub.connectionState, .connected)
        record("baseline", printer: initialPrinter, connection: hub.connectionState)

        try await setScenario("shutdown", configuration: configuration)
        try await waitForPrinterState("Moonraker shutdown retains unavailable sensor state") {
            $0.isOnline && self.sensor(in: $0)?.available == false
        }
        let shutdownPrinter = try XCTUnwrap(model.printer)
        XCTAssertEqual(hub.connectionState, .connected)
        record("Klippy shutdown; Moonraker reachable", printer: shutdownPrinter, connection: hub.connectionState)

        try await setHumidity(53.1, configuration: configuration)
        try await waitForPrinterState("Live humidity update reaches retained app state") {
            self.hasHumidity(53.1, in: $0) && $0.isOnline && self.sensor(in: $0)?.available == false
        }
        let liveHumidityPrinter = try XCTUnwrap(model.printer)
        record("sensor-only humidity update", printer: liveHumidityPrinter, connection: hub.connectionState)

        _ = try await postControl("/stop-api", payload: [:], configuration: configuration)
        try await waitForConnectionState(.reconnecting, on: hub)
        let disconnectedPrinter = try XCTUnwrap(model.printer)
        XCTAssertTrue(disconnectedPrinter.isOnline)
        XCTAssertEqual(sensor(in: disconnectedPrinter)?.available, false)
        XCTAssertTrue(hasHumidity(53.1, in: disconnectedPrinter))
        record("API transport disconnected", printer: disconnectedPrinter, connection: hub.connectionState)

        try await setHumidity(67.4, configuration: configuration)
        let retainedWhileDisconnected = try XCTUnwrap(model.printer)
        XCTAssertTrue(hasHumidity(53.1, in: retainedWhileDisconnected))
        XCTAssertFalse(hasHumidity(67.4, in: retainedWhileDisconnected))
        record("emulator mutated while API is stopped", printer: retainedWhileDisconnected, connection: hub.connectionState)

        _ = try await postControl("/start-api", payload: [:], configuration: configuration)
        try await waitForConnectionState(.connected, on: hub)
        try await waitForPrinterState("Reconnect recovery publishes fresh humidity while sensor remains unavailable") {
            self.hasHumidity(67.4, in: $0) && $0.isOnline && self.sensor(in: $0)?.available == false
        }
        let recoveredPrinter = try XCTUnwrap(model.printer)
        record("SignalR reconnect recovery", printer: recoveredPrinter, connection: hub.connectionState)

        try await setScenario("ready", configuration: configuration)
        try await waitForPrinterState("Ready restoration marks retained sensor available") {
            self.hasHumidity(42.0, in: $0) && $0.isOnline && self.sensor(in: $0)?.available == true
        }
        let readyPrinter = try XCTUnwrap(model.printer)
        XCTAssertEqual(hub.connectionState, .connected)
        record("Klippy ready restoration", printer: readyPrinter, connection: hub.connectionState)
    }

    private func authenticate(_ configuration: Configuration) async throws -> String {
        var request = URLRequest(url: configuration.apiURL.appending(path: "/api/auth/login"))
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try JSONSerialization.data(withJSONObject: [
            "usernameOrEmail": configuration.username,
            "password": configuration.password,
        ])
        let (data, response) = try await URLSession.shared.data(for: request)
        guard let httpResponse = response as? HTTPURLResponse,
              (200..<300).contains(httpResponse.statusCode) else {
            throw NSError(
                domain: "PrinterSensorLiveStateTests",
                code: 1,
                userInfo: [NSLocalizedDescriptionKey: "The isolated API login failed."]
            )
        }
        return try JSONDecoder().decode(LoginResponse.self, from: data).token
    }

    private func postControl(
        _ path: String,
        payload: [String: Any],
        configuration: Configuration
    ) async throws -> Data {
        var request = URLRequest(url: configuration.controlURL.appending(path: path))
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try JSONSerialization.data(withJSONObject: payload)
        let (data, response) = try await URLSession.shared.data(for: request)
        guard let httpResponse = response as? HTTPURLResponse,
              (200..<300).contains(httpResponse.statusCode) else {
            throw NSError(
                domain: "PrinterSensorLiveStateTests",
                code: 2,
                userInfo: [NSLocalizedDescriptionKey: "The isolated E2E control request \(path) failed."]
            )
        }
        return data
    }

    private func setHumidity(_ value: Double, configuration: Configuration) async throws {
        let data = try await postControl(
            "/moonraker-sensor",
            payload: [
                "objectName": "temperature_sensor endstop",
                "fields": ["humidity": value],
            ],
            configuration: configuration
        )
        XCTAssertTrue(try JSONDecoder().decode(UpdateResponse.self, from: data).updated)
    }

    private func setScenario(_ scenario: String, configuration: Configuration) async throws {
        let data = try await postControl(
            "/moonraker-scenario",
            payload: ["scenario": scenario],
            configuration: configuration
        )
        XCTAssertTrue(try JSONDecoder().decode(UpdateResponse.self, from: data).updated)
    }

    private func waitForConnectionState(
        _ expected: SignalRConnectionState,
        on service: SignalRService
    ) async throws {
        let stateExpectation = expectation(description: "SignalR reaches \(expected)")
        let registration = service.onConnectionStateChanged { state in
            if state == expected {
                stateExpectation.fulfill()
            }
        }
        defer { registration.subscription.cancel() }
        if registration.initial == expected {
            stateExpectation.fulfill()
        }
        await fulfillment(of: [stateExpectation], timeout: 60)
        guard service.connectionState == expected else {
            throw NSError(
                domain: "PrinterSensorLiveStateTests",
                code: 3,
                userInfo: [NSLocalizedDescriptionKey: "SignalR did not reach \(expected)."]
            )
        }
    }

    private func waitForPrinterState(
        _ description: String,
        until condition: @escaping @MainActor @Sendable (Printer) -> Bool
    ) async throws {
        guard let viewModel else {
            throw NSError(
                domain: "PrinterSensorLiveStateTests",
                code: 4,
                userInfo: [NSLocalizedDescriptionKey: "The production printer detail model is unavailable."]
            )
        }
        if let printer = viewModel.printer, condition(printer) {
            return
        }
        let stateExpectation = expectation(description: description)
        let observer = PrinterStateObserver(
            viewModel: viewModel,
            condition: condition,
            expectation: stateExpectation
        )
        stateObservers.append(observer)
        observer.start()
        await fulfillment(of: [stateExpectation], timeout: 60)
        stateObservers.removeAll { $0 === observer }
        guard let printer = viewModel.printer, condition(printer) else {
            throw NSError(
                domain: "PrinterSensorLiveStateTests",
                code: 5,
                userInfo: [NSLocalizedDescriptionKey: "Timed out waiting for retained app state: \(description)."]
            )
        }
    }

    private func sensor(in printer: Printer) -> PrinterSensor? {
        printer.sensors.first { $0.id == "temperature_sensor endstop" }
    }

    private func humidity(in printer: Printer) -> Double? {
        sensor(in: printer)?.reading(.humidity)?.value.number
    }

    private func hasHumidity(_ expected: Double, in printer: Printer) -> Bool {
        humidity(in: printer).map { abs($0 - expected) < 0.001 } == true
    }

    private func record(
        _ label: String,
        printer: Printer,
        connection: SignalRConnectionState
    ) {
        let available = sensor(in: printer).map { String($0.available) } ?? "missing"
        let humidityValue = humidity(in: printer).map { String($0) } ?? "missing"
        evidence.append(
            "\(label): signalR=\(connection), printer.isOnline=\(printer.isOnline), " +
                "sensor.available=\(available), humidity=\(humidityValue)"
        )
    }
}

@MainActor
private final class PrinterStateObserver {
    private let viewModel: PrinterDetailViewModel
    private let condition: @MainActor @Sendable (Printer) -> Bool
    private let expectation: XCTestExpectation

    init(
        viewModel: PrinterDetailViewModel,
        condition: @escaping @MainActor @Sendable (Printer) -> Bool,
        expectation: XCTestExpectation
    ) {
        self.viewModel = viewModel
        self.condition = condition
        self.expectation = expectation
    }

    func start() {
        observe()
    }

    private func observe() {
        withObservationTracking {
            _ = viewModel.printer.map(condition)
        } onChange: { [weak self] in
            Task { @MainActor [weak self] in
                guard let self else { return }
                if let printer = self.viewModel.printer, self.condition(printer) {
                    self.expectation.fulfill()
                } else {
                    self.observe()
                }
            }
        }
    }
}

/// Tests for PrinterDetailViewModel: commands, confirmations,
/// state computation, and error handling.
/// Uses MockPrinterService via configure() DI pattern.
@MainActor
final class PrinterDetailViewModelTests: XCTestCase {

    private var mockService: MockPrinterService!
    private var viewModel: PrinterDetailViewModel!

    override func setUp() async throws {
        try await super.setUp()
        mockService = MockPrinterService()
        viewModel = PrinterDetailViewModel(printerId: TestData.testUUID)
        viewModel.configure(printerService: mockService)
    }

    override func tearDown() async throws {
        viewModel?.stopSnapshotPolling()
        mockService = nil
        viewModel = nil
        try await super.tearDown()
    }

    // MARK: - Load Printer Detail

    func testNativeWebURLSurvivesCanonicalDetailLoadThroughPrinterService() async throws {
        let api = MockAPIClient()
        let service = PrinterService(apiClient: api.apiClient)
        viewModel.configure(printerService: service)
        let address = "https://printer.local:8443/mainsail"
        var json = try XCTUnwrap(
            JSONSerialization.jsonObject(with: Data(TestJSON.printerMinimal.utf8)) as? [String: Any]
        )
        json["frontendUrl"] = address
        json["isOnline"] = false
        let payload = try JSONSerialization.data(withJSONObject: json)
        let detailPath = "/api/printers/\(TestData.testUUID)"
        api.requestHandler = { request in
            let canonical = request.url?.path == detailPath
            return (TestData.httpResponse(url: request.url, statusCode: canonical ? 200 : 404),
                    canonical ? payload : Data())
        }

        for cached in [false, true] {
            if cached { viewModel.seedCachedPrinter(try printerWithFrontendURL(address)) }
            await viewModel.loadPrinter()
            XCTAssertNil(viewModel.errorMessage)
            XCTAssertFalse(viewModel.isShowingCachedPrinter)
            XCTAssertEqual(viewModel.nativeWebURL?.absoluteString, address,
                           "Both direct navigation and replacement of a list seed must retain the native URL")
        }
        let requests = api.capturedRequests.filter { $0.url?.path == detailPath }
        XCTAssertEqual(requests.count, 2)
        XCTAssertTrue(requests.allSatisfy { $0.httpMethod == "GET" })

        json.removeValue(forKey: "frontendUrl")
        api.stubResponse(json: String(decoding: try JSONSerialization.data(withJSONObject: json), as: UTF8.self))
        await viewModel.loadPrinter()
        XCTAssertNil(viewModel.nativeWebURL, "A missing canonical URL must hide the link, not keep a stale list URL")
    }

    func testNativeWebURLUsesPrinterFrontendWithoutReplacingItsPortOrPath() throws {
        for address in [
            "http://192.168.1.100",
            "https://printer.local:8443/mainsail/?printer=one",
            "http://[fd00::1234]:8080/fluidd/"
        ] {
            viewModel.printer = try printerWithFrontendURL(address)
            XCTAssertEqual(viewModel.nativeWebURL?.absoluteString, address)
            XCTAssertNotEqual(viewModel.nativeWebURL?.port, 7125, "Never substitute the Moonraker API endpoint")
        }
    }

    func testNativeWebURLHidesMissingInvalidAndCredentialBearingAddresses() throws {
        XCTAssertNil(viewModel.nativeWebURL, "No link before the printer loads")
        for address: String? in [
            nil, "", " ", "/printers/123", "printer.local",
            "javascript:alert(1)", "file:///etc/hosts", "ftp://printer.local",
            "https://", "http://user:password@printer.local", "http://user@printer.local"
        ] {
            viewModel.printer = try printerWithFrontendURL(address)
            XCTAssertNil(viewModel.nativeWebURL, String(describing: address))
        }
    }

    private func printerWithFrontendURL(_ address: String?) throws -> Printer {
        var json = try XCTUnwrap(
            JSONSerialization.jsonObject(with: Data(TestJSON.printer.utf8)) as? [String: Any]
        )
        if let address {
            json["frontendUrl"] = address
        } else {
            json.removeValue(forKey: "frontendUrl")
        }
        return try TestData.decoder.decode(Printer.self, from: JSONSerialization.data(withJSONObject: json))
    }

    func testEveryDetailPageTransitionStopsAndRestartsStatusCameraPolling() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        printer.isOnline = true
        mockService.printerToReturn = printer
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: nil, snapshotUrl: nil, accessMode: .snapshotOnly,
            streamFormat: .unknown, snapshotStrategy: .snapmakerU1MonitorJpeg
        )
        await viewModel.loadPrinter()
        for destination in [PrinterDetailPanel.control, .filament, .queue] {
            viewModel.setSnapshotPollingAllowed(PrinterDetailCameraLifecycleMapping.isForeground(
                scenePhase: .active, selectedPanel: destination
            ))
            XCTAssertFalse(viewModel.isSnapshotPollingActive, "\(destination) must stop the camera")
            viewModel.setSnapshotPollingAllowed(PrinterDetailCameraLifecycleMapping.isForeground(
                scenePhase: .active, selectedPanel: .status
            ))
            XCTAssertTrue(viewModel.isSnapshotPollingActive, "Returning to Status must restart the camera")
        }
        viewModel.stopSnapshotPolling()
    }

    func testLoadPrinterSuccess() async throws {
        let printer = try TestData.decodePrinter()
        mockService.printerToReturn = printer

        await viewModel.loadPrinter()

        XCTAssertEqual(viewModel.printer?.name, "Prusa MK4")
        XCTAssertEqual(mockService.getPrinterCalledWith, TestData.testUUID)
        XCTAssertFalse(viewModel.isLoading)
        XCTAssertNil(viewModel.errorMessage)
    }

    // MARK: - Instant render from cached printer (#3507)

    func testCachedPrinterRendersBeforeCanonicalGetResolves() async throws {
        let cached = try TestData.decodePrinter(
            from: TestJSON.printer.replacingOccurrences(of: "Prusa MK4", with: "Cached MK4")
        )
        let canonical = try TestData.decodePrinter()
        let gate = ShiftTaskResultGate<Printer>()
        let script = ScriptedCanonicalResult<Printer>([.gated(gate)])
        mockService.getHandler = { _ in try await script.next() }

        viewModel.seedCachedPrinter(cached)
        XCTAssertEqual(viewModel.printer?.name, "Cached MK4", "Cached content must render with no network wait")
        XCTAssertTrue(viewModel.isShowingCachedPrinter)

        let request = Task { await viewModel.loadPrinter() }
        await script.waitForCallCount(1)
        XCTAssertEqual(viewModel.printer?.name, "Cached MK4", "The pending canonical load must not blank the page")
        XCTAssertTrue(viewModel.isLoading)

        await gate.succeed(canonical)
        await request.value

        XCTAssertEqual(viewModel.printer?.name, "Prusa MK4")
        XCTAssertFalse(viewModel.isShowingCachedPrinter)
        XCTAssertFalse(viewModel.isLoading)
    }

    func testSeedIgnoresMismatchedPrinterAndCanonicalContent() async throws {
        viewModel.seedCachedPrinter(try TestData.decodePrinter(from: TestJSON.printerMinimal))
        XCTAssertNil(viewModel.printer, "A different printer's cached summary must never seed this page")

        mockService.printerToReturn = try TestData.decodePrinter()
        await viewModel.loadPrinter()
        viewModel.seedCachedPrinter(try TestData.decodePrinter(
            from: TestJSON.printer.replacingOccurrences(of: "Prusa MK4", with: "Stale")
        ))
        XCTAssertEqual(viewModel.printer?.name, "Prusa MK4", "Seeding must not overwrite canonical content")
    }

    func testFailedBackgroundRefreshKeepsCachedPrinter() async throws {
        let cached = try TestData.decodePrinter(
            from: TestJSON.printer.replacingOccurrences(of: "Prusa MK4", with: "Cached MK4")
        )
        mockService.errorToThrow = NetworkError.invalidResponse

        viewModel.seedCachedPrinter(cached)
        await viewModel.loadPrinter()

        XCTAssertEqual(viewModel.printer?.name, "Cached MK4", "A failed refresh must not replace shown content")
        XCTAssertFalse(viewModel.isLoading)
    }

    func testCanonicalPrinterPublishesBeforeSlowStatusResolves() async throws {
        mockService.printerToReturn = try TestData.decodePrinter()
        let statusGate = ShiftTaskResultGate<PrinterStatusDetail>()
        let statusScript = ScriptedCanonicalResult<PrinterStatusDetail>([.gated(statusGate)])
        mockService.statusHandler = { _ in try await statusScript.next() }

        let request = Task { await viewModel.loadPrinter() }
        await statusScript.waitForCallCount(1)

        XCTAssertEqual(viewModel.printer?.name, "Prusa MK4", "The printer must publish as soon as get returns")
        XCTAssertTrue(viewModel.isLoading, "Remaining canonical data is still loading in the background")

        await statusGate.fail(.forced("offline backend timeout"))
        await request.value
        XCTAssertEqual(viewModel.printer?.name, "Prusa MK4")
        XCTAssertNil(viewModel.errorMessage)
    }

    func testOfflinePrinterSkipsCameraMetadataAndSnapshotFetches() async throws {
        let vm = PrinterDetailViewModel(printerId: TestData.testUUID2)
        vm.configure(printerService: mockService)
        let offline = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        XCTAssertFalse(offline.isOnline)
        mockService.printerToReturn = offline
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: nil, snapshotUrl: nil, accessMode: .snapshotOnly,
            streamFormat: .unknown, snapshotStrategy: .snapmakerU1MonitorJpeg
        )

        await vm.loadPrinter()

        XCTAssertEqual(vm.printer?.name, "Ender 3")
        XCTAssertNil(mockService.getCameraUrlCalledWith, "Offline printers must not wait on camera metadata")
        XCTAssertEqual(mockService.getSnapshotCallCount, 0, "Offline printers must not fetch a snapshot")
        XCTAssertFalse(vm.isSnapshotPollingActive, "Offline printers must not poll snapshots")
        vm.stopSnapshotPolling()
    }

    // MARK: - #3511 review findings

    func testCachedPrinterBlocksMutationsUntilCanonicalLoad() async throws {
        // R3511-V01/H01: no mutation path may run on unconfirmed cached state.
        var cached = try TestData.decodePrinter()
        cached.isOnline = true
        viewModel.seedCachedPrinter(cached)

        await viewModel.pausePrinter()
        await viewModel.resumePrinter()
        await viewModel.stopPrinter()
        viewModel.requestCancel()
        await viewModel.toggleMaintenance()
        XCTAssertNil(mockService.pauseCalledWith, "Pause must not dispatch from cached state")
        XCTAssertNil(mockService.resumeCalledWith)
        XCTAssertNil(mockService.stopCalledWith)
        XCTAssertNil(viewModel.pendingAction, "Cancel must not be requested from cached state")
        XCTAssertEqual(
            viewModel.physicalFilamentCommandBlockedReason(for: .load), "Confirming printer status."
        )

        mockService.printerToReturn = try TestData.decodePrinter()
        await viewModel.loadPrinter()
        XCTAssertFalse(viewModel.isShowingCachedPrinter)
        await viewModel.pausePrinter()
        XCTAssertEqual(mockService.pauseCalledWith, TestData.testUUID, "Canonical data lifts the gate")
    }

    func testEmergencyStopStillDispatchesFromCachedPrinter() async throws {
        var cached = try TestData.decodePrinter()
        cached.isOnline = true
        viewModel.seedCachedPrinter(cached)

        viewModel.requestEmergencyStop()
        await viewModel.confirmAction()

        XCTAssertEqual(mockService.emergencyStopCalledWith, TestData.testUUID,
                       "Emergency Stop is a fail-safe and must never wait for canonical data")
    }

    func testClearCachedPrinterDropsSeedButNeverCanonicalData() async throws {
        viewModel.seedCachedPrinter(try TestData.decodePrinter())
        viewModel.clearCachedPrinter()
        XCTAssertNil(viewModel.printer, "R3511-V02: a stale-server seed must be removable")
        XCTAssertFalse(viewModel.isShowingCachedPrinter)

        mockService.printerToReturn = try TestData.decodePrinter()
        await viewModel.loadPrinter()
        viewModel.clearCachedPrinter()
        XCTAssertEqual(viewModel.printer?.name, "Prusa MK4", "Canonical content must never be cleared")
    }

    func testFailedRefreshFlagsStaleCachedPrinter() async throws {
        viewModel.seedCachedPrinter(try TestData.decodePrinter())
        mockService.errorToThrow = NetworkError.invalidResponse
        await viewModel.loadPrinter()
        XCTAssertTrue(viewModel.isCachedRefreshFailed, "R3511-V04: a failed refresh must surface as stale")

        mockService.errorToThrow = nil
        mockService.printerToReturn = try TestData.decodePrinter()
        await viewModel.loadPrinter()
        XCTAssertFalse(viewModel.isCachedRefreshFailed)
    }

    private func liveUpdate(id: UUID, isOnline: Bool, state: String?) -> PrinterStatusUpdate {
        PrinterStatusUpdate(
            id: id, isOnline: isOnline, state: state, progress: nil,
            jobName: nil, fileName: nil, thumbnailUrl: nil, cameraStreamUrl: nil,
            x: nil, y: nil, z: nil, hotendTemp: nil, bedTemp: nil,
            hotendTarget: nil, bedTarget: nil, homedAxes: nil, spoolInfo: nil, mmuStatus: nil
        )
    }

    /// Delivers one SignalR printer update through the VM's callback queue
    /// and runs it to completion — no elapsed-time waits (R3528-H01).
    private func deliver(
        _ update: PrinterStatusUpdate,
        via signalR: MockSignalRService,
        queue: ShiftTaskCallbackQueue
    ) async {
        let target = queue.count + 1
        signalR.simulatePrinterUpdate(update)
        await queue.waitForCount(target)
        await queue.runNext()
    }

    func testLiveOnlineTransitionDuringOfflinePassSchedulesCameraFetch() async throws {
        // R3511-V03/H02, R3528-H01: the pass deferred camera metadata because
        // `get` said offline; a live online update while the fan-out is still
        // blocked must request the follow-up load before the pass is released.
        let queue = ShiftTaskCallbackQueue()
        let vm = PrinterDetailViewModel(printerId: TestData.testUUID2, callbackEnqueuer: queue.enqueuer)
        vm.configure(printerService: mockService)
        let offline = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        var online = offline
        online.isOnline = true
        online.state = "idle"
        let getScript = ScriptedCanonicalResult<Printer>([.value(offline), .value(online)])
        mockService.getHandler = { _ in try await getScript.next() }
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: nil, snapshotUrl: nil, accessMode: .snapshotOnly,
            streamFormat: .unknown, snapshotStrategy: .snapmakerU1MonitorJpeg
        )
        let statusGate = ShiftTaskResultGate<PrinterStatusDetail>()
        let statusScript = ScriptedCanonicalResult<PrinterStatusDetail>([.gated(statusGate)])
        mockService.statusHandler = { _ in try await statusScript.next() }
        let signalR = MockSignalRService()
        vm.configureSignalR(signalR)

        let request = Task { await vm.loadPrinter() }
        await statusScript.waitForCallCount(1)
        XCTAssertNil(mockService.getCameraUrlCalledWith)
        XCTAssertFalse(vm.hasPendingCanonicalLoadForTesting)

        await deliver(liveUpdate(id: offline.id, isOnline: true, state: "idle"), via: signalR, queue: queue)
        XCTAssertEqual(vm.printer?.isOnline, true)
        XCTAssertTrue(vm.hasPendingCanonicalLoadForTesting,
                      "The follow-up camera load must be requested while the first pass is still blocked")
        let getCallsBeforeRelease = await getScript.callCount
        XCTAssertEqual(getCallsBeforeRelease, 1, "The follow-up waits for the in-flight pass")

        mockService.statusHandler = nil
        await statusGate.fail(.forced("offline backend timeout"))
        await request.value
        await getScript.waitForCallCount(2)
        await vm.waitForCanonicalLoadToBecomeIdle()
        XCTAssertEqual(mockService.getCameraUrlCalledWith, offline.id,
                       "Coming online must run the deferred camera metadata fetch")
        XCTAssertEqual(vm.printer?.isOnline, true)
        vm.stopSnapshotPolling()
    }

    func testPublishKeepsNewerLiveConnectivityOverStaleSnapshot() async throws {
        // R3511-V03/H02: a SignalR connectivity change during the pass is
        // newer than the pass's REST reads and must survive `publish`.
        let queue = ShiftTaskCallbackQueue()
        let vm = PrinterDetailViewModel(printerId: TestData.testUUID, callbackEnqueuer: queue.enqueuer)
        vm.configure(printerService: mockService)
        mockService.printerToReturn = try TestData.decodePrinter()
        let statusGate = ShiftTaskResultGate<PrinterStatusDetail>()
        let statusScript = ScriptedCanonicalResult<PrinterStatusDetail>([.gated(statusGate)])
        mockService.statusHandler = { _ in try await statusScript.next() }
        let signalR = MockSignalRService()
        vm.configureSignalR(signalR)

        let request = Task { await vm.loadPrinter() }
        await statusScript.waitForCallCount(1)
        XCTAssertEqual(vm.printer?.isOnline, true)

        await deliver(liveUpdate(id: TestData.testUUID, isOnline: false, state: "offline"), via: signalR, queue: queue)

        await statusGate.fail(.forced("timeout"))
        await request.value
        XCTAssertEqual(vm.printer?.isOnline, false, "publish must not clobber newer live connectivity")
        XCTAssertEqual(vm.printer?.state, "offline")
    }

    func testNilStateLiveUpdateDuringLoadKeepsRestStateOverCachedState() async throws {
        // R3528-B01: a mid-load update that carries connectivity but no state
        // must not let the cached `idle` overwrite REST's `printing`.
        let queue = ShiftTaskCallbackQueue()
        let vm = PrinterDetailViewModel(printerId: TestData.testUUID, callbackEnqueuer: queue.enqueuer)
        vm.configure(printerService: mockService)
        vm.configureOperatorServices(jobService: MockJobService(), maintenanceService: MockMaintenanceService())
        var cached = try TestData.decodePrinter()
        cached.isOnline = true
        cached.state = "idle"
        var printing = cached
        printing.state = "printing"
        let getGate = ShiftTaskResultGate<Printer>()
        let getScript = ScriptedCanonicalResult<Printer>([.gated(getGate)])
        mockService.getHandler = { _ in try await getScript.next() }
        let statusGate = ShiftTaskResultGate<PrinterStatusDetail>()
        let statusScript = ScriptedCanonicalResult<PrinterStatusDetail>([.gated(statusGate)])
        mockService.statusHandler = { _ in try await statusScript.next() }
        let signalR = MockSignalRService()
        vm.configureSignalR(signalR)
        vm.seedCachedPrinter(cached)

        let request = Task { await vm.loadPrinter() }
        await getScript.waitForCallCount(1)
        await deliver(liveUpdate(id: TestData.testUUID, isOnline: true, state: nil), via: signalR, queue: queue)
        XCTAssertEqual(vm.printer?.state, "idle", "precondition: the cached state is still shown")

        await getGate.succeed(printing)
        await statusScript.waitForCallCount(1)
        XCTAssertEqual(vm.printer?.state, "printing", "The progressive publish must keep REST's state")

        await statusGate.fail(.forced("timeout"))
        await request.value
        XCTAssertFalse(vm.isShowingCachedPrinter)
        XCTAssertEqual(vm.printer?.state, "printing", "The final publish must keep REST's state")
        XCTAssertNotNil(vm.physicalFilamentCommandBlockedReason(for: .load),
                        "Filament load must stay blocked while printing")
        XCTAssertNotNil(vm.physicalFilamentCommandBlockedReason(for: .unload),
                        "Filament unload must stay blocked while printing")

        let jobService = MockJobService()
        vm.configureOperatorServices(jobService: jobService, maintenanceService: MockMaintenanceService())
        vm.assignedQueue = [makeQueuedJob(
            id: UUID().uuidString, assignedTo: TestData.testUUID, status: "Queued",
            position: 1, revision: "revision"
        )]
        await vm.startNextJob(vm.assignedQueue[0])
        XCTAssertNil(jobService.dispatchCalledWith, "Start Next Job must stay blocked while printing")
    }

    func testRestartedPassRebaselinesLiveStateSoNewerRestStateWins() async throws {
        // R3528 (Bishop): a pass restarted by a mid-pass request issues fresh
        // REST reads. A live `state` seen during the superseded pass is older
        // than those reads and must not override the restarted pass's result.
        let queue = ShiftTaskCallbackQueue()
        let vm = PrinterDetailViewModel(printerId: TestData.testUUID, callbackEnqueuer: queue.enqueuer)
        vm.configure(printerService: mockService)
        var printing = try TestData.decodePrinter()
        printing.isOnline = true
        printing.state = "printing"
        var idle = printing
        idle.state = "idle"
        let getGate = ShiftTaskResultGate<Printer>()
        let getScript = ScriptedCanonicalResult<Printer>([.gated(getGate), .value(idle)])
        mockService.getHandler = { _ in try await getScript.next() }
        mockService.statusHandler = { _ in throw NetworkError.invalidResponse }
        let signalR = MockSignalRService()
        vm.configureSignalR(signalR)

        let first = Task { await vm.loadPrinter() }
        await getScript.waitForCallCount(1)
        await deliver(liveUpdate(id: TestData.testUUID, isOnline: true, state: "printing"), via: signalR, queue: queue)
        let second = Task { await vm.loadPrinter() }
        while !vm.hasPendingCanonicalLoadForTesting { await Task.yield() }

        await getGate.succeed(printing)
        await getScript.waitForCallCount(2)
        await first.value
        await second.value
        await vm.waitForCanonicalLoadToBecomeIdle()
        XCTAssertEqual(vm.printer?.state, "idle",
                       "The restarted pass's REST state is newer than the live update from the superseded pass")
    }

    func testPrepareReadyConfirmationReportsWhetherItStaged() async throws {
        // R3528-H02: the view keeps the NFC-ready intent unless preparation
        // actually staged (or surfaced an error for) the confirmation.
        let vm = makeOperatorViewModel()
        let staged = await vm.prepareReadyConfirmation()
        XCTAssertFalse(staged, "No auto-dispatch service: nothing was staged")

        let autoDispatch = MockAutoDispatchService()
        autoDispatch.statusToReturn = AutoDispatchStatus(
            printerId: TestData.testUUID, enabled: true, queueDepth: 1, state: "PendingReady"
        )
        vm.configureAutoDispatch(autoDispatch)
        vm.isViewActive = false
        let inactive = await vm.prepareReadyConfirmation()
        XCTAssertFalse(inactive, "An inactive view must not stage")
        XCTAssertNil(autoDispatch.getStatusCalledWith)

        vm.isViewActive = true
        let active = await vm.prepareReadyConfirmation()
        XCTAssertTrue(active)
        XCTAssertEqual(autoDispatch.getStatusCalledWith, TestData.testUUID)
        XCTAssertTrue(vm.showNFCReadyConfirmation)
        XCTAssertEqual(vm.reviewedReadyStatus?.state, "PendingReady")
    }

    func testPrepareReadyConfirmationRefusesOccupiedStatusAndAllowsLaterValidReview() async throws {
        // #4119: the server reports an occupying job in preference to Ready state.
        for state in ["Starting", "Printing", "Paused"] {
            let vm = makeOperatorViewModel()
            let autoDispatch = MockAutoDispatchService()
            autoDispatch.statusToReturn = AutoDispatchStatus(
                printerId: TestData.testUUID, enabled: true, currentJobName: "Bracket",
                queueDepth: 0, state: state
            )
            vm.configureAutoDispatch(autoDispatch)
            let handled = await vm.prepareReadyConfirmation()
            XCTAssertTrue(handled, "\(state): the intent is handled with feedback")
            XCTAssertFalse(vm.showNFCReadyConfirmation, state)
            XCTAssertNil(vm.reviewedReadyStatus, state)
            XCTAssertEqual(vm.actionError, PrinterDetailViewModel.readyOccupiedMessage, state)
            XCTAssertFalse(vm.readyBlocksStart, state)
            await vm.markPrinterReady()
            XCTAssertEqual(autoDispatch.markReadyCallCount, 0, "\(state): no command may be sent")

            vm.actionError = nil
            autoDispatch.statusToReturn = AutoDispatchStatus(
                printerId: TestData.testUUID, enabled: true, queueDepth: 1, state: "PendingReady"
            )
            let staged = await vm.prepareReadyConfirmation()
            XCTAssertTrue(staged, state)
            XCTAssertTrue(vm.showNFCReadyConfirmation, "\(state): a later valid intent can be reviewed")
            XCTAssertEqual(vm.reviewedReadyStatus?.state, "PendingReady")
            XCTAssertNil(vm.actionError)
        }
    }

    func testCanonicalUnknownStatusStateReplacesStaleReadyStateAndFailsClosed() async throws {
        var ready = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        ready.state = "ready"
        mockService.printerToReturn = ready
        mockService.statusToReturn = PrinterStatusDetail(
            id: ready.id, isOnline: true, state: nil, progress: nil,
            jobName: nil, thumbnailUrl: nil, cameraStreamUrl: nil, cameraSnapshotUrl: nil,
            x: nil, y: nil, z: nil, hotendTemp: nil, bedTemp: nil,
            hotendTarget: nil, bedTarget: nil, spoolInfo: nil, mmuStatus: nil
        )

        await viewModel.loadPrinter()

        XCTAssertNil(viewModel.printer?.state, "An authoritative unknown status must not preserve stale readiness.")
        XCTAssertFalse(viewModel.isIdle, "Unknown status cannot authorize idle-only actions.")
        XCTAssertNil(viewModel.errorMessage)
    }

    func testLoadPrinterError() async {
        mockService.errorToThrow = NetworkError.notFound

        await viewModel.loadPrinter()

        XCTAssertNil(viewModel.printer)
        XCTAssertNotNil(viewModel.errorMessage)
        XCTAssertFalse(viewModel.isLoading)
    }

    func testReconnectRecoveryRefreshesCanonicalDetailOnceAndFencesStaleService() async throws {
        let callbackQueue = ShiftTaskCallbackQueue()
        let oldPrinterService = MockPrinterService()
        oldPrinterService.printerToReturn = try TestData.decodePrinter()
        let oldSignalR = MockSignalRService()
        let currentPrinterService = MockPrinterService()
        currentPrinterService.printerToReturn = try TestData.decodePrinter(
            from: TestJSON.printerMinimal
        )
        let currentSignalR = MockSignalRService()
        let vm = PrinterDetailViewModel(
            printerId: TestData.testUUID,
            callbackEnqueuer: callbackQueue.enqueuer
        )
        vm.configure(printerService: oldPrinterService)
        vm.configureSignalR(oldSignalR)

        oldSignalR.simulateConnectionStateChange(.connected)
        await callbackQueue.runNext()
        XCTAssertEqual(oldPrinterService.getPrinterCallCount, 0)
        oldSignalR.simulateConnectionStateChange(.reconnecting)
        await callbackQueue.runNext()
        XCTAssertEqual(oldPrinterService.getPrinterCallCount, 0)
        oldSignalR.simulateConnectionStateChange(.connected)
        await callbackQueue.runNext()
        await vm.waitForCanonicalLoadToBecomeIdle()
        XCTAssertEqual(oldPrinterService.getPrinterCallCount, 1)
        XCTAssertEqual(vm.printer?.name, "Prusa MK4")

        oldSignalR.simulateConnectionStateChange(.connected)
        XCTAssertEqual(callbackQueue.count, 0)
        XCTAssertEqual(oldPrinterService.getPrinterCallCount, 1)

        vm.configure(printerService: currentPrinterService)
        vm.configureSignalR(currentSignalR)
        oldSignalR.simulateCapturedConnectionStateChange(at: 0, state: .reconnecting)
        oldSignalR.simulateCapturedConnectionStateChange(at: 0, state: .connected)
        XCTAssertEqual(callbackQueue.count, 2)
        await callbackQueue.runNext()
        await callbackQueue.runNext()
        XCTAssertEqual(oldPrinterService.getPrinterCallCount, 1)
        XCTAssertEqual(currentPrinterService.getPrinterCallCount, 0)

        currentSignalR.simulateConnectionStateChange(.connected)
        await callbackQueue.runNext()
        currentSignalR.simulateConnectionStateChange(.reconnecting)
        await callbackQueue.runNext()
        XCTAssertEqual(currentPrinterService.getPrinterCallCount, 0)

        currentSignalR.simulateConnectionStateChange(.connected)
        vm.isViewActive = false
        await callbackQueue.runNext()
        XCTAssertEqual(currentPrinterService.getPrinterCallCount, 0)

        vm.isViewActive = true
        vm.configureSignalR(currentSignalR)
        currentSignalR.simulateConnectionStateChange(.reconnecting)
        await callbackQueue.runNext()
        currentSignalR.simulateConnectionStateChange(.connected)
        await callbackQueue.runNext()
        await vm.waitForCanonicalLoadToBecomeIdle()

        XCTAssertEqual(currentPrinterService.getPrinterCallCount, 1)
        XCTAssertEqual(vm.printer?.name, "Ender 3")
        XCTAssertEqual(callbackQueue.count, 0)
        vm.stopSnapshotPolling()
    }

    func testCanonicalDetailRejectsReconfiguredInFlightDataAndSnapshotPublication() async throws {
        let oldGate = ShiftTaskResultGate<Printer>()
        let oldScript = ScriptedCanonicalResult<Printer>([.gated(oldGate)])
        mockService.getHandler = { _ in try await oldScript.next() }
        let currentService = MockPrinterService()
        currentService.printerToReturn = try TestData.decodePrinter(
            from: TestJSON.printerMinimal
        )

        let oldRequest = Task { await viewModel.loadPrinter() }
        await oldScript.waitForCallCount(1)
        viewModel.configure(printerService: currentService)
        await viewModel.loadPrinter()
        XCTAssertEqual(viewModel.printer?.name, "Ender 3")
        XCTAssertNil(viewModel.errorMessage)
        XCTAssertNil(viewModel.snapshotData)
        XCTAssertFalse(viewModel.isLoading)

        await oldGate.succeed(try TestData.decodePrinter())
        await viewModel.waitForSupersededCanonicalLoads()
        await oldRequest.value

        XCTAssertEqual(viewModel.printer?.name, "Ender 3")
        XCTAssertNil(viewModel.errorMessage)
        XCTAssertNil(viewModel.snapshotData)
        XCTAssertFalse(viewModel.isLoading)
    }

    func testCanonicalDetailRejectsReconfiguredInFlightErrorPublication() async throws {
        let oldGate = ShiftTaskResultGate<Printer>()
        let oldScript = ScriptedCanonicalResult<Printer>([.gated(oldGate)])
        mockService.getHandler = { _ in try await oldScript.next() }
        let currentService = MockPrinterService()
        currentService.printerToReturn = try TestData.decodePrinter(
            from: TestJSON.printerMinimal
        )

        let oldRequest = Task { await viewModel.loadPrinter() }
        await oldScript.waitForCallCount(1)
        viewModel.configure(printerService: currentService)
        await viewModel.loadPrinter()
        await oldGate.fail(.forced("stale detail failure"))
        await viewModel.waitForSupersededCanonicalLoads()
        await oldRequest.value

        XCTAssertEqual(viewModel.printer?.name, "Ender 3")
        XCTAssertNil(viewModel.errorMessage)
        XCTAssertNil(viewModel.snapshotData)
        XCTAssertFalse(viewModel.isLoading)
    }

    func testManualDetailRefreshCoalescesReconnectIntoOneAuthoritativeFollowUp() async throws {
        let callbackQueue = ShiftTaskCallbackQueue()
        let firstGate = ShiftTaskResultGate<Printer>()
        let stale = try TestData.decodePrinter()
        let current = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        let script = ScriptedCanonicalResult<Printer>([
            .gated(firstGate),
            .value(current)
        ])
        mockService.getHandler = { _ in try await script.next() }
        let signalR = MockSignalRService()
        let vm = PrinterDetailViewModel(
            printerId: TestData.testUUID,
            callbackEnqueuer: callbackQueue.enqueuer
        )
        vm.configure(printerService: mockService)
        vm.configureSignalR(signalR)

        let manualRefresh = Task { await vm.loadPrinter() }
        await script.waitForCallCount(1)
        signalR.simulateConnectionStateChange(.reconnecting)
        await callbackQueue.runNext()
        signalR.simulateConnectionStateChange(.connected)
        await callbackQueue.runNext()
        var callCount = await script.callCount
        XCTAssertEqual(callCount, 1)

        await firstGate.succeed(stale)
        await script.waitForCallCount(2)
        await manualRefresh.value

        callCount = await script.callCount
        XCTAssertEqual(callCount, 2)
        XCTAssertEqual(vm.printer?.name, "Ender 3")
        signalR.simulateCapturedConnectionStateChange(at: 0, state: .connected)
        await callbackQueue.runNext()
        await vm.waitForCanonicalLoadToBecomeIdle()
        callCount = await script.callCount
        XCTAssertEqual(callCount, 2)
        vm.stopSnapshotPolling()
    }

    func testSameServiceReconfigurePreservesQueuedDetailReconnectEdge() async throws {
        let callbackQueue = ShiftTaskCallbackQueue()
        let current = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        let script = ScriptedCanonicalResult<Printer>([.value(current)])
        mockService.getHandler = { _ in try await script.next() }
        let signalR = MockSignalRService()
        let vm = PrinterDetailViewModel(
            printerId: TestData.testUUID,
            callbackEnqueuer: callbackQueue.enqueuer
        )
        vm.configure(printerService: mockService)
        vm.configureSignalR(signalR)

        signalR.simulateConnectionStateChange(.reconnecting)
        signalR.simulateConnectionStateChange(.connected)
        XCTAssertEqual(callbackQueue.count, 2)
        vm.configureSignalR(signalR)
        await callbackQueue.runNext()
        await callbackQueue.runNext()
        await script.waitForCallCount(1)
        await vm.waitForCanonicalLoadToBecomeIdle()

        let callCount = await script.callCount
        XCTAssertEqual(callCount, 1)
        XCTAssertEqual(vm.printer?.name, "Ender 3")
        vm.stopSnapshotPolling()
    }

    func testDeactivationRejectsParkedDetailPublication() async throws {
        let gate = ShiftTaskResultGate<Printer>()
        let script = ScriptedCanonicalResult<Printer>([.gated(gate)])
        mockService.getHandler = { _ in try await script.next() }

        let request = Task { await viewModel.loadPrinter() }
        await script.waitForCallCount(1)
        viewModel.isViewActive = false
        await gate.succeed(try TestData.decodePrinter())
        await viewModel.waitForSupersededCanonicalLoads()
        await request.value

        XCTAssertNil(viewModel.printer)
        XCTAssertNil(viewModel.errorMessage)
        XCTAssertNil(viewModel.snapshotData)
        XCTAssertFalse(viewModel.isLoading)
    }

    func testCancellingOneDetailCallerCompletesPromptlyAndPreservesPeerDemand() async throws {
        let firstGate = ShiftTaskResultGate<Printer>()
        let current = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        let script = ScriptedCanonicalResult<Printer>([
            .gated(firstGate),
            .value(current)
        ])
        mockService.getHandler = { _ in try await script.next() }

        let cancelledCaller = Task { await viewModel.loadPrinter() }
        await script.waitForCallCount(1)
        let peerCaller = Task { await viewModel.loadPrinter() }
        await viewModel.waitForCanonicalWaiterCount(2)

        cancelledCaller.cancel()
        await cancelledCaller.value
        XCTAssertEqual(viewModel.canonicalWaiterCountForTesting, 1)
        XAssertEqual(await script.callCount, 1)

        await firstGate.succeed(try TestData.decodePrinter())
        await peerCaller.value

        XAssertEqual(await script.callCount, 2)
        XCTAssertEqual(viewModel.printer?.id, current.id)
        XCTAssertEqual(viewModel.canonicalWaiterCountForTesting, 0)
    }

    func testCancellingSoleDetailCallerUnwindsDemandWithoutWaitingForService() async throws {
        let callbackQueue = ShiftTaskCallbackQueue()
        let gate = ShiftTaskResultGate<Printer>()
        let script = ScriptedCanonicalResult<Printer>([.gated(gate)])
        mockService.getHandler = { _ in try await script.next() }
        let vm = PrinterDetailViewModel(
            printerId: TestData.testUUID,
            callbackEnqueuer: callbackQueue.enqueuer
        )
        vm.configure(printerService: mockService)

        let caller = Task { await vm.loadPrinter() }
        await script.waitForCallCount(1)
        caller.cancel()
        await caller.value
        XCTAssertEqual(callbackQueue.count, 1)
        await callbackQueue.runNext()

        XCTAssertEqual(vm.canonicalWaiterCountForTesting, 0)
        XCTAssertFalse(vm.isLoading)
        XCTAssertNil(vm.printer)
        XAssertEqual(await script.callCount, 1)

        await gate.succeed(try TestData.decodePrinter())
        await vm.waitForSupersededCanonicalLoads()
        XCTAssertNil(vm.printer)
    }

    func testParkedDetailServiceDoesNotRetainViewModelOrCaller() async throws {
        let gate = ShiftTaskResultGate<Printer>()
        let script = ScriptedCanonicalResult<Printer>([.gated(gate)])
        mockService.getHandler = { _ in try await script.next() }
        var vm: PrinterDetailViewModel? = PrinterDetailViewModel(
            printerId: TestData.testUUID
        )
        vm?.configure(printerService: mockService)
        let weakVM = CanonicalOwnerWeakReference(vm)
        let waiter = vm?.beginCanonicalLoadForTesting()
        let caller = Task { await waiter?.wait() }
        await script.waitForCallCount(1)

        vm = nil
        XCTAssertNil(weakVM.value)
        await caller.value

        await gate.succeed(try TestData.decodePrinter())
    }

    func testOldSnapshotPollCannotPublishIntoReactivatedNewService() async throws {
        let oldPollGate = ShiftTaskResultGate<Data>()
        let initialData = Data([0x01])
        let staleData = Data([0x02])
        let oldSnapshotScript = ScriptedCanonicalResult<Data>([
            .value(initialData),
            .gated(oldPollGate)
        ])
        mockService.snapshotHandler = { _ in try await oldSnapshotScript.next() }
        var mockServicePrinter = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockServicePrinter.isOnline = true  // Snapshot fetches are skipped while offline (#3507).
        mockService.printerToReturn = mockServicePrinter
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: nil,
            snapshotUrl: nil,
            accessMode: .snapshotOnly,
            streamFormat: .unknown,
            snapshotStrategy: .snapmakerU1MonitorJpeg
        )

        await viewModel.loadPrinter()
        await oldSnapshotScript.waitForCallCount(2)
        XCTAssertTrue(viewModel.isSnapshotPollingActive)
        XCTAssertEqual(viewModel.snapshotData, initialData)

        viewModel.setSnapshotPollingAllowed(false)
        viewModel.isViewActive = false
        let newService = MockPrinterService()
        var newServicePrinter = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        newServicePrinter.isOnline = true  // Snapshot fetches are skipped while offline (#3507).
        newService.printerToReturn = newServicePrinter
        newService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: nil,
            snapshotUrl: nil,
            accessMode: .snapshotOnly,
            streamFormat: .unknown,
            snapshotStrategy: .snapmakerU1MonitorJpeg
        )
        let newCanonicalData = Data([0x03])
        let newPollData = Data([0x04])
        let newPollGate = ShiftTaskResultGate<Data>()
        let newSnapshotScript = ScriptedCanonicalResult<Data>([
            .value(newCanonicalData),
            .gated(newPollGate)
        ])
        newService.snapshotHandler = { _ in try await newSnapshotScript.next() }
        viewModel.configure(printerService: newService)
        viewModel.isViewActive = true

        await viewModel.loadPrinter()
        XCTAssertEqual(viewModel.snapshotData, newCanonicalData)
        XCTAssertFalse(viewModel.isSnapshotPollingActive)

        await oldPollGate.succeed(staleData)
        await viewModel.waitForSnapshotRequestsToBecomeIdle()
        XCTAssertEqual(viewModel.snapshotData, newCanonicalData)
        XCTAssertFalse(viewModel.snapshotPublicationsForTesting.contains(staleData))

        viewModel.setSnapshotPollingAllowed(true)
        await newSnapshotScript.waitForCallCount(2)
        XCTAssertTrue(viewModel.isSnapshotPollingActive)
        await newPollGate.succeed(newPollData)
        await viewModel.waitForSnapshotRequestsToBecomeIdle()
        viewModel.stopSnapshotPolling()

        XCTAssertEqual(viewModel.snapshotData, newPollData)
        XCTAssertEqual(
            viewModel.snapshotPublicationsForTesting,
            [initialData, newCanonicalData, newPollData]
        )
    }

    // MARK: - Computed State

    func testIsPrintingState() async throws {
        let printer = try TestData.decodePrinter() // state: "printing"
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        XCTAssertTrue(viewModel.isPrinting)
        XCTAssertFalse(viewModel.isPaused)
        XCTAssertFalse(viewModel.isIdle)
        XCTAssertTrue(viewModel.isOnline)
    }

    func testIsOfflineState() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        XCTAssertFalse(viewModel.isPrinting)
        XCTAssertFalse(viewModel.isOnline)
    }

    // MARK: - Camera Branching

    func testSnapshotOnlyCameraStartsPollingSnapshots() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        printer.isOnline = true  // Camera fetches are skipped while offline (#3507).
        mockService.printerToReturn = printer
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: nil,
            snapshotUrl: nil,
            accessMode: .snapshotOnly,
            streamFormat: .unknown,
            snapshotStrategy: .snapmakerU1MonitorJpeg
        )
        mockService.snapshotDataToReturn = Data([0xff, 0xd8, 0xff, 0xd9])
        viewModel = PrinterDetailViewModel(
            printerId: TestData.testUUID,
            snapshotPollInterval: .milliseconds(10),
            snapshotErrorBackoffBaseSeconds: 1,
            snapshotErrorBackoffMaxSeconds: 1
        )
        viewModel.configure(printerService: mockService)

        await viewModel.loadPrinter()
        try? await Task.sleep(for: .milliseconds(25))
        viewModel.stopSnapshotPolling()

        XCTAssertEqual(viewModel.cameraPreviewMode, .snapshotPolling)
        XCTAssertEqual(viewModel.printer?.cameraSnapshotStrategy, .snapmakerU1MonitorJpeg)
        XCTAssertGreaterThan(mockService.getSnapshotCallCount, 0)
        XCTAssertNotNil(viewModel.snapshotData)
    }

    func testSnapshotOnlyDirectUrlUsesDirectSnapshot() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        printer.isOnline = true  // Camera fetches are skipped while offline (#3507).
        mockService.printerToReturn = printer
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: nil,
            snapshotUrl: "http://printer.local/snapshot.jpg",
            accessMode: .snapshotOnly,
            streamFormat: .unknown,
            snapshotStrategy: .directUrl
        )

        await viewModel.loadPrinter()

        XCTAssertEqual(viewModel.cameraPreviewMode, .directSnapshot)
        XCTAssertFalse(viewModel.isSnapshotPollingActive)
    }

    func testStreamAndSnapshotSnapmakerStrategyWithoutUrlPollsSnapshot() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        printer.isOnline = true  // Camera fetches are skipped while offline (#3507).
        mockService.printerToReturn = printer
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: nil,
            snapshotUrl: nil,
            accessMode: .streamAndSnapshot,
            streamFormat: .unsupported,
            snapshotStrategy: .snapmakerU1MonitorJpeg
        )
        mockService.snapshotDataToReturn = Data([0xff, 0xd8, 0xff, 0xd9])

        await viewModel.loadPrinter()

        XCTAssertEqual(viewModel.cameraPreviewMode, .snapshotPolling)
        XCTAssertGreaterThan(mockService.getSnapshotCallCount, 0)
    }

    func testMjpegStreamCameraDoesNotStartSnapshotPolling() async throws {
        let printer = try TestData.decodePrinter()
        mockService.printerToReturn = printer
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: "http://192.168.1.100:8080/?action=stream",
            snapshotUrl: "http://192.168.1.100/snapshot.jpg",
            accessMode: .streamAndSnapshot,
            streamFormat: .mjpeg,
            snapshotStrategy: .directUrl
        )

        await viewModel.loadPrinter()
        viewModel.startSnapshotPollingIfNeeded()
        try? await Task.sleep(for: .milliseconds(25))

        XCTAssertEqual(viewModel.cameraPreviewMode, .mjpegStream)
        XCTAssertFalse(viewModel.isSnapshotPollingActive)
        XCTAssertEqual(mockService.getSnapshotCallCount, 0)
    }

    func testUnsupportedStreamWithSnapshotUrlUsesDirectSnapshot() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        printer.isOnline = true  // Camera fetches are skipped while offline (#3507).
        mockService.printerToReturn = printer
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: "rtsp://printer.local/live",
            snapshotUrl: "http://printer.local/snapshot.jpg",
            accessMode: .unsupportedStream,
            streamFormat: .rtsp,
            snapshotStrategy: .directUrl
        )

        await viewModel.loadPrinter()

        XCTAssertEqual(viewModel.cameraPreviewMode, .directSnapshot)
        XCTAssertFalse(viewModel.isSnapshotPollingActive)
    }

    func testUnsupportedStreamCameraUsesUnsupportedPreviewMode() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        printer.isOnline = true  // Camera fetches are skipped while offline (#3507).
        mockService.printerToReturn = printer
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: "rtsp://printer.local/live",
            snapshotUrl: nil,
            accessMode: .unsupportedStream,
            streamFormat: .rtsp,
            snapshotStrategy: .none
        )

        await viewModel.loadPrinter()

        XCTAssertEqual(viewModel.cameraPreviewMode, .unsupported)
        XCTAssertFalse(viewModel.isSnapshotPollingActive)
        XCTAssertEqual(mockService.getSnapshotCallCount, 0)
    }

    // MARK: - Relative proxy camera routes (#3334)

    private var streamProxyPath: String { "/api/printers/\(TestData.testUUID.uuidString.lowercased())/camera/stream" }
    private var snapshotProxyPath: String { "/api/printers/\(TestData.testUUID.uuidString.lowercased())/camera/snapshot" }

    func testRelativeMjpegProxyRoutesSelectMjpegStream() async throws {
        mockService.printerToReturn = try TestData.decodePrinter()
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: streamProxyPath,
            snapshotUrl: snapshotProxyPath,
            accessMode: .streamAndSnapshot,
            streamFormat: .mjpeg,
            snapshotStrategy: .directUrl
        )

        await viewModel.loadPrinter()

        XCTAssertEqual(viewModel.printer?.cameraStreamUrl, streamProxyPath)
        XCTAssertEqual(viewModel.cameraPreviewMode, .mjpegStream)
        XCTAssertFalse(viewModel.isSnapshotPollingActive)
    }

    func testRelativeSnapshotOnlyProxyRouteLoadsSnapshotThroughAuthenticatedService() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        printer.isOnline = true  // Camera fetches are skipped while offline (#3507).
        mockService.printerToReturn = printer
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: nil,
            snapshotUrl: snapshotProxyPath,
            accessMode: .snapshotOnly,
            streamFormat: .unknown,
            snapshotStrategy: .directUrl
        )
        let jpeg = Data([0xff, 0xd8, 0xff, 0xd9])
        mockService.snapshotDataToReturn = jpeg

        await viewModel.loadPrinter()

        XCTAssertEqual(viewModel.cameraPreviewMode, .directSnapshot)
        XCTAssertGreaterThan(mockService.getSnapshotCallCount, 0)
        XCTAssertEqual(viewModel.snapshotData, jpeg)
    }

    func testRelativeMjpegRouteSnapshotFallbackRefreshUsesAuthenticatedService() async throws {
        mockService.printerToReturn = try TestData.decodePrinter()
        mockService.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: streamProxyPath,
            snapshotUrl: snapshotProxyPath,
            accessMode: .streamAndSnapshot,
            streamFormat: .mjpeg,
            snapshotStrategy: .directUrl
        )
        let jpeg = Data([0xff, 0xd8, 0xff, 0xd9])
        mockService.snapshotDataToReturn = jpeg
        await viewModel.loadPrinter()
        XCTAssertEqual(mockService.getSnapshotCallCount, 0)

        let loaded = await viewModel.refreshSnapshot()

        XCTAssertTrue(loaded)
        XCTAssertEqual(mockService.getSnapshotCallCount, 1)
        XCTAssertEqual(viewModel.snapshotData, jpeg)
    }

    func testOlderServerWithoutContractHintsStillSelectsStreamFromRelativeRoute() async throws {
        mockService.printerToReturn = try TestData.decodePrinter()
        let camera = try JSONDecoder().decode(
            PrinterCameraUrl.self,
            from: Data("{\"streamUrl\":\"\(streamProxyPath)\",\"snapshotUrl\":\"\(snapshotProxyPath)\"}".utf8)
        )
        XCTAssertEqual(camera.accessMode, .unknown)
        XCTAssertEqual(camera.streamFormat, .unknown)
        XCTAssertEqual(camera.snapshotStrategy, .none)
        mockService.cameraUrlToReturn = camera

        await viewModel.loadPrinter()

        XCTAssertEqual(viewModel.cameraPreviewMode, .mjpegStream)
    }

    // MARK: - Pause/Resume Commands

    func testPausePrinterCallsService() async throws {
        let printer = try TestData.decodePrinter()
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        await viewModel.pausePrinter()

        XCTAssertEqual(mockService.pauseCalledWith, TestData.testUUID)
    }

    func testResumePrinterCallsService() async throws {
        let printer = try TestData.decodePrinter()
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        await viewModel.resumePrinter()

        XCTAssertEqual(mockService.resumeCalledWith, TestData.testUUID)
    }

    func testStopPrinterCallsService() async throws {
        let printer = try TestData.decodePrinter()
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        await viewModel.stopPrinter()

        XCTAssertEqual(mockService.stopCalledWith, TestData.testUUID)
    }

    func testConfirmedCancelWarnsOnceWhenStartIsUnsettledAndLatePauseDoesNotEraseIt() async throws {
        let api = MockAPIClient()
        viewModel.configure(printerService: PrinterService(apiClient: api.apiClient))
        let printer = TestJSON.printer.replacingOccurrences(of: "Prusa MK4", with: "Workshop")
        viewModel.printer = try TestData.decodePrinter(from: printer)
        let path = "/api/printers/\(TestData.testUUID)"
        let barrier = AsyncBarrier()
        defer { barrier.close() }
        api.asyncRequestHandler = { request in
            let body: String
            switch request.url?.path ?? "" {
            case "\(path)/pause":
                await barrier.arriveAndWait()
                body = TestJSON.commandSuccess
            case "\(path)/cancel":
                body = #"{"success":true,"warningCode":"start_in_progress","printerName":"Workshop","message":"Accepted"}"#
            case path:
                body = printer
            default:
                return (TestData.httpResponse(url: request.url, statusCode: 404), Data())
            }
            return (TestData.httpResponse(url: request.url, statusCode: 200), Data(body.utf8))
        }
        let pause = Task { await viewModel.pausePrinter() }
        await barrier.waitUntilArrived()
        viewModel.requestCancel()
        XCTAssertTrue(viewModel.showConfirmation)
        XCTAssertFalse(api.capturedRequests.contains { $0.url?.path == "\(path)/cancel" })
        await viewModel.confirmAction()

        let warning = "Workshop accepted Cancel, but a print may still start. Check the printer."
        XCTAssertEqual(viewModel.printControls.feedback.map(\.message), [warning])
        XCTAssertEqual(viewModel.printControls.pendingKinds, [.pause])
        barrier.release()
        await pause.value
        let responses = viewModel.printControls.feedback
        XCTAssertEqual(responses.map(\.message), [warning, "Pause request accepted for Workshop. Check the printer to confirm."])
        XCTAssertEqual(responses.map(\.hasStartWarning), [true, false])
        XCTAssertEqual(responses.map(\.accepted), [true, true])
        XCTAssertEqual(api.capturedRequests.filter { $0.httpMethod == "POST" }.compactMap { $0.url?.path },
                       ["\(path)/pause", "\(path)/cancel"])
    }

    func testOnlyAcceptedCancelWithStructuredStartWarningChangesPrinterFeedback() {
        let warning = "Workshop accepted Cancel, but a print may still start. Check the printer."
        let normal = PrintControlFeedback(
            PrinterRunActionKind.cancel, printerName: "Workshop", result: .success(CommandResult(success: true, message: warning))
        )
        XCTAssertEqual(normal.message, "Cancel request accepted for Workshop. Check the printer to confirm.")
        XCTAssertFalse(normal.hasStartWarning)
        let rejected = PrintControlFeedback(
            PrinterRunActionKind.cancel, printerName: "Workshop",
            result: .success(CommandResult(success: false, message: warning, warningCode: "start_in_progress"))
        )
        XCTAssertEqual(rejected.message, "The cancellation request was rejected on Workshop. Check the printer before retrying.")
        XCTAssertFalse(rejected.hasStartWarning)
        let stop = PrintControlFeedback(
            PrinterRunActionKind.stop, printerName: "Workshop",
            result: .success(CommandResult(success: true, message: warning, warningCode: "start_in_progress"))
        )
        XCTAssertEqual(stop.message, "Stop request accepted for Workshop. Check the printer to confirm.")
        XCTAssertFalse(stop.hasStartWarning)
    }

    func testConfirmedCancelAndStopReachOutOfServicePrinterDuringPauseWithoutLosingFeedback() async throws {
        mockService.printerToReturn = try TestData.decodePrinter(from: TestJSON.printer
            .replacingOccurrences(of: "\"isEnabled\": true", with: "\"isEnabled\": false")
            .replacingOccurrences(of: "Prusa MK4", with: "Workshop"))
        await viewModel.loadPrinter()
        XCTAssertEqual(viewModel.printer?.isEnabled, false)
        XCTAssertTrue(viewModel.isPrinting)

        let barrier = AsyncBarrier()
        defer { barrier.close() }
        mockService.beforePause = { await barrier.arriveAndWait() }
        let pause = Task { await viewModel.pausePrinter() }
        await barrier.waitUntilArrived()

        viewModel.requestCancel()
        XCTAssertTrue(viewModel.showConfirmation)
        XCTAssertNil(mockService.cancelCalledWith)
        mockService.errorToThrow = NetworkError.serverErrorMessage(503, "Internal lease detail")
        await viewModel.confirmAction()
        XCTAssertEqual(mockService.cancelCalledWith, TestData.testUUID)
        XCTAssertEqual(viewModel.printControls.feedback.first?.message,
                       "Couldn’t confirm cancellation on Workshop. Check the printer before retrying.")
        mockService.errorToThrow = NetworkError.serverError(502)
        await viewModel.stopPrinter()
        XCTAssertEqual(mockService.stopCalledWith, TestData.testUUID)
        XCTAssertEqual(viewModel.printControls.pendingKinds, [.pause])

        mockService.errorToThrow = nil
        barrier.release()
        await pause.value
        let responses = viewModel.printControls.feedback
        XCTAssertEqual(responses.map(\.kind), [.cancel, .stop, .pause])
        XCTAssertEqual(responses.map(\.accepted), [false, false, true])
        XCTAssertTrue(responses.first(where: { $0.kind == .stop })?.message.contains("rejected on Workshop") == true)
        XCTAssertEqual(responses.last?.message, "Pause request accepted for Workshop. Check the printer to confirm.")
        XCTAssertTrue(viewModel.printControls.pendingKinds.isEmpty)
    }

    func testCancelConfirmationAndInFlightResponseDoNotMoveToAnotherServer() async throws {
        mockService.printerToReturn = try TestData.decodePrinter()
        await viewModel.loadPrinter()
        let barrier = AsyncBarrier()
        defer { barrier.close() }
        mockService.beforePause = { await barrier.arriveAndWait() }
        let pause = Task { await viewModel.pausePrinter() }
        await barrier.waitUntilArrived()
        viewModel.requestCancel()
        let replacement = MockPrinterService()
        viewModel.configure(printerService: replacement)
        await viewModel.confirmAction()
        barrier.release()
        await pause.value

        XCTAssertNil(replacement.cancelCalledWith)
        XCTAssertNil(replacement.getPrinterCalledWith)
        XCTAssertTrue(viewModel.printControls.feedback.isEmpty)
    }

    // MARK: - Filament Assignment (issue #2522, Vasquez review finding 7)

    /// `clearActiveSpoolAssignment()` must be assignment-only: it dispatches
    /// `setActiveSpool(spoolId: nil, ...)` and must NEVER also dispatch the
    /// physical `unloadFilament()` POST — that combined behavior belongs
    /// exclusively to `ejectFilament()`, reachable separately with distinct,
    /// truthful wording ("Eject Filament").
    func testClearActiveSpoolAssignmentClearsAssignmentWithoutPhysicalUnload() async throws {
        // Uses `printerMinimal`, not the default fixture: it carries a
        // non-empty `rowVersion`, required by `reviewedPrinterRowVersion()`
        // before either service call can dispatch.
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        await viewModel.clearActiveSpoolAssignment()

        guard let called = mockService.setActiveSpoolCalledWith else {
            XCTFail("setActiveSpool must be called")
            return
        }
        XCTAssertEqual(called.printerId, TestData.testUUID)
        XCTAssertNil(called.spoolId, "Assignment-only clear must pass a nil spoolId")
        XCTAssertNil(
            mockService.unloadFilamentCalledWith,
            "Assignment-only clear must never dispatch a physical unload"
        )
        XCTAssertNil(viewModel.actionError)
        XCTAssertFalse(viewModel.isPerformingAction)
    }

    /// `ejectFilament()` itself is unchanged and still performs the combined
    /// operation — this pins that its behavior did NOT silently change while
    /// `clearActiveSpoolAssignment()` was split out.
    func testEjectFilamentStillClearsAssignmentAndPhysicallyUnloads() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        await viewModel.ejectFilament()

        guard let called = mockService.setActiveSpoolCalledWith else {
            XCTFail("setActiveSpool must be called")
            return
        }
        XCTAssertEqual(called.printerId, TestData.testUUID)
        XCTAssertNil(called.spoolId)
        XCTAssertEqual(
            mockService.unloadFilamentCalledWith,
            TestData.testUUID,
            "Eject must still dispatch the physical unload"
        )
    }

    func testPhysicalFilamentCommandsRequireReportedSupportAndDoNotChangeAssignment() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        printer.isOnline = true
        printer.state = "ready"
        mockService.printerToReturn = printer
        var capabilities = PrinterBackendCapabilities.fallback(for: .moonraker)
        capabilities.supportsFilamentLoad = true
        capabilities.supportsFilamentUnload = true
        capabilities.verifiedSafety = VerifiedSafetyFixtures.discovery()
        mockService.capabilitiesToReturn = capabilities
        mockService.statusToReturn = VerifiedSafetyFixtures.status(id: printer.id, state: "ready")
        await viewModel.loadPrinter()
        await viewModel.loadFilamentCommandCapabilities()

        await viewModel.loadPhysicalFilament()
        await viewModel.unloadPhysicalFilament()

        XCTAssertEqual(mockService.physicalFilamentCalls, ["load", "unload"])
        XCTAssertEqual(mockService.loadFilamentCalledWith, TestData.testUUID)
        XCTAssertEqual(mockService.unloadFilamentCalledWith, TestData.testUUID)
        XCTAssertNil(mockService.setActiveSpoolCalledWith, "Physical unload must not unassign the spool.")
        XCTAssertNil(viewModel.actionError)
    }

    func testPhysicalFilamentCommandsDoNotRequireMeasuredTemperatureEvidence() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        printer.isOnline = true
        printer.state = nil
        mockService.printerToReturn = printer
        mockService.statusToReturn = VerifiedSafetyFixtures.status(id: printer.id, state: "ready")
        var capabilities = PrinterBackendCapabilities.fallback(for: .moonraker)
        capabilities.supportsFilamentLoad = true
        capabilities.supportsFilamentUnload = true
        capabilities.verifiedSafety = nil
        mockService.capabilitiesToReturn = capabilities
        var status = VerifiedSafetyFixtures.status(id: printer.id)
        status.safetyTelemetry?.measuredHotendTemperatureC.value = 219.9
        mockService.statusToReturn = status
        await viewModel.loadPrinter()
        await viewModel.loadFilamentCommandCapabilities()

        XCTAssertNil(viewModel.physicalFilamentCommandBlockedReason(for: .load))
        await viewModel.loadPhysicalFilament()
        XCTAssertEqual(mockService.physicalFilamentCalls, ["load"])

        status.safetyTelemetry?.measuredHotendTemperatureC.value = 220
        status.safetyTelemetry?.measuredHotendTemperatureC.observedAtUtc = Date()
        mockService.statusToReturn = status
        await viewModel.loadPrinter()
        XCTAssertNil(viewModel.physicalFilamentCommandBlockedReason(for: .load))
        await viewModel.loadPhysicalFilament()
        XCTAssertEqual(mockService.physicalFilamentCalls, ["load", "load"])
    }

    func testPhysicalFilamentCommandsFailClosedWhilePrintingOrWithoutBackendSupport() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        printer.isOnline = true
        printer.state = "printing"
        mockService.printerToReturn = printer
        var capabilities = PrinterBackendCapabilities.fallback(for: .moonraker)
        capabilities.supportsFilamentLoad = true
        capabilities.supportsFilamentUnload = true
        capabilities.verifiedSafety = VerifiedSafetyFixtures.discovery()
        mockService.capabilitiesToReturn = capabilities
        mockService.statusToReturn = VerifiedSafetyFixtures.status(id: printer.id, state: "printing")
        await viewModel.loadPrinter()
        await viewModel.loadFilamentCommandCapabilities()

        await viewModel.loadPhysicalFilament()
        await viewModel.unloadPhysicalFilament()

        XCTAssertTrue(mockService.physicalFilamentCalls.isEmpty)
        XCTAssertNil(viewModel.actionError, "Blocked commands are refused silently (#3548)")
        XCTAssertNotNil(viewModel.physicalFilamentCommandBlockedReason(for: .load), "Gating is unchanged")

        printer.state = "ready"
        mockService.printerToReturn = printer
        mockService.statusToReturn = VerifiedSafetyFixtures.status(id: printer.id, state: "ready")
        capabilities.supportsFilamentLoad = false
        capabilities.supportsFilamentUnload = false
        mockService.capabilitiesToReturn = capabilities
        await viewModel.loadPrinter()
        await viewModel.loadFilamentCommandCapabilities()

        await viewModel.loadPhysicalFilament()
        await viewModel.unloadPhysicalFilament()

        XCTAssertTrue(mockService.physicalFilamentCalls.isEmpty)
        XCTAssertNil(viewModel.actionError, "Blocked commands are refused silently (#3548)")
        XCTAssertEqual(viewModel.physicalFilamentCommandBlock(for: .load), .unsupported)
    }

    /// Shared fixture for tests that need a printer starting WITH an active
    /// spool assignment (used by both `clearActiveSpoolAssignment` and
    /// `ejectFilament`'s stale-snapshot-override regression tests).
    private static let assignedPrinterJSON = """
    {
        "id": "660e8400-e29b-41d4-a716-446655440001",
        "rowVersion": "AQIDBA==",
        "name": "Ender 3",
        "backend": "Moonraker",
        "backendPort": 7125,
        "inMaintenance": false,
        "isEnabled": true,
        "isOnline": true,
        "spoolInfo": {
            "hasActiveSpool": true,
            "activeSpoolId": 42
        }
    }
    """

    /// Hicks review finding 14: a confirmed server-side clear must survive a
    /// FAILED post-clear `loadPrinter()` refresh. `loadPrinter()`'s failure
    /// path leaves `printer` untouched, so without an explicit local
    /// override the pre-clear snapshot's `spoolInfo.hasActiveSpool == true`
    /// would win in `effectiveSpoolInfo` and resurrect the very assignment
    /// the server just confirmed cleared.
    func testClearActiveSpoolAssignmentOverridesStalePrinterSnapshotWhenReloadFails() async throws {
        let printer = try TestData.decodePrinter(from: Self.assignedPrinterJSON)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        guard let before = viewModel.effectiveSpoolInfo, before.hasActiveSpool else {
            XCTFail("Setup: printer must start with an active spool assignment")
            return
        }

        // The reload `clearActiveSpoolAssignment()` triggers must fail,
        // while `setActiveSpool` itself still succeeds.
        mockService.getHandler = { _ in throw NetworkError.invalidResponse }

        await viewModel.clearActiveSpoolAssignment()

        guard let called = mockService.setActiveSpoolCalledWith else {
            XCTFail("setActiveSpool must still be called")
            return
        }
        XCTAssertNil(called.spoolId)
        XCTAssertNil(mockService.unloadFilamentCalledWith)
        XCTAssertFalse(
            viewModel.effectiveSpoolInfo?.hasActiveSpool ?? true,
            "A confirmed server-side clear must not be resurrected by a failed post-clear reload"
        )
    }

    // MARK: - Guided-swap toolhead bind retired-session protection
    // (issue #2522, Hicks review finding 20)

    private func makeSpool(id: Int = 42) -> SpoolmanSpool {
        SpoolmanSpool(
            id: id,
            name: "PLA Spool",
            material: "PLA",
            colorHex: "#000000",
            inUse: false,
            filamentName: "PLA Spool",
            vendor: "TestVendor",
            registeredAt: nil,
            firstUsedAt: nil,
            lastUsedAt: nil,
            remainingWeightG: 750.0,
            initialWeightG: 1000.0,
            usedWeightG: 250.0,
            spoolWeightG: 200.0,
            remainingLengthMm: nil,
            usedLengthMm: nil,
            location: nil,
            lotNumber: nil,
            archived: false,
            price: nil,
            comment: nil,
            hasNfcTag: nil,
            usedPercent: nil,
            remainingPercent: nil
        )
    }

    /// Navigation-away: the view tears down (`isViewActive = false`, as
    /// `PrinterDetailView.onDisappear` does) WHILE the bind request is still
    /// in flight. The retired session must not still refresh the printer
    /// once the request completes, and the deactivation itself must clear
    /// `isPerformingAction` rather than leaving it stuck `true` forever on a
    /// view model nobody is observing anymore.
    func testBindToolheadSpoolSkipsRefreshAfterViewTornDownMidFlight() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        mockService.beforeBindToolheadSpool = { [weak viewModel] in
            await MainActor.run { viewModel?.isViewActive = false }
        }

        await viewModel.bindToolheadSpool(makeSpool(), at: 0)

        XCTAssertEqual(mockService.bindToolheadSpoolCalls.count, 1, "The in-flight request itself must still fire")
        XCTAssertEqual(
            mockService.getPrinterCallCount, 0,
            "A torn-down session must not refresh the printer after the bind completes"
        )
        XCTAssertFalse(viewModel.isPerformingAction)
    }

    /// ABA (issue #2522, Hicks review finding 24): the view deactivates
    /// THEN REACTIVATES — a materially different session — before the bind
    /// request's uncancellable network await resolves. A boolean-only
    /// `isViewActive` check would see `true` again at completion time and
    /// wrongly conclude this stale call still owns the current session;
    /// `actionLifecycleEpoch` (bumped on every activation-state transition)
    /// must still detect it and skip both the refresh and any busy-flag
    /// mutation — the reactivation transition itself is what already reset
    /// `isPerformingAction` for the NEW session, not this stale call's own
    /// tail check.
    func testBindToolheadSpoolSkipsRefreshAfterDeactivateReactivateABAMidFlight() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        mockService.beforeBindToolheadSpool = { [weak viewModel] in
            await MainActor.run {
                viewModel?.isViewActive = false
                viewModel?.isViewActive = true
            }
        }

        await viewModel.bindToolheadSpool(makeSpool(), at: 0)

        XCTAssertEqual(mockService.bindToolheadSpoolCalls.count, 1)
        XCTAssertEqual(
            mockService.getPrinterCallCount, 0,
            "A stale call surviving a deactivate/reactivate ABA cycle must not refresh the reactivated session"
        )
        XCTAssertFalse(
            viewModel.isPerformingAction,
            "The reactivated session must not be stranded with a busy flag the retired call no longer owns"
        )
    }

    /// Same-UUID/different-server: `configure(printerService:)` reassigns a
    /// DIFFERENT service instance for the SAME view (a supported, tested
    /// scenario elsewhere in this view model — server reconnect/hot-swap)
    /// WHILE the bind request against the OLD service is still in flight.
    /// The stale request's completion must not refresh through either the
    /// old (retired) or the newly reconfigured service, and the
    /// reconfiguration itself must clear `isPerformingAction` for the new
    /// session rather than leaving it stuck `true` (issue #2522, Hicks
    /// review finding 24 — "service replacement busy cleanup").
    func testBindToolheadSpoolSkipsRefreshAfterServiceReconfiguredMidFlight() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        let newService = MockPrinterService()
        newService.printerToReturn = printer
        mockService.beforeBindToolheadSpool = { [weak viewModel] in
            await MainActor.run { viewModel?.configure(printerService: newService) }
        }

        await viewModel.bindToolheadSpool(makeSpool(), at: 0)

        XCTAssertEqual(mockService.bindToolheadSpoolCalls.count, 1)
        XCTAssertEqual(
            mockService.getPrinterCallCount, 0,
            "The retired old service must not be refreshed after a mid-flight reconfigure"
        )
        XCTAssertEqual(
            newService.getPrinterCallCount, 0,
            "The new service must not be refreshed on behalf of an operation it never targeted"
        )
        XCTAssertFalse(
            viewModel.isPerformingAction,
            "The reconfigured session must not be stranded with a busy flag the retired call no longer owns"
        )
    }

    // MARK: - Generalized action authority: sibling actions, concurrency,
    // ABA (Frost directive following Hicks/Bishop review findings 24/25)
    //
    // `bindToolheadSpool`'s `ActionAuthority` (epoch + service identity,
    // `defer`-based busy cleanup) is now the SHARED implementation every
    // `printerService`-dispatching, `isPerformingAction`-tracking sibling
    // action uses: `ejectFilament`, `clearActiveSpoolAssignment`,
    // `setActiveSpool`, `loadSpoolById` (private, exercised via NFC scan),
    // and `performAction` (pause/resume/cancel/stop/emergencyStop). The two
    // tests below prove the generalization on a DIFFERENT sibling action
    // than the ones already covered above, and prove the specific hazard a
    // single-action epoch check cannot by itself rule out: two sibling
    // actions racing concurrently must not clobber each other's busy state.

    /// ABA on a sibling action, not `bindToolheadSpool`: `setActiveSpool`
    /// deactivates then REACTIVATES before its network await resolves.
    func testSetActiveSpoolSkipsRefreshAfterDeactivateReactivateABAMidFlight() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        // `setActiveSpool` requires `viewModel.printer` to already carry a
        // non-empty `rowVersion` (via `reviewedPrinterRowVersion()`) before
        // it can dispatch at all — without this, the ABA hook below would
        // never fire.
        await viewModel.loadPrinter()
        let baselineGetPrinterCallCount = mockService.getPrinterCallCount

        mockService.beforeSetActiveSpool = { [weak viewModel] in
            await MainActor.run {
                viewModel?.isViewActive = false
                viewModel?.isViewActive = true
            }
        }

        await viewModel.setActiveSpool(makeSpool())

        XCTAssertNotNil(mockService.setActiveSpoolCalledWith, "The in-flight request itself must still fire")
        XCTAssertEqual(
            mockService.getPrinterCallCount, baselineGetPrinterCallCount,
            "A stale call surviving a deactivate/reactivate ABA cycle must not refresh the reactivated session"
        )
        XCTAssertFalse(
            viewModel.isPerformingAction,
            "The reactivated session must not be stranded with a busy flag the retired call no longer owns"
        )
    }

    /// Concurrent sibling actions: `bindToolheadSpool` (operation A, against
    /// the OLD service) is still in flight when a `configure(printerService:)`
    /// hot-swap occurs — a lifecycle event unrelated to A itself — and
    /// `setActiveSpool` (operation B, against the NEW service) starts and is
    /// ALSO still in flight when A's stale, now-authority-less network call
    /// finally resolves. A's stale completion must not clear
    /// `isPerformingAction` out from under B, which still legitimately owns
    /// it; only B's own completion may do so.
    func testStaleOperationCompletionDoesNotClobberConcurrentSiblingActionsBusyState() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        let newService = MockPrinterService()
        newService.printerToReturn = printer

        // `setActiveSpool` (operation B, below) requires `viewModel.printer`
        // to already carry a non-empty `rowVersion` before it can dispatch
        // at all — without this, B's mock hook would never fire and this
        // test would hang forever waiting on `bEntered`.
        await viewModel.loadPrinter()
        let baselineOldServiceGetPrinterCallCount = mockService.getPrinterCallCount

        let aEntered = ShiftTaskResultGate<Void>()
        let aRelease = ShiftTaskResultGate<Void>()
        mockService.beforeBindToolheadSpool = {
            await aEntered.succeed(())
            _ = try? await aRelease.wait()
        }

        let aTask = Task { await viewModel.bindToolheadSpool(makeSpool(id: 1), at: 0) }
        _ = try await aEntered.wait()
        XCTAssertTrue(viewModel.isPerformingAction, "Setup: operation A must be genuinely in flight")

        // An unrelated lifecycle event: the server is hot-swapped WHILE A is
        // still suspended in its network await. This revokes A's RESULT/
        // REFRESH authority, but must NOT touch busy-state tracking — A's
        // own token remains held until A's own completion releases it, so
        // busy correctly stays `true` straight through this reconfigure
        // (a later Hicks review round: an earlier revision force-cleared
        // the shared boolean here, which is exactly the same hazard the
        // per-operation token set now replaces).
        viewModel.configure(printerService: newService)
        XCTAssertTrue(
            viewModel.isPerformingAction,
            "A's own outstanding token must keep busy true across an unrelated reconfigure, not be reset by the transition itself"
        )

        let bEntered = ShiftTaskResultGate<Void>()
        let bRelease = ShiftTaskResultGate<Void>()
        newService.beforeSetActiveSpool = {
            await bEntered.succeed(())
            _ = try? await bRelease.wait()
        }

        let bTask = Task { await viewModel.setActiveSpool(makeSpool(id: 2)) }
        _ = try await bEntered.wait()
        XCTAssertTrue(viewModel.isPerformingAction, "Setup: operation B must be genuinely in flight")

        // Release A. Its stale completion must detect it lost RESULT/REFRESH
        // authority (the epoch moved on when B's host service was
        // reconfigured above) and skip refreshing — but releasing A's OWN
        // token must not clear B's separate token.
        await aRelease.succeed(())
        await aTask.value
        XCTAssertTrue(
            viewModel.isPerformingAction,
            "Operation A's own token release must not clobber operation B's separate token while B is still genuinely in flight"
        )
        XCTAssertEqual(
            mockService.getPrinterCallCount, baselineOldServiceGetPrinterCallCount,
            "Operation A must not refresh through the retired old service"
        )

        // Release B. Its own, still-current completion must clear the flag.
        await bRelease.succeed(())
        await bTask.value
        XCTAssertFalse(
            viewModel.isPerformingAction,
            "Operation B's own legitimate completion must clear the busy flag it still owns"
        )
        XCTAssertEqual(newService.getPrinterCallCount, 1, "Operation B must refresh through the service it actually targeted")
    }

    /// Same-service, SAME epoch Emergency Stop overlap (Hicks review
    /// finding: per-operation busy identity) — completion order 1: the
    /// ordinary filament action (`setActiveSpool`) finishes FIRST while
    /// Emergency Stop is still in flight. Deliberately does NOT reconfigure
    /// or deactivate between the two: `ActionAuthority`'s epoch/service
    /// identity are IDENTICAL for both calls, so only the per-operation
    /// token set can tell them apart. `setActiveSpool`'s own completion
    /// must not clear busy while Emergency Stop — a materially different,
    /// still-outstanding operation against the exact same session — is
    /// still genuinely in flight.
    func testSameServiceEmergencyStopOverlapFilamentActionCompletesFirstKeepsBusyUntilEmergencyStopCompletes() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        let spoolEntered = ShiftTaskResultGate<Void>()
        let spoolRelease = ShiftTaskResultGate<Void>()
        mockService.beforeSetActiveSpool = {
            await spoolEntered.succeed(())
            _ = try? await spoolRelease.wait()
        }
        let spoolTask = Task { await viewModel.setActiveSpool(makeSpool(id: 1)) }
        _ = try await spoolEntered.wait()
        XCTAssertTrue(viewModel.isPerformingAction, "Setup: the filament action must be genuinely in flight")

        let stopEntered = ShiftTaskResultGate<Void>()
        let stopRelease = ShiftTaskResultGate<Void>()
        mockService.beforeEmergencyStop = {
            await stopEntered.succeed(())
            _ = try? await stopRelease.wait()
        }
        viewModel.requestEmergencyStop()
        let stopTask = Task { await viewModel.confirmAction() }
        _ = try await stopEntered.wait()
        XCTAssertTrue(
            viewModel.isPerformingAction,
            "Setup: Emergency Stop must ALSO be genuinely in flight, overlapping the filament action"
        )

        // Complete the filament action FIRST. Ordinary/filament actions and
        // Emergency Stop must both stay disabled (busy) throughout, since
        // Emergency Stop is still outstanding.
        await spoolRelease.succeed(())
        await spoolTask.value
        XCTAssertTrue(
            viewModel.isPerformingAction,
            "The filament action's own completion must not clear busy while Emergency Stop is still genuinely in flight"
        )

        // Complete Emergency Stop. Only NOW may busy clear.
        await stopRelease.succeed(())
        await stopTask.value
        XCTAssertFalse(
            viewModel.isPerformingAction,
            "Busy must clear once every overlapping operation has completed"
        )
    }

    /// Same scenario, REVERSED completion order: Emergency Stop finishes
    /// FIRST while the ordinary filament action is still in flight.
    func testSameServiceEmergencyStopOverlapEmergencyStopCompletesFirstKeepsBusyUntilFilamentActionCompletes() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        let spoolEntered = ShiftTaskResultGate<Void>()
        let spoolRelease = ShiftTaskResultGate<Void>()
        mockService.beforeSetActiveSpool = {
            await spoolEntered.succeed(())
            _ = try? await spoolRelease.wait()
        }
        let spoolTask = Task { await viewModel.setActiveSpool(makeSpool(id: 1)) }
        _ = try await spoolEntered.wait()
        XCTAssertTrue(viewModel.isPerformingAction, "Setup: the filament action must be genuinely in flight")

        let stopEntered = ShiftTaskResultGate<Void>()
        let stopRelease = ShiftTaskResultGate<Void>()
        mockService.beforeEmergencyStop = {
            await stopEntered.succeed(())
            _ = try? await stopRelease.wait()
        }
        viewModel.requestEmergencyStop()
        let stopTask = Task { await viewModel.confirmAction() }
        _ = try await stopEntered.wait()
        XCTAssertTrue(
            viewModel.isPerformingAction,
            "Setup: Emergency Stop must ALSO be genuinely in flight, overlapping the filament action"
        )

        // Complete Emergency Stop FIRST this time. Busy must stay true: the
        // filament action is still genuinely outstanding.
        await stopRelease.succeed(())
        await stopTask.value
        XCTAssertTrue(
            viewModel.isPerformingAction,
            "Emergency Stop's own completion must not clear busy while the filament action is still genuinely in flight"
        )

        // Complete the filament action. Only NOW may busy clear.
        await spoolRelease.succeed(())
        await spoolTask.value
        XCTAssertFalse(
            viewModel.isPerformingAction,
            "Busy must clear once every overlapping operation has completed"
        )
    }

    /// Bishop review: same-service, same-epoch Pause + Emergency Stop
    /// overlap — a DIFFERENT `performAction`-routed pair than the filament-
    /// action tests above, both dispatched via `performAction` itself.
    /// Completion order 1: Pause finishes FIRST while Emergency Stop is
    /// still in flight.
    func testSameServicePauseAndEmergencyStopOverlapPauseCompletesFirstKeepsBusyUntilEmergencyStopCompletes() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        let pauseEntered = ShiftTaskResultGate<Void>()
        let pauseRelease = ShiftTaskResultGate<Void>()
        mockService.beforePause = {
            await pauseEntered.succeed(())
            _ = try? await pauseRelease.wait()
        }
        let pauseTask = Task { await viewModel.pausePrinter() }
        _ = try await pauseEntered.wait()
        XCTAssertTrue(viewModel.isPerformingAction, "Setup: Pause must be genuinely in flight")

        let stopEntered = ShiftTaskResultGate<Void>()
        let stopRelease = ShiftTaskResultGate<Void>()
        mockService.beforeEmergencyStop = {
            await stopEntered.succeed(())
            _ = try? await stopRelease.wait()
        }
        viewModel.requestEmergencyStop()
        let stopTask = Task { await viewModel.confirmAction() }
        _ = try await stopEntered.wait()
        XCTAssertTrue(
            viewModel.isPerformingAction,
            "Setup: Emergency Stop must ALSO be genuinely in flight, overlapping Pause"
        )

        await pauseRelease.succeed(())
        await pauseTask.value
        XCTAssertTrue(
            viewModel.isPerformingAction,
            "Pause's own completion must not clear busy while Emergency Stop is still genuinely in flight"
        )
        XCTAssertEqual(viewModel.printControls.pendingKinds, [.emergencyStop])
        mockService.emergencyStopErrorToThrow = NetworkError.serverError(503)

        await stopRelease.succeed(())
        await stopTask.value
        XCTAssertEqual(viewModel.printControls.feedback.map(\.kind), [.pause])
        XCTAssertEqual(viewModel.actionError,
                       "Couldn’t confirm Emergency Stop on Ender 3. Check the printer before retrying.")
        XCTAssertFalse(
            viewModel.isPerformingAction,
            "Busy must clear once every overlapping operation has completed"
        )
    }

    /// Same scenario, REVERSED completion order: Emergency Stop finishes
    /// FIRST while Pause is still in flight.
    func testSameServicePauseAndEmergencyStopOverlapEmergencyStopCompletesFirstKeepsBusyUntilPauseCompletes() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        let pauseEntered = ShiftTaskResultGate<Void>()
        let pauseRelease = ShiftTaskResultGate<Void>()
        mockService.beforePause = {
            await pauseEntered.succeed(())
            _ = try? await pauseRelease.wait()
        }
        let pauseTask = Task { await viewModel.pausePrinter() }
        _ = try await pauseEntered.wait()
        XCTAssertTrue(viewModel.isPerformingAction, "Setup: Pause must be genuinely in flight")

        let stopEntered = ShiftTaskResultGate<Void>()
        let stopRelease = ShiftTaskResultGate<Void>()
        mockService.beforeEmergencyStop = {
            await stopEntered.succeed(())
            _ = try? await stopRelease.wait()
        }
        viewModel.requestEmergencyStop()
        let stopTask = Task { await viewModel.confirmAction() }
        _ = try await stopEntered.wait()
        XCTAssertTrue(
            viewModel.isPerformingAction,
            "Setup: Emergency Stop must ALSO be genuinely in flight, overlapping Pause"
        )

        await stopRelease.succeed(())
        await stopTask.value
        XCTAssertTrue(
            viewModel.isPerformingAction,
            "Emergency Stop's own completion must not clear busy while Pause is still genuinely in flight"
        )
        XCTAssertEqual(viewModel.printControls.pendingKinds, [.pause])
        XCTAssertEqual(viewModel.printControls.feedback.map(\.message),
                       ["Emergency Stop request accepted for Ender 3. Check the printer to confirm."])
        XCTAssertNil(viewModel.actionError)

        await pauseRelease.succeed(())
        await pauseTask.value
        XCTAssertEqual(viewModel.printControls.feedback.map(\.kind), [.emergencyStop, .pause])
        XCTAssertFalse(
            viewModel.isPerformingAction,
            "Busy must clear once every overlapping operation has completed"
        )
    }

    // MARK: - Eject silent gate (#3548)

    /// Eject is disabled while offline or printing; it never explains why
    /// through `actionError`.
    func testCanEjectFilamentOnlyWhenOnlineIdleWithoutAlert() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        for (isOnline, state, expected) in [
            (false, "idle", false), (true, "printing", false), (true, "paused", false), (true, "idle", true)
        ] {
            printer.isOnline = isOnline
            printer.state = state
            mockService.printerToReturn = printer
            await viewModel.loadPrinter()
            XCTAssertEqual(viewModel.canEjectFilament, expected, "online=\(isOnline) state=\(state)")
            XCTAssertNil(viewModel.actionError, "online=\(isOnline) state=\(state): no blocked-reason alert")
        }
    }

    /// Eject was available when the dialog opened, then the printer changed
    /// state: confirming must neither dispatch nor raise an alert (#3548).
    func testRacedEjectConfirmationRefusesSilently() async throws {
        var printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        for (isOnline, state) in [(false, "idle"), (true, "printing"), (true, "paused")] {
            printer.isOnline = true
            printer.state = "idle"
            mockService.printerToReturn = printer
            await viewModel.loadPrinter()
            XCTAssertTrue(viewModel.canEjectFilament, "Eject must be available when the dialog opens")

            printer.isOnline = isOnline
            printer.state = state
            mockService.printerToReturn = printer
            await viewModel.loadPrinter()

            XCTAssertNil(viewModel.confirmEjectFilament(), "online=\(isOnline) state=\(state): must refuse")
            XCTAssertNil(mockService.setActiveSpoolCalledWith, "online=\(isOnline) state=\(state): no dispatch")
            XCTAssertNil(mockService.unloadFilamentCalledWith, "online=\(isOnline) state=\(state): no dispatch")
            XCTAssertNil(viewModel.actionError, "online=\(isOnline) state=\(state): no blocked-reason alert")
        }

        printer.isOnline = true
        printer.state = "idle"
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        await viewModel.confirmEjectFilament()?.value
        XCTAssertEqual(mockService.unloadFilamentCalledWith, TestData.testUUID, "Idle confirmation still ejects")
    }

    // MARK: - Eject physical-unload safety (Bishop review finding)

    /// The physical unload leg of `ejectFilament()` must ALWAYS complete
    /// once the assignment-clear leg has already succeeded, even if this
    /// call's result/refresh authority is lost BETWEEN the two legs (a
    /// deactivate/reactivate ABA cycle here) — never silently skipped.
    func testEjectFilamentCompletesPhysicalUnloadEvenAfterAuthorityLostBetweenLegs() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        // `ejectFilament`'s first leg requires `viewModel.printer` to
        // already carry a non-empty `rowVersion` before it can dispatch at
        // all — without this it throws before the mock hook below ever
        // fires.
        await viewModel.loadPrinter()
        mockService.beforeUnloadFilament = { [weak viewModel] in
            await MainActor.run {
                viewModel?.isViewActive = false
                viewModel?.isViewActive = true
            }
        }

        await viewModel.ejectFilament()

        XCTAssertNotNil(mockService.setActiveSpoolCalledWith, "The assignment-clear leg must have fired")
        XCTAssertEqual(
            mockService.unloadFilamentCalledWith, TestData.testUUID,
            "The physical unload leg must still complete despite authority loss between the two legs"
        )
    }

    /// If the physical unload leg itself fails AFTER the assignment was
    /// already cleared, that must be surfaced as an explicit error — never
    /// silently swallowed — regardless of this call's own result/refresh
    /// authority.
    func testEjectFilamentSurfacesExplicitErrorWhenPhysicalUnloadFailsAfterAssignmentCleared() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        mockService.unloadFilamentErrorToThrow = NetworkError.invalidResponse

        await viewModel.ejectFilament()

        XCTAssertNotNil(mockService.setActiveSpoolCalledWith, "The assignment-clear leg must have fired and succeeded")
        XCTAssertEqual(mockService.unloadFilamentCalledWith, TestData.testUUID, "The physical unload leg must still have been attempted")
        let error = try XCTUnwrap(viewModel.actionError)
        XCTAssertTrue(
            error.contains("assignment cleared"),
            "The error must explicitly say the assignment was already cleared, not just that the unload failed: \(error)"
        )
    }

    /// Safety precedence (issue #2522, Vasquez review finding — CRITICAL):
    /// Emergency Stop, engaged BETWEEN eject's two legs (right as the
    /// assignment-clear leg resolves, simulated via the mock hook below,
    /// before the physical-unload leg would otherwise dispatch), must
    /// preempt the physical unload rather than letting it proceed — never
    /// silently: the operator must still see an explicit message.
    func testEjectFilamentSkipsPhysicalUnloadWhenEmergencyStopEngagedBetweenLegs() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        mockService.beforeSetActiveSpool = { [weak viewModel] in
            await MainActor.run { viewModel?.engageEmergencyStopSafetyOverrideForTesting() }
        }

        await viewModel.ejectFilament()

        XCTAssertNotNil(mockService.setActiveSpoolCalledWith, "The assignment-clear leg must still have fired and succeeded")
        XCTAssertNil(
            mockService.unloadFilamentCalledWith,
            "The physical unload must NOT be sent once Emergency Stop has been engaged"
        )
        let error = try XCTUnwrap(viewModel.actionError)
        XCTAssertTrue(
            error.contains("Emergency Stop"),
            "The error must explicitly name Emergency Stop as the reason the unload was withheld, not silently return: \(error)"
        )
    }

    /// Bishop review finding (parity with `clearActiveSpoolAssignment()`'s
    /// own Hicks review finding 14 fix): the assignment is ALREADY cleared
    /// server-side once the first leg succeeds, so the local
    /// `printer.spoolInfo` snapshot must be reconciled immediately — before
    /// Emergency Stop preempts the physical unload — not left showing an
    /// assigned spool the server no longer has recorded.
    func testEjectFilamentOverridesStalePrinterSnapshotWhenEmergencyStopPreemptsUnload() async throws {
        let printer = try TestData.decodePrinter(from: Self.assignedPrinterJSON)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        guard let before = viewModel.effectiveSpoolInfo, before.hasActiveSpool else {
            XCTFail("Setup: printer must start with an active spool assignment")
            return
        }
        mockService.beforeSetActiveSpool = { [weak viewModel] in
            await MainActor.run { viewModel?.engageEmergencyStopSafetyOverrideForTesting() }
        }

        await viewModel.ejectFilament()

        XCTAssertFalse(
            viewModel.effectiveSpoolInfo?.hasActiveSpool ?? true,
            "The local snapshot must show the assignment cleared even though Emergency Stop preempted the physical unload"
        )
    }

    /// Same parity fix, different early-return path: the physical unload
    /// leg itself fails AFTER the assignment was already cleared. The local
    /// snapshot must still be reconciled, not left showing a stale
    /// assignment.
    func testEjectFilamentOverridesStalePrinterSnapshotWhenPhysicalUnloadFails() async throws {
        let printer = try TestData.decodePrinter(from: Self.assignedPrinterJSON)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        guard let before = viewModel.effectiveSpoolInfo, before.hasActiveSpool else {
            XCTFail("Setup: printer must start with an active spool assignment")
            return
        }
        mockService.unloadFilamentErrorToThrow = NetworkError.invalidResponse

        await viewModel.ejectFilament()

        XCTAssertFalse(
            viewModel.effectiveSpoolInfo?.hasActiveSpool ?? true,
            "The local snapshot must show the assignment cleared even though the physical unload leg failed"
        )
    }

    /// Hicks review finding: the local `printer.spoolInfo` reconciliation
    /// above must be GATED on `hasActionAuthority`, not unconditional. If
    /// `configure(printerService:)` hot-swaps mid-flight, a NEWER session
    /// may already have published its OWN active-spool truth (e.g. via a
    /// fresh `loadPrinter()`/live update) between eject's assignment-clear
    /// leg succeeding (against the OLD, now-retired service) and this
    /// point. The retired eject must not overwrite that with stale
    /// "cleared" state.
    func testEjectFilamentDoesNotOverwriteReplacementServicesPublishedSpoolStateAfterHotSwap() async throws {
        let printer = try TestData.decodePrinter(from: Self.assignedPrinterJSON)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        guard let before = viewModel.effectiveSpoolInfo, before.hasActiveSpool else {
            XCTFail("Setup: printer must start with an active spool assignment")
            return
        }

        let newService = MockPrinterService()
        newService.printerToReturn = printer
        mockService.beforeSetActiveSpool = { [weak viewModel] in
            await MainActor.run {
                guard let viewModel else { return }
                // The replacement session hot-swaps in and publishes its
                // OWN active spool — simulating a fresh loadPrinter()/live
                // update that completed for the NEW session WHILE the
                // retired eject (targeting the OLD service) was still
                // suspended in its own network call.
                viewModel.configure(printerService: newService)
                if var updatedPrinter = viewModel.printer {
                    updatedPrinter.spoolInfo = PrinterSpoolInfo(hasActiveSpool: true, activeSpoolId: 99)
                    viewModel.printer = updatedPrinter
                }
            }
        }

        await viewModel.ejectFilament()

        XCTAssertEqual(
            viewModel.effectiveSpoolInfo?.activeSpoolId, 99,
            "A retired eject must not overwrite the replacement session's own published spool state"
        )
        XCTAssertTrue(
            viewModel.effectiveSpoolInfo?.hasActiveSpool ?? false,
            "The replacement session's active spool must remain visible, not clobbered by the retired eject's stale clear"
        )
    }

    /// Bishop review finding: `lastSetSpoolInfo` (this view model's OWN
    /// internal optimistic-state cache, never written by a replacement
    /// service and never reset by a refresh) must be cleared
    /// UNCONDITIONALLY, not gated on `hasActionAuthority` like
    /// `printer.spoolInfo` correctly is. A STALE `lastSetSpoolInfo` left
    /// over from an earlier successful assignment, if not cleared by a
    /// hot-swapped eject, would resurface once the REPLACEMENT session's
    /// own refresh reports `hasActiveSpool: false` — `effectiveSpoolInfo`
    /// falls through to `lastSetSpoolInfo ?? printer?.spoolInfo` in exactly
    /// that case.
    func testEjectFilamentClearsStaleLastSetSpoolInfoEvenAfterHotSwapWhenReplacementPublishesCleared() async throws {
        let printer = try TestData.decodePrinter(from: Self.assignedPrinterJSON)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        // Establish a STALE `lastSetSpoolInfo` via a normal, successful
        // assignment BEFORE the hot-swap below — `setActiveSpool` sets it
        // internally on success.
        await viewModel.setActiveSpool(makeSpool(id: 7))
        guard let staleBefore = viewModel.effectiveSpoolInfo, staleBefore.hasActiveSpool else {
            XCTFail("Setup: a stale lastSetSpoolInfo must be recorded before the hot-swap")
            return
        }

        let newService = MockPrinterService()
        newService.printerToReturn = printer
        mockService.beforeSetActiveSpool = { [weak viewModel] in
            await MainActor.run {
                guard let viewModel else { return }
                viewModel.configure(printerService: newService)
                // The replacement session's own refresh concludes there is
                // NO active spool.
                if var updatedPrinter = viewModel.printer {
                    updatedPrinter.spoolInfo = PrinterSpoolInfo(hasActiveSpool: false)
                    viewModel.printer = updatedPrinter
                }
            }
        }

        await viewModel.ejectFilament()

        XCTAssertFalse(
            viewModel.effectiveSpoolInfo?.hasActiveSpool ?? true,
            "A stale lastSetSpoolInfo from before the hot-swap must not resurrect an active spool once the replacement session reports none"
        )
    }

    // MARK: - actionError Observability (Hicks review finding — the
    // #2400 `@Observable` trap)

    /// `operationErrorMessages`/`operationErrorOrder` (which
    /// `actionError`'s computed getter reads) must NOT be
    /// `@ObservationIgnored`, or SwiftUI would never re-evaluate
    /// `actionError` on a path that mutates nothing else observable
    /// alongside it. `markPrinterReady()`'s missing-status early return is
    /// exactly such a path: it sets an error and returns BEFORE ever
    /// calling `beginBusyToken()`, so `activeActionTokens` — which IS
    /// tracked, and whose own mutation is what incidentally masked this bug
    /// on every OTHER sibling action's error path — never changes here at
    /// all. The failing pass leaves every other observable property
    /// untouched, so the invalidation below can only have come from the
    /// error storage itself.
    func testActionErrorObservationInvalidatesOnSetWithoutAnyBusyTokenChange() async throws {
        let invalidated = expectation(description: "actionError observation fired on set")
        withObservationTracking {
            _ = viewModel.actionError
        } onChange: {
            invalidated.fulfill()
        }

        await viewModel.markPrinterReady()

        await fulfillment(of: [invalidated], timeout: 2)
        XCTAssertEqual(viewModel.actionError, "Refresh the auto-dispatch status before confirming.")
    }

    /// Same trap, the clearing direction: dismissing the alert
    /// (`viewModel.actionError = nil`) must also invalidate Observation.
    func testActionErrorObservationInvalidatesOnClear() async throws {
        await viewModel.markPrinterReady()
        XCTAssertNotNil(viewModel.actionError, "precondition: an error is already recorded")

        let invalidated = expectation(description: "actionError observation fired on clear")
        withObservationTracking {
            _ = viewModel.actionError
        } onChange: {
            invalidated.fulfill()
        }

        viewModel.actionError = nil

        await fulfillment(of: [invalidated], timeout: 2)
        XCTAssertNil(viewModel.actionError)
    }

    // MARK: - Concurrent error preservation (Hicks review finding: a single
    // shared `actionError` let two concurrent operations silently clobber
    // each other's error message)

    /// Both eject AND Emergency Stop are genuinely concurrent and BOTH
    /// fail. Completion order 1: eject completes FIRST. Emergency Stop's
    /// own error, set when it completes SECOND, must not be lost, and it
    /// must not clobber eject's own error either.
    func testConcurrentFailingEjectAndEmergencyStopPreserveBothErrorsWhenEjectCompletesFirst() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        // Eject's first leg (`setActiveSpool`) fails via the shared
        // `errorToThrow`; Emergency Stop fails via its OWN dedicated error
        // so the two produce DISTINGUISHABLE messages.
        mockService.errorToThrow = NetworkError.invalidResponse
        mockService.emergencyStopErrorToThrow = NetworkError.serverErrorMessage(502, "Internal detail")

        let ejectEntered = ShiftTaskResultGate<Void>()
        let ejectRelease = ShiftTaskResultGate<Void>()
        mockService.beforeSetActiveSpool = {
            await ejectEntered.succeed(())
            _ = try? await ejectRelease.wait()
        }
        let ejectTask = Task { await viewModel.ejectFilament() }
        _ = try await ejectEntered.wait()

        let stopEntered = ShiftTaskResultGate<Void>()
        let stopRelease = ShiftTaskResultGate<Void>()
        mockService.beforeEmergencyStop = {
            await stopEntered.succeed(())
            _ = try? await stopRelease.wait()
        }
        viewModel.requestEmergencyStop()
        let stopTask = Task { await viewModel.confirmAction() }
        _ = try await stopEntered.wait()

        // Eject completes FIRST.
        await ejectRelease.succeed(())
        await ejectTask.value
        let afterEject = try XCTUnwrap(viewModel.actionError)
        XCTAssertTrue(
            afterEject.contains("Invalid server response"),
            "Eject's own error must be visible immediately after it completes: \(afterEject)"
        )

        // Emergency Stop completes SECOND — must not clobber eject's error.
        await stopRelease.succeed(())
        await stopTask.value
        let combined = try XCTUnwrap(viewModel.actionError)
        XCTAssertTrue(
            combined.contains("Invalid server response"),
            "Eject's error must survive Emergency Stop completing second: \(combined)"
        )
        XCTAssertTrue(
            combined.contains("The Emergency Stop request was rejected on Ender 3."),
            "Emergency Stop's own error must also be present, not lost: \(combined)"
        )
    }

    /// Same scenario, REVERSED completion order: Emergency Stop completes
    /// FIRST. Eject's own error, set when it completes SECOND, must not be
    /// lost, and it must not clobber Emergency Stop's error either.
    func testConcurrentFailingEjectAndEmergencyStopPreserveBothErrorsWhenEmergencyStopCompletesFirst() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        mockService.errorToThrow = NetworkError.invalidResponse
        mockService.emergencyStopErrorToThrow = NetworkError.serverErrorMessage(502, "Internal detail")

        let ejectEntered = ShiftTaskResultGate<Void>()
        let ejectRelease = ShiftTaskResultGate<Void>()
        mockService.beforeSetActiveSpool = {
            await ejectEntered.succeed(())
            _ = try? await ejectRelease.wait()
        }
        let ejectTask = Task { await viewModel.ejectFilament() }
        _ = try await ejectEntered.wait()

        let stopEntered = ShiftTaskResultGate<Void>()
        let stopRelease = ShiftTaskResultGate<Void>()
        mockService.beforeEmergencyStop = {
            await stopEntered.succeed(())
            _ = try? await stopRelease.wait()
        }
        viewModel.requestEmergencyStop()
        let stopTask = Task { await viewModel.confirmAction() }
        _ = try await stopEntered.wait()

        // Emergency Stop completes FIRST this time.
        await stopRelease.succeed(())
        await stopTask.value
        let afterStop = try XCTUnwrap(viewModel.actionError)
        XCTAssertTrue(
            afterStop.contains("The Emergency Stop request was rejected on Ender 3."),
            "Emergency Stop's own error must be visible immediately after it completes: \(afterStop)"
        )

        // Eject completes SECOND — must not clobber Emergency Stop's error.
        await ejectRelease.succeed(())
        await ejectTask.value
        let combined = try XCTUnwrap(viewModel.actionError)
        XCTAssertTrue(
            combined.contains("The Emergency Stop request was rejected on Ender 3."),
            "Emergency Stop's error must survive eject completing second: \(combined)"
        )
        XCTAssertTrue(
            combined.contains("Invalid server response"),
            "Eject's own error must also be present, not lost: \(combined)"
        )
    }

    // MARK: - Pull-to-refresh transition-during-refresh (issue #2522, Hicks
    // review finding 23)

    /// `PrinterDetailViewLifecycle.refresh` must re-evaluate its caller's
    /// CURRENT page/scene state when it finally applies
    /// `setSnapshotPollingAllowed`, not a value captured before its
    /// `loadPrinter()` await — a pull-to-refresh can leave that await in
    /// flight for a while, long enough for the operator to switch from the
    /// Status page (foreground for the camera) to Controls (not) or back.
    func testRefreshAppliesSnapshotPollingStateAsOfCompletionNotAsOfStart() async throws {
        let printer = try TestData.decodePrinter(from: TestJSON.printerMinimal)
        let gate = ShiftTaskResultGate<Printer>()
        let script = ScriptedCanonicalResult<Printer>([.gated(gate)])
        mockService.getHandler = { _ in try await script.next() }
        let coverageViewModel = PrinterFilamentCoverageViewModel(printerId: TestData.testUUID)

        // Mirrors `PrinterDetailView.isStatusPageForeground` at the moment
        // refresh STARTS: the Status page is foreground, so polling should
        // resume once refresh concludes — UNLESS the operator switches away
        // before it does, below.
        var isStatusPageForegroundNow = true

        let refreshTask = Task {
            await PrinterDetailViewLifecycle.refresh(
                viewModel: viewModel,
                coverageViewModel: coverageViewModel,
                refreshCoverage: false,
                snapshotPollingAllowed: { isStatusPageForegroundNow }
            )
        }
        await script.waitForCallCount(1)

        // The operator switches to the Controls page while `loadPrinter()`'s
        // network request is still in flight.
        isStatusPageForegroundNow = false

        await gate.succeed(printer)
        await refreshTask.value

        XCTAssertFalse(
            viewModel.isSnapshotPollingActive,
            "Refresh must apply the CURRENT (post-switch) page state, not the state captured when refresh started"
        )
    }

    // MARK: - Destructive Action Confirmation

    func testRequestCancelShowsConfirmation() {
        viewModel.requestCancel()

        XCTAssertTrue(viewModel.showConfirmation)
        XCTAssertNotNil(viewModel.pendingAction)
        if case .cancelPrint = viewModel.pendingAction {
            // Expected
        } else {
            XCTFail("Expected .cancelPrint pending action")
        }
    }

    func testRequestEmergencyStopShowsConfirmation() {
        viewModel.requestEmergencyStop()

        XCTAssertTrue(viewModel.showConfirmation)
        if case .emergencyStop = viewModel.pendingAction {
            // Expected
        } else {
            XCTFail("Expected .emergencyStop pending action")
        }
    }

    func testConfirmedEmergencyStopReportsNegativeRejectedUnknownAndAccessFailuresWithoutReplay() async throws {
        let api = MockAPIClient()
        viewModel.configure(printerService: PrinterService(apiClient: api.apiClient))
        viewModel.printer = try TestData.decodePrinter()
        let rejection = "The Emergency Stop request was rejected on Prusa MK4. Check the printer before retrying."
        let access = "Couldn’t send the Emergency Stop request to Prusa MK4. Refresh and check printer access."
        for (code, message) in [
            (200, rejection),
            (502, rejection),
            (503, "Couldn’t confirm Emergency Stop on Prusa MK4. Check the printer before retrying."),
            (403, access),
            (404, access)
        ] {
            api.reset()
            api.stubResponse(json: #"{"success":false,"message":"Internal detail"}"#, statusCode: code)
            viewModel.requestEmergencyStop()
            XCTAssertTrue(viewModel.showConfirmation)
            XCTAssertTrue(api.capturedRequests.isEmpty)
            await viewModel.confirmAction()

            XCTAssertEqual(api.capturedRequests.compactMap { $0.url?.path },
                           ["/api/printers/\(TestData.testUUID)/emergency-stop"])
            XCTAssertEqual(viewModel.actionError, message, "HTTP \(code)")
            XCTAssertTrue(viewModel.printControls.feedback.isEmpty)
            XCTAssertTrue(viewModel.printControls.pendingKinds.isEmpty)
            XCTAssertFalse(viewModel.isPerformingAction)
            viewModel.actionError = nil
        }
    }

    func testEmergencyStopConfirmationDoesNotTransferToAnotherServer() async {
        viewModel.requestEmergencyStop()
        let replacement = MockPrinterService()
        viewModel.configure(printerService: replacement)
        await viewModel.confirmAction()

        XCTAssertFalse(viewModel.showConfirmation)
        XCTAssertNil(replacement.emergencyStopCalledWith)
    }

    func testDestructiveActionTitles() {
        XCTAssertEqual(PrinterDetailViewModel.DestructiveAction.cancelPrint.title, "Cancel Print")
        XCTAssertEqual(PrinterDetailViewModel.DestructiveAction.emergencyStop.title, "Emergency Stop")
    }

    func testDestructiveActionMessages() {
        XCTAssertFalse(PrinterDetailViewModel.DestructiveAction.cancelPrint.message.isEmpty)
        XCTAssertFalse(PrinterDetailViewModel.DestructiveAction.emergencyStop.message.isEmpty)
    }

    // MARK: - Command Error Handling

    func testCommandFailureDoesNotClaimPhysicalCompletionOrExposeBackendDetails() async throws {
        let printer = try TestData.decodePrinter()
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()

        mockService.errorToThrow = NetworkError.serverError(500)
        await viewModel.pausePrinter()

        XCTAssertEqual(viewModel.printControls.feedback.first?.message,
                       "Couldn’t confirm pause on Prusa MK4. Check the printer before retrying.")
        XCTAssertFalse(viewModel.isPerformingAction)
        mockService.errorToThrow = nil
        mockService.commandResultToReturn = CommandResult(success: false, message: "Internal lease detail")
        await viewModel.resumePrinter()
        XCTAssertEqual(viewModel.printControls.feedback.first?.message,
                       "The resume request was rejected on Prusa MK4. Check the printer before retrying.")
    }

    // MARK: - Not Configured

    func testActionsWithoutConfigureDoNotCrash() async {
        let unconfigured = PrinterDetailViewModel(printerId: TestData.testUUID)
        await unconfigured.loadPrinter()
        await unconfigured.pausePrinter()
        // Should silently return
        XCTAssertFalse(unconfigured.isLoading)
    }

    // MARK: - SignalR Live Updates (Refs #706 reviewer BLOCK)

    /// Regression (F1 #706): `PrinterDetailView.task` wires
    /// `configureSignalR(services.signalRService)` so state/lockouts refresh
    /// live and pending commands clear. This test pins the underlying
    /// `PrinterDetailViewModel.configureSignalR` seam: once wired to a
    /// SignalR service and a printer is loaded, a `printerupdated` broadcast
    /// for the same printer must be applied to `viewModel.printer`.
    func testConfigureSignalRAppliesLivePrinterUpdate() async throws {
        let printer = try TestData.decodePrinter() // testUUID, state: "printing"
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        viewModel.isViewActive = true

        let signalR = MockSignalRService()
        viewModel.configureSignalR(signalR)

        let update = PrinterStatusUpdate(
            id: TestData.testUUID,
            isOnline: true,
            state: "idle",
            progress: 42.0,
            jobName: nil,
            fileName: nil,
            thumbnailUrl: nil,
            cameraStreamUrl: nil,
            x: nil, y: nil, z: nil,
            hotendTemp: 210.5,
            bedTemp: 60.0,
            hotendTarget: nil,
            bedTarget: nil,
            homedAxes: nil,
            spoolInfo: nil,
            mmuStatus: nil
        )
        signalR.simulatePrinterUpdate(update)

        // Live update is dispatched via `Task { @MainActor }`; yield
        // to the runloop so the hop lands before we assert.
        await Task.yield()
        try? await Task.sleep(for: .milliseconds(20))

        XCTAssertEqual(viewModel.printer?.state, "idle",
                       "SignalR update must transition state so Advanced controls unlock")
        XCTAssertEqual(viewModel.printer?.progress, 0.42,
                       "SignalR progress (0–100) must be normalized to 0–1.0")
        XCTAssertEqual(viewModel.printer?.hotendTemp, 210.5)
        XCTAssertEqual(viewModel.printer?.bedTemp, 60.0)
    }

    func testConfigureSignalRSensorOnlyUpdatePropagatesKeepsCacheAndEmptyReplaces() async throws {
        mockService.printerToReturn = try TestData.decodePrinter()
        await viewModel.loadPrinter()
        viewModel.isViewActive = true
        let signalR = MockSignalRService()
        viewModel.configureSignalR(signalR)

        func update(sensors: [PrinterSensor]?) -> PrinterStatusUpdate {
            PrinterStatusUpdate(
                id: TestData.testUUID, isOnline: true, state: "printing", progress: 10,
                sensors: sensors, jobName: nil, fileName: nil, thumbnailUrl: nil,
                cameraStreamUrl: nil, x: nil, y: nil, z: nil, hotendTemp: nil, bedTemp: nil,
                hotendTarget: nil, bedTarget: nil, homedAxes: nil, spoolInfo: nil, mmuStatus: nil
            )
        }
        let json = """
        [{"id":"chamber","displayName":"Chamber","kind":"Chamber",
          "readings":[{"quantity":"Temperature","value":31.5,"unit":"Celsius"}],
          "available":true,"writable":[]}]
        """
        let sensors = try JSONDecoder().decode([PrinterSensor].self, from: Data(json.utf8))

        signalR.simulatePrinterUpdate(update(sensors: sensors))
        try? await Task.sleep(for: .milliseconds(30))
        XCTAssertEqual(viewModel.printer?.sensors, sensors)

        signalR.simulatePrinterUpdate(update(sensors: nil))
        try? await Task.sleep(for: .milliseconds(30))
        XCTAssertEqual(viewModel.printer?.sensors, sensors, "Omitted sensors keeps the cache")

        signalR.simulatePrinterUpdate(update(sensors: []))
        try? await Task.sleep(for: .milliseconds(30))
        XCTAssertEqual(viewModel.printer?.sensors, [], "A reported empty list replaces the cache")
    }

    func testReconnectCanonicalLoadDoesNotOverwriteNewerLiveSensorSnapshot() async throws {
        let callbackQueue = ShiftTaskCallbackQueue()
        let service = MockPrinterService()
        service.printerToReturn = try TestData.decodePrinter()
        let vm = PrinterDetailViewModel(
            printerId: TestData.testUUID,
            callbackEnqueuer: callbackQueue.enqueuer
        )
        vm.configure(printerService: service)
        vm.isViewActive = true
        await vm.loadPrinter()

        let signalR = MockSignalRService()
        vm.configureSignalR(signalR)
        let statusRequestStarted = ShiftTaskResultGate<Bool>()
        let staleStatusGate = ShiftTaskResultGate<PrinterStatusDetail>()
        service.statusHandler = { _ in
            await statusRequestStarted.succeed(true)
            return try await staleStatusGate.wait()
        }

        signalR.simulateConnectionStateChange(.reconnecting)
        await callbackQueue.waitForCount(1)
        await callbackQueue.runNext()
        signalR.simulateConnectionStateChange(.connected)
        await callbackQueue.waitForCount(1)
        await callbackQueue.runNext()
        _ = try await statusRequestStarted.wait()

        let liveSensors = try JSONDecoder().decode(
            [PrinterSensor].self,
            from: Data(
                """
                [{"id":"chamber","displayName":"Chamber","kind":"Chamber",
                  "readings":[{"quantity":"Temperature","value":39.2,"unit":"Celsius"}],
                  "available":true,"writable":[]}]
                """.utf8
            )
        )
        signalR.simulatePrinterUpdate(
            PrinterStatusUpdate(
                id: TestData.testUUID,
                isOnline: true,
                state: "idle",
                progress: nil,
                sensors: liveSensors,
                jobName: nil,
                fileName: nil,
                thumbnailUrl: nil,
                cameraStreamUrl: nil,
                x: nil,
                y: nil,
                z: nil,
                hotendTemp: 207,
                bedTemp: nil,
                hotendTarget: 0,
                bedTarget: nil,
                homedAxes: nil,
                spoolInfo: nil,
                mmuStatus: nil
            )
        )
        await callbackQueue.waitForCount(1)
        await callbackQueue.runNext()
        XCTAssertEqual(vm.printer?.sensors, liveSensors)
        XCTAssertNil(vm.printer?.bedTemp)
        XCTAssertNil(vm.statusDetail?.bedTarget)

        await staleStatusGate.succeed(
            PrinterStatusDetail(
                id: TestData.testUUID,
                isOnline: true,
                state: "idle",
                progress: nil,
                sensors: [],
                jobName: nil,
                thumbnailUrl: nil,
                cameraStreamUrl: nil,
                cameraSnapshotUrl: nil,
                x: nil,
                y: nil,
                z: nil,
                hotendTemp: 190,
                bedTemp: 62,
                hotendTarget: 205,
                bedTarget: 65,
                spoolInfo: nil,
                mmuStatus: nil
            )
        )
        await vm.waitForCanonicalLoadToBecomeIdle()

        XCTAssertEqual(
            vm.printer?.sensors,
            liveSensors,
            "A stale reconnect snapshot must not erase a sensor update received while it loaded."
        )
        XCTAssertEqual(vm.statusDetail?.sensors, liveSensors)
        XCTAssertEqual(vm.printer?.hotendTemp, 207)
        XCTAssertEqual(vm.statusDetail?.hotendTarget, 0)
        XCTAssertNil(vm.printer?.bedTemp, "A REST value must not restore a cleared Moonraker measurement")
        XCTAssertNil(vm.statusDetail?.bedTarget)
        vm.stopSnapshotPolling()
    }

    func testMoonrakerThermalClearBeforeFirstPrinterResponseSurvivesPartialAndFinalLoad() async throws {
        let queue = ShiftTaskCallbackQueue()
        let printerStarted = ShiftTaskResultGate<Bool>(), printerResponse = ShiftTaskResultGate<Printer>()
        let statusStarted = ShiftTaskResultGate<Bool>(), statusResponse = ShiftTaskResultGate<PrinterStatusDetail>()
        let service = MockPrinterService()
        service.getHandler = { _ in
            await printerStarted.succeed(true)
            return try await printerResponse.wait()
        }
        service.statusHandler = { _ in
            await statusStarted.succeed(true)
            return try await statusResponse.wait()
        }
        let printer = try TestData.decodePrinter()
        var staleStatus = makeLayerStatusDetail(currentLayer: nil, totalLayers: nil)
        staleStatus.bedTemp = 62
        staleStatus.bedTarget = 65
        let vm = PrinterDetailViewModel(printerId: printer.id, callbackEnqueuer: queue.enqueuer)
        vm.configure(printerService: service)
        vm.isViewActive = true
        let signalR = MockSignalRService()
        vm.configureSignalR(signalR)

        let load = Task { await vm.loadPrinter() }
        _ = try await printerStarted.wait()
        XCTAssertNil(vm.printer)
        signalR.simulatePrinterUpdate(PrinterStatusUpdate(
            id: printer.id, isOnline: true, state: "printing", progress: nil, sensors: [],
            jobName: nil, fileName: nil, thumbnailUrl: nil, cameraStreamUrl: nil, x: nil, y: nil, z: nil,
            hotendTemp: 209, bedTemp: nil, hotendTarget: 0, bedTarget: nil, homedAxes: nil,
            spoolInfo: nil, mmuStatus: nil
        ))
        await queue.waitForCount(1)
        await queue.runNext()
        XCTAssertNotNil(printer.bedTemp)
        await printerResponse.succeed(printer)
        _ = try await statusStarted.wait()
        XCTAssertEqual(vm.printer?.hotendTemp, 209, "The first visible printer must use the live reading")
        XCTAssertNil(vm.printer?.bedTemp, "A Moonraker clear must apply as soon as the backend is known")
        await statusResponse.succeed(staleStatus)
        await load.value
        XCTAssertEqual(vm.printer?.hotendTarget, 0)
        XCTAssertNil(vm.printer?.bedTemp)
        XCTAssertNil(vm.statusDetail?.bedTarget)
        vm.stopSnapshotPolling()
    }

    func testInitialCanonicalLoadDoesNotOverwriteNewerLiveSensorSnapshot() async throws {
        let callbackQueue = ShiftTaskCallbackQueue()
        let service = MockPrinterService()
        service.printerToReturn = try TestData.decodePrinter(from: TestJSON.printer.replacingOccurrences(
            of: "\"Moonraker\"", with: "\"OctoPrint\""
        ))
        service.cameraUrlToReturn = PrinterCameraUrl(
            streamUrl: nil, snapshotUrl: nil, accessMode: .snapshotOnly,
            snapshotStrategy: .snapmakerU1MonitorJpeg
        )
        let partialStatusPublished = ShiftTaskResultGate<Bool>()
        let finishSnapshot = ShiftTaskResultGate<Data>()
        service.snapshotHandler = { _ in
            await partialStatusPublished.succeed(true)
            return try await finishSnapshot.wait()
        }
        let vm = PrinterDetailViewModel(
            printerId: TestData.testUUID,
            callbackEnqueuer: callbackQueue.enqueuer
        )
        vm.configure(printerService: service)
        vm.isViewActive = true

        let signalR = MockSignalRService()
        vm.configureSignalR(signalR)
        let statusRequestStarted = ShiftTaskResultGate<Bool>()
        let staleStatusGate = ShiftTaskResultGate<PrinterStatusDetail>()
        service.statusHandler = { _ in
            await statusRequestStarted.succeed(true)
            return try await staleStatusGate.wait()
        }

        let loadTask = Task { await vm.loadPrinter() }
        _ = try await statusRequestStarted.wait()

        let liveSensors = try JSONDecoder().decode(
            [PrinterSensor].self,
            from: Data(
                """
                [{"id":"chamber","displayName":"Chamber","kind":"Chamber",
                  "readings":[{"quantity":"Temperature","value":39.2,"unit":"Celsius"}],
                  "available":true,"writable":[]}]
                """.utf8
            )
        )
        signalR.simulatePrinterUpdate(
            PrinterStatusUpdate(
                id: TestData.testUUID,
                isOnline: true,
                state: "idle",
                progress: nil,
                sensors: liveSensors,
                jobName: nil,
                fileName: nil,
                thumbnailUrl: nil,
                cameraStreamUrl: nil,
                x: nil,
                y: nil,
                z: nil,
                hotendTemp: 209,
                bedTemp: nil,
                hotendTarget: nil,
                bedTarget: 0,
                homedAxes: nil,
                spoolInfo: nil,
                mmuStatus: nil
            )
        )
        await callbackQueue.waitForCount(1)
        await callbackQueue.runNext()
        XCTAssertNotNil(vm.printer, "The canonical printer publishes before its status fan-out resolves (#3507).")
        XCTAssertEqual(vm.statusDetail?.sensors, liveSensors)

        await staleStatusGate.succeed(
            PrinterStatusDetail(
                id: TestData.testUUID,
                isOnline: true,
                state: "idle",
                progress: nil,
                jobName: nil,
                thumbnailUrl: nil,
                cameraStreamUrl: nil,
                cameraSnapshotUrl: nil,
                x: nil,
                y: nil,
                z: nil,
                hotendTemp: 180,
                bedTemp: 59,
                hotendTarget: 210,
                bedTarget: 60,
                spoolInfo: nil,
                mmuStatus: nil
            )
        )
        _ = try await partialStatusPublished.wait()
        XCTAssertEqual(vm.printer?.hotendTemp, 209)
        XCTAssertEqual(vm.statusDetail?.bedTarget, 0)
        XCTAssertEqual(vm.printer?.bedTemp, 59, "An omitted sparse field must use the fresh REST reading")
        XCTAssertEqual(vm.statusDetail?.hotendTarget, 210)
        await finishSnapshot.succeed(Data([1]))
        await loadTask.value

        XCTAssertEqual(
            vm.printer?.sensors,
            liveSensors,
            "A stale initial snapshot must not erase a sensor update received while it loaded."
        )
        XCTAssertEqual(vm.statusDetail?.sensors, liveSensors)
        XCTAssertEqual(vm.statusDetail?.hotendTemp, 209)
        XCTAssertEqual(vm.printer?.bedTarget, 0)
        XCTAssertEqual(vm.statusDetail?.bedTemp, 59)
        XCTAssertEqual(vm.printer?.hotendTarget, 210)
        vm.stopSnapshotPolling()
    }

    /// Unanimous #706 BLOCK: a live `printerupdated` carrying `homedAxes`
    /// must propagate into `viewModel.printer.homedAxes`. Before the fix
    /// `applyLiveUpdate` mutated position/temperature/spool but silently
    /// dropped `homedAxes`, so `PrinterControlsViewModel.handlePrinterUpdate`
    /// never saw the homing confirmation and a pending Home command could
    /// stick forever. This exercises the real SignalR → applyLiveUpdate
    /// pipeline (not a hand-built Printer) so the home-command correlation
    /// has genuine production evidence to correlate against.
    func testConfigureSignalRAppliesLiveHomedAxesUpdate() async throws {
        let printer = try TestData.decodePrinter() // testUUID, homedAxes: "xyz"
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        viewModel.isViewActive = true
        XCTAssertEqual(viewModel.printer?.homedAxes, "xyz")

        let signalR = MockSignalRService()
        viewModel.configureSignalR(signalR)

        let update = PrinterStatusUpdate(
            id: TestData.testUUID,
            isOnline: true,
            state: nil, // no state transition — homing arrives on its own
            progress: nil,
            jobName: nil,
            fileName: nil,
            thumbnailUrl: nil,
            cameraStreamUrl: nil,
            x: nil, y: nil, z: nil,
            hotendTemp: nil,
            bedTemp: nil,
            hotendTarget: nil,
            bedTarget: nil,
            homedAxes: "xy",
            spoolInfo: nil,
            mmuStatus: nil
        )
        signalR.simulatePrinterUpdate(update)

        // Live update is dispatched via `Task { @MainActor }`; yield to the
        // runloop so the hop lands before we assert.
        await Task.yield()
        try? await Task.sleep(for: .milliseconds(20))

        XCTAssertEqual(viewModel.printer?.homedAxes, "xy",
                       "Live homedAxes must propagate so the controls VM can confirm a Home command")
    }

    /// Ignores updates targeting a different printer so the Advanced
    /// destination does not clobber its own state with unrelated
    /// broadcasts on the shared SignalR channel.
    func testConfigureSignalRIgnoresUpdatesForOtherPrinters() async throws {
        let printer = try TestData.decodePrinter() // testUUID, state: "printing"
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        viewModel.isViewActive = true

        let signalR = MockSignalRService()
        viewModel.configureSignalR(signalR)

        let update = PrinterStatusUpdate(
            id: TestData.testUUID2,
            isOnline: false,
            state: "idle",
            progress: nil,
            jobName: nil,
            fileName: nil,
            thumbnailUrl: nil,
            cameraStreamUrl: nil,
            x: nil, y: nil, z: nil,
            hotendTemp: nil,
            bedTemp: nil,
            hotendTarget: nil,
            bedTarget: nil,
            homedAxes: nil,
            spoolInfo: nil,
            mmuStatus: nil
        )
        signalR.simulatePrinterUpdate(update)

        await Task.yield()
        try? await Task.sleep(for: .milliseconds(20))

        XCTAssertEqual(viewModel.printer?.state, "printing",
                       "Foreign-printer update must not overwrite this view's printer state")
    }

    // MARK: - Layer counters (issue #3240)

    func testLayerLabelFormatsCoherentCounters() {
        XCTAssertEqual(PrinterDetailViewModel.layerLabel(current: 3, total: 10), "3/10")
        XCTAssertEqual(PrinterDetailViewModel.layerLabel(current: 0, total: 10), "0/10")
        XCTAssertEqual(PrinterDetailViewModel.layerLabel(current: 10, total: 10), "10/10")
    }

    func testLayerLabelIsPlaceholderForMissingOrIncoherentCounters() {
        XCTAssertEqual(PrinterDetailViewModel.layerLabel(current: nil, total: 10), "--")
        XCTAssertEqual(PrinterDetailViewModel.layerLabel(current: 3, total: nil), "--")
        XCTAssertEqual(PrinterDetailViewModel.layerLabel(current: nil, total: nil), "--")
        XCTAssertEqual(PrinterDetailViewModel.layerLabel(current: 0, total: 0), "--")
        XCTAssertEqual(PrinterDetailViewModel.layerLabel(current: 11, total: 10), "--")
        XCTAssertEqual(PrinterDetailViewModel.layerLabel(current: -1, total: 10), "--")
    }

    func testLayerLabelPrefersPrinterCountersAndFallsBackPerFieldToStatusDetail() throws {
        var printer = try TestData.decodePrinter()
        printer.currentLayer = nil
        printer.totalLayers = 200
        viewModel.statusDetail = makeLayerStatusDetail(currentLayer: 42, totalLayers: 999)

        XCTAssertEqual(viewModel.layerLabel(for: printer), "42/200",
                       "Missing printer currentLayer must fall back to statusDetail while keeping the printer's totalLayers")

        printer.currentLayer = 7
        XCTAssertEqual(viewModel.layerLabel(for: printer), "7/200",
                       "Printer counters take precedence over statusDetail")

        printer.totalLayers = nil
        viewModel.statusDetail = makeLayerStatusDetail(currentLayer: 99, totalLayers: 150)
        XCTAssertEqual(viewModel.layerLabel(for: printer), "7/150",
                       "Missing printer totalLayers must fall back to statusDetail while keeping the printer's currentLayer")

        printer.currentLayer = nil
        printer.totalLayers = nil
        viewModel.statusDetail = nil
        XCTAssertEqual(viewModel.layerLabel(for: printer), "--")
    }

    func testConfigureSignalRAppliesLiveLayerCountersToStatusLabel() async throws {
        var printer = try TestData.decodePrinter()
        printer.currentLayer = 1
        printer.totalLayers = 100
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        viewModel.isViewActive = true

        let signalR = MockSignalRService()
        viewModel.configureSignalR(signalR)

        var update = PrinterStatusUpdate(
            id: TestData.testUUID,
            isOnline: true,
            state: "printing",
            progress: 25,
            jobName: nil,
            fileName: nil,
            thumbnailUrl: nil,
            cameraStreamUrl: nil,
            x: nil, y: nil, z: nil,
            hotendTemp: nil,
            bedTemp: nil,
            hotendTarget: nil,
            bedTarget: nil,
            homedAxes: nil,
            spoolInfo: nil,
            mmuStatus: nil
        )
        update.currentLayer = 25
        update.totalLayers = 100
        signalR.simulatePrinterUpdate(update)

        await Task.yield()
        try? await Task.sleep(for: .milliseconds(20))

        let live = try XCTUnwrap(viewModel.printer)
        XCTAssertEqual(live.currentLayer, 25)
        XCTAssertEqual(live.totalLayers, 100)
        XCTAssertEqual(viewModel.statusDetail?.currentLayer, 25)
        XCTAssertEqual(viewModel.statusDetail?.totalLayers, 100)
        XCTAssertEqual(viewModel.layerLabel(for: live), "25/100",
                       "Live printerupdated layer counters must reach the Status-page Layer fact")
    }

    private func makeLayerStatusDetail(currentLayer: Int?, totalLayers: Int?) -> PrinterStatusDetail {
        PrinterStatusDetail(
            id: TestData.testUUID,
            isOnline: true,
            state: "printing",
            progress: 0.5,
            currentLayer: currentLayer,
            totalLayers: totalLayers,
            fanSpeedPercent: nil,
            liveZOffsetMm: nil,
            jobName: nil,
            thumbnailUrl: nil,
            cameraStreamUrl: nil,
            cameraSnapshotUrl: nil,
            x: nil, y: nil, z: nil,
            hotendTemp: nil, bedTemp: nil, hotendTarget: nil, bedTarget: nil,
            homedAxes: nil, spoolInfo: nil, mmuStatus: nil,
            printTimeLeftSeconds: nil,
            currentJobThumbnailUrl: nil
        )
    }

    func testStatusThumbnailIsEligibleWhilePrintingOrPausedButNotIdle() throws {
        var printer = try TestData.decodePrinter()
        printer.state = "printing"
        printer.currentJobThumbnailUrl = "/current-thumbnail"
        viewModel.printer = printer
        XCTAssertEqual(viewModel.currentJobThumbnailUrl, "/current-thumbnail")

        viewModel.snapshotData = Data([1])
        viewModel.printer?.state = "paused"
        XCTAssertEqual(viewModel.currentJobThumbnailUrl, "/current-thumbnail")

        viewModel.printer?.state = "idle"
        XCTAssertNil(viewModel.currentJobThumbnailUrl, "An idle printer can retain the previous file")
    }

    func testConfigureSignalRAppliesAndClearsCurrentJobThumbnailAcrossJobChanges() async throws {
        var printer = try TestData.decodePrinter()
        printer.state = "printing"
        printer.jobName = "old-job"
        printer.currentJobThumbnailUrl = "/old-thumbnail"
        mockService.printerToReturn = printer
        await viewModel.loadPrinter()
        viewModel.isViewActive = true
        viewModel.statusDetail = PrinterStatusDetail(
            id: TestData.testUUID,
            isOnline: true,
            state: "printing",
            progress: 0.05,
            currentLayer: nil,
            totalLayers: nil,
            fanSpeedPercent: nil,
            liveZOffsetMm: nil,
            jobName: "old-job",
            thumbnailUrl: nil,
            cameraStreamUrl: nil,
            cameraSnapshotUrl: nil,
            x: nil, y: nil, z: nil,
            hotendTemp: nil, bedTemp: nil, hotendTarget: nil, bedTarget: nil,
            homedAxes: nil, spoolInfo: nil, mmuStatus: nil,
            printTimeLeftSeconds: 2_400,
            currentJobThumbnailUrl: "/old-thumbnail"
        )

        let signalR = MockSignalRService()
        viewModel.configureSignalR(signalR)

        signalR.simulatePrinterUpdate(PrinterStatusUpdate(
            id: TestData.testUUID,
            isOnline: true,
            state: "printing",
            progress: 3,
            jobName: "old-job",
            fileName: "old-job.gcode",
            thumbnailUrl: nil,
            currentJobThumbnailUrl: nil,
            cameraStreamUrl: nil,
            x: nil, y: nil, z: nil,
            hotendTemp: nil, bedTemp: nil, hotendTarget: nil, bedTarget: nil,
            homedAxes: nil, spoolInfo: nil, mmuStatus: nil
        ))
        await Task.yield()
        try? await Task.sleep(for: .milliseconds(20))
        XCTAssertEqual(viewModel.statusDetail?.printTimeLeftSeconds, 2_400,
                       "A same-job SignalR update must preserve HTTP-sourced ETA.")

        signalR.simulatePrinterUpdate(PrinterStatusUpdate(
            id: TestData.testUUID,
            isOnline: true,
            state: "printing",
            progress: 5,
            jobName: "new-job",
            fileName: "new-job.gcode",
            thumbnailUrl: nil,
            currentJobThumbnailUrl: nil,
            cameraStreamUrl: nil,
            x: nil, y: nil, z: nil,
            hotendTemp: nil, bedTemp: nil, hotendTarget: nil, bedTarget: nil,
            homedAxes: nil, spoolInfo: nil, mmuStatus: nil
        ))
        await Task.yield()
        try? await Task.sleep(for: .milliseconds(20))
        XCTAssertNil(viewModel.printer?.currentJobThumbnailUrl,
                     "A new job without a thumbnail must not retain the previous job's image")
        XCTAssertNil(viewModel.statusDetail?.printTimeLeftSeconds,
                     "A new job must wait for a fresh HTTP status ETA.")

        signalR.simulatePrinterUpdate(PrinterStatusUpdate(
            id: TestData.testUUID,
            isOnline: true,
            state: "printing",
            progress: 10,
            jobName: "new-job",
            fileName: "new-job.gcode",
            thumbnailUrl: nil,
            currentJobThumbnailUrl: "/new-thumbnail",
            cameraStreamUrl: nil,
            x: nil, y: nil, z: nil,
            hotendTemp: nil, bedTemp: nil, hotendTarget: nil, bedTarget: nil,
            homedAxes: nil, spoolInfo: nil, mmuStatus: nil
        ))
        await Task.yield()
        try? await Task.sleep(for: .milliseconds(20))
        XCTAssertEqual(viewModel.printer?.currentJobThumbnailUrl, "/new-thumbnail")
        XCTAssertEqual(viewModel.statusDetail?.currentJobThumbnailUrl, "/new-thumbnail")
        XCTAssertNil(viewModel.statusDetail?.printTimeLeftSeconds)

        viewModel.statusDetail = PrinterStatusDetail(
            id: TestData.testUUID,
            isOnline: true,
            state: "printing",
            progress: 0.1,
            jobName: "new-job",
            thumbnailUrl: nil,
            cameraStreamUrl: nil,
            cameraSnapshotUrl: nil,
            x: nil, y: nil, z: nil,
            hotendTemp: nil, bedTemp: nil, hotendTarget: nil, bedTarget: nil,
            spoolInfo: nil, mmuStatus: nil,
            printTimeLeftSeconds: 900,
            currentJobThumbnailUrl: "/new-thumbnail"
        )
        signalR.simulatePrinterUpdate(PrinterStatusUpdate(
            id: TestData.testUUID,
            isOnline: true,
            state: "ready",
            progress: 100,
            jobName: nil,
            fileName: nil,
            thumbnailUrl: nil,
            currentJobThumbnailUrl: nil,
            cameraStreamUrl: nil,
            x: nil, y: nil, z: nil,
            hotendTemp: nil, bedTemp: nil, hotendTarget: nil, bedTarget: nil,
            homedAxes: nil, spoolInfo: nil, mmuStatus: nil
        ))
        await Task.yield()
        try? await Task.sleep(for: .milliseconds(20))
        XCTAssertNil(viewModel.printer?.currentJobThumbnailUrl)
        XCTAssertNil(viewModel.statusDetail?.currentJobThumbnailUrl)
        XCTAssertNil(viewModel.statusDetail?.printTimeLeftSeconds,
                     "An ended print must not retain its previous ETA.")
    }
}

// MARK: - F7 Printer Detail v2 (issue #712)

/// Fixed instant for deterministic ETA assertions. Declared at file scope so it
/// is nonisolated and safe to capture inside the `@Sendable` clock closure.
private let f7FixedNow = Date(timeIntervalSince1970: 1_700_000_000)

/// Operator-section coverage for Printer Detail v2: queue filtering / match
/// state, ETA formatting off the backend `printTimeLeftSeconds` (deterministic
/// via injected clock), odometer due logic, history mapping, the Mainsail deep
/// link, dispatch-to and maintenance-log actions, and empty/absent states.
/// All deterministic — no sleeps, polling, or retries.
extension PrinterDetailViewModelTests {

    private static let fixedNow = f7FixedNow

    private func makeOperatorViewModel(
        jobService: MockJobService = MockJobService(),
        maintenanceService: MockMaintenanceService = MockMaintenanceService()
    ) -> PrinterDetailViewModel {
        let vm = PrinterDetailViewModel(printerId: TestData.testUUID, now: { f7FixedNow })
        vm.configure(printerService: mockService)
        vm.configureOperatorServices(jobService: jobService, maintenanceService: maintenanceService)
        return vm
    }

    private func makeToolhead(index: Int, material: String?) -> Toolhead {
        Toolhead(
            id: UUID(),
            name: "Tool \(index)",
            index: index,
            isPrimary: index == 0,
            currentMaterial: material
        )
    }

    private func makeQueuedJob(
        id: String,
        assignedTo: UUID?,
        status: String,
        position: Int,
        material: String? = nil,
        filamentName: String? = nil,
        revision: String? = nil,
        priority: PrintJobPriority = .normal,
        createdAt: Date? = nil
    ) -> QueuedPrintJobResponse {
        var job = QueuedJobInfo(
            id: id,
            name: "job-\(id)",
            fileName: "job-\(id).gcode",
            assignedPrinterId: assignedTo?.uuidString,
            printerName: nil,
            printerModel: nil,
            status: status,
            priority: priority,
            queuePosition: position,
            estimatedPrintTimeSeconds: nil,
            actualStartTimeUtc: nil,
            actualEndTimeUtc: nil,
            actualPrintTimeSeconds: nil,
            failureReason: nil,
            createdAtUtc: createdAt ?? Self.fixedNow,
            updatedAtUtc: nil,
            thumbnailUrl: nil,
            filamentName: filamentName,
            filamentColor: nil,
            copies: 1,
            completedCopies: 0,
            remainingCopies: 1
        )
        job.rowVersion = revision
        let gcode = material.map { material in
            QueueGcodeFileMeta(
                id: "g-\(id)",
                name: "job-\(id)",
                fileName: "job-\(id).gcode",
                fileSizeBytes: nil,
                materialType: material,
                nozzleDiameter: nil,
                estimatedPrintTimeSeconds: nil,
                estimatedFilamentUsageGrams: nil,
                thumbnailUrl: nil
            )
        }
        return QueuedPrintJobResponse(
            job: job,
            gcodeFile: gcode,
            assignedPrinter: nil,
            estimatedStartTime: nil,
            estimatedCompletionTime: nil
        )
    }

    private func makeHistoryJob(id: String, status: String, end: Double?) -> PrinterHistoryJob {
        PrinterHistoryJob(
            jobId: id,
            status: status,
            filename: "\(id).gcode",
            startTime: 100,
            endTime: end,
            printDuration: 10,
            totalDuration: 12,
            filamentUsed: 5,
            thumbnailUrl: nil
        )
    }

    private func makeUpcoming(
        name: String,
        hoursUntilDue: Double?,
        isOverdue: Bool = false,
        isDueToday: Bool = false
    ) -> UpcomingMaintenanceTask {
        UpcomingMaintenanceTask(
            id: name,
            taskId: UUID(),
            printerId: TestData.testUUID,
            printerName: "Prusa MK4",
            taskName: name,
            component: "Nozzle",
            description: nil,
            priority: 1,
            intervalType: "hours",
            intervalValue: 100,
            dueDate: nil,
            daysUntilDue: nil,
            hoursUntilDue: hoursUntilDue,
            isOverdue: isOverdue,
            isDueToday: isDueToday,
            lastPerformedAt: nil
        )
    }

    // MARK: Queue filtering + match state

    func testFilterAssignedQueueKeepsAssignedNonTerminalInServerOrder() {
        let jobs = [
            makeQueuedJob(id: "a", assignedTo: TestData.testUUID, status: "Queued", position: 3),
            makeQueuedJob(id: "b", assignedTo: TestData.testUUID, status: "Printing", position: 1),
            makeQueuedJob(id: "c", assignedTo: TestData.testUUID, status: "Queued", position: 2)
        ]
        let filtered = PrinterDetailViewModel.filterAssignedQueue(jobs, printerId: TestData.testUUID)
        XCTAssertEqual(filtered.map(\.id), ["a", "b", "c"], "Filtering must not replace server scope order")
    }

    func testFilterAssignedQueueExcludesTerminalAndForeign() {
        let jobs = [
            makeQueuedJob(id: "mine", assignedTo: TestData.testUUID, status: "Queued", position: 1),
            makeQueuedJob(id: "done", assignedTo: TestData.testUUID, status: "Completed", position: 2),
            makeQueuedJob(id: "cancelled", assignedTo: TestData.testUUID, status: "Cancelled", position: 3),
            makeQueuedJob(id: "foreign", assignedTo: TestData.testUUID2, status: "Queued", position: 4),
            makeQueuedJob(id: "unassigned", assignedTo: nil, status: "Queued", position: 5)
        ]
        let filtered = PrinterDetailViewModel.filterAssignedQueue(jobs, printerId: TestData.testUUID)
        XCTAssertEqual(filtered.map(\.id), ["mine"], "Only non-terminal jobs assigned to this printer survive")
    }

    func testNextQueuedJobsIncludesAllWaitingJobsAndExcludesActiveJobs() {
        let vm = makeOperatorViewModel()
        vm.assignedQueue = (0..<5).map {
            makeQueuedJob(id: "\($0)", assignedTo: TestData.testUUID, status: "Queued", position: $0)
        }
        vm.assignedQueue.append(
            makeQueuedJob(id: "active", assignedTo: TestData.testUUID, status: "Printing", position: 6)
        )
        XCTAssertEqual(vm.nextQueuedJobs.map(\.id), ["0", "1", "2", "3", "4"])
    }

    func testAssignedQueueDoesNotReinterpretServerPriorityOrPositionOrder() {
        let jobs = [
            makeQueuedJob(id: "normal", assignedTo: TestData.testUUID, status: "Queued", position: 1),
            makeQueuedJob(id: "high-later", assignedTo: TestData.testUUID, status: "Queued", position: 4, priority: .high),
            makeQueuedJob(id: "high-next", assignedTo: TestData.testUUID, status: "Queued", position: 3, priority: .high)
        ]
        XCTAssertEqual(
            PrinterDetailViewModel.filterAssignedQueue(jobs, printerId: TestData.testUUID).map(\.id),
            ["normal", "high-later", "high-next"]
        )
    }

    func testCommittedAndOccupyingJobsRemainVisibleButCannotBeStartedAgain() async throws {
        let service = MockJobService()
        let vm = makeOperatorViewModel(jobService: service)
        var printer = try TestData.decodePrinter()
        printer.isOnline = true
        printer.state = "idle"
        vm.printer = printer
        let active = ["Starting", "Printing", "Paused", "Assigned"].map {
            makeQueuedJob(id: UUID().uuidString, assignedTo: printer.id, status: $0,
                          position: 0, revision: "active-revision")
        }
        let queued = makeQueuedJob(id: UUID().uuidString, assignedTo: printer.id, status: "Queued",
                                   position: 1, revision: "queued-revision")
        vm.assignedQueue = active + [queued]
        XCTAssertEqual(vm.displayedQueueJobs.map(\.id), (active + [queued]).map(\.id))
        XCTAssertEqual(vm.nextQueuedJobs.map(\.id), [queued.id])
        for job in active {
            await vm.startNextJob(job)
            XCTAssertNil(service.dispatchCalledWith, "\(job.job.status) must not be dispatched twice")
            XCTAssertEqual(vm.dispatchError, "The next job changed. Refresh the queue and review the new head before starting it.")
        }
    }

    func testMatchStateMatchMismatchUnknown() {
        let vm = makeOperatorViewModel()
        vm.toolheads = [makeToolhead(index: 0, material: "PLA")]

        let matching = makeQueuedJob(id: "m", assignedTo: TestData.testUUID, status: "Queued", position: 1, material: "pla")
        XCTAssertEqual(vm.matchState(for: matching), .match, "Case-insensitive material match")

        let mismatched = makeQueuedJob(id: "x", assignedTo: TestData.testUUID, status: "Queued", position: 2, material: "PETG")
        XCTAssertEqual(vm.matchState(for: mismatched), .mismatch)

        let noMeta = makeQueuedJob(id: "u", assignedTo: TestData.testUUID, status: "Queued", position: 3, material: nil)
        XCTAssertEqual(vm.matchState(for: noMeta), .unknown, "No required material ⇒ unknown")

        vm.toolheads = []
        XCTAssertEqual(vm.matchState(for: matching), .unknown, "No loaded material ⇒ unknown")
    }

    func testMatchStateFallsBackToQueueMaterialWithoutGcodeMetadata() {
        let vm = makeOperatorViewModel()
        vm.toolheads = [makeToolhead(index: 0, material: "PLA")]

        let matching = makeQueuedJob(
            id: "queue-material-match", assignedTo: TestData.testUUID,
            status: "Queued", position: 1, filamentName: "pla"
        )
        let mismatched = makeQueuedJob(
            id: "queue-material-mismatch", assignedTo: TestData.testUUID,
            status: "Queued", position: 2, filamentName: "PETG"
        )
        let unavailable = makeQueuedJob(
            id: "queue-material-unknown", assignedTo: TestData.testUUID,
            status: "Queued", position: 3
        )

        XCTAssertEqual(vm.matchState(for: matching), .match)
        XCTAssertEqual(vm.matchState(for: mismatched), .mismatch)
        XCTAssertEqual(vm.matchState(for: unavailable), .unknown)
    }

    // MARK: ETA formatting (deterministic clock)

    func testCurrentJobEtaUsesInjectedClockAndBackendSeconds() async throws {
        let vm = makeOperatorViewModel()
        mockService.printerToReturn = try TestData.decodePrinter() // state: printing
        await vm.loadPrinter()
        vm.statusDetail = PrinterStatusDetail(
            id: TestData.testUUID, isOnline: true, state: "printing", progress: 0.5,
            jobName: "benchy", thumbnailUrl: nil, cameraStreamUrl: nil, cameraSnapshotUrl: nil,
            x: nil, y: nil, z: nil, hotendTemp: nil, bedTemp: nil, hotendTarget: nil, bedTarget: nil,
            spoolInfo: nil, mmuStatus: nil, printTimeLeftSeconds: 4500
        )

        XCTAssertEqual(vm.currentJobRemainingSeconds, 4500)
        XCTAssertEqual(vm.currentJobEtaDate, Self.fixedNow.addingTimeInterval(4500))
        XCTAssertNotNil(vm.formattedTimeRemaining)
        XCTAssertNotNil(vm.formattedEtaClock)
    }

    func testCurrentJobEtaNilWhenNotPrintingOrNoBackendSeconds() {
        // No printer loaded ⇒ isActivelyPrinting is false regardless of a
        // backend-supplied remaining-seconds value.
        let vm = makeOperatorViewModel()
        vm.statusDetail = PrinterStatusDetail(
            id: TestData.testUUID, isOnline: false, state: "idle", progress: nil,
            jobName: nil, thumbnailUrl: nil, cameraStreamUrl: nil, cameraSnapshotUrl: nil,
            x: nil, y: nil, z: nil, hotendTemp: nil, bedTemp: nil, hotendTarget: nil, bedTarget: nil,
            spoolInfo: nil, mmuStatus: nil, printTimeLeftSeconds: 4500
        )
        XCTAssertNil(vm.currentJobRemainingSeconds, "Not actively printing ⇒ no ETA")
        XCTAssertNil(vm.currentJobEtaDate)
        XCTAssertNil(vm.formattedTimeRemaining)
    }

    func testPhysicalFilamentBlockMessagesAreHintOnly() {
        typealias Block = PrinterDetailViewModel.PhysicalFilamentBlock
        XCTAssertEqual(Block.unsupported.message, Block.unsupportedMessage)
        XCTAssertEqual(Block.blocked("Printer is offline.").message, "Printer is offline.")
    }

    func testIdlePrinterWithStaleFileNameDoesNotShowCurrentJob() throws {
        let vm = makeOperatorViewModel()
        var printer = try TestData.decodePrinter()
        printer.isOnline = true
        printer.fileName = "gear_set_v3.gcode"
        for state in ["idle", "ready", "standby", "complete", "cancelled", "error", "starting", "STARTING"] {
            printer.state = state
            vm.printer = printer
            XCTAssertFalse(vm.showsCurrentJob, "A stale file name on a \(state) printer must show No active print.")
        }
        for state in ["printing", "paused", "Printing"] {
            printer.state = state
            vm.printer = printer
            XCTAssertTrue(vm.showsCurrentJob, "\(state) printers show the current job.")
        }
    }

    // MARK: Odometer due logic

    func testOdometerRowsDeriveThresholdAndDueState() {
        let vm = makeOperatorViewModel()
        vm.printerStatistics = PrinterMaintenanceStatistics(printerId: TestData.testUUID, totalPrintHours: 120)
        vm.upcomingMaintenance = [
            makeUpcoming(name: "OnSchedule", hoursUntilDue: 30),
            makeUpcoming(name: "Overdue", hoursUntilDue: -5, isOverdue: true),
            makeUpcoming(name: "DueToday", hoursUntilDue: 2, isDueToday: true)
        ]

        let rows = vm.odometerRows
        // Overdue sorts first.
        XCTAssertEqual(rows.first?.title, "Overdue")

        let onSchedule = rows.first { $0.title == "OnSchedule" }
        XCTAssertEqual(onSchedule?.thresholdHours, 150, "threshold = current 120h + 30h until due")
        XCTAssertEqual(onSchedule?.currentHours, 120)
        XCTAssertFalse(onSchedule?.isDue ?? true)
        XCTAssertEqual(onSchedule?.stateLabel, "In 30 h")

        let overdue = rows.first { $0.title == "Overdue" }
        XCTAssertTrue(overdue?.isDue ?? false)
        XCTAssertEqual(overdue?.stateLabel, "Overdue")

        let dueToday = rows.first { $0.title == "DueToday" }
        XCTAssertTrue(dueToday?.isDue ?? false)
        XCTAssertEqual(dueToday?.stateLabel, "Due today")
    }

    // MARK: History mapping

    func testSortedHistoryNewestFirstAndTailCapsAtFive() {
        let jobs = (1...7).map { makeHistoryJob(id: "j\($0)", status: "completed", end: Double($0 * 100)) }
        let vm = makeOperatorViewModel()
        vm.history = PrinterDetailViewModel.sortedHistory(jobs)
        XCTAssertEqual(vm.history.first?.id, "j7", "Newest (largest endTime) first")
        XCTAssertEqual(vm.historyTail.count, 5, "History tail capped at five")
        XCTAssertEqual(vm.historyTail.map(\.id), ["j7", "j6", "j5", "j4", "j3"])
    }

    func testHistoryOutcomeMapping() {
        XCTAssertEqual(makeHistoryJob(id: "a", status: "completed", end: 1).outcome, .completed)
        XCTAssertEqual(makeHistoryJob(id: "b", status: "aborted", end: 1).outcome, .cancelled)
        XCTAssertEqual(makeHistoryJob(id: "c", status: "klippy_shutdown", end: 1).outcome, .failed)
        XCTAssertEqual(makeHistoryJob(id: "d", status: "printing", end: nil).outcome, .inProgress)
        XCTAssertEqual(makeHistoryJob(id: "e", status: "weird", end: 1).outcome, .unknown)
    }

    // MARK: Mainsail deep link

    func testMainsailUrlValidHttpOnly() async throws {
        let vm = makeOperatorViewModel()
        mockService.printerToReturn = try TestData.decodePrinter() // has backendUrl
        await vm.loadPrinter()
        // backendUrl comes from the fixture; assert scheme guard behavior explicitly.
        if let url = vm.mainsailUrl {
            XCTAssertTrue(url.scheme?.hasPrefix("http") ?? false)
        }
    }

    // MARK: Section population + empty/absent states

    func testLoadOperatorSectionsPopulatesEverySection() async {
        let jobService = MockJobService()
        jobService.queuedJobResponsesToReturn = [
            makeQueuedJob(id: "q1", assignedTo: TestData.testUUID, status: "Queued", position: 1, material: "PLA")
        ]
        let maintenance = MockMaintenanceService()
        maintenance.printerStatisticsToReturn = PrinterMaintenanceStatistics(printerId: TestData.testUUID, totalPrintHours: 88)
        maintenance.upcomingTasksToReturn = [makeUpcoming(name: "Lube", hoursUntilDue: 10)]
        mockService.detailsToReturn = PrinterDetails(
            id: TestData.testUUID, name: "Prusa MK4", backend: .moonraker,
            toolheads: [makeToolhead(index: 0, material: "PLA")],
            capabilities: .init(maxBuildVolumeX: nil, maxBuildVolumeY: nil, maxBuildVolumeZ: nil,
                                maxHotendTemp: nil, maxBedTemp: nil, hasHeatedBed: false)
        )
        mockService.historyToReturn = PrinterHistoryList(count: 1, jobs: [makeHistoryJob(id: "h1", status: "completed", end: 500)])

        let vm = makeOperatorViewModel(jobService: jobService, maintenanceService: maintenance)
        await vm.loadOperatorSections()

        XCTAssertEqual(vm.toolheads.count, 1)
        XCTAssertEqual(vm.hasHeatedBed, false, "Bed visibility uses read-only details, not heater-control permission")
        XCTAssertEqual(vm.assignedQueue.count, 1)
        XCTAssertEqual(vm.printerStatistics?.totalPrintHours, 88)
        XCTAssertEqual(vm.upcomingMaintenance.count, 1)
        XCTAssertEqual(vm.history.count, 1)
        XCTAssertEqual(maintenance.getUpcomingCalledWith?.printerId, TestData.testUUID, "Upcoming must be scoped to this printer")
        XCTAssertEqual(mockService.getHistoryCalledWith?.id, TestData.testUUID)
    }

    func testOperatorSectionsEmptyWhenServicesReturnNothing() async {
        let vm = makeOperatorViewModel()
        await vm.loadOperatorSections() // all mocks empty / stubbed to throw
        XCTAssertTrue(vm.toolheads.isEmpty)
        XCTAssertTrue(vm.assignedQueue.isEmpty)
        XCTAssertTrue(vm.nextQueuedJobs.isEmpty)
        XCTAssertTrue(vm.odometerRows.isEmpty)
        XCTAssertTrue(vm.historyTail.isEmpty)
        XCTAssertNil(vm.printerStatistics)
    }

    func testMainsailUrlNilWithoutBackendUrl() {
        let vm = makeOperatorViewModel()
        XCTAssertNil(vm.printer, "No printer loaded ⇒ no deep link")
        XCTAssertNil(vm.mainsailUrl)
    }

    // MARK: Dispatch-to action

    func testPrinterScopedServerHeadWinsWhenTimestampAndPositionDisagree() async throws {
        for reorderedServer in [false, true] {
            let service = MockJobService()
            let vm = makeOperatorViewModel(jobService: service)
            var printer = try TestData.decodePrinter()
            printer.isOnline = true
            printer.state = "idle"
            mockService.printerToReturn = printer
            let older = makeQueuedJob(
                id: UUID().uuidString, assignedTo: printer.id, status: "Queued",
                position: 2, revision: "older-revision", createdAt: Self.fixedNow.addingTimeInterval(-3600)
            )
            let moved = makeQueuedJob(
                id: UUID().uuidString, assignedTo: printer.id, status: "Queued",
                position: 1, revision: "moved-revision", createdAt: Self.fixedNow
            )
            service.queuedJobResponsesToReturn = reorderedServer ? [moved, older] : [older, moved]

            await vm.loadPrinter()
            let reviewed = try XCTUnwrap(vm.nextQueuedJobs.first)
            XCTAssertEqual(service.listPrinterQueueCalledWith, printer.id)
            XCTAssertFalse(service.listAllJobsCalled, "A cross-scope 200-row list cannot establish this printer's head")
            XCTAssertEqual(vm.nextQueuedJobs.map(\.id), service.queuedJobResponsesToReturn.map(\.id))
            await vm.startNextJob(reviewed)

            XCTAssertEqual(service.dispatchCalledWith, reorderedServer ? moved.job.jobUUID : older.job.jobUUID)
            XCTAssertEqual(service.dispatchReviewedRowVersion, reorderedServer ? "moved-revision" : "older-revision")
        }
    }

    func testStartNextJobUsesAssignedHeadAndReviewedRevision() async throws {
        let service = MockJobService()
        let vm = makeOperatorViewModel(jobService: service)
        var printer = try TestData.decodePrinter()
        printer.isOnline = true
        printer.state = "idle"
        vm.printer = printer
        mockService.printerToReturn = printer
        let id = UUID()
        vm.assignedQueue = [
            makeQueuedJob(id: id.uuidString, assignedTo: printer.id, status: "Queued",
                          position: 1, revision: "reviewed-revision")
        ]
        await vm.startNextJob(vm.assignedQueue[0])
        XCTAssertEqual(service.dispatchCalledWith, id)
        XCTAssertEqual(service.dispatchReviewedRowVersion, "reviewed-revision")
        XCTAssertNil(service.dispatchToCalledWith, "Starting an assigned job must not reassign it")
        XCTAssertNil(vm.dispatchError)
        XCTAssertFalse(vm.isDispatching)
        XCTAssertFalse(vm.isPerformingAction)
    }

    func testStartNextJobBlocksMissingRevisionAndActivePrinter() async throws {
        let service = MockJobService()
        let vm = makeOperatorViewModel(jobService: service)
        var printer = try TestData.decodePrinter()
        printer.isOnline = true
        printer.state = "idle"
        vm.printer = printer
        vm.assignedQueue = [
            makeQueuedJob(id: UUID().uuidString, assignedTo: printer.id, status: "Queued", position: 1)
        ]
        await vm.startNextJob(vm.assignedQueue[0])
        XCTAssertNil(service.dispatchCalledWith)
        XCTAssertNotNil(vm.dispatchError)
        printer.state = "printing"
        vm.printer = printer
        vm.assignedQueue = [
            makeQueuedJob(id: UUID().uuidString, assignedTo: printer.id, status: "Queued",
                          position: 1, revision: "revision")
        ]
        await vm.startNextJob(vm.assignedQueue[0])
        XCTAssertNil(service.dispatchCalledWith)
        XCTAssertNotNil(vm.dispatchError)
    }

    func testStartNextJobRejectsEveryOnlineNonIdleState() async throws {
        for state: String? in ["error", "maintenance", "busy", "unknown", "printing", "starting", "paused", nil] {
            let service = MockJobService()
            let vm = makeOperatorViewModel(jobService: service)
            var printer = try TestData.decodePrinter()
            printer.isOnline = true
            printer.state = state
            vm.printer = printer
            vm.assignedQueue = [
                makeQueuedJob(id: UUID().uuidString, assignedTo: printer.id, status: "Queued",
                              position: 1, revision: "revision")
            ]

            XCTAssertFalse(vm.isIdle, "\(state ?? "nil") must disable Start next job")
            await vm.startNextJob(vm.assignedQueue[0])

            XCTAssertNil(service.dispatchCalledWith, "\(state ?? "nil") must not dispatch")
            XCTAssertNil(service.dispatchToCalledWith)
            XCTAssertEqual(vm.dispatchError, "The printer must be idle before starting the next job.")
            XCTAssertFalse(vm.isDispatching)
        }
    }

    func testStartNextJobExplainsOfflineBusyEmptyStaleAndMalformedQueue() async throws {
        for scenario in ["offline", "busy", "empty", "stale", "invalid-id", "missing-revision"] {
            let service = MockJobService()
            let vm = makeOperatorViewModel(jobService: service)
            var printer = try TestData.decodePrinter()
            printer.isOnline = scenario != "offline"
            printer.state = "idle"
            vm.printer = printer
            let reviewed = makeQueuedJob(
                id: scenario == "invalid-id" ? "not-a-uuid" : UUID().uuidString,
                assignedTo: printer.id, status: "Queued", position: 1,
                revision: scenario == "missing-revision" ? nil : "reviewed"
            )
            vm.assignedQueue = scenario == "empty" ? [] : [reviewed]
            if scenario == "stale" {
                vm.assignedQueue = [
                    makeQueuedJob(id: UUID().uuidString, assignedTo: printer.id, status: "Queued",
                                  position: 1, revision: "new-head")
                ]
            }
            vm.isDispatching = scenario == "busy"

            await vm.startNextJob(reviewed)

            let expected: String
            switch scenario {
            case "offline": expected = "Reconnect this printer before starting the next job."
            case "busy": expected = "Wait for the current printer action to finish before starting a job."
            case "empty": expected = "There is no waiting job assigned to this printer. Refresh the queue."
            case "stale": expected = "The next job changed. Refresh the queue and review the new head before starting it."
            case "invalid-id": expected = "The next job has an invalid identifier. Refresh the queue before starting it."
            default: expected = "The next job has no revision. Refresh the queue before starting it."
            }
            XCTAssertEqual(vm.dispatchError, expected, scenario)
            XCTAssertNil(service.dispatchCalledWith, scenario)
        }
    }

    func testStartNextJobSurfacesServiceFailure() async throws {
        let service = MockJobService()
        service.actionErrorToThrow = NetworkError.forbidden
        let vm = makeOperatorViewModel(jobService: service)
        var printer = try TestData.decodePrinter()
        printer.isOnline = true
        printer.state = "idle"
        vm.printer = printer
        vm.assignedQueue = [
            makeQueuedJob(id: UUID().uuidString, assignedTo: printer.id, status: "Queued",
                          position: 1, revision: "revision")
        ]
        await vm.startNextJob(vm.assignedQueue[0])
        XCTAssertNotNil(vm.dispatchError)
        XCTAssertFalse(vm.isDispatching)
    }

    func testStartNextJobDoesNotSubstituteNewHeadForReviewedJob() async throws {
        let service = MockJobService()
        let vm = makeOperatorViewModel(jobService: service)
        var printer = try TestData.decodePrinter()
        printer.isOnline = true
        printer.state = "idle"
        vm.printer = printer
        let reviewed = makeQueuedJob(id: UUID().uuidString, assignedTo: printer.id,
                                     status: "Queued", position: 1, revision: "old")
        vm.assignedQueue = [
            makeQueuedJob(id: UUID().uuidString, assignedTo: printer.id,
                          status: "Queued", position: 1, revision: "new")
        ]
        await vm.startNextJob(reviewed)
        XCTAssertNil(service.dispatchCalledWith)
        XCTAssertNotNil(vm.dispatchError)
    }

    func testBeginDispatchLoadsCandidatesSortedByScore() async {
        let jobService = MockJobService()
        jobService.candidatesToReturn = [
            DispatchCandidate(printerId: TestData.testUUID, printerName: "Low", score: 10, eliminated: false, eliminationReasons: []),
            DispatchCandidate(printerId: TestData.testUUID2, printerName: "High", score: 90, eliminated: false, eliminationReasons: [])
        ]
        let vm = makeOperatorViewModel(jobService: jobService)
        let job = makeQueuedJob(id: UUID().uuidString, assignedTo: TestData.testUUID, status: "Queued", position: 1)

        await vm.beginDispatch(for: job)

        XCTAssertEqual(vm.dispatchTargetJob?.id, job.id)
        XCTAssertEqual(vm.dispatchCandidates.map(\.printerName), ["High", "Low"], "Candidates sorted by descending score")
        XCTAssertEqual(jobService.getCandidatesCalledWith, job.job.jobUUID)
        XCTAssertFalse(vm.isLoadingCandidates)
    }

    func testDispatchToCallsServiceAndClearsTarget() async {
        let jobService = MockJobService()
        let vm = makeOperatorViewModel(jobService: jobService)
        let job = makeQueuedJob(id: UUID().uuidString, assignedTo: TestData.testUUID, status: "Queued", position: 1)
        vm.dispatchTargetJob = job

        await vm.dispatch(job, to: TestData.testUUID2)

        XCTAssertEqual(jobService.dispatchToCalledWith?.jobId, job.job.jobUUID)
        XCTAssertEqual(jobService.dispatchToCalledWith?.printerId, TestData.testUUID2)
        XCTAssertNil(vm.dispatchTargetJob, "Successful dispatch clears the sheet")
        XCTAssertFalse(vm.isDispatching)
    }

    // MARK: Maintenance log completion

    func testLogMaintenanceCompletionPostsRequestAndRecordsTask() async {
        let maintenance = MockMaintenanceService()
        let taskId = UUID()
        maintenance.createdLogToReturn = MaintenanceLog(
            id: UUID(), printerId: TestData.testUUID, printerMaintenanceScheduleId: nil,
            resolvedAlertId: nil, maintenanceTaskId: taskId, taskName: "Nozzle swap",
            notes: nil, component: "Nozzle", performedBy: "op", performedAt: Self.fixedNow,
            durationMinutes: nil, cost: nil, partsReplaced: nil, printerHoursAtMaintenance: nil,
            createdAt: Self.fixedNow
        )
        let vm = makeOperatorViewModel(maintenanceService: maintenance)
        let row = PrinterDetailViewModel.OdometerRow(
            id: "r", title: "Nozzle swap", component: "Nozzle", taskId: taskId,
            currentHours: 120, thresholdHours: 120, hoursUntilDue: 0,
            isOverdue: true, isDueToday: false
        )

        await vm.logMaintenanceCompletion(row, performedBy: "op")

        XCTAssertEqual(maintenance.createLogCalledWith?.printerId, TestData.testUUID)
        XCTAssertEqual(maintenance.createLogCalledWith?.taskId, taskId)
        XCTAssertEqual(maintenance.createLogCalledWith?.taskName, "Nozzle swap")
        XCTAssertEqual(maintenance.createLogCalledWith?.performedBy, "op")
        XCTAssertEqual(vm.lastLoggedMaintenanceTaskId, taskId)
        XCTAssertNil(vm.actionError)
    }

    /// R3528-B04: every mutation entry point fails closed while the page
    /// shows the unconfirmed cached summary — no service call of any kind.
    func testEveryMutationIsGatedWhileCachedPrinterIsShown() async throws {
        let jobService = MockJobService()
        let maintenance = MockMaintenanceService()
        let autoDispatch = MockAutoDispatchService()
        let vm = makeOperatorViewModel(jobService: jobService, maintenanceService: maintenance)
        vm.configureAutoDispatch(autoDispatch)
        var cached = try TestData.decodePrinter()
        cached.isOnline = true
        cached.state = "idle"
        vm.seedCachedPrinter(cached)
        XCTAssertTrue(vm.isShowingCachedPrinter)

        let job = makeQueuedJob(
            id: UUID().uuidString, assignedTo: cached.id, status: "Queued",
            position: 1, revision: "revision"
        )
        vm.assignedQueue = [job]
        let row = PrinterDetailViewModel.OdometerRow(
            id: "r", title: "Nozzle swap", component: "Nozzle", taskId: UUID(),
            currentHours: 120, thresholdHours: 120, hoursUntilDue: 0,
            isOverdue: true, isDueToday: false
        )
        let actions: [(name: String, run: () async -> Void)] = [
            ("startNextJob", { await vm.startNextJob(job) }),
            ("dispatch", { await vm.dispatch(job, to: UUID()) }),
            ("setActiveSpool", { await vm.setActiveSpool(self.makeSpool()) }),
            ("ejectFilament", { await vm.ejectFilament() }),
            ("clearActiveSpoolAssignment", { await vm.clearActiveSpoolAssignment() }),
            ("bindToolheadSpool", { await vm.bindToolheadSpool(self.makeSpool(), at: 0) }),
            ("prepareReadyConfirmation", { await vm.prepareReadyConfirmation() }),
            ("markPrinterReady", { await vm.markPrinterReady() }),
            ("logMaintenanceCompletion", { await vm.logMaintenanceCompletion(row, performedBy: "op") }),
            ("loadPhysicalFilament", { await vm.loadPhysicalFilament() }),
            ("pausePrinter", { await vm.pausePrinter() }),
            ("resumePrinter", { await vm.resumePrinter() }),
            ("toggleMaintenance", { await vm.toggleMaintenance() }),
            ("loadFilament", { vm.loadFilament() }),
            ("requestCancel", { vm.requestCancel() }),
        ]

        for action in actions {
            await action.run()
            XCTAssertNil(jobService.dispatchCalledWith, "\(action.name) must not start a job")
            XCTAssertNil(jobService.dispatchToCalledWith, "\(action.name) must not dispatch")
            XCTAssertNil(mockService.setActiveSpoolCalledWith, "\(action.name) must not touch the spool")
            XCTAssertTrue(mockService.bindToolheadSpoolCalls.isEmpty, "\(action.name) must not bind a spool")
            XCTAssertTrue(mockService.physicalFilamentCalls.isEmpty, "\(action.name) must not move filament")
            XCTAssertNil(mockService.pauseCalledWith, "\(action.name) must not pause")
            XCTAssertNil(mockService.resumeCalledWith, "\(action.name) must not resume")
            XCTAssertNil(mockService.maintenanceCalledWith, "\(action.name) must not toggle maintenance")
            XCTAssertNil(autoDispatch.getStatusCalledWith, "\(action.name) must not review ready status")
            XCTAssertNil(autoDispatch.markReadyCalledWith, "\(action.name) must not mark ready")
            XCTAssertNil(maintenance.createLogCalledWith, "\(action.name) must not log maintenance")
            XCTAssertFalse(vm.showSpoolPicker, "\(action.name) must not open the spool picker")
            XCTAssertNil(vm.pendingAction, "\(action.name) must not stage a confirmation")
            XCTAssertFalse(vm.isPerformingAction, "\(action.name) must not go busy")
        }
    }
}

/// Camera route resolution and stream authentication for the Printer Status camera (#3334).
final class CameraURLResolverTests: XCTestCase {
    private let base = URL(string: "https://farm.example.com:8443")!
    private let proxyPath = "/api/printers/11111111-2222-3333-4444-555555555555/camera/stream"

    func testRelativeProxyPathResolvesAgainstServerBaseURL() {
        let resolved = CameraURLResolver.resolve(proxyPath, baseURL: base)
        XCTAssertEqual(resolved?.absoluteString, "https://farm.example.com:8443\(proxyPath)")
    }

    func testRelativePathResolutionMatchesAPIClientSemanticsForBaseWithPath() {
        let resolved = CameraURLResolver.resolve(proxyPath, baseURL: URL(string: "https://farm.example.com/ui/")!)
        XCTAssertEqual(resolved?.absoluteString, "https://farm.example.com\(proxyPath)")
    }

    func testAbsoluteHTTPURLPassesThroughUnchanged() {
        let absolute = "http://192.168.1.50:8080/?action=stream"
        XCTAssertEqual(CameraURLResolver.resolve(absolute, baseURL: base)?.absoluteString, absolute)
        XCTAssertEqual(CameraURLResolver.resolve(absolute, baseURL: nil)?.absoluteString, absolute)
    }

    func testRelativePathWithoutBaseURLIsUnresolvable() {
        XCTAssertNil(CameraURLResolver.resolve(proxyPath, baseURL: nil))
    }

    func testNilEmptyAndNonHTTPValuesAreRejected() {
        XCTAssertNil(CameraURLResolver.resolve(nil, baseURL: base))
        XCTAssertNil(CameraURLResolver.resolve("   ", baseURL: base))
        XCTAssertNil(CameraURLResolver.resolve("rtsp://printer.local/live", baseURL: base))
    }

    func testSnapshotReferenceAcceptsRelativeProxyAndAbsoluteHTTP() {
        XCTAssertTrue(CameraURLResolver.isSnapshotReference("/api/printers/x/camera/snapshot"))
        XCTAssertTrue(CameraURLResolver.isSnapshotReference("http://printer.local/snapshot.jpg"))
        XCTAssertFalse(CameraURLResolver.isSnapshotReference(nil))
        XCTAssertFalse(CameraURLResolver.isSnapshotReference(""))
        XCTAssertFalse(CameraURLResolver.isSnapshotReference("rtsp://printer.local/live"))
    }

    func testMjpegRequestToServerOriginCarriesBearerToken() throws {
        let url = try XCTUnwrap(CameraURLResolver.resolve(proxyPath, baseURL: base))
        let request = CameraURLResolver.streamRequest(for: url, serverBaseURL: base, accessToken: "token-123")
        XCTAssertEqual(request.url, url)
        XCTAssertEqual(request.value(forHTTPHeaderField: "Authorization"), "Bearer token-123")
    }

    func testMjpegRequestToDefaultPortServerOriginCarriesBearerToken() throws {
        let server = URL(string: "https://farm.example.com")!
        let url = try XCTUnwrap(URL(string: "https://farm.example.com:443\(proxyPath)"))
        let request = CameraURLResolver.streamRequest(for: url, serverBaseURL: server, accessToken: "token-123")
        XCTAssertEqual(request.value(forHTTPHeaderField: "Authorization"), "Bearer token-123")
    }

    func testMjpegRequestToForeignOriginOmitsBearerToken() throws {
        let url = try XCTUnwrap(URL(string: "http://192.168.1.50:8080/?action=stream"))
        let request = CameraURLResolver.streamRequest(for: url, serverBaseURL: base, accessToken: "token-123")
        XCTAssertNil(request.value(forHTTPHeaderField: "Authorization"))
    }

    func testMjpegRequestWithoutTokenOmitsAuthorization() throws {
        let url = try XCTUnwrap(CameraURLResolver.resolve(proxyPath, baseURL: base))
        XCTAssertNil(CameraURLResolver.streamRequest(for: url, serverBaseURL: base, accessToken: nil)
            .value(forHTTPHeaderField: "Authorization"))
    }

    func testDemoServiceReturnsRelativeProxyRoutes() async throws {
        var printer = try TestData.decodePrinter()
        let id = printer.id
        printer.cameraStreamUrl = "http://demo.local/stream"
        printer.cameraSnapshotUrl = "http://demo.local/snapshot.jpg"
        let service = DemoPrinterService(printers: [printer])

        let camera = try await service.getCameraUrl(id: id)

        let lowered = id.uuidString.lowercased()
        XCTAssertEqual(camera.streamUrl, "/api/printers/\(lowered)/camera/stream")
        XCTAssertEqual(camera.snapshotUrl, "/api/printers/\(lowered)/camera/snapshot")
        XCTAssertNotNil(CameraURLResolver.resolve(camera.streamUrl, baseURL: base))
        let listed = try await service.listCameraUrls()
        XCTAssertEqual(listed.first?.cameraStreamUrl, camera.streamUrl)
    }
}
