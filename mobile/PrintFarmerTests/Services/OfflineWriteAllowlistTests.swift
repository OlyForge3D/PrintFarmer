import XCTest
@testable import PrintFarmer

// MARK: - Allowlist, classifier, review-and-retry, and VM enqueue integration
//
// Proves the scope lock (only part adjustment + harvest can be encoded /
// enqueued — no live printer/filament command has any representation), the
// single shared failure classifier, the two-step review-and-retry-as-new
// (reads current state, mints a NEW key ONLY on explicit confirm), and the
// additive view-model enqueue-on-offline-failure integration.

@MainActor
final class OfflineWriteAllowlistTests: XCTestCase {

    // MARK: Static allowlist proof

    func testAllowlistIsExactlyFourKinds() {
        XCTAssertEqual(
            OfflineWriteKind.allCases,
            [.partAdjustment, .harvest, .taskComplete, .toolheadBind]
        )
        XCTAssertEqual(
            OfflineWriteKind.allCases.count, 4,
            "After Q2 the queue encodes EXACTLY four operation kinds — part adjustment, harvest, task complete, toolhead bind. Widening scope requires adding a case here; a live printer/filament command has no kind."
        )
    }

    func testAllowlistedOperationsRouteOnlyToPartWriteEndpoints() {
        let adjust = OfflineQueueFixtures.adjust(sku: "SKU-A", key: "k")
        let harvest = OfflineQueueFixtures.harvest(key: "k")
        XCTAssertEqual(adjust.route.method, "POST")
        XCTAssertTrue(adjust.route.path.hasPrefix("/api/parts-inventory/"))
        XCTAssertTrue(adjust.route.path.hasSuffix("/adjust"))
        XCTAssertEqual(harvest.route.method, "POST")
        XCTAssertTrue(harvest.route.path.hasPrefix("/api/job-queue/"))
        XCTAssertTrue(harvest.route.path.hasSuffix("/harvest"))
    }

    func testTaskCompleteAndToolheadBindRouteToTheirCanonicalEndpoints() {
        let complete = OfflineQueueFixtures.taskComplete(taskID: "T-1", key: "k")
        XCTAssertEqual(complete.route.method, "POST")
        XCTAssertEqual(complete.route.path, "/api/tasks/T-1/complete")

        let printerID = UUID()
        let bind = OfflineQueueFixtures.toolheadBind(printerID: printerID, toolheadIndex: 2, key: "k", spoolId: 9)
        XCTAssertEqual(bind.route.method, "PUT")
        XCTAssertEqual(bind.route.path, "/api/printers/\(printerID.uuidString)/toolheads/2/spool")
    }

    // MARK: Runtime encode/decode round-trip

    func testBothOperationsRoundTripThroughCodable() throws {
        let encoder = JSONEncoder()
        let decoder = JSONDecoder()
        for op in [OfflineQueueFixtures.adjust(sku: "SKU-A", key: "k1", delta: -3),
                   OfflineQueueFixtures.harvest(jobId: UUID(), key: "k2"),
                   OfflineQueueFixtures.taskComplete(taskID: "T-1", key: "k3"),
                   OfflineQueueFixtures.toolheadBind(toolheadIndex: 1, key: "k4", spoolId: 7, expectedPriorSpoolId: 3)] {
            let data = try encoder.encode(op)
            let decoded = try decoder.decode(OfflineWriteOperation.self, from: data)
            XCTAssertEqual(decoded, op)
        }
    }

    // MARK: Live-command discriminators cannot decode into a replayable op

    func testUnknownKindDiscriminatorsAreRejected() {
        // A representative set of live printer/filament commands that must
        // NEVER be encodable/enqueueable — each is rejected on decode.
        let liveCommands = ["pausePrint", "resumePrint", "cancelPrint",
                            "setTemperature", "moveAxis", "unloadFilament",
                            "loadFilament", "purge", "toolChange",
                            "mmuSelect", "validateSwap",
                            "taskSkip", "taskDismiss"]
        let decoder = JSONDecoder()
        for command in liveCommands {
            let json = Data("{\"kind\":\"\(command)\"}".utf8)
            XCTAssertThrowsError(try decoder.decode(OfflineWriteOperation.self, from: json)) { error in
                guard let unknown = error as? OfflineWriteOperation.UnknownKindError else {
                    return XCTFail("\(command) should be an UnknownKindError, got \(error)")
                }
                XCTAssertEqual(unknown.raw, command)
            }
        }
    }

    // MARK: Classifier mapping table

