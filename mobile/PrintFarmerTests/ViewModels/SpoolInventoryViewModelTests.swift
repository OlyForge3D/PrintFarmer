import XCTest
@testable import PrintFarmer

/// Tests for SpoolInventoryViewModel: loading, filtering, search, NFC scanning,
/// delete, and error handling using MockSpoolService and MockScannerService.
@MainActor
final class SpoolInventoryViewModelTests: XCTestCase {

    private var mockService: MockSpoolService!
    private var mockScanner: MockScannerService!
    private var viewModel: SpoolInventoryViewModel!

    override func setUp() async throws {
        try await super.setUp()
        mockService = MockSpoolService()
        mockScanner = MockScannerService()
        viewModel = SpoolInventoryViewModel()
        viewModel.configure(spoolService: mockService)
        viewModel.configureNFC(scanner: mockScanner)
    }

    override func tearDown() async throws {
        viewModel = nil
        mockScanner = nil
        mockService = nil
        try await super.tearDown()
    }

    // MARK: - Initial State

    func testInitialState() {
        XCTAssertTrue(viewModel.spools.isEmpty)
        XCTAssertEqual(viewModel.searchText, "")
        XCTAssertNil(viewModel.selectedMaterial)
        XCTAssertNil(viewModel.selectedStatus)
        XCTAssertFalse(viewModel.isLoading)
        XCTAssertNil(viewModel.errorMessage)
        XCTAssertFalse(viewModel.isScanning)
        XCTAssertNil(viewModel.scanError)
        XCTAssertNil(viewModel.scannedSpoolData)
        XCTAssertFalse(viewModel.showScannedDataSheet)
        XCTAssertNil(viewModel.highlightedSpoolId)
    }

    // MARK: - Load Spools

    func testLoadSpoolsSuccess() async {
        let spools = [makeSpool(id: 1, material: "PLA"), makeSpool(id: 2, material: "PETG")]
        mockService.spoolsPageToReturn = SpoolmanPagedResult(items: spools, totalCount: 2)

        await viewModel.loadSpools()

        XCTAssertEqual(viewModel.spools.count, 2)
        XCTAssertTrue(mockService.listSpoolsCalled)
        XCTAssertFalse(viewModel.isLoading)
        XCTAssertNil(viewModel.errorMessage)
    }

    func testInventoryRefreshKeepsLoadedFilterButUpdatesAssignments() async throws {
        let printers = MockPrinterService()
        var printer = try TestData.decodePrinter()
        printer.spoolInfo = PrinterSpoolInfo(hasActiveSpool: true, activeSpoolId: 1)
        printers.printersToReturn = [printer]
        viewModel.configure(printerService: printers)
        viewModel.selectedStatus = .inUse
        mockService.spoolsPageToReturn = SpoolmanPagedResult(
            items: [makeSpool(id: 1, material: "PLA", inUse: true)], totalCount: 1
        )
        await viewModel.loadSpools()
        XCTAssertEqual(viewModel.assignedPrinterName(for: 1), printer.name)
        XCTAssertEqual(viewModel.filteredSpools.map(\.id), [1])

        printers.printersToReturn = []
        mockService.spoolsPageToReturn = SpoolmanPagedResult(
            items: [makeSpool(id: 1, material: "PLA", inUse: false)], totalCount: 1
        )
        await viewModel.loadSpools()
        XCTAssertNil(viewModel.assignedPrinterName(for: 1))
        XCTAssertEqual(viewModel.selectedStatus, .inUse)
        XCTAssertTrue(viewModel.filteredSpools.isEmpty)
    }

    func testCachedScanKeepsSnapshotWhenRouteOvertakesOrdinaryPrinterRead() async throws {
        let model = try XCTUnwrap(viewModel)
        let router = AppRouter()
        router.selectedTab = .filament
        let cached = makeSpool(id: 2, material: "PETG", inUse: true)
        let printers = MockPrinterService()
        var printer = try TestData.decodePrinter()
        printer.spoolInfo = PrinterSpoolInfo(hasActiveSpool: true, activeSpoolId: cached.id)
        printers.printersToReturn = [printer]
        model.configure(printerService: printers)
        mockService.spoolsPageToReturn = SpoolmanPagedResult(items: [cached], totalCount: 1)
        await SpoolInventoryView.reloadInventory(viewModel: model, router: router)

        let ordinaryRead = AsyncBarrier()
        let routeRead = AsyncBarrier()
        let expiry = AsyncBarrier()
        defer { ordinaryRead.close(); routeRead.close(); model.clearHighlight(); expiry.close() }
        model._highlightExpirySleepOverride = { _, _ in await expiry.arriveAndWait() }
        mockService.spoolsPageToReturn = SpoolmanPagedResult(
            items: [makeSpool(id: 1, material: "PLA"), makeSpool(id: cached.id, material: "ABS")], totalCount: 2
        )
        printers.listHandler = { _ in await ordinaryRead.arriveAndWait(); return [] }
        let refresh = Task { await SpoolInventoryView.reloadInventory(viewModel: model, router: router) }
        await ordinaryRead.waitUntilArrived()
        @MainActor func checkSnapshot() {
            XCTAssertEqual(model.spools.map(\.id), [cached.id])
            XCTAssertEqual(model.spools.first?.material, cached.material)
            XCTAssertEqual(model.spools.first?.inUse, true)
            XCTAssertTrue(model.printerAssignmentsLoaded)
            XCTAssertEqual(model.assignedPrinterName(for: cached.id), printer.name)
        }
        checkSnapshot()
        router.navigate(to: .spoolDetail(id: 1), capabilities: .defaults)
        mockService.beforeListSpools = { await routeRead.arriveAndWait() }
        let route = Task { await SpoolInventoryView.reloadInventory(viewModel: model, router: router) }
        await routeRead.waitUntilArrived()
        mockScanner.scanResultToReturn = .spoolId(cached.id)
        let scan = try XCTUnwrap(model.handleNFCScan())
        let completed = expectation(description: "Cached scan completed before either obsolete read")
        Task {
            await scan.value
            completed.fulfill()
        }
        await fulfillment(of: [completed], timeout: 5)
        XCTAssertEqual(model.highlightedSpoolId, cached.id)
        XCTAssertNil(router.pendingSpoolHighlightId)
        checkSnapshot()
        ordinaryRead.release()
        await refresh.value
        checkSnapshot()
        routeRead.release()
        await route.value
        await scan.value
        checkSnapshot()
        XCTAssertEqual(model.highlightedSpoolId, cached.id)
        XCTAssertEqual(model.highlightGeneration, 1)

        mockService.beforeListSpools = nil
        printers.listHandler = nil
        printers.printersToReturn = []
        await SpoolInventoryView.reloadInventory(viewModel: model, router: router)
        XCTAssertEqual(model.findSpool(byId: cached.id)?.material, "ABS")
        XCTAssertTrue(model.printerAssignmentsLoaded)
        XCTAssertNil(model.assignedPrinterName(for: cached.id))
    }

