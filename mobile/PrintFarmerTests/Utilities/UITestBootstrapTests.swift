import XCTest
import os
@testable import PrintFarmer

/// Tests for the launch-mode decision that gates the UI-test bootstrap
/// (issue #706). The bootstrap is production-safe: it only activates
/// when `--uitesting` is present in `CommandLine.arguments`, and it uses
/// a dedicated `UserDefaults` suite so nothing leaks into normal
/// launches.
@MainActor
final class UITestBootstrapTests: XCTestCase {

    // MARK: - Launch-mode decision

    func test_isEnabled_returnsFalse_forEmptyArgs() {
        XCTAssertFalse(UITestBootstrap.isEnabled(in: []))
    }

    func test_isEnabled_returnsFalse_forNormalLaunchArgs() {
        XCTAssertFalse(UITestBootstrap.isEnabled(in: ["/path/to/PrintFarmer.app/PrintFarmer"]))
        XCTAssertFalse(UITestBootstrap.isEnabled(in: ["Xcode", "-NSDocumentRevisionsDebugMode", "YES"]))
    }

    func test_isEnabled_returnsTrue_whenLaunchArgumentPresent() {
        XCTAssertTrue(UITestBootstrap.isEnabled(in: ["--uitesting"]))
        XCTAssertTrue(UITestBootstrap.isEnabled(in: ["/App", "--uitesting", "-extra"]))
    }

    func test_launchArgument_matchesUITestsHarness() {
        // The value is contract with PrintFarmerUITests.PrintFarmerUITestCase.
        // Changing it silently would break every UI test.
        XCTAssertEqual(UITestBootstrap.launchArgument, "--uitesting")
    }

    func test_unauthenticatedLaunchArgument_matchesUITestsHarness() {
        // Contract with LoginFlowUITests.additionalLaunchArguments, which
        // hardcodes this literal (UI test targets cannot import the app).
        XCTAssertEqual(UITestBootstrap.unauthenticatedLaunchArgument, "--uitesting-unauthenticated")
    }

    func test_navigationChromeLaunchArgument_matchesUITestsHarness() {
        XCTAssertEqual(
            UITestBootstrap.navigationChromeLaunchArgument,
            "--uitesting-navigation-chrome"
        )
    }

    // MARK: - Main-thread heartbeat (#3013)

    func test_mainThreadHeartbeatName_matchesUITestsHarness() {
        // Contract with PrintFarmerUITests.AppMainThreadHeartbeat.notificationName.
        XCTAssertEqual(
            UITestMainThreadHeartbeat.notificationName,
            "com.olyforge3d.printfarmer.uitesting.main-heartbeat"
        )
    }

    func test_mainThreadHeartbeatState_packsPidAboveWholeMillisecondsOfUptime() {
        // Contract with PrintFarmerUITests.AppMainThreadHeartbeat.decode(_:).
        XCTAssertEqual(UITestMainThreadHeartbeat.uptimeBits, 42)
        XCTAssertEqual(UITestMainThreadHeartbeat.state(forUptime: 107.5, pid: 0), 107_500)
        XCTAssertEqual(UITestMainThreadHeartbeat.state(forUptime: -1, pid: 0), 0)
        let state = UITestMainThreadHeartbeat.state(forUptime: 107.5, pid: 30_978)
        XCTAssertEqual(state >> 42, 30_978)
        XCTAssertEqual(state & UITestMainThreadHeartbeat.uptimeMask, 107_500)
    }

    func test_stallMeter_firesOnlyAfterContiguousTicksWithoutABeat() {
        var meter = UITestMainThreadStallMeter(limit: 20)
        XCTAssertFalse(meter.tick(beat: 1, at: 0))
        for second in 1..<20 {
            XCTAssertFalse(meter.tick(beat: 1, at: TimeInterval(second)))
        }
        XCTAssertTrue(meter.tick(beat: 1, at: 20))
        XCTAssertEqual(meter.stalled, 20)
    }

    func test_stallMeter_resetsWhenTheMainRunLoopBeats() {
        var meter = UITestMainThreadStallMeter(limit: 20)
        for second in 0...15 {
            XCTAssertFalse(meter.tick(beat: 1, at: TimeInterval(second)))
        }
        XCTAssertEqual(meter.stalled, 15)
        XCTAssertFalse(meter.tick(beat: 2, at: 16))
        XCTAssertEqual(meter.stalled, 0)
        XCTAssertFalse(meter.tick(beat: 2, at: 17))
        XCTAssertEqual(meter.stalled, 1)
    }

    func test_stallMeter_ignoresProcessSuspensionGaps() {
        // A suspended app stops the watchdog too; the gap is not main-thread stall.
        var meter = UITestMainThreadStallMeter(limit: 20)
        XCTAssertFalse(meter.tick(beat: 1, at: 0))
        XCTAssertFalse(meter.tick(beat: 1, at: 1))
        XCTAssertFalse(meter.tick(beat: 1, at: 301))
        XCTAssertEqual(meter.stalled, 0)
        XCTAssertFalse(meter.tick(beat: 1, at: 302))
        XCTAssertEqual(meter.stalled, 1)
    }

    func test_stallReport_carriesMainThreadCPUShareAndHostLoad() {
        // #4248: the abort text must separate a blocked, busy or starved main thread.
        XCTAssertEqual(
            UITestMainThreadStallReport.message(
                stalled: 20, mainThreadCPU: 3.104, loadAverage: [14.214, 9.8, 6.02], processorCount: 6
            ),
            "UI-test main run loop stalled for 20s; main-thread CPU 3.10s (15.5% of stall); "
                + "host load 14.21/9.80/6.02 on 6 CPUs; "
                + "aborting to retain the main-thread backtrace (#3013)"
        )
        XCTAssertEqual(
            UITestMainThreadStallReport.message(
                stalled: 20, mainThreadCPU: nil, loadAverage: nil, processorCount: 6
            ),
            "UI-test main run loop stalled for 20s; main-thread CPU unavailable; "
                + "host load unavailable; aborting to retain the main-thread backtrace (#3013)"
        )
    }