    private func reason(_ outcome: OfflineWriteReplayOutcome) -> OfflineWriteConflictReason? {
        if case .conflict(let conflict) = outcome { return conflict.reason }
        return nil
    }

    private func wrongBinConflict() -> PartsInventoryConflict {
        PartsInventoryConflict(
            code: PartsInventoryConflict.wrongBinCode, title: "Wrong bin", detail: "Scan B1",
            mismatches: [WrongBinMismatch(partSku: "SKU-A", expectedBinCode: "B1", scannedBinCode: "B2")],
            jobId: nil, projectFileId: nil, gcodeFileId: nil, guidance: nil
        )
    }

    private func mappingRequiredConflict() -> PartsInventoryConflict {
        PartsInventoryConflict(
            code: PartsInventoryConflict.partMappingRequiredCode, title: "Mapping required",
            detail: "No output mapping", mismatches: nil, jobId: UUID(),
            projectFileId: nil, gcodeFileId: nil, guidance: "Add a mapping"
        )
    }

    func testTransientAndServerFailuresAreRetryable() {
        let retryables: [NetworkError] = [
            .noConnection, .timeout, .serverUnreachable, .staleServerResponse,
            .invalidResponse, .serverError(500), .serverError(503),
            .transportError(URLError(.networkConnectionLost)),
            .clientError(408, nil), .clientError(425, nil), .clientError(429, nil)
        ]
        for error in retryables {
            XCTAssertEqual(OfflineWriteReplayClassifier.outcome(for: error), .retryable, "\(error) must be retryable")
            XCTAssertTrue(OfflineWriteReplayClassifier.isEnqueueableOfflineFailure(error), "\(error) is enqueueable")
        }
    }

    func testIdentityFailuresStopReplayWithoutMutation() {
        for error in [NetworkError.unauthorized, NetworkError.authFailed("expired")] {
            XCTAssertEqual(OfflineWriteReplayClassifier.outcome(for: error), .identityChanged)
            XCTAssertFalse(OfflineWriteReplayClassifier.isEnqueueableOfflineFailure(error))
        }
    }