    func testCancelledRefreshAndListFailureKeepSnapshotButPrinterFailureClearsNames() async throws {
        let model = try XCTUnwrap(viewModel)
        let printers = MockPrinterService()
        var printer = try TestData.decodePrinter()
        printer.spoolInfo = PrinterSpoolInfo(hasActiveSpool: true, activeSpoolId: 2)
        printers.printersToReturn = [printer]
        model.configure(printerService: printers)
        mockService.spoolsPageToReturn = SpoolmanPagedResult(items: [makeSpool(id: 2, material: "PLA", inUse: true)], totalCount: 1)
        await model.loadSpools()
        mockService.spoolsPageToReturn = SpoolmanPagedResult(items: [makeSpool(id: 2, material: "ABS")], totalCount: 1)
        let read = AsyncBarrier()
        defer { read.close() }
        printers.listHandler = { _ in await read.arriveAndWait(); return [] }
        let refresh = Task { await model.loadSpools() }
        await read.waitUntilArrived()
        refresh.cancel()
        read.release()
        await refresh.value
        XCTAssertFalse(model.isLoading)
        XCTAssertNil(model.errorMessage)
        XCTAssertEqual(model.spools.first?.material, "PLA")
        XCTAssertTrue(model.printerAssignmentsLoaded)
        XCTAssertEqual(model.assignedPrinterName(for: 2), printer.name)

        printers.listHandler = nil
        mockService.errorToThrow = NetworkError.timeout
        await model.loadSpools()
        XCTAssertNotNil(model.errorMessage)
        XCTAssertEqual(printers.listPrintersCallCount, 2)
        XCTAssertEqual(model.spools.first?.material, "PLA")
        XCTAssertTrue(model.printerAssignmentsLoaded)
        XCTAssertEqual(model.assignedPrinterName(for: 2), printer.name)

        mockService.errorToThrow = nil
        printers.errorToThrow = NetworkError.timeout
        await model.loadSpools()
        XCTAssertEqual(model.spools.first?.material, "ABS")
        XCTAssertFalse(model.printerAssignmentsLoaded)
        XCTAssertNil(model.assignedPrinterName(for: 2))
    }

    func testStagedRouteRespectsOnlySuccessfulDeletesAndLaterRefresh() async throws {
        let model = try XCTUnwrap(viewModel)
        let router = AppRouter()
        router.selectedTab = .filament
        let target = makeSpool(id: 1, material: "PLA", inUse: true)
        let removed = makeSpool(id: 2, material: "PETG")
        let retained = makeSpool(id: 3, material: "ABS")
        let printers = MockPrinterService()
        var printer = try TestData.decodePrinter()
        printer.spoolInfo = PrinterSpoolInfo(hasActiveSpool: true, activeSpoolId: target.id)
        model.configure(printerService: printers)
        mockService.spoolsPageToReturn = SpoolmanPagedResult(items: [removed, retained], totalCount: 2)
        await SpoolInventoryView.reloadInventory(viewModel: model, router: router)
        let read = AsyncBarrier()
        defer { read.close(); model.clearHighlight() }
        printers.listHandler = { [printer] _ in await read.arriveAndWait(); return [printer] }
        mockService.spoolsPageToReturn = SpoolmanPagedResult(items: [target, removed, retained], totalCount: 3)
        router.navigate(to: .spoolDetail(id: target.id), capabilities: .defaults)
        let route = Task { await SpoolInventoryView.reloadInventory(viewModel: model, router: router) }
        await read.waitUntilArrived()
        await model.deleteSpool(removed)
        mockService.errorToThrow = NetworkError.timeout
        await model.deleteSpool(retained)
        XCTAssertNotNil(model.errorMessage)
        XCTAssertEqual(model.spools.map(\.id), [retained.id])
        read.release()
        await route.value
        XCTAssertEqual(model.spools.map(\.id), [target.id, retained.id])
        XCTAssertEqual(model.highlightedSpoolId, target.id)
        XCTAssertEqual(model.assignedPrinterName(for: target.id), printer.name)
        XCTAssertTrue(model.printerAssignmentsLoaded)
        XCTAssertNil(router.pendingSpoolHighlightId)
        XCTAssertNotNil(model.errorMessage)

        mockService.errorToThrow = nil
        printers.listHandler = nil
        await SpoolInventoryView.reloadInventory(viewModel: model, router: router)
        XCTAssertEqual(model.spools.map(\.id), [target.id, removed.id, retained.id])
        XCTAssertNil(model.errorMessage)
        XCTAssertNil(model.assignedPrinterName(for: target.id))
        XCTAssertEqual(model.highlightGeneration, 1)
    }

    func testOrdinaryRefreshPreservesInterveningTagUpdateAndLinkedSpool() async throws {
        for priorTag: Bool? in [false, nil] {
            let model = SpoolInventoryViewModel()
            model.configure(spoolService: mockService)
            let cached = makeSpool(id: 1, material: "PLA", hasNfcTag: false)
            let linked = makeSpool(id: 2, material: "PETG", name: "Ocean PETG", hasNfcTag: priorTag)
            let untagged = makeSpool(id: 3, material: "PLA", hasNfcTag: false)
            model.spools = [cached, untagged]
            let read = AsyncBarrier()
            let expiry = AsyncBarrier()
            defer { read.close(); model.clearHighlight(); expiry.close() }
            model._highlightExpirySleepOverride = { _, _ in await expiry.arriveAndWait() }
            let printers = MockPrinterService()
            printers.listHandler = { _ in await read.arriveAndWait(); return [] }
            model.configure(printerService: printers)
            mockService.spoolsPageToReturn = SpoolmanPagedResult(
                items: [makeSpool(id: 1, material: "ABS", hasNfcTag: false), untagged], totalCount: 2
            )
            let refresh = Task { await model.loadSpools() }
            await read.waitUntilArrived()
            model.completeNFCTagLink(to: cached)
            model.completeNFCTagLink(to: linked)
            let immediateTag = model.findSpool(byId: linked.id)?.hasNfcTag
            let immediateHighlight = model.highlightedSpoolId
            model.showOnlyMissingNFC = true
            let immediatelyMissing = model.filteredSpools.map(\.id)
            model.showOnlyMissingNFC = false
            read.release()
            await refresh.value

            let published = try XCTUnwrap(model.findSpool(byId: linked.id))
            let state = priorTag == nil ? "nil" : "false"
            XCTAssertEqual(immediateTag, true, "Immediate tag: \(state)")
            XCTAssertEqual(immediatelyMissing, [untagged.id], "Immediate filter: \(state)")
            XCTAssertEqual(immediateHighlight, linked.id)
            XCTAssertEqual(model.spools.map(\.id), [linked.id, cached.id, untagged.id])
            XCTAssertEqual(model.findSpool(byId: cached.id)?.hasNfcTag, true)
            XCTAssertEqual(model.findSpool(byId: cached.id)?.material, "ABS")
            XCTAssertEqual(published.hasNfcTag, true, "Published tag: \(state)")
            XCTAssertEqual(model.highlightedSpoolId, linked.id)
            XCTAssertTrue(model.printerAssignmentsLoaded)
            model.showOnlyMissingNFC = true
            XCTAssertEqual(model.filteredSpools.map(\.id), [untagged.id], "Published filter: \(state)")
        }
    }