    func test_stallProbe_reportsCPUConsumedSinceTheStallWindowBeganAndHostLoad() {
        var probe = UITestMainThreadStallProbe(limit: 3)
        var loadReads = 0
        func tick(_ beat: UInt64, _ second: TimeInterval, cpu: TimeInterval?) -> String? {
            probe.tick(
                beat: beat, at: second, mainThreadCPU: cpu,
                loadAverage: { loadReads += 1; return [7.99, 4, 2] }, processorCount: 4
            )
        }
        XCTAssertNil(tick(1, 0, cpu: 1.0))
        XCTAssertNil(tick(1, 1, cpu: 1.5))
        // A beat restarts both the stall window and its CPU baseline.
        XCTAssertNil(tick(2, 2, cpu: 5.0))
        XCTAssertNil(tick(2, 3, cpu: 5.25))
        XCTAssertNil(tick(2, 4, cpu: 5.5))
        XCTAssertEqual(loadReads, 0, "Host load is read only when the watchdog fires")
        XCTAssertEqual(
            tick(2, 5, cpu: 5.75),
            "UI-test main run loop stalled for 3s; main-thread CPU 0.75s (25.0% of stall); "
                + "host load 7.99/4.00/2.00 on 4 CPUs; "
                + "aborting to retain the main-thread backtrace (#3013)"
        )
        XCTAssertEqual(loadReads, 1)
    }

    /// Ticks one stall from second 0 with a constant main-thread CPU share and
    /// host load, returning the second the watchdog fired and its message.
    private func firstAbort(
        limit: TimeInterval = 20,
        starvedLimit: TimeInterval = 45,
        cpuShare: Double,
        load1: Double,
        processorCount: Int = 3
    ) -> (second: Int, message: String)? {
        var probe = UITestMainThreadStallProbe(limit: limit, starvedLimit: starvedLimit)
        for second in 0...120 {
            if let message = probe.tick(
                beat: 1, at: TimeInterval(second), mainThreadCPU: 10 + cpuShare * Double(second),
                loadAverage: { [load1, load1, load1] }, processorCount: processorCount
            ) {
                return (second, message)
            }
        }
        return nil
    }

    func test_stallProbe_defersAProgressingMainThreadStarvedByTheHostUntilTheStarvedLimit() throws {
        // #4248: at load 300-600 on 3 CPUs, XCTest's AX traversal on the main
        // thread ran 100-800x slower, about its fair share of 0.5-1% of a CPU.
        let abort = try XCTUnwrap(firstAbort(cpuShare: 0.006, load1: 600))
        XCTAssertEqual(abort.second, 45)
        XCTAssertEqual(
            abort.message,
            "UI-test main run loop stalled for 45s; main-thread CPU 0.27s (0.6% of stall); "
                + "host load 600.00/600.00/600.00 on 3 CPUs; "
                + "deferred past the stall limit for host starvation; "
                + "aborting to retain the main-thread backtrace (#3013)"
        )
        XCTAssertEqual(firstAbort(cpuShare: 0.01, load1: 327)?.second, 45)
        XCTAssertEqual(firstAbort(cpuShare: 0.2, load1: 6)?.second, 45)
        XCTAssertLessThan(UITestMainThreadStallProbe.starvedLimit, 60, "Must abort before XCTest's 60s snapshot timeout")
    }

    func test_stallProbe_stillAbortsBlockedBusyOrUnloadedStallsAtTheLimit() {
        // Blocked (deadlock or wait): almost no main-thread CPU, even under load.
        XCTAssertEqual(firstAbort(cpuShare: 0, load1: 600)?.second, 20)
        XCTAssertEqual(firstAbort(cpuShare: 0.001, load1: 600)?.second, 20)
        // Above a quarter of the fair share at load 600, but under the 0.3% floor.
        XCTAssertEqual(firstAbort(cpuShare: 0.002, load1: 600)?.second, 20)
        // Busy: the main thread holds half a CPU or more, which load does not explain.
        XCTAssertEqual(firstAbort(cpuShare: 0.5, load1: 600)?.second, 20)
        XCTAssertEqual(firstAbort(cpuShare: 1, load1: 600)?.second, 20)
        // Unloaded: load below twice the CPU count is not starvation.
        XCTAssertEqual(firstAbort(cpuShare: 0.1, load1: 5.99)?.second, 20)
        XCTAssertFalse(firstAbort(cpuShare: 0.1, load1: 5.99)?.message.contains("deferred") ?? true)
    }

    func test_stallProbe_progressFloorIsAQuarterOfTheFairShare() {
        // Load 12 on 3 CPUs gives a fair share of 25% of a CPU; the floor is 6.25%.
        XCTAssertEqual(firstAbort(cpuShare: 0.0625, load1: 12)?.second, 45)
        XCTAssertEqual(firstAbort(cpuShare: 0.06, load1: 12)?.second, 20)
        XCTAssertEqual(firstAbort(cpuShare: 0.49, load1: 12)?.second, 45)
    }

    func test_stallMeter_bridgesALongGapOnlyWhenAsked() {
        var meter = UITestMainThreadStallMeter(limit: 10)
        XCTAssertFalse(meter.tick(beat: 1, at: 0))
        XCTAssertFalse(meter.tick(beat: 1, at: 4, bridgeGap: true))
        XCTAssertEqual(meter.stalled, 4)
        XCTAssertFalse(meter.tick(beat: 1, at: 8))
        XCTAssertEqual(meter.stalled, 0)
    }