    func testTerminalConflictsMapToExplicitReasons() {
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: NetworkError.forbidden)), .authorization)
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: .partsInventoryConflict(wrongBinConflict()))), .wrongBin)
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: .partsInventoryConflict(mappingRequiredConflict()))), .mappingRequired)
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: .clientError(400, nil))), .validation)
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: .clientError(422, nil))), .validation)
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: .conflict(nil))), .businessConflict)
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: .notFound)), .businessConflict)
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: .methodNotAllowed)), .businessConflict)
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: .clientError(409, nil))), .businessConflict)
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: .preconditionFailed(nil))), .staleState)
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: .preconditionRequired(nil))), .staleState)

        let idempotencyConflict = APIError(title: nil, status: 409, detail: "dup", errors: nil, message: nil, code: "idempotencyKeyConflict")
        XCTAssertEqual(reason(OfflineWriteReplayClassifier.outcome(for: .clientError(409, idempotencyConflict))), .sameKeyDifferentBody)

        // None of the terminal rejections may be silently re-enqueued.
        for error in [NetworkError.forbidden, .clientError(422, nil), .clientError(409, idempotencyConflict),
                     .partsInventoryConflict(wrongBinConflict()), .notFound,
                     .preconditionFailed(nil), .preconditionRequired(nil)] {
            XCTAssertFalse(OfflineWriteReplayClassifier.isEnqueueableOfflineFailure(error), "\(error) must NOT be enqueued")
        }
    }

    // MARK: Review-and-retry-as-new (status VM)

    func testConflictRetainsServerExplanationWithoutEnqueueing() {
        let api = APIError(
            title: "Conflict", status: 409, detail: "Another physical operation owns the printer barrier.",
            errors: nil, message: nil, code: "FenceConflict"
        )
        let error = NetworkError.conflict(api)
        guard case .conflict(let conflict) = OfflineWriteReplayClassifier.outcome(for: error) else {
            return XCTFail("Expected terminal conflict")
        }
        XCTAssertEqual(conflict.reason, .businessConflict)
        XCTAssertEqual(conflict.message, api.detail)
        XCTAssertFalse(OfflineWriteReplayClassifier.isEnqueueableOfflineFailure(error))
        XCTAssertFalse(OfflineWriteReplayClassifier.isEnqueueableOfflineFailure(NetworkError.conflict(nil)))
    }

    func testReviewReadsCurrentStateAndMintsNewKeyOnlyOnConfirm() async {
        let serverID = UUID(); let userID = UUID()
        let store = InMemoryOfflineWriteQueueStore()
        let clock = MutableOfflineQueueClock(OfflineQueueFixtures.epoch)
        let queue = OfflineWriteQueue(
            store: store, transport: ScriptedReplayTransport(fallback: .success), clock: clock
        )
        await queue.bind(serverID: serverID, userID: userID)
        _ = await queue.enqueue(OfflineQueueFixtures.adjust(sku: "SKU-A", key: "original-key"))

        // Age the item strictly beyond the 7-day window, then a replay pass
        // parks it as expiredNeedsReview WITHOUT any network request.
        clock.advance(OfflineQueueFixtures.sevenDays + 1)
        await queue.replayPending()

        let service = MockPartsInventoryService()
        service.partsToReturn = [makePart(sku: "SKU-A", onHand: 42)]
        let vm = OfflineQueueStatusViewModel(queue: queue, partsInventoryService: service)
        await vm.refresh()
        XCTAssertEqual(vm.entries.count, 1)
        guard let entry = vm.entries.first else { return XCTFail("expected one entry") }
        XCTAssertEqual(entry.item.status, .expiredNeedsReview)

        // STEP 1 — beginReview reads current server state and stages it, but
        // mints NOTHING: the queue still holds the SAME item with the OLD key.
        await vm.beginReview(entry)
        XCTAssertEqual(service.listPartsCalls.count, 1, "review must read current server state exactly once")
        XCTAssertEqual(vm.review?.currentOnHandBySku["SKU-A"], 42)
        let beforeConfirm = await queue.items(forServer: serverID, user: userID)
        XCTAssertEqual(beforeConfirm.map { $0.idempotencyKey }, ["original-key"], "no new intent may be minted before explicit confirm")
        XCTAssertTrue(service.adjustPartCalls.isEmpty, "review must NOT silently replay")

        // STEP 2 — confirm mints a NEW key and replaces the reviewed item.
        await vm.confirmRetryAsNew()
        let afterConfirm = await queue.items(forServer: serverID, user: userID)
        XCTAssertEqual(afterConfirm.count, 1, "exactly one item remains — the renewed intent")
        let newKey = afterConfirm[0].idempotencyKey
        XCTAssertNotEqual(newKey, "original-key", "retry-as-new must mint a fresh idempotency key")
        XCTAssertTrue(afterConfirm[0].status.isPending, "the renewed intent is a fresh, replayable item")
        XCTAssertNil(vm.review)
    }

    /// A double tap on Retry as New confirms one review once, not twice.
    func test_concurrentRetryAsNewConfirmsMintOneIntent() async {
        let serverID = UUID(); let userID = UUID()
        let store = InMemoryOfflineWriteQueueStore()
        let clock = MutableOfflineQueueClock(OfflineQueueFixtures.epoch)
        let queue = OfflineWriteQueue(
            store: store, transport: ScriptedReplayTransport(fallback: .success), clock: clock
        )
        await queue.bind(serverID: serverID, userID: userID)
        _ = await queue.enqueue(OfflineQueueFixtures.adjust(sku: "SKU-A", key: "original-key"))
        clock.advance(OfflineQueueFixtures.sevenDays + 1)
        await queue.replayPending()

        let service = MockPartsInventoryService()
        service.partsToReturn = [makePart(sku: "SKU-A", onHand: 42)]
        let vm = OfflineQueueStatusViewModel(queue: queue, partsInventoryService: service)
        await vm.refresh()
        guard let entry = vm.entries.first else { return XCTFail("expected one entry") }
        await vm.beginReview(entry)

        async let first: Void = vm.confirmRetryAsNew()
        async let second: Void = vm.confirmRetryAsNew()
        _ = await (first, second)

        let items = await queue.items(forServer: serverID, user: userID)
        XCTAssertEqual(items.count, 1, "one review must mint exactly one new intent")
        XCTAssertNotEqual(items.first?.idempotencyKey, "original-key")
    }

    // MARK: Local fixtures

    private func makePart(sku: String, onHand: Int) -> PartInventoryResponse {
        PartInventoryResponse(
            id: UUID(), sku: sku, name: "Part", description: nil, modelFileRef: nil,
            defaultBinId: nil, defaultBinCode: nil, defaultBinName: nil,
            onHand: onHand, reorderPoint: 2, needsReorder: false, isActive: true,
            createdAt: .now, updatedAt: .now
        )
    }
}