    func testFailedTargetLookupRetainsRouteUntilFilteredSpoolIsRevealedOnRetry() async {
        let router = AppRouter()
        let loaded = makeSpool(id: 1, material: "PLA", inUse: true)
        let scanned = makeSpool(id: 501, material: "PETG", inUse: false)
        router.navigate(to: .spoolDetail(id: scanned.id), capabilities: .defaults)
        let firstPage = SpoolmanPagedResult(items: [loaded], totalCount: 2)
        mockService.spoolsPagesToReturn = [
            firstPage, firstPage, firstPage,
            SpoolmanPagedResult(items: [loaded, scanned], totalCount: 2)
        ]
        mockService.onListSpools = { [weak service = mockService] in
            if service?.listSpoolsCallHistory.count == 1 { service?.errorToThrow = NetworkError.timeout }
        }
        viewModel.selectedStatus = .inUse
        viewModel.selectedMaterial = "PETG"
        viewModel.searchText = "pet"
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertNotNil(viewModel.scanError)
        XCTAssertEqual(viewModel.spools.map(\.id), [loaded.id])
        XCTAssertEqual(router.pendingSpoolHighlightId, scanned.id)
        XCTAssertNil(viewModel.highlightedSpoolId)

        mockService.errorToThrow = nil
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertNil(router.pendingSpoolHighlightId)
        XCTAssertNil(viewModel.scanError)
        XCTAssertEqual(viewModel.highlightedSpoolId, scanned.id)
        XCTAssertEqual(viewModel.filteredSpools.map(\.id), [scanned.id])
        XCTAssertEqual(viewModel.selectedMaterial, "PETG")
        XCTAssertEqual(viewModel.searchText, "pet")
        viewModel.clearHighlight()
    }

    func testFailedSpoolRouteDoesNotReplayAfterAnotherDestination() async {
        let router = AppRouter()
        router.navigate(to: .spoolDetail(id: 501), capabilities: .defaults)
        mockService.errorToThrow = NetworkError.timeout
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertEqual(router.pendingSpoolHighlightId, 501)
        router.navigate(to: .farm, capabilities: .defaults)
        XCTAssertNil(router.pendingSpoolHighlightId)
        router.navigate(to: .spoolDetail(id: 502), capabilities: .defaults)
        mockService.errorToThrow = nil
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertNil(router.pendingSpoolHighlightId)
        XCTAssertEqual(viewModel.scanError, "Spool #502 not found in inventory.")
    }

    func testLoadSpoolsEmpty() async {
        mockService.spoolsPageToReturn = SpoolmanPagedResult(items: [], totalCount: 0)

        await viewModel.loadSpools()

        XCTAssertTrue(viewModel.spools.isEmpty)
        XCTAssertNil(viewModel.errorMessage)
    }

    func testLoadSpoolsError() async {
        mockService.errorToThrow = NetworkError.serverError(500)

        await viewModel.loadSpools()

        XCTAssertTrue(viewModel.spools.isEmpty)
        XCTAssertNotNil(viewModel.errorMessage)
        XCTAssertFalse(viewModel.isLoading)
    }

    func testLoadSpoolsClearsError() async {
        mockService.errorToThrow = NetworkError.noConnection
        await viewModel.loadSpools()
        XCTAssertNotNil(viewModel.errorMessage)

        mockService.errorToThrow = nil
        mockService.spoolsPageToReturn = SpoolmanPagedResult(items: [], totalCount: 0)
        await viewModel.loadSpools()
        XCTAssertNil(viewModel.errorMessage)
    }

    func testLoadSpoolsWithoutConfigureShowsError() async {
        let unconfigured = SpoolInventoryViewModel()

        await unconfigured.loadSpools()

        XCTAssertEqual(unconfigured.errorMessage, "Spool service not available")
    }

    func testLoadSpoolsPassesCorrectLimitAndOffset() async {
        mockService.spoolsPageToReturn = SpoolmanPagedResult(items: [], totalCount: 0)

        await viewModel.loadSpools()

        XCTAssertEqual(mockService.listSpoolsArgs?.limit, 200)
        XCTAssertEqual(mockService.listSpoolsArgs?.offset, 0)
    }

    // MARK: - Available Materials