    func test_stallProbe_keepsTheStarvedDeadlineAcrossLateWatchdogTicks() {
        // A starved watchdog can tick late; the deferred stall must still abort
        // at 45s of wall time, before XCTest's 60s timeout.
        var probe = UITestMainThreadStallProbe(limit: 20, starvedLimit: 45)
        let seconds = Array(0...22) + Array(26...60)
        let fired = seconds.first { second in
            probe.tick(
                beat: 1, at: TimeInterval(second), mainThreadCPU: 0.01 * Double(second),
                loadAverage: { [600, 600, 600] }, processorCount: 3
            ) != nil
        }
        XCTAssertEqual(fired, 45)
    }

    func test_stallProbe_restartsTimingWhenTheWholeProcessWasSuspended() {
        // No main-thread CPU across the gap means the process was suspended,
        // not starved, so the stall restarts instead of being bridged.
        var probe = UITestMainThreadStallProbe(limit: 20, starvedLimit: 45)
        let seconds = Array(0...22) + Array(40...120)
        let fired = seconds.first { second in
            let cpu = second <= 22 ? 0.01 * Double(second) : 0.22 + 0.01 * Double(second - 40)
            return probe.tick(
                beat: 1, at: TimeInterval(second), mainThreadCPU: cpu,
                loadAverage: { [600, 600, 600] }, processorCount: 3
            ) != nil
        }
        XCTAssertEqual(fired, 40 + 45)
    }

    func test_stallProbe_restartsTimingWhenTheProcessWasSuspendedAfterBrieflyRunning() {
        // A few ms of main-thread CPU across an 18s gap is far below a starved
        // share, so the gap is a suspension and the stall restarts.
        var probe = UITestMainThreadStallProbe(limit: 20, starvedLimit: 45)
        let seconds = Array(0...22) + Array(40...120)
        let fired = seconds.first { second in
            let cpu = second <= 22 ? 0.01 * Double(second) : 0.23 + 0.01 * Double(second - 40)
            return probe.tick(
                beat: 1, at: TimeInterval(second), mainThreadCPU: cpu,
                loadAverage: { [600, 600, 600] }, processorCount: 3
            ) != nil
        }
        XCTAssertEqual(fired, 40 + 45)
    }

    func test_stallProbe_abortsADeferredStallThatTurnsBusyAcrossALateTick() {
        // Starved until 22s, then a full CPU across a late tick: the gap is
        // bridged and the busy thread aborts on that tick, not 20s later.
        var probe = UITestMainThreadStallProbe(limit: 20, starvedLimit: 45)
        let seconds = Array(0...22) + Array(26...90)
        let fired = seconds.first { second in
            let cpu = second <= 22 ? 0.01 * Double(second) : 0.22 + Double(second - 22)
            return probe.tick(
                beat: 1, at: TimeInterval(second), mainThreadCPU: cpu,
                loadAverage: { [600, 600, 600] }, processorCount: 3
            ) != nil
        }
        XCTAssertEqual(fired, 26)
    }

    func test_stallProbe_keepsTheDeadlineAcrossALateTickBeforeTheFirstDeferral() {
        // A tick gap at 19-23s, before the stall reaches 20s, must not restart
        // timing for a thread still progressing at 0.6% of a CPU.
        var probe = UITestMainThreadStallProbe(limit: 20, starvedLimit: 45)
        let seconds = Array(0...19) + Array(23...90)
        let fired = seconds.first { second in
            probe.tick(
                beat: 1, at: TimeInterval(second), mainThreadCPU: 0.006 * Double(second),
                loadAverage: { [600, 600, 600] }, processorCount: 3
            ) != nil
        }
        XCTAssertEqual(fired, 45)
    }

    func test_stallProbe_abortsWhenTheHostRecoversAcrossALateTick() {
        // Deferred at load 600, then load falls to 1 across a 22-42s gap while
        // the main thread keeps 1% of a CPU: the stall aborts at 42s.
        var probe = UITestMainThreadStallProbe(limit: 20, starvedLimit: 45)
        let seconds = Array(0...22) + Array(42...90)
        let fired = seconds.first { second in
            let load: Double = second <= 22 ? 600 : 1
            return probe.tick(
                beat: 1, at: TimeInterval(second), mainThreadCPU: 0.01 * Double(second),
                loadAverage: { [load, load, load] }, processorCount: 3
            ) != nil
        }
        XCTAssertEqual(fired, 42)
    }

    func test_stallProbe_doesNotDeferAThreadThatBurstThenBlocked() {
        // 0.2s of CPU early, then none: 1% over the stall, but 0% recently.
        var probe = UITestMainThreadStallProbe(limit: 20, starvedLimit: 45)
        let fired = (0...60).first { second in
            probe.tick(
                beat: 1, at: TimeInterval(second), mainThreadCPU: second == 0 ? 0 : 0.2,
                loadAverage: { [600, 600, 600] }, processorCount: 3
            ) != nil
        }
        XCTAssertEqual(fired, 20)
    }

    func test_stallProbe_abortsADeferredStallOnceTheHostRecovers() {
        var probe = UITestMainThreadStallProbe(limit: 20, starvedLimit: 45)
        var load1 = 600.0
        var fired: (Int, String)?
        for second in 0...60 where fired == nil {
            if second == 30 { load1 = 1 }
            if let message = probe.tick(
                beat: 1, at: TimeInterval(second), mainThreadCPU: 0.1 * Double(second),
                loadAverage: { [load1, load1, load1] }, processorCount: 3
            ) {
                fired = (second, message)
            }
        }
        XCTAssertEqual(fired?.0, 30)
        XCTAssertTrue(fired?.1.contains("deferred past the stall limit for host starvation") ?? false)
    }

    func test_stallReport_readsCPUTimeOfTheCallingThread() throws {
        let thread = pthread_mach_thread_np(pthread_self())
        let start = try XCTUnwrap(UITestMainThreadStallReport.cpuSeconds(of: thread))
        let deadline = Date().addingTimeInterval(0.05)
        var spin = 0
        while Date() < deadline { spin &+= 1 }
        XCTAssertGreaterThan(spin, 0)
        let end = try XCTUnwrap(UITestMainThreadStallReport.cpuSeconds(of: thread))
        XCTAssertGreaterThan(end, start)
        XCTAssertEqual(UITestMainThreadStallReport.hostLoadAverage()?.count, 3)
    }

    // MARK: - Launch mode

    func test_mode_defaultsToAuthenticated() {
        XCTAssertEqual(UITestBootstrap.mode(in: ["--uitesting"]), .authenticated)
        XCTAssertEqual(UITestBootstrap.mode(in: []), .authenticated)
    }

    func test_mode_isUnauthenticated_whenArgumentPresent() {
        XCTAssertEqual(
            UITestBootstrap.mode(in: ["--uitesting", "--uitesting-unauthenticated"]),
            .unauthenticated
        )
    }

    #if DEBUG
    func test_catalogRoot_requiresBothGatesAndOneState() {
        XCTAssertNil(UITestBootstrap.catalogRootState(in: ["--uitesting-catalog-root",
                                                          "--uitesting-catalog-root-loading"]))
        XCTAssertNil(UITestBootstrap.catalogRootState(in: ["--uitesting",
                                                          "--uitesting-catalog-root-loading"]))
        XCTAssertNil(UITestBootstrap.catalogRootState(in: ["--uitesting", "--uitesting-catalog-root",
                                                          "--uitesting-catalog-root-loading",
                                                          "--uitesting-catalog-root-snapshot"]))
        for state in UITestBootstrap.CatalogRootState.allCases {
            XCTAssertEqual(UITestBootstrap.catalogRootState(in: [
                "--uitesting", "--uitesting-catalog-root",
                "--uitesting-catalog-root-\(state.rawValue)"
            ]), state)
        }
    }