    func testAvailableMaterialsSorted() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PETG"),
            makeSpool(id: 2, material: "ABS"),
            makeSpool(id: 3, material: "PLA"),
        ]

        XCTAssertEqual(viewModel.availableMaterials, ["ABS", "PETG", "PLA"])
    }

    func testAvailableMaterialsDeduplicates() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA"),
            makeSpool(id: 2, material: "PLA"),
            makeSpool(id: 3, material: "PETG"),
        ]

        XCTAssertEqual(viewModel.availableMaterials, ["PETG", "PLA"])
    }

    // MARK: - Status Filtering

    func testFilterAvailableExcludesInUseAndArchived() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", inUse: false, archived: false),
            makeSpool(id: 2, material: "PLA", inUse: true, archived: false),
            makeSpool(id: 3, material: "PLA", inUse: false, archived: true),
        ]
        viewModel.selectedStatus = .available

        XCTAssertEqual(viewModel.filteredSpools.count, 1)
        XCTAssertEqual(viewModel.filteredSpools.first?.id, 1)
    }

    func testFilterAvailableWithFalseInUse() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", inUse: false, archived: false),
        ]
        viewModel.selectedStatus = .available

        XCTAssertEqual(viewModel.filteredSpools.count, 1)
    }

    func testFilterInUse() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", inUse: true),
            makeSpool(id: 2, material: "PLA", inUse: false),
            makeSpool(id: 3, material: "PLA", inUse: false),
        ]
        viewModel.selectedStatus = .inUse

        XCTAssertEqual(viewModel.filteredSpools.count, 1)
        XCTAssertEqual(viewModel.filteredSpools.first?.id, 1)
    }

    func testFilterLow() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", remainingWeightG: 100, initialWeightG: 1000),  // 10% — low
            makeSpool(id: 2, material: "PLA", remainingWeightG: 500, initialWeightG: 1000),  // 50% — not low
            makeSpool(id: 3, material: "PLA", remainingWeightG: 199, initialWeightG: 1000),  // 19.9% — low
        ]
        viewModel.selectedStatus = .low

        XCTAssertEqual(viewModel.filteredSpools.count, 2)
        let ids = viewModel.filteredSpools.map(\.id)
        XCTAssertTrue(ids.contains(1))
        XCTAssertTrue(ids.contains(3))
    }

    func testFilterLowExcludesNilWeights() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", remainingWeightG: nil, initialWeightG: 1000),
            makeSpool(id: 2, material: "PLA", remainingWeightG: 100, initialWeightG: nil),
            makeSpool(id: 3, material: "PLA", remainingWeightG: nil, initialWeightG: nil),
        ]
        viewModel.selectedStatus = .low

        XCTAssertTrue(viewModel.filteredSpools.isEmpty)
    }

    func testFilterLowExcludesZeroInitialWeight() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", remainingWeightG: 0, initialWeightG: 0),
        ]
        viewModel.selectedStatus = .low

        XCTAssertTrue(viewModel.filteredSpools.isEmpty)
    }

    func testFilterEmpty() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", remainingWeightG: 0, initialWeightG: 1000),
            makeSpool(id: 2, material: "PLA", remainingWeightG: 500, initialWeightG: 1000),
        ]
        viewModel.selectedStatus = .empty

        XCTAssertEqual(viewModel.filteredSpools.count, 1)
        XCTAssertEqual(viewModel.filteredSpools.first?.id, 1)
    }

    func testFilterEmptyWithNilRemainingAndNonNilInitial() {
        // Unknown remaining weight is not evidence that the spool is empty.
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", remainingWeightG: nil, initialWeightG: 1000),
        ]
        viewModel.selectedStatus = .empty

        XCTAssertTrue(viewModel.filteredSpools.isEmpty)
    }

    func testFilterEmptyWithBothNilReturnsNothing() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", remainingWeightG: nil, initialWeightG: nil),
        ]
        viewModel.selectedStatus = .empty

        XCTAssertTrue(viewModel.filteredSpools.isEmpty)
    }

    func testNoStatusFilterReturnsAll() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA"),
            makeSpool(id: 2, material: "PETG"),
        ]
        viewModel.selectedStatus = nil

        XCTAssertEqual(viewModel.filteredSpools.count, 2)
    }

    // MARK: - Material Filtering

    func testFilterByMaterial() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA"),
            makeSpool(id: 2, material: "PETG"),
            makeSpool(id: 3, material: "PLA"),
        ]
        viewModel.selectedMaterial = "PLA"

        XCTAssertEqual(viewModel.filteredSpools.count, 2)
    }

    func testNoMaterialFilterReturnsAll() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA"),
            makeSpool(id: 2, material: "PETG"),
        ]
        viewModel.selectedMaterial = nil

        XCTAssertEqual(viewModel.filteredSpools.count, 2)
    }

    // MARK: - Search

    func testSearchByMaterial() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA"),
            makeSpool(id: 2, material: "PETG"),
        ]
        viewModel.searchText = "PLA"

        XCTAssertEqual(viewModel.filteredSpools.count, 1)
        XCTAssertEqual(viewModel.filteredSpools.first?.id, 1)
    }

    func testSearchIsCaseInsensitive() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA"),
        ]
        viewModel.searchText = "pla"

        XCTAssertEqual(viewModel.filteredSpools.count, 1)
    }

    func testSearchByVendor() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", vendor: "Prusament"),
            makeSpool(id: 2, material: "PLA", vendor: "Hatchbox"),
        ]
        viewModel.searchText = "Prusament"

        XCTAssertEqual(viewModel.filteredSpools.count, 1)
        XCTAssertEqual(viewModel.filteredSpools.first?.id, 1)
    }

    func testSearchByName() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", name: "Galaxy Black"),
            makeSpool(id: 2, material: "PLA", name: "Signal White"),
        ]
        viewModel.searchText = "galaxy"

        XCTAssertEqual(viewModel.filteredSpools.count, 1)
        XCTAssertEqual(viewModel.filteredSpools.first?.id, 1)
    }

    func testEmptySearchReturnsAll() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA"),
            makeSpool(id: 2, material: "PETG"),
        ]
        viewModel.searchText = ""

        XCTAssertEqual(viewModel.filteredSpools.count, 2)
    }

    func testSearchNoMatch() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA"),
        ]
        viewModel.searchText = "NYLON"

        XCTAssertTrue(viewModel.filteredSpools.isEmpty)
    }

    // MARK: - Combined Filters

    func testMaterialAndStatusCombined() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", inUse: true),
            makeSpool(id: 2, material: "PETG", inUse: true),
            makeSpool(id: 3, material: "PLA", inUse: false, archived: false),
        ]
        viewModel.selectedMaterial = "PLA"
        viewModel.selectedStatus = .inUse

        XCTAssertEqual(viewModel.filteredSpools.count, 1)
        XCTAssertEqual(viewModel.filteredSpools.first?.id, 1)
    }

    func testMaterialAndSearchCombined() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", vendor: "Prusament"),
            makeSpool(id: 2, material: "PLA", vendor: "Hatchbox"),
            makeSpool(id: 3, material: "PETG", vendor: "Prusament"),
        ]
        viewModel.selectedMaterial = "PLA"
        viewModel.searchText = "Prusament"

        XCTAssertEqual(viewModel.filteredSpools.count, 1)
        XCTAssertEqual(viewModel.filteredSpools.first?.id, 1)
    }

    func testAllThreeFiltersCombined() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", inUse: true, vendor: "Prusament"),
            makeSpool(id: 2, material: "PLA", inUse: true, vendor: "Hatchbox"),
            makeSpool(id: 3, material: "PLA", inUse: false, vendor: "Prusament"),
            makeSpool(id: 4, material: "PETG", inUse: true, vendor: "Prusament"),
        ]
        viewModel.selectedMaterial = "PLA"
        viewModel.selectedStatus = .inUse
        viewModel.searchText = "Prusament"

        XCTAssertEqual(viewModel.filteredSpools.count, 1)
        XCTAssertEqual(viewModel.filteredSpools.first?.id, 1)
    }

    func testStatusCountsRespectSearchMaterialAndNFCFilters() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA", inUse: true, vendor: "Prusament", remainingWeightG: 100, hasNfcTag: true),
            makeSpool(id: 2, material: "PLA", vendor: "Prusament", remainingWeightG: 0, hasNfcTag: false),
            makeSpool(id: 3, material: "PLA", vendor: "Hatchbox", remainingWeightG: nil, hasNfcTag: false),
            makeSpool(id: 4, material: "PETG", vendor: "Prusament", remainingWeightG: nil, hasNfcTag: false),
        ]
        viewModel.selectedMaterial = "PLA"
        viewModel.showOnlyMissingNFC = true
        viewModel.searchText = "Prusament"
        viewModel.selectedStatus = .inUse

        XCTAssertTrue(viewModel.filteredSpools.isEmpty)
        XCTAssertEqual(viewModel.count(for: nil), 1)
        XCTAssertEqual(viewModel.count(for: .empty), 1)
        XCTAssertEqual(viewModel.count(for: .inUse), 0)
    }

    // MARK: - hasActiveSearch & activeFilterDescription

    func testHasActiveSearchFalseWhenNoFilters() {
        XCTAssertFalse(viewModel.hasActiveSearch)
    }

    func testHasActiveSearchTrueWithSearchText() {
        viewModel.searchText = "PLA"
        XCTAssertTrue(viewModel.hasActiveSearch)
    }

    func testHasActiveSearchTrueWithMaterial() {
        viewModel.selectedMaterial = "PLA"
        XCTAssertTrue(viewModel.hasActiveSearch)
    }

    func testHasActiveSearchTrueWithStatus() {
        viewModel.selectedStatus = .available
        XCTAssertTrue(viewModel.hasActiveSearch)
    }

    func testActiveFilterDescriptionIncludesAllFilters() {
        viewModel.selectedMaterial = "PLA"
        viewModel.selectedStatus = .inUse
        viewModel.searchText = "test"

        let desc = viewModel.activeFilterDescription
        XCTAssertTrue(desc.contains("material: PLA"))
        XCTAssertTrue(desc.contains("status: In Use"))
        XCTAssertTrue(desc.contains("search: \"test\""))
    }

    // MARK: - Clear Filters

    func testClearFiltersResetsAll() {
        viewModel.selectedMaterial = "PLA"
        viewModel.selectedStatus = .inUse
        viewModel.searchText = "test"

        viewModel.clearFilters()

        XCTAssertNil(viewModel.selectedMaterial)
        XCTAssertNil(viewModel.selectedStatus)
        XCTAssertEqual(viewModel.searchText, "")
    }

    // MARK: - Find & Highlight

    func testFindSpoolById() {
        viewModel.spools = [
            makeSpool(id: 1, material: "PLA"),
            makeSpool(id: 2, material: "PETG"),
        ]

        let found = viewModel.findSpool(byId: 2)
        XCTAssertNotNil(found)
        XCTAssertEqual(found?.id, 2)
    }

    func testFindSpoolByIdNotFound() {
        viewModel.spools = [makeSpool(id: 1, material: "PLA")]

        XCTAssertNil(viewModel.findSpool(byId: 999))
    }

    func testClearHighlight() {
        viewModel.highlightedSpoolId = 42
        viewModel.clearHighlight()
        XCTAssertNil(viewModel.highlightedSpoolId)
    }

    // MARK: - #726 Highlight authority (generation + identity guard)

    /// Deterministic park/release helper for the highlight-expiry seam.
    /// Awaits a `CheckedContinuation` keyed by (generation, spoolId) so tests
    /// can pause the retained expiry task, mutate authority synchronously,
    /// then release the parked continuation and `await task.value` to
    /// observe the guard's decision. No sleep / Task.yield / polling / clock.
    private final class ExpiryPark: @unchecked Sendable {
        private let lock = NSLock()
        private var waiting: [String: CheckedContinuation<Void, Never>] = [:]
        private var preReleased: Set<String> = []

        private static func key(_ gen: UInt64, _ spoolId: Int) -> String {
            "\(gen)-\(spoolId)"
        }

        func park(gen: UInt64, spoolId: Int) async {
            let k = Self.key(gen, spoolId)
            await withCheckedContinuation { (c: CheckedContinuation<Void, Never>) in
                lock.lock()
                if preReleased.remove(k) != nil {
                    lock.unlock()
                    c.resume()
                } else {
                    waiting[k] = c
                    lock.unlock()
                }
            }
        }

        func release(gen: UInt64, spoolId: Int) {
            let k = Self.key(gen, spoolId)
            lock.lock()
            if let c = waiting.removeValue(forKey: k) {
                lock.unlock()
                c.resume()
            } else {
                preReleased.insert(k)
                lock.unlock()
            }
        }
    }

    func testSetHighlightAdvancesGenerationSynchronously() {
        XCTAssertEqual(viewModel.highlightGeneration, 0)
        viewModel.setHighlight(spoolId: 1)
        XCTAssertEqual(viewModel.highlightedSpoolId, 1)
        XCTAssertEqual(viewModel.highlightGeneration, 1)
        viewModel.setHighlight(spoolId: 2)
        XCTAssertEqual(viewModel.highlightedSpoolId, 2)
        XCTAssertEqual(viewModel.highlightGeneration, 2)
    }

    func testStaleExpiryUnderControlledContinuationDoesNotClearNewerHighlight() async {
        // Primary Dallas-required test: park expiry A immediately before its
        // clear attempt, synchronously accept/publish B, release A, and prove
        // B and its destination identity remain. Then release B's expiry and
        // prove B clears exactly once.
        let park = ExpiryPark()
        viewModel._highlightExpirySleepOverride = { gen, sid in
            await park.park(gen: gen, spoolId: sid)
        }

        viewModel.setHighlight(spoolId: 1)
        let taskA = viewModel._currentHighlightExpiryTask
        XCTAssertNotNil(taskA)
        XCTAssertEqual(viewModel.highlightedSpoolId, 1)
        XCTAssertEqual(viewModel.highlightGeneration, 1)

        // Synchronously accept/publish B; the authority advance happens
        // inside the setter, not deferred to a SwiftUI `.onChange`.
        viewModel.setHighlight(spoolId: 2)
        let taskB = viewModel._currentHighlightExpiryTask
        XCTAssertNotNil(taskB)
        XCTAssertEqual(viewModel.highlightedSpoolId, 2)
        XCTAssertEqual(viewModel.highlightGeneration, 2)

        // Release A's parked continuation. Its cancellation was requested by
        // `setHighlight(spoolId: 2)`, but the guard must not depend on that:
        // even if the sleep-override ignores cancellation and resumes, the
        // captured (gen=1, spoolId=1) must not match current (gen=2, spoolId=2).
        park.release(gen: 1, spoolId: 1)
        await taskA?.value

        XCTAssertEqual(viewModel.highlightedSpoolId, 2,
                       "Stale expiry A must not clear newer highlight B")
        XCTAssertEqual(viewModel.highlightGeneration, 2)

        // Release B's current expiry and prove it clears exactly once.
        park.release(gen: 2, spoolId: 2)
        await taskB?.value

        XCTAssertNil(viewModel.highlightedSpoolId, "Current expiry B clears B")
    }

    func testStaleExpiryClearsNothingEvenWhenSpoolIdCollides() async {
        // Same-spool sequence: A=1 → B=2 → C=1. C reassigns spoolId 1 with
        // generation 3. Stale expiry for the first assignment (gen=1, id=1)
        // must not clear C, because generations differ even though ids match.
        let park = ExpiryPark()
        viewModel._highlightExpirySleepOverride = { gen, sid in
            await park.park(gen: gen, spoolId: sid)
        }

        viewModel.setHighlight(spoolId: 1)
        let taskA = viewModel._currentHighlightExpiryTask
        viewModel.setHighlight(spoolId: 2)
        viewModel.setHighlight(spoolId: 1)
        XCTAssertEqual(viewModel.highlightedSpoolId, 1)
        XCTAssertEqual(viewModel.highlightGeneration, 3)

        park.release(gen: 1, spoolId: 1)
        await taskA?.value

        XCTAssertEqual(viewModel.highlightedSpoolId, 1,
                       "Same-id stale expiry must be a no-op via generation guard")
        XCTAssertEqual(viewModel.highlightGeneration, 3)
    }

    func testCurrentExpiryClearsHighlightWhenGuardMatches() async {
        let park = ExpiryPark()
        viewModel._highlightExpirySleepOverride = { gen, sid in
            await park.park(gen: gen, spoolId: sid)
        }

        viewModel.setHighlight(spoolId: 7)
        let task = viewModel._currentHighlightExpiryTask
        XCTAssertEqual(viewModel.highlightedSpoolId, 7)

        park.release(gen: viewModel.highlightGeneration, spoolId: 7)
        await task?.value

        XCTAssertNil(viewModel.highlightedSpoolId)
    }

    func testInvalidateHighlightOwnershipPreventsParkedExpiryFromClearing() async {
        // Simulates the view's `.onDisappear` invalidating expiry ownership
        // while a parked task exists. Releasing the parked continuation must
        // not clear the still-visible highlight, and must not mutate the
        // highlight after the view is off-screen.
        let park = ExpiryPark()
        viewModel._highlightExpirySleepOverride = { gen, sid in
            await park.park(gen: gen, spoolId: sid)
        }

        viewModel.setHighlight(spoolId: 9)
        let parkedTask = viewModel._currentHighlightExpiryTask
        XCTAssertEqual(viewModel.highlightedSpoolId, 9)
        let priorGen = viewModel.highlightGeneration

        viewModel.invalidateHighlightOwnership()
        XCTAssertEqual(viewModel.highlightedSpoolId, 9,
                       "Invalidation must not preemptively clear the visible highlight")
        XCTAssertGreaterThan(viewModel.highlightGeneration, priorGen,
                             "Invalidation must advance generation to stale parked expiries")
        XCTAssertNil(viewModel._currentHighlightExpiryTask,
                     "Invalidation must release ownership of the expiry task")

        park.release(gen: priorGen, spoolId: 9)
        await parkedTask?.value

        XCTAssertEqual(viewModel.highlightedSpoolId, 9,
                       "Stale off-screen expiry must not clear the highlight")
    }

    func testClearHighlightInvalidatesGenerationAndClearsValue() async {
        // Legacy `clearHighlight()` must also invalidate any retained expiry
        // ownership so a parked task cannot later revive/clear stale state.
        let park = ExpiryPark()
        viewModel._highlightExpirySleepOverride = { gen, sid in
            await park.park(gen: gen, spoolId: sid)
        }

        viewModel.setHighlight(spoolId: 5)
        let parkedTask = viewModel._currentHighlightExpiryTask
        let priorGen = viewModel.highlightGeneration

        viewModel.clearHighlight()
        XCTAssertNil(viewModel.highlightedSpoolId)
        XCTAssertGreaterThan(viewModel.highlightGeneration, priorGen)

        park.release(gen: priorGen, spoolId: 5)
        await parkedTask?.value

        XCTAssertNil(viewModel.highlightedSpoolId)
    }

    // MARK: - Delete Spool

    func testDeleteSpoolSuccess() async {
        let spool = makeSpool(id: 1, material: "PLA")
        viewModel.spools = [spool, makeSpool(id: 2, material: "PETG")]

        await viewModel.deleteSpool(spool)

        XCTAssertEqual(viewModel.spools.count, 1)
        XCTAssertEqual(viewModel.spools.first?.id, 2)
        XCTAssertEqual(mockService.deleteSpoolCalledWith, 1)
        XCTAssertNil(viewModel.errorMessage)
    }

    func testDeleteSpoolError() async {
        let spool = makeSpool(id: 1, material: "PLA")
        viewModel.spools = [spool]
        mockService.errorToThrow = NetworkError.serverError(500)

        await viewModel.deleteSpool(spool)

        // Spool should remain on error
        XCTAssertEqual(viewModel.spools.count, 1)
        XCTAssertNotNil(viewModel.errorMessage)
    }

    func testDeleteWithoutConfigureDoesNotCrash() async {
        let unconfigured = SpoolInventoryViewModel()
        let spool = makeSpool(id: 1, material: "PLA")
        unconfigured.spools = [spool]

        await unconfigured.deleteSpool(spool)

        // Spool should remain since service isn't configured
        XCTAssertEqual(unconfigured.spools.count, 1)
    }

    // MARK: - NFC Scanning

    func testHighlightExpiringOffscreenRestartsOnceUnlessSuperseded() async throws {
        let router = AppRouter()
        router.selectedTab = .filament
        mockService.spoolsPageToReturn = SpoolmanPagedResult(
            items: [makeSpool(id: 1, material: "PLA"), makeSpool(id: 2, material: "PETG")], totalCount: 2
        )
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        for supersede in [false, true] {
            let expiry = AsyncBarrier()
            defer { expiry.close() }
            viewModel._highlightExpirySleepOverride = { _, _ in await expiry.arriveAndWait() }
            viewModel.setHighlight(spoolId: 1)
            let task = try XCTUnwrap(viewModel._currentHighlightExpiryTask)
            router.selectedTab = .farm
            expiry.release()
            await task.value
            XCTAssertNil(viewModel.highlightedSpoolId)
            viewModel._highlightExpirySleepOverride = nil
            router.selectedTab = .filament
            if supersede { viewModel.setHighlight(spoolId: 2) }
            await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
            XCTAssertEqual(viewModel.highlightedSpoolId, supersede ? 2 : 1)
            viewModel.clearHighlight()
        }
    }

    func testLinkBehindScanSheetRevealsOnlyAfterDismissalAndOutlivesOldExpiry() async throws {
        let router = AppRouter()
        router.selectedTab = .filament
        mockService.spoolsPageToReturn = SpoolmanPagedResult(
            items: [makeSpool(id: 1, material: "PLA"), makeSpool(id: 2, material: "PETG")], totalCount: 2
        )
        let oldExpiry = AsyncBarrier()
        let newExpiry = AsyncBarrier()
        defer { oldExpiry.close(); newExpiry.close(); viewModel.clearHighlight() }
        viewModel._highlightExpirySleepOverride = { _, spool in
            await (spool == 1 ? oldExpiry : newExpiry).arriveAndWait()
        }
        router.navigate(to: .spoolDetail(id: 1), capabilities: .defaults)
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertEqual(viewModel.highlightedSpoolId, 1)
        let expiring = try XCTUnwrap(viewModel._currentHighlightExpiryTask)

        let scan = UUID()
        router.scanSheetPresented(scan)
        router.navigate(to: .spoolDetail(id: 2), capabilities: .defaults)
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertTrue(router.hasDeferredRoute)
        XCTAssertNil(router.pendingSpoolHighlightId)
        XCTAssertEqual(viewModel.highlightedSpoolId, 1, "Nothing new is revealed behind the scanner")

        router.scanSheetDismissed(scan)
        XCTAssertEqual(router.pendingSpoolHighlightId, 2)
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertNil(router.pendingSpoolHighlightId)
        XCTAssertEqual(viewModel.highlightedSpoolId, 2)
        oldExpiry.release()
        await expiring.value
        XCTAssertEqual(viewModel.highlightedSpoolId, 2, "The superseded expiry cannot clear the revealed link")
    }

    func testResultRoutedDuringDismissalWaitsForRetriedScanAndOutlivesOldExpiry() async throws {
        try await checkRoutedResultWaitsForRetriedScan(retryRoutes: false)
    }

    func testRetriedScanResultSupersedesResultWaitingBehindIt() async throws {
        try await checkRoutedResultWaitsForRetriedScan(retryRoutes: true)
    }

    /// The scanner's own result and an external link arriving while it
    /// dismisses route the same way. A queued retry then presents Scan again
    /// from ContentView's onDismiss, so no route is deferred.
    private func checkRoutedResultWaitsForRetriedScan(retryRoutes: Bool) async throws {
        let router = AppRouter()
        router.selectedTab = .filament
        mockService.spoolsPageToReturn = SpoolmanPagedResult(
            items: [makeSpool(id: 1, material: "PLA"), makeSpool(id: 2, material: "PETG"), makeSpool(id: 3, material: "ABS")],
            totalCount: 3
        )
        let oldExpiry = AsyncBarrier()
        let newExpiry = AsyncBarrier()
        defer { oldExpiry.close(); newExpiry.close(); viewModel.clearHighlight() }
        viewModel._highlightExpirySleepOverride = { _, spool in
            await (spool == 1 ? oldExpiry : newExpiry).arriveAndWait()
        }
        router.navigate(to: .spoolDetail(id: 1), capabilities: .defaults)
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertEqual(viewModel.highlightedSpoolId, 1)
        let expiring = try XCTUnwrap(viewModel._currentHighlightExpiryTask)
        let reads = mockService.listSpoolsCallHistory.count

        let scan = UUID()
        router.scanSheetPresented(scan)
        router.beginScanFlowDismissal(queuedExternalRequestID: UUID())
        router.navigate(to: .spoolDetail(id: 2), capabilities: .defaults)
        XCTAssertEqual(router.pendingSpoolHighlightId, 2)
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertEqual(mockService.listSpoolsCallHistory.count, reads, "Nothing loads while the scanner dismisses")

        router.completeScanFlowDismissal(capabilities: .defaults)
        XCTAssertTrue(router.consumeExternalScanRequest())
        router.scanSheetPresented(scan)
        XCTAssertFalse(router.hasDeferredRoute)
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertEqual(mockService.listSpoolsCallHistory.count, reads, "Nothing loads behind the retried scanner")
        XCTAssertEqual(router.pendingSpoolHighlightId, 2)
        XCTAssertEqual(viewModel.highlightedSpoolId, 1)

        var revealed = 2
        if retryRoutes {
            router.beginScanFlowDismissal(queuedExternalRequestID: nil)
            router.navigate(to: .spoolDetail(id: 3), capabilities: .defaults)
            router.completeScanFlowDismissal(capabilities: .defaults)
            revealed = 3
        }
        router.scanSheetDismissed(scan)
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertGreaterThan(mockService.listSpoolsCallHistory.count, reads)
        XCTAssertNil(router.pendingSpoolHighlightId)
        XCTAssertEqual(viewModel.highlightedSpoolId, revealed)
        oldExpiry.release()
        await expiring.value
        XCTAssertEqual(viewModel.highlightedSpoolId, revealed, "The superseded expiry cannot clear the revealed result")
    }

    func testNewScanDoesNotWaitForSupersededMissingSpoolLookup() async throws {
        try await checkScanSupersedesLookup(routed: false)
    }

    func testNewScanSupersedesSuspendedSpoolRoute() async throws {
        try await checkScanSupersedesLookup(routed: true)
    }

    private func checkScanSupersedesLookup(routed: Bool) async throws {
        for stage in ["spools", "printers"] {
            let router = AppRouter()
            router.selectedTab = .filament
            let model = SpoolInventoryViewModel()
            let service = MockSpoolService()
            let scanner = MockScannerService()
            let printers = MockPrinterService()
            let current = makeSpool(id: 2, material: "PETG", inUse: true)
            var printer = try TestData.decodePrinter()
            printer.spoolInfo = PrinterSpoolInfo(hasActiveSpool: true, activeSpoolId: current.id)
            printers.printersToReturn = [printer]
            service.spoolsPageToReturn = SpoolmanPagedResult(items: [current], totalCount: 1)
            model.configure(spoolService: service)
            model.configure(printerService: printers)
            model.configureNFC(scanner: scanner)
            await SpoolInventoryView.reloadInventory(viewModel: model, router: router)
            let lookup = AsyncBarrier()
            let expiry = AsyncBarrier()
            defer { lookup.close(); model.clearHighlight(); expiry.close() }
            model._highlightExpirySleepOverride = { _, _ in await expiry.arriveAndWait() }
            service.spoolsPageToReturn = SpoolmanPagedResult(
                items: [makeSpool(id: 1, material: "PLA"), makeSpool(id: 2, material: "ABS")], totalCount: 2
            )
            if stage == "spools" { service.beforeListSpools = { await lookup.arriveAndWait() } }
            printers.listHandler = { _ in
                if stage == "printers" { await lookup.arriveAndWait() }
                return []
            }
            let first: Task<Void, Never>
            if routed {
                router.navigate(to: .spoolDetail(id: 1), capabilities: .defaults)
                first = Task { await SpoolInventoryView.reloadInventory(viewModel: model, router: router) }
            } else {
                scanner.scanResultToReturn = .spoolId(1)
                first = try XCTUnwrap(model.handleNFCScan())
            }
            await lookup.waitUntilArrived()
            scanner.scanResultToReturn = .spoolId(current.id)
            let second = try XCTUnwrap(model.handleNFCScan())
            let completed = expectation(description: "Cached scan finished while \(stage) suspended")
            Task {
                await second.value
                completed.fulfill()
            }
            await fulfillment(of: [completed], timeout: 5)
            @MainActor func checkCurrent() {
                XCTAssertNil(router.pendingSpoolHighlightId, stage)
                XCTAssertFalse(model.isScanning, stage)
                XCTAssertFalse(model.isLoading, stage)
                XCTAssertNil(model.scanError, stage)
                XCTAssertEqual(model.highlightedSpoolId, current.id, stage)
                XCTAssertEqual(model.highlightGeneration, 1, stage)
                XCTAssertEqual(model.spools.map(\.id), [current.id], stage)
                XCTAssertEqual(model.spools.first?.material, current.material, stage)
                XCTAssertTrue(model.printerAssignmentsLoaded, stage)
                XCTAssertEqual(model.assignedPrinterName(for: current.id), printer.name, stage)
            }
            checkCurrent()
            lookup.release()
            await first.value
            await second.value
            checkCurrent()
            XCTAssertEqual(scanner.scanCallCount, routed ? 1 : 2)
            XCTAssertEqual(service.listSpoolsCallHistory.count, 2)
        }
    }

    func testNewScanReplacesFailedSpoolRouteButYieldsToNextLink() async throws {
        let router = AppRouter()
        let routed = makeSpool(id: 1, material: "PLA")
        let cached = makeSpool(id: 2, material: "PETG")
        mockService.spoolsPageToReturn = SpoolmanPagedResult(items: [cached], totalCount: 1)
        router.selectedTab = .filament
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        router.navigate(to: .spoolDetail(id: routed.id), capabilities: .defaults)
        mockService.errorToThrow = NetworkError.timeout
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertNotNil(viewModel.scanError)
        XCTAssertEqual(router.pendingSpoolHighlightId, routed.id)
        viewModel.scanError = nil
        mockService.errorToThrow = nil

        let expiry = AsyncBarrier()
        defer { viewModel.clearHighlight(); expiry.close() }
        viewModel._highlightExpirySleepOverride = { _, _ in await expiry.arriveAndWait() }
        mockScanner.scanResultToReturn = .spoolId(cached.id)
        let scan = try XCTUnwrap(viewModel.handleNFCScan())
        await scan.value
        XCTAssertNil(router.pendingSpoolHighlightId)
        XCTAssertEqual(viewModel.highlightedSpoolId, cached.id)
        mockService.spoolsPageToReturn = SpoolmanPagedResult(items: [routed, cached], totalCount: 2)
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertEqual(viewModel.highlightedSpoolId, cached.id)
        XCTAssertEqual(viewModel.highlightGeneration, 1)

        router.navigate(to: .spoolDetail(id: routed.id), capabilities: .defaults)
        router.selectedTab = .queue
        XCTAssertNil(viewModel.handleNFCScan())
        XCTAssertEqual(router.pendingSpoolHighlightId, routed.id)
        router.selectedTab = .filament
        await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
        XCTAssertNil(router.pendingSpoolHighlightId)
        XCTAssertEqual(viewModel.highlightedSpoolId, routed.id)
        XCTAssertEqual(viewModel.highlightGeneration, 2)
    }

    func testHiddenNFCMatchWaitsForVisibleInventoryAndYieldsToNewerRoutes() async throws {
        for reroute in [false, true] {
            let router = AppRouter()
            router.selectedTab = .filament
            let scanned = makeSpool(id: 1, material: "PLA")
            let newer = makeSpool(id: 2, material: "PETG")
            mockService.spoolsPageToReturn = SpoolmanPagedResult(items: [scanned, newer], totalCount: 2)
            await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
            mockScanner.scanResultToReturn = .nfcTag(ScannedNFCTag(
                uid: "test-tag", technology: .iso14443, openPrintTagPayload: nil, legacyContent: nil
            ))
            let lookup = AsyncBarrier()
            defer { lookup.close() }
            mockService.beforeScanTag = { await lookup.arriveAndWait() }
            mockService.tagScanToReturn = SpoolmanTagScanResponse(
                matchedSpoolId: scanned.id, matchedFilamentId: nil, spool: nil, filament: nil, created: false
            )
            let scan = try XCTUnwrap(viewModel.handleNFCScan())
            await lookup.waitUntilArrived()
            router.selectedTab = .queue
            if reroute {
                router.navigate(to: .spoolDetail(id: newer.id), capabilities: .defaults)
                router.selectedTab = .queue
            }
            lookup.release()
            await scan.value
            XCTAssertFalse(viewModel.isScanning)
            XCTAssertNil(viewModel.highlightedSpoolId)
            XCTAssertNil(viewModel._currentHighlightExpiryTask)
            XCTAssertNil(viewModel.scanError)
            router.selectedTab = .filament
            await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
            XCTAssertEqual(viewModel.highlightedSpoolId, reroute ? newer.id : scanned.id)
            XCTAssertNotNil(viewModel._currentHighlightExpiryTask)
            viewModel.clearHighlight()
            await SpoolInventoryView.reloadInventory(viewModel: viewModel, router: router)
            XCTAssertNil(viewModel.highlightedSpoolId, "The result must only be consumed once")
        }
    }

    func testHandleNFCScanNotAvailable() {
        mockScanner.mockIsAvailable = false

        viewModel.handleNFCScan()

        XCTAssertEqual(viewModel.scanError, "NFC scanning is not available on this device.")
        XCTAssertFalse(viewModel.isScanning)
    }

    func testHandleNFCScanWithoutScannerConfigured() {
        let unconfigured = SpoolInventoryViewModel()
        unconfigured.configure(spoolService: mockService)

        unconfigured.handleNFCScan()

        XCTAssertNotNil(unconfigured.scanError)
    }

    // MARK: - Helpers

    private func makeSpool(
        id: Int,
        material: String,
        name: String = "Test Spool",
        inUse: Bool = false,
        archived: Bool? = false,
        vendor: String? = nil,
        filamentName: String? = nil,
        remainingWeightG: Double? = 500,
        initialWeightG: Double? = 1000,
        hasNfcTag: Bool? = nil
    ) -> SpoolmanSpool {
        SpoolmanSpool(
            id: id, name: name, material: material,
            colorHex: "#000000", inUse: inUse, filamentName: filamentName,
            vendor: vendor, registeredAt: nil, firstUsedAt: nil,
            lastUsedAt: nil, remainingWeightG: remainingWeightG,
            initialWeightG: initialWeightG, usedWeightG: nil,
            spoolWeightG: nil, remainingLengthMm: nil, usedLengthMm: nil,
            location: nil, lotNumber: nil, archived: archived,
            price: nil, comment: nil, hasNfcTag: hasNfcTag, usedPercent: nil,
            remainingPercent: nil
        )
    }
}

/// #4199: iOS 27.2 drops More menu item images at accessibility text sizes, so
/// the active choice must be marked in its title there and only there.
final class InventoryMenuChoiceTests: XCTestCase {
    func testSelectedChoiceIsMarkedInTextAtAccessibilitySizes() {
        XCTAssertEqual(
            InventoryMenuChoice.title("PETG", isSelected: true, accessibilityTextSize: true),
            "Selected: PETG"
        )
        XCTAssertEqual(
            InventoryMenuChoice.title("No NFC", isSelected: true, accessibilityTextSize: true),
            "Selected: No NFC"
        )
    }

    func testUnselectedAndStandardSizeTitlesStayUnchanged() {
        XCTAssertEqual(
            InventoryMenuChoice.title("PETG", isSelected: false, accessibilityTextSize: true),
            "PETG"
        )
        XCTAssertEqual(
            InventoryMenuChoice.title("No NFC", isSelected: true, accessibilityTextSize: false),
            "No NFC"
        )
    }
}