    func test_catalogRoot_emptyRegistryDoesNotSeedServer() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(defaults: defaults, arguments: [
            "--uitesting", "--uitesting-catalog-root", "--uitesting-catalog-root-first-server"
        ])
        XCTAssertTrue(bundle.serverRegistry.servers.isEmpty)
        XCTAssertNil(bundle.serverRegistry.activeServerID)
    }

    func test_catalogRoot_loadingAndSnapshotSurviveRestore() async throws {
        for state in ["loading", "snapshot"] {
            let defaults = try makeEphemeralDefaults()
            let bundle = UITestBootstrap.makeBundle(defaults: defaults, arguments: [
                "--uitesting", "--uitesting-catalog-root", "--uitesting-catalog-root-\(state)"
            ])
            await bundle.authViewModel.restoreSession()
            XCTAssertTrue(bundle.authViewModel.hasCheckedAuth)
            XCTAssertTrue(bundle.authViewModel.isAuthenticated)
            XCTAssertEqual(bundle.authViewModel.isLoading, state == "loading")
            XCTAssertEqual(bundle.authViewModel.snapshotActivationPending, state == "snapshot")
        }
    }

    func test_catalogOfflineReview_isSyntheticAndRequiresRootGates() throws {
        XCTAssertNil(UITestBootstrap.catalogOfflineWriteReview(in: ["--uitesting-catalog-root-offline-review"]))
        XCTAssertNil(UITestBootstrap.catalogOfflineWriteReview(in: [
            "--uitesting-catalog-root", "--uitesting-catalog-root-offline-review"
        ]))
        let review = try XCTUnwrap(UITestBootstrap.catalogOfflineWriteReview(in: [
            "--uitesting", "--uitesting-catalog-root", "--uitesting-catalog-root-offline-review"
        ]))
        XCTAssertEqual(review.currentOnHandBySku, ["BRACKET-01": 12])
    }

    func test_catalogCertificate_isSyntheticAndRequiresRootGates() throws {
        XCTAssertNil(UITestBootstrap.catalogCertificateRequest(in: ["--uitesting-catalog-root-certificate"]))
        let request = try XCTUnwrap(UITestBootstrap.catalogCertificateRequest(in: [
            "--uitesting", "--uitesting-catalog-root", "--uitesting-catalog-root-certificate"
        ]))
        XCTAssertEqual(request.endpoint, "synthetic.printfarmer.invalid:5245")
        XCTAssertEqual(request.subjectAlternativeNames, ["synthetic.printfarmer.invalid"])
        XCTAssertEqual(request.fingerprint, String(repeating: "AB", count: 32))
        XCTAssertEqual(CertificateFingerprint.display(request.fingerprint), Array(repeating: "ABAB", count: 16).joined(separator: " "))
    }

    func test_catalogReadOnlyFixtures_requireEveryGateAndExactlyOneFixture() {
        let gates = ["--uitesting", "--uitesting-issue3259-visual-acceptance",
                     "--uitesting-app-store-screenshots", "--uitesting-catalog-read-only"]
        for fixture in UITestBootstrap.CatalogReadOnlyFixture.allCases {
            let selector = "--uitesting-catalog-\(fixture.rawValue)"
            XCTAssertEqual(UITestBootstrap.catalogReadOnlyFixture(in: gates + [selector]), fixture)
            for gate in gates {
                XCTAssertNil(UITestBootstrap.catalogReadOnlyFixture(in: gates.filter { $0 != gate } + [selector]))
            }
        }
        XCTAssertNil(UITestBootstrap.catalogReadOnlyFixture(in: gates))
        XCTAssertNil(UITestBootstrap.catalogReadOnlyFixture(in: gates + ["--uitesting-catalog-parts"]))
    }

    func test_catalogHistory_usesFixedSyntheticServices() async throws {
        let arguments = ["--uitesting", "--uitesting-issue3259-visual-acceptance",
                         "--uitesting-app-store-screenshots", "--uitesting-catalog-read-only",
                         "--uitesting-catalog-history"]
        let date = try XCTUnwrap(UITestBootstrap.appStoreScreenshotDate(in: arguments))
        let bundle = UITestBootstrap.makeBundle(defaults: try makeEphemeralDefaults(), arguments: arguments)
        let history = try await bundle.services.jobAnalyticsService.getHistory(
            limit: nil, offset: nil, sortBy: nil, statuses: "Completed", dateStart: nil, dateEnd: nil
        )
        let entry = try XCTUnwrap(history.entries.first { $0.id == DemoData.job7ID.uuidString })
        let job = try await bundle.services.jobService.get(id: DemoData.job7ID)
        XCTAssertEqual(job.status, .completed)
        XCTAssertEqual(job.actualEndTime, date.addingTimeInterval(-166_400))
        XCTAssertEqual(entry.completedAt, job.actualEndTime)
    }

    func test_catalogScanner_requiresBothTestLaunchGates() {
        XCTAssertNil(UITestBootstrap.catalogBarcodeScanner(arguments: []))
        XCTAssertNil(UITestBootstrap.catalogBarcodeScanner(arguments: [
            "--uitesting-catalog-scanner", "--uitesting-catalog-scan-error"
        ]))
        XCTAssertNil(UITestBootstrap.catalogBarcodeScanner(arguments: [
            "--uitesting", "--uitesting-catalog-scan-error"
        ]))
    }

    func test_catalogScanner_returnsPermissionFailureWithoutOpeningCamera() async throws {
        let scanner = try XCTUnwrap(UITestBootstrap.catalogBarcodeScanner(arguments: [
            "--uitesting", "--uitesting-catalog-scanner", "--uitesting-catalog-scan-error"
        ]))
        guard case .error(.permissionDenied) = await scanner.scanBarcode() else {
            return XCTFail("Expected the synthetic permission failure.")
        }
    }

    func test_issue3259VisualAcceptanceLaunchArgument_selectsSyntheticCaptureMode() {
        XCTAssertEqual(
            UITestBootstrap.issue3259VisualAcceptanceLaunchArgument,
            "--uitesting-issue3259-visual-acceptance"
        )
        XCTAssertEqual(
            UITestBootstrap.mode(in: [
                "--uitesting",
                UITestBootstrap.issue3259VisualAcceptanceLaunchArgument
            ]),
            .authenticatedIssue3259VisualAcceptance
        )
    }
    #endif

    // MARK: - Operator-features-disabled mode (#2117)

    func test_operatorFeaturesDisabledLaunchArgument_matchesUITestsHarness() {
        // Contract with OperatorShellUITests.OperatorFeatureVisibilityUITests,
        // which hardcodes this literal (UI test targets cannot import the app).
        XCTAssertEqual(
            UITestBootstrap.operatorFeaturesDisabledLaunchArgument,
            "--uitesting-operator-features-disabled"
        )
    }

    func test_mode_isOperatorFeaturesDisabled_whenArgumentPresent() {
        XCTAssertEqual(
            UITestBootstrap.mode(in: [
                "--uitesting",
                "--uitesting-operator-features-disabled"
            ]),
            .authenticatedOperatorFeaturesDisabled
        )
    }

    func test_mode_operatorFeaturesDisabled_takesPrecedenceOverUnauthenticated() {
        XCTAssertEqual(
            UITestBootstrap.mode(in: [
                "--uitesting",
                "--uitesting-unauthenticated",
                "--uitesting-operator-features-disabled"
            ]),
            .authenticatedOperatorFeaturesDisabled
        )
    }

    // MARK: - Attention actions mode (#780)

    func test_attentionActionsLaunchArgument_matchesUITestsHarness() {
        XCTAssertEqual(
            UITestBootstrap.attentionActionsLaunchArgument,
            "--uitesting-attention-actions"
        )
    }

    func test_mode_isAttentionActions_whenArgumentPresent() {
        XCTAssertEqual(
            UITestBootstrap.mode(in: [
                "--uitesting",
                "--uitesting-attention-actions",
            ]),
            .authenticatedAttentionActions
        )
    }

    func test_makeBundle_attentionActions_seedsActionMediaAndStableIDs() async throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(
            mode: .authenticatedAttentionActions,
            defaults: defaults
        )
        let attentionService = try XCTUnwrap(
            bundle.services.attentionService as? DemoAttentionService
        )
        let printerService = try XCTUnwrap(
            bundle.services.printerService as? DemoPrinterService
        )

        let feed = try await attentionService.getFeed(
            cursor: nil,
            limit: nil
        )
        XCTAssertEqual(feed.items.count, 3)
        XCTAssertEqual(
            feed.items.first?.printerId,
            UITestBootstrap.duplicateNamePrinterID
        )
        XCTAssertEqual(
            AttentionFeedViewModel.supportedActions(
                in: try XCTUnwrap(feed.items.first)
            ).map(\.kind),
            [.resume, .cancel, .snooze]
        )

        let duplicatePrinter = try await printerService.get(
            id: UITestBootstrap.duplicateNamePrinterID
        )
        let snapshot = try await printerService.getSnapshot(
            id: UITestBootstrap.duplicateNamePrinterID
        )
        XCTAssertEqual(duplicatePrinter.name, "Prusa MK4 #1")
        XCTAssertFalse(snapshot.isEmpty)
        XCTAssertTrue(bundle.authViewModel.isAuthenticated)
    }

    #if DEBUG
    func test_shiftTaskMutationErrorLaunchArgument_matchesUITestsHarness() {
        XCTAssertEqual(
            UITestBootstrap.shiftTaskMutationErrorLaunchArgument,
            "--uitesting-shift-task-mutation-error"
        )
    }
    #endif

    #if DEBUG
    func test_mode_isShiftTaskMutationError_whenArgumentPresent() {
        XCTAssertEqual(
            UITestBootstrap.mode(in: [
                "--uitesting",
                "--uitesting-shift-task-mutation-error"
            ]),
            .authenticatedShiftTaskMutationError
        )
    }
    #endif

    #if DEBUG
    func test_makeBundle_shiftTaskMutationError_usesScriptedTaskService() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(
            mode: .authenticatedShiftTaskMutationError,
            defaults: defaults
        )

        XCTAssertTrue(bundle.services.shiftTaskService is DemoShiftTaskService)
        XCTAssertTrue(bundle.authViewModel.isAuthenticated)
        XCTAssertTrue(
            bundle.services.capabilitiesService.resolved.shiftPlanEnabled
        )
    }
    #endif

    #if DEBUG
    func test_shiftTaskInitialLoadFailureLaunchArgument_matchesUITestsHarness() {
        XCTAssertEqual(
            UITestBootstrap.shiftTaskInitialLoadFailureLaunchArgument,
            "--uitesting-shift-task-initial-load-failure"
        )
    }
    #endif

    #if DEBUG
    func test_mode_isShiftTaskInitialLoadFailure_whenArgumentPresent() {
        XCTAssertEqual(
            UITestBootstrap.mode(in: [
                "--uitesting",
                "--uitesting-shift-task-initial-load-failure"
            ]),
            .authenticatedShiftTaskInitialLoadFailure
        )
    }
    #endif

    #if DEBUG
    func test_mode_mutationError_takesPrecedenceOverInitialLoadFailure() {
        // The two shift-task scenarios are mutually exclusive; when both
        // flags are present the mutation-error scenario wins so the
        // resolution stays deterministic.
        XCTAssertEqual(
            UITestBootstrap.mode(in: [
                "--uitesting",
                "--uitesting-shift-task-mutation-error",
                "--uitesting-shift-task-initial-load-failure"
            ]),
            .authenticatedShiftTaskMutationError
        )
    }
    #endif

    #if DEBUG
    func test_makeBundle_shiftTaskInitialLoadFailure_usesScriptedTaskService() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(
            mode: .authenticatedShiftTaskInitialLoadFailure,
            defaults: defaults
        )

        XCTAssertTrue(bundle.services.shiftTaskService is DemoShiftTaskService)
        XCTAssertTrue(bundle.authViewModel.isAuthenticated)
        XCTAssertTrue(
            bundle.services.capabilitiesService.resolved.shiftPlanEnabled
        )
    }
    #endif

    #if DEBUG
    func test_makeBundle_shiftTaskInitialLoadFailure_failsFirstLoadThenRecovers() async throws {
        // Contract for the failed-state pull-to-refresh XCUI proof: the
        // first canonical load throws (drives `.failed`), the next load
        // recovers to the grouped plan.
        let service = DemoShiftTaskService(scenario: .initialLoadFailureThenSuccess)

        do {
            _ = try await service.loadSnapshot(shiftPlanEnabled: true)
            XCTFail("The first load must fail so the view reaches its .failed terminal state")
        } catch {
            // expected
        }

        let recovered = try await service.loadSnapshot(shiftPlanEnabled: true)
        XCTAssertEqual(recovered.mode, .grouped)
        XCTAssertFalse(
            recovered.groups.isEmpty,
            "Recovery must publish the grouped multi-section plan"
        )
    }
    #endif

    func test_makeBundle_operatorFeaturesDisabled_overridesCapabilities() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(
            mode: .authenticatedOperatorFeaturesDisabled,
            defaults: defaults
        )
        let resolved = bundle.services.capabilitiesService.resolved

        XCTAssertFalse(resolved.attentionEnabled)
        XCTAssertFalse(resolved.filamentCoverageEnabled)
        XCTAssertFalse(resolved.shiftPlanEnabled)
        XCTAssertTrue(resolved.guidedSwapEnabled)
        XCTAssertTrue(resolved.multiSlotFallbackEnabled)
        XCTAssertTrue(resolved.offlineWriteReplayEnabled)
    }

    func test_makeBundle_operatorFeaturesDisabled_staysAuthenticated() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(
            mode: .authenticatedOperatorFeaturesDisabled,
            defaults: defaults
        )

        XCTAssertTrue(
            bundle.authViewModel.isAuthenticated,
            "The disabled-operator-features mode must still render the authenticated shell"
        )
        XCTAssertEqual(bundle.authViewModel.currentUser?.id, DemoData.demoUser.id)
    }

    func test_makeBundle_authenticated_leavesDefaultCapabilities() throws {
        // Guard against regressions where the disabled-feature override
        // leaks into the default authenticated mode.
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(mode: .authenticated, defaults: defaults)

        XCTAssertTrue(
            bundle.services.capabilitiesService.resolved.attentionEnabled,
            "Default authenticated mode must keep attentionEnabled=true"
        )
    }

    // MARK: - Bundle wiring

    func test_makeBundle_seedsActiveServer() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(defaults: defaults)

        XCTAssertFalse(bundle.serverRegistry.servers.isEmpty,
                       "Bootstrap must register at least one server so RootView skips AddFirstServerView")
        XCTAssertNotNil(bundle.serverRegistry.activeServerID,
                        "Bootstrap must select an active server")
        XCTAssertEqual(bundle.serverRegistry.activeServer?.id,
                       bundle.serverRegistry.servers.first?.id)
    }

    func test_makeBundle_navigationChromeArgument_seedsVisibleServerSwitcher() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(
            defaults: defaults,
            arguments: ["--uitesting", "--uitesting-navigation-chrome"]
        )

        XCTAssertEqual(bundle.serverRegistry.servers.count, 2)
        XCTAssertEqual(bundle.serverRegistry.activeServer?.displayName, "UI Test Server")
    }

    func test_makeBundle_marksAuthenticated_withDemoUser() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(defaults: defaults)

        XCTAssertTrue(bundle.authViewModel.isAuthenticated,
                      "ContentView is only rendered when isAuthenticated is true")
        XCTAssertNotNil(bundle.authViewModel.currentUser)
        XCTAssertEqual(bundle.authViewModel.currentUser?.id, DemoData.demoUser.id)
        // `hasCheckedAuth` gates RootView past the launch splash.
        // Without it the app renders the launch screen forever.
        // (Verified indirectly by the second restoreSession call being a no-op below.)
    }

    func test_makeBundle_usesDemoServices() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(defaults: defaults)

        // Demo services keep the operator shell fully renderable on a
        // fresh simulator without hitting the network.
        XCTAssertTrue(bundle.services.authService is DemoAuthService)
        XCTAssertTrue(bundle.services.printerService is DemoPrinterService)
        XCTAssertNil(bundle.services.apiClient,
                     "Demo container must not carry a live APIClient")
    }

    #if DEBUG
    func test_demoProgressAdvancesAsPercentAndNormalizesOnceInFarmAndDetail() async throws {
        let services = UITestBootstrap.makeBundle(defaults: try makeEphemeralDefaults()).services
        let signalR = try XCTUnwrap(services.signalRService as? DemoSignalRService)
        let callbacks = ShiftTaskCallbackQueue()
        let farm = DashboardViewModel(callbackEnqueuer: callbacks.enqueuer)
        farm.configure(printerService: services.printerService)
        farm.configureSignalR(signalR)
        await farm.loadDashboard()
        let detail = PrinterDetailViewModel(printerId: DemoData.prusaMK4_1_ID, callbackEnqueuer: callbacks.enqueuer)
        detail.printer = try XCTUnwrap(farm.printers.first { $0.id == detail.printerId })
        detail.configureSignalR(signalR)

        let updates = await simulate(signalR, ticks: 2)
        while callbacks.count > 0 { await callbacks.runNext() }

        for (id, seed) in [(DemoData.prusaMK4_1_ID, 67.3), (DemoData.bambuX1C_ID, 23.1)] {
            let percentages = updates.filter { $0.id == id }.compactMap(\.progress)
            XCTAssertEqual(percentages.count, 2)
            let first = try XCTUnwrap(percentages.first)
            let last = try XCTUnwrap(percentages.last)
            XCTAssertGreaterThan(first, seed)
            XCTAssertGreaterThan(last, first)
            XCTAssertLessThanOrEqual(last, seed + 1.4)
            XCTAssertEqual(farm.printers.first { $0.id == id }?.progress, last / 100)
            if id == detail.printerId {
                XCTAssertEqual(detail.printer?.progress, last / 100)
                XCTAssertEqual(detail.statusDetail?.progress, last / 100)
            }
        }
    }

    func test_demoCompletionEmitsIdleOnceWithoutProgressOrJob() async throws {
        // Even the slower printer finishes within 257 ticks at the minimum 0.3% step.
        let updates = await simulate(DemoSignalRService(), ticks: 260)
        for id in [DemoData.prusaMK4_1_ID, DemoData.bambuX1C_ID] {
            let events = updates.filter { $0.id == id }
            let terminal = try XCTUnwrap(events.last)
            XCTAssertEqual(terminal.state, "idle")
            XCTAssertNil(terminal.progress)
            XCTAssertNil(terminal.jobName)
            XCTAssertTrue(events.dropLast().allSatisfy { $0.state == "printing" && $0.progress != nil })
        }
    }

    func test_coldOfflineFarmRetainsLastConfirmedFleetAcrossDemoTicks() async throws {
        let arguments = ["--uitesting", "--uitesting-cold-offline-shell"]
        let services = UITestBootstrap.makeBundle(
            mode: UITestBootstrap.mode(in: arguments),
            defaults: try makeEphemeralDefaults(),
            arguments: arguments
        ).services
        let signalR = try XCTUnwrap(services.signalRService as? DemoSignalRService)
        let callbacks = ShiftTaskCallbackQueue()
        let farm = DashboardViewModel(callbackEnqueuer: callbacks.enqueuer)
        farm.configure(printerService: services.printerService)
        farm.configureSnapshot(store: services.farmSnapshotStore, autoPrintService: services.autoPrintService)
        farm.configureSignalR(signalR)
        await farm.hydrateFromCache()
        await farm.loadDashboard()
        let revision = farm.farmDataRevision

        let updates = await simulate(signalR, ticks: 6)
        while callbacks.count > 0 { await callbacks.runNext() }

        XCTAssertTrue(updates.isEmpty)
        XCTAssertEqual(farm.farmDataRevision, revision)
        XCTAssertTrue(farm.isReadOnly)
        XCTAssertTrue(farm.isStaleBannerReportable)
        XCTAssertEqual(farm.lastUpdatedAt, Date(timeIntervalSince1970: 1_704_067_200))
        XCTAssertEqual(farm.printers.first { $0.id == DemoData.prusaMK4_1_ID }?.progress?.percentFormatted, "67%")
        XCTAssertEqual(farm.printers.first { $0.id == DemoData.bambuX1C_ID }?.progress?.percentFormatted, "23%")
    }

    private func simulate(_ signalR: DemoSignalRService, ticks: Int) async -> [PrinterStatusUpdate] {
        let updates = OSAllocatedUnfairLock(initialState: [PrinterStatusUpdate]())
        let subscription = signalR.onPrinterUpdated { update in
            updates.withLock { $0.append(update) }
        }
        defer { subscription.cancel() }
        await signalR.connectForTesting(ticks: ticks)
        await signalR.disconnect()
        return updates.withLock { $0 }
    }
    #endif

    // MARK: - Unauthenticated (login-flow) mode

    func test_makeBundle_unauthenticated_leavesSessionSignedOut() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(mode: .unauthenticated, defaults: defaults)

        XCTAssertFalse(bundle.authViewModel.isAuthenticated,
                       "Unauthenticated mode must leave the session signed out so LoginView renders")
        XCTAssertNil(bundle.authViewModel.currentUser)
    }

    func test_makeBundle_unauthenticated_stillSeedsActiveServer() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(mode: .unauthenticated, defaults: defaults)

        // A registered active server keeps RootView on LoginView instead of
        // AddFirstServerView.
        XCTAssertFalse(bundle.serverRegistry.servers.isEmpty)
        XCTAssertNotNil(bundle.serverRegistry.activeServerID)
    }

    func test_makeBundle_unauthenticated_usesDemoServices_noNetwork() throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(mode: .unauthenticated, defaults: defaults)

        // The sign-in path must stay off the real network in the login flow.
        XCTAssertTrue(bundle.services.authService is DemoAuthService)
        XCTAssertNil(bundle.services.apiClient)
    }

    func test_restoreSession_isNoOp_afterBootstrap() async throws {
        let defaults = try makeEphemeralDefaults()
        let bundle = UITestBootstrap.makeBundle(defaults: defaults)

        let userBefore = bundle.authViewModel.currentUser
        XCTAssertTrue(bundle.authViewModel.isAuthenticated)

        // The RootView `.task` calls `restoreSession()` after init. It
        // must not clobber the pre-bootstrapped authenticated state
        // (DemoAuthService.restoreSession returns nil when
        // DemoMode.shared.isActive is false, which is the case here).
        await bundle.authViewModel.restoreSession()

        XCTAssertTrue(bundle.authViewModel.isAuthenticated,
                      "restoreSession must not de-authenticate a UI-test bootstrapped session")
        XCTAssertEqual(bundle.authViewModel.currentUser?.id, userBefore?.id)
    }

    // MARK: - Isolation from production state

    func test_makeBundle_doesNotActivateDemoModeSingleton() throws {
        // Preserve/restore whatever the running process had so unit
        // tests don't accidentally flip the shared singleton.
        let wasActive = DemoMode.shared.isActive
        defer { if wasActive { DemoMode.shared.activate() } else { DemoMode.shared.deactivate() } }
        DemoMode.shared.deactivate()

        let defaults = try makeEphemeralDefaults()
        _ = UITestBootstrap.makeBundle(defaults: defaults)

        XCTAssertFalse(DemoMode.shared.isActive,
                       "Bootstrap must not touch the shared DemoMode singleton; that state persists to real UserDefaults")
    }

    func test_makeBundle_doesNotWriteToStandardUserDefaults() throws {
        let key = ServerRegistry.storageKey
        let before = UserDefaults.standard.data(forKey: key)

        let defaults = try makeEphemeralDefaults()
        _ = UITestBootstrap.makeBundle(defaults: defaults)

        let after = UserDefaults.standard.data(forKey: key)
        XCTAssertEqual(before, after,
                       "Bootstrap must not persist the test server into UserDefaults.standard")
    }

    func test_makeBundle_persistsIntoInjectedDefaults() throws {
        let defaults = try makeEphemeralDefaults()
        _ = UITestBootstrap.makeBundle(defaults: defaults)

        // Registry writes on `add(...)`, so the seeded server must be
        // present in the injected suite.
        XCTAssertNotNil(defaults.data(forKey: ServerRegistry.storageKey))
    }

    func test_makeBundle_resolvesNavigationIdentityForActiveDemoServer() async throws {
        let defaults = try makeEphemeralDefaults()
        let environment = UITestBootstrap.makeBundle(defaults: defaults)
        let activeServer = try XCTUnwrap(environment.serverRegistry.activeServer)

        let resolution = await environment.services.currentUserForNavigation(
            serverID: activeServer.id,
            generation: environment.services.activeServerGeneration,
            expectedEndpoint: activeServer.normalizedURLString
        )

        XCTAssertEqual(
            resolution,
            .verified(
                NavigationUserIdentity(
                    userID: DemoData.demoUser.id,
                    roles: DemoData.demoUser.roles
                )
            )
        )
    }

    // MARK: - Helpers

    /// A fresh in-memory-ish UserDefaults suite unique per test, to keep
    /// the shared bootstrap suite untouched.
    private func makeEphemeralDefaults() throws -> UserDefaults {
        let suite = "com.printfarmer.uitest.tests.\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defaults.removePersistentDomain(forName: suite)
        addTeardownBlock {
            defaults.removePersistentDomain(forName: suite)
        }
        return defaults
    }
}
