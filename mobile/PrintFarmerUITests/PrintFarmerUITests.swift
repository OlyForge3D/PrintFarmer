import XCTest
import notify

extension XCUIElement {
    @MainActor
    func waitForKeyboardFocus() -> XCTWaiter.Result {
        let focused = XCTNSPredicateExpectation(
            predicate: NSPredicate(format: "hasKeyboardFocus == true"),
            object: self
        )
        return XCTWaiter.wait(for: [focused], timeout: 3)
    }

    @MainActor
    func tapAndWaitForKeyboardFocus() -> XCTWaiter.Result {
        var result: XCTWaiter.Result = .timedOut
        for _ in 0..<3 {
            tap()
            result = waitForKeyboardFocus()
            if result == .completed { break }
        }
        return result
    }
}

/// Stops starting remote work after one monotonic deadline. An in-flight XCUI
/// query still needs XCTest's enabled per-test watchdog to interrupt a stall.
@MainActor
final class UIWaitBudget {
    private let now: () -> TimeInterval
    private let started: TimeInterval
    private let deadline: TimeInterval
    private(set) var lastOperation = "none"

    init(timeout: TimeInterval, hardDeadline: TimeInterval? = nil, now: @escaping () -> TimeInterval = {
        ProcessInfo.processInfo.systemUptime
    }) {
        self.now = now
        started = now()
        deadline = min(started + max(0, timeout), hardDeadline ?? .infinity)
    }

    var remaining: TimeInterval { max(0, deadline - now()) }
    func child(timeout: TimeInterval) -> UIWaitBudget {
        UIWaitBudget(timeout: timeout, hardDeadline: deadline, now: now)
    }
    var diagnostic: String {
        "elapsed=\(now() - started)s; last operation=\(lastOperation); remaining=\(remaining)s"
    }

    func perform<T>(_ operation: String, _ body: () throws -> T) rethrows -> T? {
        guard remaining > 0 else { return nil }
        lastOperation = operation
        let result = try body()
        return remaining > 0 ? result : nil
    }

    func exists(_ element: XCUIElement, named identifier: String) -> Bool {
        perform("exists: \(identifier)") { element.exists } == true
    }

    private(set) var lastShellObservation = "not observed"
    private(set) var shellFailure = "none"
    private(set) var interruptionDismissalAttempts = 0

    func rejectInterruption(_ reason: String) -> Bool {
        shellFailure = reason
        return false
    }

    var shellDiagnostic: String {
        "\(diagnostic); failure=\(shellFailure); dismissal attempts=\(interruptionDismissalAttempts); "
            + "last snapshot: \(lastShellObservation)"
    }

    func observeShell(
        observeInterruption: () throws -> ShellNode?,
        observeApplication: () throws -> ShellObservation
    ) rethrows -> ShellObservation {
        // Login's password prompt is a separate accessibility root. Check it
        // before resolving or revealing navigation behind that interruption.
        guard let interruption = try perform("navigation interruption", observeInterruption) else {
            return ShellObservation(ShellNode(.application))
        }
        if let interruption, !interruption.frame.isEmpty {
            return ShellObservation(
                ShellNode(.application, frame: interruption.frame, children: [interruption]),
                interruptionSheetTitles: [interruption.label]
            )
        }
        guard remaining > 0 else { return ShellObservation(ShellNode(.application)) }
        lastOperation = "application shell snapshot"
        // Retain a late snapshot for diagnosis only. waitForShell rejects it
        // before resolving navigation or starting any further remote work.
        return try observeApplication()
    }

    func waitForShell<T>(
        observe: () throws -> ShellObservation,
        resolve: (ShellObservation) -> T?,
        reveal: (ShellNode) -> Bool,
        leadingEdge: (ShellNode) -> Bool,
        revealCompactDestination: (ShellObservation) -> (() -> Bool)? = { _ in nil },
        dismissInterruption: (ShellNode) -> Bool = { _ in false },
        retryUnchangedInterruption: Bool = false,
        pause: (() -> Void)? = nil
    ) rethrows -> T? {
        var revealedAt: TimeInterval?
        var usedLeadingEdge = false
        var compactReveals = 0
        var dismissedAlert: ShellNode?
        var retriedInterruptionDismissal = false
        var dismissalDeadline: TimeInterval?
        while remaining > 0 {
            if let dismissalDeadline, now() >= dismissalDeadline {
                shellFailure = "interruption did not disappear after dismissal"
                return nil
            }
            guard let observation = try perform("shell snapshot", {
                let observation = try observe()
                lastShellObservation = observation.diagnostic
                return observation
            }) else {
                shellFailure = "snapshot exceeded navigation deadline"
                return nil
            }
            if let alert = observation.blockingAlert {
                if let previous = dismissedAlert {
                    guard dismissalDeadline != nil else {
                        shellFailure = "interruption reappeared after disappearance"
                        return nil
                    }
                    guard alert.identifier == previous.identifier, alert.label == previous.label,
                          alert.frame == previous.frame else {
                        shellFailure = "interruption changed after dismissal"
                        return nil
                    }
                }
                if let dismissalDeadline, now() >= dismissalDeadline {
                    shellFailure = "interruption did not disappear after dismissal"
                    return nil
                }
                if dismissedAlert == nil || (retryUnchangedInterruption && !retriedInterruptionDismissal) {
                    retriedInterruptionDismissal = dismissedAlert != nil
                    dismissedAlert = alert
                    interruptionDismissalAttempts += 1
                    guard perform("dismiss observed alert: \(alert.label)", {
                        dismissInterruption(alert)
                    }) == true else {
                        if remaining == 0 {
                            shellFailure = "interruption dismissal exceeded navigation deadline"
                        } else if shellFailure == "none" {
                            shellFailure = "interruption dismissal rejected"
                        }
                        return nil
                    }
                    // Neither the optional retry nor repeated observations can
                    // renew the original disappearance grace.
                    if dismissalDeadline == nil { dismissalDeadline = min(deadline, now() + 3) }
                }
            } else {
                dismissalDeadline = nil
                if let result = perform("resolve observed shell", { resolve(observation) }) ?? nil {
                    return result
                }
                if case .collapsed(let toggle) = observation.state {
                    if revealedAt == nil {
                        if perform("reveal observed sidebar", { reveal(toggle) }) == true {
                            revealedAt = now()
                        }
                    } else if toggle.label == "Show Sidebar",
                              now() - (revealedAt ?? now()) >= 1, !usedLeadingEdge {
                        // A second observation must still advertise Show Sidebar.
                        // Never toggle a now-visible sidebar closed.
                        usedLeadingEdge = true
                        _ = perform("reveal observed sidebar from edge", { leadingEdge(toggle) })
                    }
                } else if compactReveals < 2, let revealDestination = revealCompactDestination(observation) {
                    // Each scoped scroll needs a fresh observation that still shows
                    // its target hidden; only a later visible snapshot resolves it.
                    compactReveals += 1
                    _ = perform("reveal off-screen compact destination", revealDestination)
                }
            }
            if remaining > 0 {
                if let pause { pause() } else { self.pause() }
            }
        }
        shellFailure = "navigation deadline exhausted"
        return nil
    }

    func waitFor(
        _ element: XCUIElement,
        named identifier: String,
        upTo timeout: TimeInterval
    ) -> Bool {
        let stepDeadline = now() + min(timeout, remaining)
        while now() < stepDeadline {
            if exists(element, named: identifier) { return true }
            pause(upTo: min(0.2, stepDeadline - now()))
        }
        return false
    }

    func pause(upTo interval: TimeInterval = 0.2) {
        let delay = min(interval, remaining)
        if delay > 0 {
            RunLoop.current.run(until: Date().addingTimeInterval(delay))
        }
    }
}

/// Reads the app's UI-test main-run-loop heartbeat (#3013) from Darwin
/// notification state. Reading performs no accessibility query, so it can gate
/// and explain shell snapshots without adding XCTest remote work.
@MainActor
final class AppMainThreadHeartbeat {
    /// Matches `UITestMainThreadHeartbeat.notificationName` in the app target.
    nonisolated static let notificationName = "com.olyforge3d.printfarmer.uitesting.main-heartbeat"
    /// The app beats every 0.5s; an older beat means its main run loop is not turning.
    nonisolated static let staleAfter: TimeInterval = 5
    static let launchGrace: TimeInterval = 5

    /// One published beat: the app's uptime and process ID.
    struct Beat: Equatable, Sendable {
        let uptime: TimeInterval
        let pid: Int32
    }

    /// Inverse of `UITestMainThreadHeartbeat.state(forUptime:pid:)` in the app target.
    nonisolated static func decode(_ state: UInt64) -> Beat? {
        guard state > 0 else { return nil }
        let uptimeBits: UInt64 = 42
        return Beat(
            uptime: TimeInterval(state & ((1 << uptimeBits) - 1)) / 1000,
            pid: Int32(truncatingIfNeeded: state >> uptimeBits)
        )
    }

    nonisolated private static let liveToken: Int32? = {
        var token: Int32 = NOTIFY_TOKEN_INVALID
        return notify_register_check(notificationName, &token) == NOTIFY_STATUS_OK ? token : nil
    }()

    /// Newest raw state from any app instance. Thread-safe; performs no XCUI work.
    nonisolated static func liveState() -> UInt64? {
        guard let token = liveToken else { return nil }
        var state: UInt64 = 0
        return notify_get_state(token, &state) == NOTIFY_STATUS_OK ? state : nil
    }

    private let launchFloor: TimeInterval
    private let previousPid: Int32?
    private let now: () -> TimeInterval
    private let readState: () -> UInt64?

    /// `previousPid` is the instance that was publishing before this launch.
    /// It may keep beating while XCTest terminates it, so it never counts.
    init(
        launchedAt: TimeInterval,
        previousPid: Int32? = nil,
        now: @escaping () -> TimeInterval = { ProcessInfo.processInfo.systemUptime },
        readState: @escaping () -> UInt64?
    ) {
        // The app publishes whole milliseconds of the same host uptime clock.
        launchFloor = (launchedAt * 1000).rounded(.down) / 1000
        self.previousPid = previousPid
        self.now = now
        self.readState = readState
    }

    /// Call before `app.launch()`, so the current publisher is recorded as previous.
    static func live(launchedAt: TimeInterval) -> AppMainThreadHeartbeat {
        AppMainThreadHeartbeat(
            launchedAt: launchedAt,
            previousPid: liveState().flatMap(decode)?.pid,
            readState: liveState
        )
    }

    /// Newest beat from the launched instance; earlier beats and the previous
    /// instance are ignored.
    var newestBeat: Beat? {
        guard let beat = readState().flatMap(Self.decode),
              beat.uptime >= launchFloor,
              beat.pid != previousPid else { return nil }
        return beat
    }

    var lastBeat: TimeInterval? { newestBeat?.uptime }

    var age: TimeInterval? { lastBeat.map { max(0, now() - $0) } }

    var diagnostic: String {
        guard let beat = newestBeat, let age else { return "app main-thread heartbeat: none since launch" }
        return "app main-thread heartbeat: last beat \(Self.seconds(age)) ago from pid \(beat.pid)"
    }

    /// Polls local notification state, never XCUI, for a beat no older than
    /// `staleAfter`. Returns nil when responsive, otherwise the failure reason.
    func awaitResponsive(
        budget: UIWaitBudget,
        grace: TimeInterval = launchGrace,
        pause: (() -> Void)? = nil
    ) -> String? {
        let deadline = now() + min(grace, budget.remaining)
        while true {
            if let age, age <= Self.staleAfter { return nil }
            guard now() < deadline else { break }
            if let pause { pause() } else { budget.pause(upTo: min(0.1, deadline - now())) }
        }
        guard let age else {
            return "app published no main-run-loop heartbeat since launch; \(budget.diagnostic)"
        }
        return "app main run loop has not turned for \(Self.seconds(age)); \(budget.diagnostic)"
    }

    /// Classifies a failed snapshot using only locally read heartbeat state.
    func snapshotAttribution(startedAt: TimeInterval) -> String {
        let duration = max(0, now() - startedAt)
        let elapsed = Self.seconds(duration)
        guard let beat = lastBeat, let age else {
            return "\(diagnostic) (snapshot ran \(elapsed))"
        }
        let offset = beat - startedAt
        let relation = offset >= 0
            ? "\(Self.seconds(offset)) after the snapshot started"
            : "\(Self.seconds(-offset)) before the snapshot started"
        if age > Self.staleAfter {
            // Silence alone cannot separate a blocked main thread from an exit;
            // the watchdog's crash report, if any, decides.
            return "\(diagnostic); its last beat was \(relation) and none followed during the "
                + "\(elapsed) snapshot, so the app main thread was blocked or the app exited"
        }
        guard offset >= 0 else {
            return "\(diagnostic); its last beat was \(relation)"
        }
        let turning = "\(diagnostic); the app main run loop kept turning during the \(elapsed) snapshot"
        // A quick non-timeout failure is not evidence that automation stalled.
        guard duration > Self.staleAfter else { return turning }
        return turning + ", so XCTest automation stalled rather than the app main thread"
    }

    private static func seconds(_ value: TimeInterval) -> String {
        String(format: "%.2fs", value)
    }
}

/// Brackets `XCUIApplication.launch()` so failures XCTest records inside it,
/// such as a missing process ID after a stalled terminate or launch (#3013),
/// say which app instance, if any, had a running main thread meanwhile.
/// Nonisolated because XCTest may record issues from any thread.
final class AppLaunchHeartbeatWindow: @unchecked Sendable {
    private let lock = NSLock()
    private var startedAt: TimeInterval?
    private let now: @Sendable () -> TimeInterval
    private let readState: @Sendable () -> UInt64?

    init(
        now: @escaping @Sendable () -> TimeInterval = { ProcessInfo.processInfo.systemUptime },
        readState: @escaping @Sendable () -> UInt64? = AppMainThreadHeartbeat.liveState
    ) {
        self.now = now
        self.readState = readState
    }

    func begin() { lock.withLock { startedAt = now() } }

    func end() { lock.withLock { startedAt = nil } }

    /// Nil outside a launch; otherwise how the newest beat relates to it.
    func attribution() -> String? {
        guard let startedAt = lock.withLock({ startedAt }) else { return nil }
        let current = now()
        let elapsed = Self.seconds(max(0, current - startedAt))
        // Beats arrive every 0.5s, so silence is only evidence once it outlasts staleness.
        let silenceIsEvidence = current - startedAt > AppMainThreadHeartbeat.staleAfter
        guard let beat = readState().flatMap(AppMainThreadHeartbeat.decode) else {
            let quiet = "app main-thread heartbeat: none from any instance during the \(elapsed) launch"
            return silenceIsEvidence ? quiet + ", so no app main thread ran while XCTest launched the app" : quiet
        }
        let offset = beat.uptime - startedAt
        guard offset >= 0 else {
            let quiet = "app main-thread heartbeat: pid \(beat.pid) last beat \(Self.seconds(-offset)) before "
                + "launch began and no instance beat during the \(elapsed) launch"
            guard silenceIsEvidence else { return quiet }
            return quiet + ", so XCTest or the simulator stalled while no app main thread was running"
        }
        return "app main-thread heartbeat: pid \(beat.pid) beat \(Self.seconds(offset)) after launch began "
            + "(\(Self.seconds(max(0, current - beat.uptime))) ago, \(elapsed) into the launch); "
            + "an app main thread was running while XCTest launched the app"
    }

    private static func seconds(_ value: TimeInterval) -> String {
        String(format: "%.2fs", value)
    }
}

/// A shell snapshot error annotated with the app heartbeat at failure time.
struct ShellSnapshotFailure: Error, CustomStringConvertible {
    let underlying: Error
    let attribution: String

    var description: String { "\(underlying); \(attribution)" }
}

    /// Values copied from XCTest's public snapshot API. All tree traversal below
    /// is local: identifier misses never initiate additional accessibility queries.
    @MainActor
    struct ShellNode {
        let type: XCUIElement.ElementType
        var identifier = ""
        var label = ""
        var enabled = true
        var frame = CGRect(x: 0, y: 0, width: 100, height: 100)
        var children: [ShellNode] = []

        init(
            _ type: XCUIElement.ElementType,
            identifier: String = "",
            label: String = "",
            enabled: Bool = true,
            frame: CGRect = CGRect(x: 0, y: 0, width: 100, height: 100),
            children: [ShellNode] = []
        ) {
            self.type = type
            self.identifier = identifier
            self.label = label
            self.enabled = enabled
            self.frame = frame
            self.children = children
        }

        init(_ snapshot: any XCUIElementSnapshot) {
            type = snapshot.elementType
            identifier = snapshot.identifier
            label = snapshot.label
            enabled = snapshot.isEnabled
            frame = snapshot.frame
            children = snapshot.children.map(ShellNode.init)
        }

        var descendants: [ShellNode] { children.flatMap { [$0] + $0.descendants } }

        /// iOS 26.5 exposes the system "Save Password?" prompt as a `.sheet`
        /// in the app's own accessibility tree, not as an `.alert` (#3032).
        static let interruptionTypes: Set<XCUIElement.ElementType> = [.alert, .sheet]

        func dismissalButton(allowedTitles: [String: String]) -> ShellNode? {
            guard Self.interruptionTypes.contains(type),
                  let buttonTitle = allowedTitles[label] ?? allowedTitles[identifier] else { return nil }
            return descendants.first {
                $0.type == .button && $0.enabled && $0.label == buttonTitle
                    && !$0.frame.isEmpty && $0.frame.intersects(frame)
            }
        }

        var liveIdentityPredicate: NSPredicate {
            // Badge counts can change after capture; a stable ID owns identity.
            identifier.isEmpty
                ? NSPredicate(format: "elementType == %lu AND identifier == '' AND label == %@",
                              type.rawValue, label)
                : NSPredicate(format: "elementType == %lu AND identifier == %@",
                              type.rawValue, identifier)
        }

        func liveIdentityPredicate(allowingPromotionTo expectedIdentifier: String?) -> NSPredicate {
            guard identifier.isEmpty, let expectedIdentifier else { return liveIdentityPredicate }
            // SwiftUI can attach the stable ID after the initial tab snapshot.
            return NSPredicate(
                format: "elementType == %lu AND (identifier == %@ OR (identifier == '' AND label == %@))",
                type.rawValue, expectedIdentifier, label
            )
        }
    }

    @MainActor
    struct ShellObservation {
        enum State {
            case notReady
            case compact([ShellNode])
            case sidebar([ShellNode])
            case collapsed(ShellNode)
        }

        struct Destination {
            let node: ShellNode
            let surface: RenderedShellRoot.Surface
            var titleFallback = false
            var promotionIdentifier: String?
        }

        /// A drag along the custom compact bar's own row that scrolls an
        /// off-screen stable-ID tab toward view. It never selects a destination.
        /// Points are offsets from the observed application frame's origin.
        struct CompactReveal {
            let target: String
            let start: CGPoint
            let end: CGPoint
        }

        let state: State
        let blockingAlert: ShellNode?
        private let readinessAnchors: [String]
        private let rootDiagnostic: String
        private var compactViewport: CGRect?
        private var hiddenCompactNodes: [ShellNode] = []
        private var applicationOrigin = CGPoint.zero

        /// Every alert blocks navigation. A sheet blocks only when its title is
        /// an allowlisted interruption, so app action sheets keep their behavior.
        init(_ root: ShellNode, interruptionSheetTitles: Set<String> = []) {
            let visible = root.descendants.filter {
                !$0.frame.isEmpty && $0.frame.intersects(root.frame)
            }
            readinessAnchors = visible.map(\.identifier).filter {
                $0 == "launchSplash" || $0 == "loginView" || $0.hasPrefix("navigation.")
            }
            let interruptions = root.descendants
                .filter { ShellNode.interruptionTypes.contains($0.type) }
                .map { "\($0.type == .alert ? "alert" : "sheet"):\($0.label)" }
            rootDiagnostic = "root=\(root.frame); tab bars=\(root.descendants.filter { $0.type == .tabBar }.map(\.frame)); "
                + "interruptions=\(interruptions)"
            blockingAlert = visible.first {
                $0.type == .alert || ($0.type == .sheet && interruptionSheetTitles.contains($0.label))
            }
            if blockingAlert != nil || visible.contains(where: {
                $0.identifier == "launchSplash" || $0.identifier == "navigation.shellLoading"
            }) {
                state = .notReady
            } else if let tabBar = visible.first(where: {
                $0.identifier == "navigation.tabBar"
            }) {
                let buttons = tabBar.descendants.filter { $0.type == .button }
                let isVisible = { (node: ShellNode) in
                    node.enabled && !node.frame.isEmpty
                        && node.frame.intersects(tabBar.frame) && node.frame.intersects(root.frame)
                }
                let nodes = buttons.filter(isVisible)
                state = nodes.isEmpty ? .notReady : .compact(nodes)
                // A tab beside the bar's visible row is hidden, not a destination. The
                // accessibility-size bar scrolled that way until #4435 made it fit (#4129).
                compactViewport = tabBar.frame.intersection(root.frame)
                hiddenCompactNodes = buttons.filter { !isVisible($0) }
                applicationOrigin = root.frame.origin
            } else if let tabBar = visible.first(where: { $0.type == .tabBar }) {
                let nodes = tabBar.descendants.filter {
                    !$0.frame.isEmpty && $0.frame.intersects(tabBar.frame)
                        && $0.frame.intersects(root.frame)
                }
                state = nodes.isEmpty ? .notReady : .compact(nodes)
            } else if visible.contains(where: {
                $0.type == .navigationBar && $0.identifier == "PrintFarmer"
            }) {
                let buttons = visible.filter {
                    $0.type == .button && $0.identifier.hasPrefix("sidebar.")
                }
                state = buttons.isEmpty ? .notReady : .sidebar(buttons)
            } else if let toggle = visible.filter({ $0.type == .navigationBar })
                .flatMap(\.descendants).first(where: {
                    $0.type == .button && $0.enabled
                        && ["Sidebar", "Toggle Sidebar", "Show Sidebar"].contains($0.label)
                        && !$0.frame.isEmpty && $0.frame.intersects(root.frame)
                }) {
                state = .collapsed(toggle)
            } else {
                state = .notReady
            }
        }

        func destination(tab: String, sidebar: String, title: String) -> Destination? {
            if let identified = identifiedDestination(tab: tab, sidebar: sidebar) { return identified }
            guard case .compact(let nodes) = state, let node = nodes.first(where: {
                $0.enabled && $0.type == .button && $0.label == title
                    && ($0.identifier.isEmpty || $0.identifier == title)
            }) else { return nil }
            return Destination(
                node: node, surface: .tabBar, titleFallback: true,
                promotionIdentifier: node.identifier.isEmpty ? tab : nil
            )
        }

        /// The destination only when it carries its stable identifier. SwiftUI can
        /// publish a compact tab by title before it attaches `tab.*` (#3033).
        func identifiedDestination(tab: String, sidebar: String) -> Destination? {
            switch state {
            case .compact(let nodes):
                (nodes.first(where: { $0.enabled && $0.type == .button && $0.identifier == tab })
                    ?? nodes.first(where: { $0.enabled && $0.identifier == tab }))
                    .map { Destination(node: $0, surface: .tabBar) }
            case .sidebar(let nodes):
                nodes.first(where: { $0.identifier == sidebar && $0.enabled })
                    .map { Destination(node: $0, surface: .sidebar) }
            case .notReady, .collapsed:
                nil
            }
        }

        /// Hidden tabs never resolve. Only an enabled stable-ID tab on the custom
        /// bar's row, wholly beside its viewport, yields a scroll toward it.
        func compactReveal(tab: String) -> CompactReveal? {
            guard case .compact = state, let screenViewport = compactViewport, !screenViewport.isEmpty,
                  let hidden = hiddenCompactNodes.first(where: {
                      $0.identifier == tab && $0.enabled && !$0.frame.isEmpty
                  }) else { return nil }
            let viewport = screenViewport.offsetBy(dx: -applicationOrigin.x, dy: -applicationOrigin.y)
            let target = hidden.frame.offsetBy(dx: -applicationOrigin.x, dy: -applicationOrigin.y)
            guard target.minY < viewport.maxY, target.maxY > viewport.minY else { return nil }
            let towardLeading: Bool
            if target.maxX <= viewport.minX {
                towardLeading = true
            } else if target.minX >= viewport.maxX {
                towardLeading = false
            } else {
                return nil
            }
            let y = min(max(target.midY, viewport.minY + 1), viewport.maxY - 1)
            let near = viewport.minX + viewport.width * 0.2
            let far = viewport.minX + viewport.width * 0.8
            return CompactReveal(
                target: tab,
                start: CGPoint(x: towardLeading ? near : far, y: y),
                end: CGPoint(x: towardLeading ? far : near, y: y)
            )
        }

        var isLaunchReady: Bool {
            switch state {
            case .compact(let nodes), .sidebar(let nodes):
                nodes.contains { $0.type == .button && $0.enabled }
            case .notReady, .collapsed:
                false
            }
        }

        var roots: [RenderedShellRoot] {
            let nodes: [ShellNode]
            let surface: RenderedShellRoot.Surface
            switch state {
            case .compact(let elements):
                nodes = elements.filter { $0.type == .button }
                surface = .tabBar
            case .sidebar(let elements):
                nodes = elements
                surface = .sidebar
            case .notReady, .collapsed:
                return []
            }

            var identifiers = Set<String>()
            return nodes.map {
                RenderedShellRoot(title: $0.label, identifier: $0.identifier, surface: surface)
            }.filter { surface == .tabBar || identifiers.insert($0.key).inserted }
        }

        var diagnostic: String {
            if let blockingAlert {
                return "\(blockingAlert.type == .sheet ? "sheet" : "alert"); title=\(blockingAlert.label)"
            }
            return switch state {
            case .notReady: "not ready; anchors=\(readinessAnchors); \(rootDiagnostic)"
            case .collapsed(let toggle): "collapsed; toggle=\(toggle.label)"
            case .compact: "compact; roots=\(roots.map(\.key))" + hiddenCompactDiagnostic
            case .sidebar: "sidebar; roots=\(roots.map(\.key))"
            }
        }

        private var hiddenCompactDiagnostic: String {
            guard !hiddenCompactNodes.isEmpty else { return "" }
            let hidden = hiddenCompactNodes.map { node -> String in
                let name = node.identifier.isEmpty ? node.label : node.identifier
                return "\(name)@\(node.frame)" + (node.enabled ? "" : " disabled")
            }
            return "; hidden=\(hidden)"
        }
    }

@MainActor
final class UIWaitBudgetTests: XCTestCase {
    private func passwordAlert(title: String = "Save Password?") -> ShellNode {
        ShellNode(.alert, label: title, children: [
            ShellNode(.button, label: "Not Now"),
            ShellNode(.button, label: "Save")
        ])
    }

    func testBlockingAlertPreventsResolvingNavigationBehindIt() {
        let observation = ShellObservation(ShellNode(.application, children: [
            ShellNode(.tabBar, children: [ShellNode(.button, identifier: "tab.attention")]),
            passwordAlert()
        ]))
        XCTAssertFalse(observation.isLaunchReady)
        XCTAssertTrue(observation.roots.isEmpty)
        XCTAssertNil(observation.destination(tab: "tab.attention", sidebar: "sidebar.attention", title: "Attention"))
        XCTAssertEqual(observation.blockingAlert?.label, "Save Password?")
    }

    func testAllowedAlertDismissalNeverChoosesSaveOrAnUnknownAlert() {
        let allowed = ["Save Password?": "Not Now"]
        XCTAssertEqual(passwordAlert().dismissalButton(allowedTitles: allowed)?.label, "Not Now")
        XCTAssertNil(passwordAlert(title: "Allow access?").dismissalButton(allowedTitles: allowed))
        XCTAssertNil(passwordAlert().dismissalButton(allowedTitles: [:]))
        XCTAssertNil(ShellNode(.other, label: "Save Password?", children: [
            ShellNode(.button, label: "Not Now")
        ]).dismissalButton(allowedTitles: allowed))
        XCTAssertNil(ShellNode(.alert, label: "Save Password?", children: [
            ShellNode(.button, label: "Not Now", enabled: false),
            ShellNode(.button, label: "Save")
        ]).dismissalButton(allowedTitles: allowed))
    }

    private func passwordSheet(title: String = "Save Password?") -> ShellNode {
        ShellNode(.sheet, label: title, children: [
            ShellNode(.button, label: "Not Now"),
            ShellNode(.button, label: "Save")
        ])
    }

    func testOnlyAllowlistedSheetBlocksNavigationBehindIt() {
        func observation(_ sheet: ShellNode, titles: Set<String>) -> ShellObservation {
            ShellObservation(ShellNode(.application, children: [
                ShellNode(.tabBar, children: [ShellNode(.button, identifier: "tab.attention")]),
                sheet
            ]), interruptionSheetTitles: titles)
        }
        let blocked = observation(passwordSheet(), titles: ["Save Password?"])
        XCTAssertEqual(blocked.blockingAlert?.label, "Save Password?")
        XCTAssertFalse(blocked.isLaunchReady)
        XCTAssertNil(blocked.destination(tab: "tab.attention", sidebar: "sidebar.attention", title: "Attention"))
        XCTAssertEqual(blocked.diagnostic, "sheet; title=Save Password?")

        // App action sheets and suites without an allowlist keep resolving as before.
        for unblocked in [
            observation(passwordSheet(), titles: []),
            observation(passwordSheet(title: "Delete printer?"), titles: ["Save Password?"])
        ] {
            XCTAssertNil(unblocked.blockingAlert)
            XCTAssertTrue(unblocked.isLaunchReady)
        }
    }

    func testAllowedSheetDismissalNeverChoosesSaveOrAnUnknownSheet() {
        let allowed = ["Save Password?": "Not Now"]
        XCTAssertEqual(passwordSheet().dismissalButton(allowedTitles: allowed)?.label, "Not Now")
        XCTAssertNil(passwordSheet(title: "Delete printer?").dismissalButton(allowedTitles: allowed))
        XCTAssertNil(passwordSheet().dismissalButton(allowedTitles: [:]))
        XCTAssertNil(ShellNode(.sheet, label: "Save Password?", children: [
            ShellNode(.button, label: "Save")
        ]).dismissalButton(allowedTitles: allowed))
    }

    func testNotReadyDiagnosticNamesUnlistedInterruptions() {
        let observation = ShellObservation(ShellNode(.application, children: [
            ShellNode(.sheet, label: "Save Password?", frame: .zero)
        ]))
        XCTAssertTrue(observation.diagnostic.hasSuffix("interruptions=[\"sheet:Save Password?\"]"),
                      observation.diagnostic)
    }

    func testSeparateSheetRootIsDismissedBeforeObservingShell() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 5, now: { clock })
        var operations: [String] = []
        var dismissed = false
        let result = budget.waitForShell(
            observe: {
                budget.observeShell(
                    observeInterruption: {
                        operations.append("interruption")
                        clock += 0.1
                        return dismissed ? nil : self.passwordSheet()
                    },
                    observeApplication: {
                        operations.append("shell")
                        clock += 0.1
                        return self.sidebar()
                    }
                )
            },
            resolve: { $0.isLaunchReady ? true : nil },
            reveal: { _ in XCTFail("No navigation"); return false },
            leadingEdge: { _ in XCTFail("No navigation"); return false },
            dismissInterruption: {
                XCTAssertEqual($0.type, .sheet)
                XCTAssertEqual($0.dismissalButton(allowedTitles: ["Save Password?": "Not Now"])?.label, "Not Now")
                operations.append("dismiss")
                dismissed = true
                return true
            },
            pause: { clock += 0.2 }
        )
        XCTAssertEqual(result, true)
        XCTAssertEqual(operations, ["interruption", "dismiss", "interruption", "shell"])
    }

    func testSeparateAlertRootIsDismissedBeforeObservingOrRevealingShell() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 5, now: { clock })
        var operations: [String] = []
        var dismissed = false
        var observations = [collapsed(), sidebar()]
        let result = budget.waitForShell(
            observe: {
                budget.observeShell(
                    observeInterruption: {
                        operations.append("alert")
                        clock += 0.1
                        return dismissed ? nil : self.passwordAlert()
                    },
                    observeApplication: {
                        operations.append("shell")
                        clock += 0.1
                        return observations.removeFirst()
                    }
                )
            },
            resolve: { $0.isLaunchReady ? true : nil },
            reveal: { _ in operations.append("reveal"); clock += 0.5; return true },
            leadingEdge: { _ in XCTFail("No additional navigation"); return false },
            dismissInterruption: {
                XCTAssertEqual($0.dismissalButton(allowedTitles: ["Save Password?": "Not Now"])?.label, "Not Now")
                operations.append("dismiss")
                dismissed = true
                clock += 0.5
                return true
            },
            pause: { clock += 0.2 }
        )
        XCTAssertEqual(result, true)
        XCTAssertEqual(operations, ["alert", "dismiss", "alert", "shell", "reveal", "alert", "shell"])
        XCTAssertEqual(budget.remaining, 3.1, accuracy: 0.001)
    }

    func testSeparateUnknownAlertFailsBeforeResolvingReadyNavigation() {
        let budget = UIWaitBudget(timeout: 5)
        let result: Bool? = budget.waitForShell(
            observe: {
                budget.observeShell(
                    observeInterruption: { self.passwordAlert(title: "Allow access?") },
                    observeApplication: {
                        XCTFail("Do not inspect navigation behind an unknown alert")
                        return self.sidebar()
                    }
                )
            },
            resolve: { $0.isLaunchReady ? true : nil },
            reveal: { _ in XCTFail("No navigation"); return false },
            leadingEdge: { _ in XCTFail("No navigation"); return false },
            dismissInterruption: { $0.dismissalButton(allowedTitles: ["Save Password?": "Not Now"]) != nil },
            pause: { XCTFail("Unknown interruptions fail closed") }
        )
        XCTAssertNil(result)
    }

    func testSeparateZeroFrameAlertDoesNotBlockReadyNavigation() {
        let budget = UIWaitBudget(timeout: 5)
        var alert = passwordAlert()
        alert.frame = .zero
        let result = budget.waitForShell(
            observe: {
                budget.observeShell(
                    observeInterruption: { alert },
                    observeApplication: { self.sidebar() }
                )
            },
            resolve: { $0.isLaunchReady ? true : nil },
            reveal: { _ in XCTFail("No navigation"); return false },
            leadingEdge: { _ in XCTFail("No navigation"); return false },
            pause: { XCTFail("Ready navigation should resolve") }
        )
        XCTAssertEqual(result, true)
    }

    func testSeparateAlertQueryOverrunNeverStartsShellWorkEvenWhenAlertIsAbsent() {
        for present in [false, true] {
            var clock: TimeInterval = 0
            let budget = UIWaitBudget(timeout: 1, now: { clock })
            let result: Bool? = budget.waitForShell(
                observe: {
                    budget.observeShell(
                        observeInterruption: { clock = 1.1; return present ? self.passwordAlert() : nil },
                        observeApplication: { XCTFail("Expired deadline"); return self.sidebar() }
                    )
                },
                resolve: { _ in XCTFail("Expired deadline"); return true },
                reveal: { _ in XCTFail("Expired deadline"); return false },
                leadingEdge: { _ in XCTFail("Expired deadline"); return false },
                dismissInterruption: { _ in XCTFail("Expired deadline"); return false },
                pause: { XCTFail("Expired deadline") }
            )
            XCTAssertNil(result)
            XCTAssertEqual(budget.lastOperation, "navigation interruption")
        }
    }

    func testLatePasswordPromptIsDismissedOnceWithinOriginalNavigationBudget() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 5, now: { clock })
        let alert = ShellObservation(ShellNode(.application, children: [passwordAlert()]))
        var snapshots = [collapsed(), alert, alert, compact([ShellNode(.button, identifier: "tab.attention")])]
        var reveals = 0
        var dismissals = 0
        let destination = budget.waitForShell(
            observe: { clock += 0.1; return snapshots.removeFirst() },
            resolve: { $0.destination(tab: "tab.attention", sidebar: "sidebar.attention", title: "Attention") },
            reveal: { _ in reveals += 1; clock += 0.5; return true },
            leadingEdge: { _ in XCTFail("No extra navigation"); return false },
            dismissInterruption: { alert in
                XCTAssertEqual(alert.dismissalButton(allowedTitles: ["Save Password?": "Not Now"])?.label, "Not Now")
                dismissals += 1
                clock += 0.5
                return true
            },
            pause: { clock += 0.2 }
        )
        XCTAssertEqual(destination?.node.identifier, "tab.attention")
        XCTAssertEqual(reveals, 1)
        XCTAssertEqual(dismissals, 1, "An alert still present during dismissal must not receive another tap")
        XCTAssertEqual(budget.remaining, 3, accuracy: 0.001)
    }

    func testIdempotentDismissalRetriesOnlyTheSameStillObservedAlertOnce() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 5, now: { clock })
        let alert = ShellObservation(ShellNode(.application, children: [passwordAlert()]))
        var snapshots = [alert, alert, alert, compact([ShellNode(.button, identifier: "tab.attention")])]
        var dismissals = 0
        let result = budget.waitForShell(
            observe: { clock += 0.1; return snapshots.removeFirst() },
            resolve: { $0.destination(tab: "tab.attention", sidebar: "sidebar.attention", title: "Attention") },
            reveal: { _ in XCTFail("No extra navigation"); return false },
            leadingEdge: { _ in XCTFail("No extra navigation"); return false },
            dismissInterruption: {
                XCTAssertEqual($0.dismissalButton(allowedTitles: ["Save Password?": "Not Now"])?.label, "Not Now")
                dismissals += 1
                clock += 0.5
                return true
            },
            retryUnchangedInterruption: true,
            pause: { clock += 0.2 }
        )
        XCTAssertEqual(result?.node.identifier, "tab.attention")
        XCTAssertEqual(dismissals, 2, "A third tap must never be requested")
        XCTAssertEqual(budget.remaining, 3, accuracy: 0.001)
    }

    func testChangedAlertCannotAuthorizeARepeatedDismissal() {
        for changedTitle in [false, true] {
            var clock: TimeInterval = 0
            var changed = passwordAlert(title: changedTitle ? "Allow access?" : "Save Password?")
            if !changedTitle { changed.frame.origin.x += 1 }
            var snapshots = [passwordAlert(), changed]
            var dismissals = 0
            let result: Bool? = UIWaitBudget(timeout: 5, now: { clock }).waitForShell(
                observe: { ShellObservation(ShellNode(.application, children: [snapshots.removeFirst()])) },
                resolve: { $0.isLaunchReady ? true : nil },
                reveal: { _ in XCTFail("No extra navigation"); return false },
                leadingEdge: { _ in XCTFail("No extra navigation"); return false },
                dismissInterruption: { _ in dismissals += 1; return true },
                retryUnchangedInterruption: true,
                pause: { clock += 0.2 }
            )
            XCTAssertNil(result)
            XCTAssertEqual(dismissals, 1)
        }
    }

    func testUnknownAlertAndDismissalOverrunFailWithoutMoreRemoteWork() {
        for known in [false, true] {
            var clock: TimeInterval = 0
            let budget = UIWaitBudget(timeout: 1, now: { clock })
            var snapshots = 0
            let result: Bool? = budget.waitForShell(
                observe: {
                    snapshots += 1
                    return ShellObservation(ShellNode(.application, children: [
                        self.passwordAlert(title: known ? "Save Password?" : "Allow access?")
                    ]))
                },
                resolve: { $0.isLaunchReady ? true : nil },
                reveal: { _ in XCTFail("No navigation behind a modal"); return false },
                leadingEdge: { _ in XCTFail("No navigation behind a modal"); return false },
                dismissInterruption: { alert in
                    guard alert.dismissalButton(allowedTitles: ["Save Password?": "Not Now"]) != nil else {
                        return false
                    }
                    clock = 1.1
                    return true
                },
                pause: { XCTFail("No renewed deadline or retry") }
            )
            XCTAssertNil(result)
            XCTAssertEqual(snapshots, 1)
        }
    }

    func testLaunchReadinessAndActionShareAnAbsoluteTestDeadline() {
        var clock: TimeInterval = 0
        let testBudget = UIWaitBudget(timeout: 10, now: { clock })
        clock = 6 // Launch consumed the same overall test allowance.
        var snapshots = [
            ShellObservation(ShellNode(.application)),
            collapsed(),
            sidebar()
        ]
        var reveals = 0
        let ready = testBudget.waitForShell(
            observe: { clock += 0.5; return snapshots.removeFirst() },
            resolve: { $0.isLaunchReady ? true : nil },
            reveal: { _ in reveals += 1; clock += 0.5; return true },
            leadingEdge: { _ in XCTFail("No additional chrome action is needed"); return false },
            pause: { clock += 0.2 }
        )
        XCTAssertEqual(ready, true)
        XCTAssertEqual(reveals, 1)
        let action = testBudget.child(timeout: 5)
        XCTAssertEqual(action.remaining, 1.6, accuracy: 0.001)
        XCTAssertNil(action.perform("overrun") { clock = 10.1; return true })
        XCTAssertEqual(testBudget.child(timeout: 5).remaining, 0,
                       "Starting another action must never renew the overall allowance")
    }

    func testReadinessChildCannotConsumeTheWholeTestAllowanceOrRenewItsDeadline() {
        var clock: TimeInterval = 0
        let testBudget = UIWaitBudget(timeout: 600, now: { clock })
        clock = 15
        let readiness = testBudget.child(timeout: 60)
        let result: Bool? = readiness.waitForShell(
            observe: { ShellObservation(ShellNode(.application)) },
            resolve: { _ in nil },
            reveal: { _ in XCTFail("No sidebar"); return false },
            leadingEdge: { _ in XCTFail("No sidebar"); return false },
            pause: { clock += 1 }
        )
        XCTAssertNil(result)
        XCTAssertEqual(clock, 75)
        XCTAssertEqual(testBudget.remaining, 525)
        XCTAssertNil(readiness.perform("expired") { XCTFail("No renewed budget"); return true })
        clock = 590
        XCTAssertEqual(testBudget.child(timeout: 60).remaining, 10)
    }

    func testApplicationSnapshotOverrunRetainsStateWithoutAcceptingIt() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 2, now: { clock })
        let result: Bool? = budget.waitForShell(
            observe: {
                budget.observeShell(
                    observeInterruption: { nil },
                    observeApplication: { clock = 3; return self.sidebar() }
                )
            },
            resolve: { _ in XCTFail("Late snapshot cannot authorize navigation"); return true },
            reveal: { _ in XCTFail("No post-deadline work"); return false },
            leadingEdge: { _ in XCTFail("No post-deadline work"); return false },
            pause: { XCTFail("No post-deadline work") }
        )
        XCTAssertNil(result)
        XCTAssertEqual(budget.lastOperation, "application shell snapshot")
        XCTAssertTrue(budget.lastShellObservation.contains("sidebar.overview"))
    }

    func testPersistentInterruptionStopsBeforeAnotherObservationAfterDisappearanceGrace() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 600, now: { clock })
        var observations = 0
        let result: Bool? = budget.waitForShell(
            observe: {
                observations += 1
                return ShellObservation(ShellNode(.application, children: [self.passwordAlert()]))
            },
            resolve: { _ in XCTFail("No navigation behind alert"); return true },
            reveal: { _ in XCTFail("No navigation behind alert"); return false },
            leadingEdge: { _ in XCTFail("No navigation behind alert"); return false },
            dismissInterruption: { _ in true },
            retryUnchangedInterruption: true,
            pause: { clock += 1 }
        )
        XCTAssertNil(result)
        XCTAssertEqual(clock, 3)
        XCTAssertEqual(observations, 3)
        XCTAssertEqual(budget.interruptionDismissalAttempts, 2)
        XCTAssertEqual(budget.shellFailure, "interruption did not disappear after dismissal")
    }

    func testDismissedAlertDoesNotLimitSubsequentShellReadinessToDisappearanceGrace() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 60, now: { clock })
        let result = budget.waitForShell(
            observe: {
                if clock == 0 {
                    return ShellObservation(ShellNode(.application, children: [self.passwordAlert()]))
                }
                return clock < 10 ? ShellObservation(ShellNode(.application)) : self.sidebar()
            },
            resolve: { $0.isLaunchReady ? true : nil },
            reveal: { _ in XCTFail("No collapsed sidebar"); return false },
            leadingEdge: { _ in XCTFail("No collapsed sidebar"); return false },
            dismissInterruption: { _ in true },
            retryUnchangedInterruption: true,
            pause: { clock += 1 }
        )
        XCTAssertEqual(result, true)
        XCTAssertEqual(clock, 10)
        XCTAssertEqual(budget.interruptionDismissalAttempts, 1)
        XCTAssertEqual(budget.remaining, 50)
        XCTAssertEqual(budget.shellFailure, "none")
    }

    func testNavigationReadinessIncludesSidebarRevealBeforeDestinationBudgetStarts() {
        var clock: TimeInterval = 0
        let testBudget = UIWaitBudget(timeout: 60, now: { clock })
        clock = 46
        var snapshots = [collapsed(), sidebar()]
        var operations: [String] = []
        let ready = testBudget.waitForShell(
            observe: {
                operations.append("snapshot")
                clock += 0.3
                return snapshots.removeFirst()
            },
            resolve: { $0.isLaunchReady ? true : nil },
            reveal: {
                XCTAssertEqual($0.label, "Show Sidebar")
                operations.append("reveal")
                clock += 5.1
                return true
            },
            leadingEdge: { _ in XCTFail("No additional chrome action is needed"); return false },
            pause: { clock += 0.2 }
        )
        XCTAssertEqual(ready, true)
        XCTAssertEqual(operations, ["snapshot", "reveal", "snapshot"],
                       "Setup reveals navigation chrome without selecting a destination")
        XCTAssertEqual(testBudget.child(timeout: 5).remaining, 5)
        XCTAssertEqual(testBudget.remaining, 8.1, accuracy: 0.001)
    }

    func testReadyLaunchDoesNotExtendAnActionBudgetOrAcceptUnreadyChrome() {
        var clock: TimeInterval = 0
        let testBudget = UIWaitBudget(timeout: 60, now: { clock })
        clock = 7
        let action = testBudget.child(timeout: 5)
        XCTAssertEqual(action.remaining, 5)
        XCTAssertFalse(compact([]).isLaunchReady)
        XCTAssertFalse(collapsed().isLaunchReady)
        XCTAssertFalse(compact([ShellNode(.button, label: "Farm", enabled: false)]).isLaunchReady)
        XCTAssertFalse(ShellObservation(ShellNode(.application, children: [
            ShellNode(.other, identifier: "navigation.shellLoading"),
            ShellNode(.tabBar, children: [ShellNode(.button, identifier: "tab.farm")])
        ])).isLaunchReady)
        XCTAssertTrue(compact([ShellNode(.button, identifier: "tab.farm")]).isLaunchReady)
        clock = 12
        XCTAssertNil(action.perform("expired action") { XCTFail("No renewed wait"); return true })
    }

    private func compact(_ nodes: [ShellNode]) -> ShellObservation {
        ShellObservation(ShellNode(.application, children: [
            ShellNode(.tabBar, children: nodes)
        ]))
    }

    private func sidebar() -> ShellObservation {
        ShellObservation(ShellNode(.application, children: [
            ShellNode(.navigationBar, identifier: "PrintFarmer"),
            ShellNode(.button, identifier: "sidebar.overview", label: "Overview")
        ]))
    }

    private func collapsed() -> ShellObservation {
        ShellObservation(ShellNode(.application, children: [
            ShellNode(.navigationBar, children: [
                ShellNode(.button, label: "Show Sidebar")
            ])
        ]))
    }

    private func destinationDriver(observe: @escaping () -> ShellObservation) -> ShellNavigationDriver {
        ShellNavigationDriver(
            observeInterruption: { titles in
                XCTAssertTrue(titles.isEmpty)
                return nil
            },
            observeApplication: observe,
            reveal: { _ in XCTFail("Unexpected sidebar reveal"); return false },
            leadingEdge: { _ in XCTFail("Unexpected gesture"); return false },
            isDismissalHittable: { _, _ in XCTFail("Unexpected interruption"); return false },
            tapDismissal: { _, _ in XCTFail("Unexpected dismissal"); return false },
            revealCompact: { _, _ in XCTFail("Unexpected compact reveal"); return false }
        )
    }

    func testDestinationAdapterObservesTheShellBeforeAnyLiveElementProbe() throws {
        // The original preflight bypassed the driver entirely. Guard the live
        // entry point as well as exercising its lookup with no app attached.
        let source = try String(contentsOfFile: #filePath, encoding: .utf8)
        let (locator, _) = try Self.isolatingFunction(
            named: "shellDestinationButton", in: Self.strippingComments(source)
        )
        XCTAssertEqual(try Self.locations(
            of: #"\.\s*(exists|waitForExistence|isHittable)\b"#,
            in: locator, file: URL(fileURLWithPath: #filePath)
        ), [])

        let harness = PrintFarmerUITestCase()
        for name in ["farm", "queue"] {
            var clock: TimeInterval = 0
            let budget = UIWaitBudget(timeout: 8, now: { clock })
            let driver = destinationDriver {
                clock += 1
                return ShellObservation(ShellNode(.application, children: [
                    ShellNode(.navigationBar, identifier: "PrintFarmer"),
                    ShellNode(.button, identifier: "sidebar.\(name)")
                ]))
            }
            let destination = harness.lookupShellDestination(
                tabIdentifier: "tab.\(name)", sidebarIdentifier: "sidebar.\(name)",
                budget: budget, driver: driver, pause: { clock += 1 }
            )
            XCTAssertEqual(destination?.node.identifier, "sidebar.\(name)")
            XCTAssertEqual(destination?.surface, .sidebar)
            XCTAssertEqual(budget.remaining, 7)
        }
    }

    func testDestinationAdapterRespectsLoadingRevealAndCustomCompactChrome() {
        let harness = PrintFarmerUITestCase()
        let farm = ShellNode(.button, identifier: "tab.farm", label: "Farm")
        let bar = ShellNode(.other, identifier: "navigation.tabBar", children: [
            ShellNode(.button, label: "Farm"), farm, ShellNode(.button, label: "Queue")
        ])
        let loading = ShellObservation(ShellNode(.application, children: [
            ShellNode(.other, identifier: "navigation.shellLoading"), bar
        ]))
        let ready = ShellObservation(ShellNode(.application, children: [bar]))
        var clock: TimeInterval = 0
        var observations = [loading, ready, ready, collapsed(), sidebar()]
        var reveals = 0
        var driver = destinationDriver { observations.isEmpty ? loading : observations.removeFirst() }
        driver.reveal = { _ in reveals += 1; return true }
        let budget = UIWaitBudget(timeout: 8, now: { clock })
        let identified = harness.lookupShellDestination(
            tabIdentifier: "tab.farm", sidebarIdentifier: "sidebar.farm",
            budget: budget, driver: driver, pause: { clock += 1 }
        )
        XCTAssertEqual(identified?.node.identifier, "tab.farm")
        XCTAssertEqual(clock, 1)
        let deferred = harness.lookupShellDestination(
            tabIdentifier: "tab.queue", sidebarIdentifier: "sidebar.queue",
            budget: budget, driver: driver, pause: { clock += 1 }
        )
        XCTAssertEqual(deferred?.promotionIdentifier, "tab.queue")
        XCTAssertEqual(deferred?.titleFallback, true)
        let revealed = harness.lookupShellDestination(
            tabIdentifier: "tab.oversight", sidebarIdentifier: "sidebar.overview",
            budget: budget, driver: driver, pause: { clock += 1 }
        )
        XCTAssertEqual(revealed?.node.identifier, "sidebar.overview")
        XCTAssertEqual(reveals, 1)
        XCTAssertTrue(observations.isEmpty)
    }

    func testDestinationAdapterRejectsExpiredAndLateShellWithoutFollowUpWork() {
        let harness = PrintFarmerUITestCase()
        var clock: TimeInterval = 0
        var operations: [String] = []
        var driver = destinationDriver {
            operations.append("snapshot")
            clock += 9
            return self.sidebar()
        }
        driver.observeInterruption = { _ in operations.append("interruption"); return nil }
        let budget = UIWaitBudget(timeout: 8, now: { clock })
        XCTAssertNil(harness.lookupShellDestination(
            tabIdentifier: "tab.overview", sidebarIdentifier: "sidebar.overview", budget: budget.child(timeout: 0),
            driver: driver, pause: { XCTFail("No pause") }
        ))
        XCTAssertTrue(operations.isEmpty)
        XCTAssertNil(harness.lookupShellDestination(
            tabIdentifier: "tab.overview", sidebarIdentifier: "sidebar.overview", budget: budget,
            driver: driver, pause: { XCTFail("No pause") }
        ))
        XCTAssertEqual(operations, ["interruption", "snapshot"])
        XCTAssertEqual(budget.shellFailure, "snapshot exceeded navigation deadline")
        XCTAssertTrue(budget.lastShellObservation.contains("sidebar.overview"))
    }

    private static let compactBarFrame = CGRect(x: 0, y: 760, width: 393, height: 60)

    private func compactTab(
        _ name: String, x: CGFloat, y: CGFloat = 765, enabled: Bool = true, identified: Bool = true
    ) -> ShellNode {
        ShellNode(.button, identifier: identified ? "tab.\(name)" : "", label: name.capitalized,
                  enabled: enabled, frame: CGRect(x: x, y: y, width: 150, height: 50))
    }

    /// A custom bar scrolled along one row, as the accessibility-size bar was before #4435 (#4129).
    private func scrolledCompactBar(
        _ tabs: [ShellNode], loading: Bool = false, origin: CGPoint = .zero
    ) -> ShellObservation {
        let root = CGRect(x: origin.x, y: origin.y, width: 393, height: 852)
        let shifted = tabs.map { tab -> ShellNode in
            var tab = tab
            tab.frame = tab.frame.offsetBy(dx: origin.x, dy: origin.y)
            return tab
        }
        var children = [ShellNode(.other, identifier: "navigation.tabBar",
                                  frame: Self.compactBarFrame.offsetBy(dx: origin.x, dy: origin.y),
                                  children: shifted)]
        if loading { children.append(ShellNode(.other, identifier: "navigation.shellLoading", frame: root)) }
        return ShellObservation(ShellNode(.application, frame: root, children: children))
    }

    private var farmScrolledAwayTabs: [ShellNode] {
        [compactTab("farm", x: -157), compactTab("queue", x: -7), compactTab("filament", x: 143)]
    }

    private var farmScrolledAway: ShellObservation { scrolledCompactBar(farmScrolledAwayTabs) }

    func testHiddenCustomCompactTabOnlyAuthorizesARowScrollTowardIt() throws {
        let hidden = farmScrolledAway
        XCTAssertNil(hidden.destination(tab: "tab.farm", sidebar: "sidebar.farm", title: "Farm"))
        XCTAssertEqual(hidden.roots.map(\.key), ["tab.queue", "tab.filament"])
        XCTAssertTrue(hidden.diagnostic.contains("hidden=[\"tab.farm@"), hidden.diagnostic)
        let leading = try XCTUnwrap(hidden.compactReveal(tab: "tab.farm"))
        XCTAssertLessThan(leading.start.x, leading.end.x, "Leading content needs a rightward drag")
        for point in [leading.start, leading.end] {
            XCTAssertTrue(Self.compactBarFrame.contains(point), "\(point) must stay on the bar's row")
        }
        XCTAssertNil(hidden.compactReveal(tab: "tab.queue"), "A visible tab resolves without scrolling")
        let shifted = try XCTUnwrap(
            scrolledCompactBar(farmScrolledAwayTabs, origin: CGPoint(x: 100, y: 50)).compactReveal(tab: "tab.farm")
        )
        for (actual, expected) in [(shifted.start, leading.start), (shifted.end, leading.end)] {
            XCTAssertEqual(actual.x, expected.x, accuracy: 0.001, "Points are relative to the application frame")
            XCTAssertEqual(actual.y, expected.y, accuracy: 0.001, "Points are relative to the application frame")
        }

        let trailing = try XCTUnwrap(scrolledCompactBar([
            compactTab("farm", x: 8), compactTab("queue", x: 158), compactTab("filament", x: 400)
        ]).compactReveal(tab: "tab.filament"))
        XCTAssertGreaterThan(trailing.start.x, trailing.end.x, "Trailing content needs a leftward drag")

        let rejected: [(String, ShellObservation)] = [
            ("disabled", scrolledCompactBar([
                compactTab("farm", x: -157, enabled: false), compactTab("queue", x: -7), compactTab("filament", x: 143)
            ])),
            ("title only", scrolledCompactBar([
                compactTab("farm", x: -157, identified: false), compactTab("queue", x: -7), compactTab("filament", x: 143)
            ])),
            ("off the bar's row", scrolledCompactBar([
                compactTab("farm", x: -157, y: 100), compactTab("queue", x: -7), compactTab("filament", x: 143)
            ])),
            ("loading", scrolledCompactBar([
                compactTab("farm", x: -157), compactTab("queue", x: -7), compactTab("filament", x: 143)
            ], loading: true)),
            ("system tab bar", compact([
                ShellNode(.button, identifier: "tab.farm", label: "Farm",
                          frame: CGRect(x: 1000, y: 0, width: 44, height: 44)),
                ShellNode(.button, identifier: "tab.queue", label: "Queue")
            ]))
        ]
        for (name, observation) in rejected {
            XCTAssertNil(observation.compactReveal(tab: "tab.farm"), "\(name): \(observation.diagnostic)")
            XCTAssertNil(observation.destination(tab: "tab.farm", sidebar: "sidebar.farm", title: "Farm"), name)
        }
    }

    func testLookupScrollsHiddenCompactTabThenResolvesOnlyAFreshVisibleSnapshot() throws {
        let harness = PrintFarmerUITestCase()
        var clock: TimeInterval = 0
        var operations: [String] = []
        var scrolled = false
        let revealed = scrolledCompactBar([
            compactTab("farm", x: 8), compactTab("queue", x: 158), compactTab("filament", x: 308)
        ])
        let hidden = farmScrolledAway
        var driver = destinationDriver {
            operations.append("snapshot")
            clock += 0.5
            return scrolled ? revealed : hidden
        }
        driver.revealCompact = { start, end in
            operations.append(start.x < end.x ? "scroll rightward" : "scroll leftward")
            scrolled = true
            clock += 0.5
            return true
        }
        let budget = UIWaitBudget(timeout: 10, now: { clock })
        let destination = try XCTUnwrap(harness.lookupShellDestination(
            tabIdentifier: "tab.farm", sidebarIdentifier: "sidebar.farm",
            budget: budget, driver: driver, pause: { clock += 0.5 }
        ))
        XCTAssertEqual(destination.node.identifier, "tab.farm")
        XCTAssertEqual(destination.surface, .tabBar)
        XCTAssertFalse(destination.titleFallback)
        XCTAssertEqual(operations, ["snapshot", "scroll rightward", "snapshot"])
        XCTAssertEqual(budget.lastOperation, "resolve observed shell")
    }

    func testCompactRevealIsBoundedAndNeverOutlivesTheDeadline() {
        let harness = PrintFarmerUITestCase()
        let hidden = farmScrolledAway
        var clock: TimeInterval = 0
        var scrolls = 0
        var persistent = destinationDriver { clock += 0.5; return hidden }
        persistent.revealCompact = { _, _ in scrolls += 1; clock += 0.5; return true }
        let budget = UIWaitBudget(timeout: 8, now: { clock })
        XCTAssertNil(harness.lookupShellDestination(
            tabIdentifier: "tab.farm", sidebarIdentifier: "sidebar.farm",
            budget: budget, driver: persistent, pause: { clock += 0.5 }
        ))
        XCTAssertEqual(scrolls, 2, "A still-hidden tab gets at most two scoped scrolls")
        XCTAssertEqual(budget.shellFailure, "navigation deadline exhausted")
        XCTAssertTrue(budget.lastShellObservation.contains("hidden=[\"tab.farm@"), budget.lastShellObservation)

        clock = 0
        var snapshots = 0
        var overrun = destinationDriver { snapshots += 1; clock += 0.5; return hidden }
        overrun.revealCompact = { _, _ in clock += 9; return true }
        let expiring = UIWaitBudget(timeout: 8, now: { clock })
        XCTAssertNil(harness.lookupShellDestination(
            tabIdentifier: "tab.farm", sidebarIdentifier: "sidebar.farm",
            budget: expiring, driver: overrun, pause: { XCTFail("No pause after the deadline") }
        ))
        XCTAssertEqual(snapshots, 1, "An overrunning scroll starts no further observation")
        XCTAssertEqual(expiring.lastOperation, "reveal off-screen compact destination")
        XCTAssertEqual(expiring.remaining, 0)
    }

    func testLoadingThenEmptyCompactRootThenDestinationUsesOnlySnapshots() {
        var clock: TimeInterval = 0
        var operations: [String] = []
        let budget = UIWaitBudget(timeout: 5, now: { clock })
        var observations = [
            ShellObservation(ShellNode(.application, children: [
                ShellNode(.other, identifier: "navigation.shellLoading")
            ])),
            compact([]),
            compact([ShellNode(.button, identifier: "tab.farm", label: "Farm")])
        ]
        let destination = budget.waitForShell(
            observe: {
                operations.append("snapshot")
                clock += 0.5
                return observations.removeFirst()
            },
            resolve: { $0.destination(tab: "tab.farm", sidebar: "sidebar.farm", title: "Farm") },
            reveal: { _ in
                operations.append("absent sidebar toggle")
                clock += 6
                return false
            },
            leadingEdge: { _ in XCTFail("No collapsed sidebar was observed"); return false },
            pause: { clock += 0.2 }
        )
        XCTAssertEqual(destination?.node.identifier, "tab.farm")
        XCTAssertEqual(destination?.surface, .tabBar)
        XCTAssertEqual(operations, ["snapshot", "snapshot", "snapshot"])
        XCTAssertEqual(budget.remaining, 3.1, accuracy: 0.001)
    }

    func testLoadingThenCollapsedThenVisibleSidebarRequiresPositiveToggleEvidence() {
        var clock: TimeInterval = 0
        var reveals: [String] = []
        var observations = [ShellObservation(ShellNode(.application)), collapsed(), sidebar()]
        let budget = UIWaitBudget(timeout: 5, now: { clock })
        let destination = budget.waitForShell(
            observe: { clock += 0.5; return observations.removeFirst() },
            resolve: {
                $0.destination(tab: "tab.oversight", sidebar: "sidebar.overview", title: "Oversight")
            },
            reveal: { reveals.append($0.label); return true },
            leadingEdge: { _ in XCTFail("The sidebar opened after its toggle"); return false },
            pause: { clock += 0.2 }
        )
        XCTAssertEqual(destination?.node.identifier, "sidebar.overview")
        XCTAssertEqual(destination?.surface, .sidebar)
        XCTAssertEqual(reveals, ["Show Sidebar"])
    }

    func testSnapshotOverrunDoesNotResolveRevealOrPause() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 2, now: { clock })
        let result: Bool? = budget.waitForShell(
            observe: { clock = 3; return self.collapsed() },
            resolve: { _ in XCTFail("Expired snapshot"); return true },
            reveal: { _ in XCTFail("Expired snapshot"); return true },
            leadingEdge: { _ in XCTFail("Expired snapshot"); return true },
            pause: { XCTFail("Expired deadline") }
        )
        XCTAssertNil(result)
        XCTAssertEqual(budget.lastOperation, "shell snapshot")
        XCTAssertEqual(budget.lastShellObservation, "collapsed; toggle=Show Sidebar")
        XCTAssertEqual(budget.shellFailure, "snapshot exceeded navigation deadline")
    }

    func testTitleFallbackAndIdentifierPriorityAreResolvedInTheSameTree() {
        let observation = compact([
            ShellNode(.button, label: "Farm"),
            ShellNode(.button, identifier: "tab.farm", label: "Farm"),
            ShellNode(.button, label: "Oversight")
        ])
        let farm = observation.destination(tab: "tab.farm", sidebar: "sidebar.farm", title: "Farm")
        XCTAssertEqual(farm?.node.identifier, "tab.farm")
        XCTAssertEqual(farm?.titleFallback, false)
        let oversight = observation.destination(
            tab: "tab.oversight", sidebar: "sidebar.overview", title: "Oversight"
        )
        XCTAssertEqual(oversight?.node.label, "Oversight")
        XCTAssertEqual(oversight?.surface, .tabBar)
        XCTAssertEqual(oversight?.titleFallback, true)
    }

    func testIdentifiedDestinationNeverAcceptsTheTitleFallback() {
        let titleOnly = compact([ShellNode(.button, label: "Farm")])
        XCTAssertEqual(titleOnly.destination(
            tab: "tab.farm", sidebar: "sidebar.farm", title: "Farm"
        )?.titleFallback, true)
        XCTAssertNil(titleOnly.identifiedDestination(tab: "tab.farm", sidebar: "sidebar.farm"))
        let identified = compact([
            ShellNode(.button, label: "Farm"),
            ShellNode(.button, identifier: "tab.farm", label: "Farm")
        ]).identifiedDestination(tab: "tab.farm", sidebar: "sidebar.farm")
        XCTAssertEqual(identified?.node.identifier, "tab.farm")
        XCTAssertEqual(identified?.titleFallback, false)
        XCTAssertEqual(sidebar().identifiedDestination(
            tab: "tab.overview", sidebar: "sidebar.overview"
        )?.node.identifier, "sidebar.overview")
    }

    /// #3033: SwiftUI can publish the Farm tab by title before attaching
    /// `tab.farm`; the stable-ID capture keeps observing until it is attached.
    func testIdentifiedCaptureWaitsForLateStableIdentifierWithinTheBudget() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 5, now: { clock })
        var observations = [
            compact([ShellNode(.button, label: "Farm")]),
            compact([ShellNode(.button, label: "Farm")]),
            compact([ShellNode(.button, identifier: "tab.farm", label: "Farm")])
        ]
        var snapshots = 0
        let captured = budget.waitForShell(
            observe: { snapshots += 1; clock += 0.5; return observations.removeFirst() },
            resolve: { $0.identifiedDestination(tab: "tab.farm", sidebar: "sidebar.farm")?.node },
            reveal: { _ in XCTFail("No collapsed sidebar was observed"); return false },
            leadingEdge: { _ in XCTFail("No collapsed sidebar was observed"); return false },
            pause: { clock += 0.2 }
        )
        XCTAssertEqual(captured?.identifier, "tab.farm")
        XCTAssertEqual(snapshots, 3)

        clock = 0
        let expiring = UIWaitBudget(timeout: 5, now: { clock })
        let missing = expiring.waitForShell(
            observe: { clock += 0.5; return compact([ShellNode(.button, label: "Farm")]) },
            resolve: { $0.identifiedDestination(tab: "tab.farm", sidebar: "sidebar.farm")?.node },
            reveal: { _ in XCTFail("No collapsed sidebar was observed"); return false },
            leadingEdge: { _ in XCTFail("No collapsed sidebar was observed"); return false },
            pause: { clock += 0.2 }
        )
        XCTAssertNil(missing, "An identifier-less title node must never be captured as the stable identity")
        XCTAssertEqual(expiring.shellFailure, "snapshot exceeded navigation deadline")
        XCTAssertEqual(expiring.remaining, 0)
    }

    func testAnyTypeIdentifierIsPreservedAndWrongIdentifiedTitleIsNotAFallback() {
        let observation = compact([
            ShellNode(.other, identifier: "tab.farm", label: "Farm"),
            ShellNode(.button, identifier: "tab.jobs", label: "Oversight")
        ])
        XCTAssertEqual(observation.destination(
            tab: "tab.farm", sidebar: "sidebar.farm", title: "Farm"
        )?.node.type, .other)
        XCTAssertNil(observation.destination(
            tab: "tab.oversight", sidebar: "sidebar.overview", title: "Oversight"
        ))
    }

    func testLiveIdentitySurvivesBadgeLabelMutationButRejectsWrongIDOrType() {
        let captured = ShellNode(.button, identifier: "sidebar.farm", label: "Farm, 3 ready")
        var live: [String: Any] = [
            "elementType": XCUIElement.ElementType.button.rawValue,
            "identifier": "sidebar.farm",
            "label": "Farm, 3 ready"
        ]
        XCTAssertTrue(captured.liveIdentityPredicate.evaluate(with: live))
        live["label"] = "Farm, 4 ready"
        XCTAssertTrue(captured.liveIdentityPredicate.evaluate(with: live))
        live["identifier"] = "sidebar.tasks"
        XCTAssertFalse(captured.liveIdentityPredicate.evaluate(with: live))
        live["identifier"] = "sidebar.farm"
        live["elementType"] = XCUIElement.ElementType.staticText.rawValue
        XCTAssertFalse(captured.liveIdentityPredicate.evaluate(with: live))
    }

    func testIdentifierlessLiveFallbackStillRequiresItsCapturedTitleAndType() {
        let captured = ShellNode(.button, label: "Farm")
        var live: [String: Any] = [
            "elementType": XCUIElement.ElementType.button.rawValue,
            "identifier": "",
            "label": "Farm"
        ]
        XCTAssertTrue(captured.liveIdentityPredicate.evaluate(with: live))
        live["label"] = "Tasks"
        XCTAssertFalse(captured.liveIdentityPredicate.evaluate(with: live))
        live["label"] = "Farm"
        live["identifier"] = "tab.tasks"
        XCTAssertFalse(captured.liveIdentityPredicate.evaluate(with: live))
        live["identifier"] = ""
        live["elementType"] = XCUIElement.ElementType.staticText.rawValue
        XCTAssertFalse(captured.liveIdentityPredicate.evaluate(with: live))
    }

    func testIdentifierlessDestinationPromotesOnlyToItsExpectedIDWithoutBindingOldLabel() throws {
        let destination = try XCTUnwrap(compact([
            ShellNode(.button, label: "Tasks")
        ]).destination(tab: "tab.tasks", sidebar: "sidebar.tasks", title: "Tasks"))
        XCTAssertEqual(destination.promotionIdentifier, "tab.tasks")
        let predicate = destination.node.liveIdentityPredicate(
            allowingPromotionTo: destination.promotionIdentifier
        )
        var live: [String: Any] = [
            "elementType": XCUIElement.ElementType.button.rawValue,
            "identifier": "", "label": "Tasks"
        ]
        XCTAssertTrue(predicate.evaluate(with: live))
        live["identifier"] = "tab.tasks"
        live["label"] = "Tasks, 4 pending"
        XCTAssertTrue(predicate.evaluate(with: live))
        live["identifier"] = "tab.inventory"
        live["label"] = "Tasks"
        XCTAssertFalse(predicate.evaluate(with: live))
        live["identifier"] = ""
        live["label"] = "Inventory"
        XCTAssertFalse(predicate.evaluate(with: live))
        live["identifier"] = "tab.tasks"
        live["elementType"] = XCUIElement.ElementType.staticText.rawValue
        XCTAssertFalse(predicate.evaluate(with: live))
    }

    func testIdentifiedDestinationNeverFallsBackOrChangesItsStableIdentity() {
        let node = ShellNode(.button, identifier: "tab.tasks", label: "Tasks")
        let predicate = node.liveIdentityPredicate(allowingPromotionTo: "tab.inventory")
        XCTAssertTrue(predicate.evaluate(with: [
            "elementType": XCUIElement.ElementType.button.rawValue,
            "identifier": "tab.tasks", "label": "Tasks, changed badge"
        ]))
        for identifier in ["", "tab.inventory"] {
            XCTAssertFalse(predicate.evaluate(with: [
                "elementType": XCUIElement.ElementType.button.rawValue,
                "identifier": identifier, "label": "Tasks"
            ]))
        }
    }

    func testOffscreenDisabledAndUnscopedNodesDoNotAuthorizeNavigation() {
        let observation = compact([
            ShellNode(.button, identifier: "tab.farm", label: "Farm", enabled: false),
            ShellNode(.button, identifier: "tab.oversight", label: "Oversight",
                      frame: CGRect(x: 1000, y: 0, width: 44, height: 44))
        ])
        XCTAssertNil(observation.destination(tab: "tab.farm", sidebar: "sidebar.farm", title: "Farm"))
        XCTAssertNil(observation.destination(
            tab: "tab.oversight", sidebar: "sidebar.overview", title: "Oversight"
        ))
        let unscoped = ShellObservation(ShellNode(.application, children: [
            ShellNode(.button, label: "Show Sidebar"),
            ShellNode(.button, identifier: "tab.farm", label: "Farm")
        ]))
        if case .notReady = unscoped.state {} else { XCTFail("No navigation surface exists") }
    }

    func testLoadingMarkerOverridesUnreadyNavigationChrome() {
        let observation = ShellObservation(ShellNode(.application, children: [
            ShellNode(.other, identifier: "launchSplash"),
            ShellNode(.tabBar, children: [ShellNode(.button, identifier: "tab.farm", label: "Farm")]),
            ShellNode(.navigationBar, children: [ShellNode(.button, label: "Show Sidebar")])
        ]))
        XCTAssertNil(observation.destination(tab: "tab.farm", sidebar: "sidebar.farm", title: "Farm"))
        if case .notReady = observation.state {} else { XCTFail("Startup is not a ready shell") }
    }

    func testRootEnumerationPreservesDisabledAndDuplicateCompactRootsForAssertions() {
        let farm = ShellNode(.button, identifier: "tab.farm", label: "Farm")
        let observation = compact([
            farm, farm,
            ShellNode(.button, identifier: "tab.tasks", label: "Tasks", enabled: false)
        ])
        XCTAssertEqual(observation.roots.map(\.identifier), ["tab.farm", "tab.farm", "tab.tasks"])
        XCTAssertNil(observation.destination(tab: "tab.tasks", sidebar: "sidebar.tasks", title: "Tasks"))
    }

    func testNonHittableCompactDestinationWaitsWithoutProbingSidebar() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 5, now: { clock })
        var hitTests = 0
        let result = budget.waitForShell(
            observe: {
                clock += 0.5
                return self.compact([ShellNode(.button, identifier: "tab.farm", label: "Farm")])
            },
            resolve: { observation -> ShellObservation.Destination? in
                guard let destination = observation.destination(
                    tab: "tab.farm", sidebar: "sidebar.farm", title: "Farm"
                ) else { return nil }
                let hittable = budget.perform("live hit test") { hitTests += 1; return hitTests == 2 }
                return hittable == true ? destination : nil
            },
            reveal: { _ in XCTFail("An obstructed compact destination is not a sidebar"); return false },
            leadingEdge: { _ in XCTFail("No sidebar gesture"); return false },
            pause: { clock += 0.2 }
        )
        XCTAssertEqual(hitTests, 2)
        XCTAssertEqual(result?.node.identifier, "tab.farm")
        XCTAssertEqual(budget.remaining, 3.8, accuracy: 0.001)
    }

    func testTitleFallbackDoesNotSpendBudgetOnMissingIdentifierQueries() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 5, now: { clock })
        var observations = 0
        let destination = budget.waitForShell(
            observe: {
                observations += 1
                clock += 4
                return self.compact([ShellNode(.button, label: "Oversight")])
            },
            resolve: { $0.destination(tab: "tab.oversight", sidebar: "sidebar.overview", title: "Oversight") },
            reveal: { _ in XCTFail("No sidebar query"); return false },
            leadingEdge: { _ in XCTFail("No gesture"); return false },
            pause: { XCTFail("Fallback is already in the captured tree") }
        )
        XCTAssertEqual(observations, 1)
        XCTAssertEqual(destination?.titleFallback, true)
        XCTAssertEqual(budget.remaining, 1)
    }

    func testPositiveMatchStillMustPassLiveResolutionBeforeDeadline() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 2, now: { clock })
        var reveals = 0
        let result: Bool? = budget.waitForShell(
            observe: { clock += 1; return self.collapsed() },
            resolve: { _ in clock += 2; return true },
            reveal: { _ in reveals += 1; return true },
            leadingEdge: { _ in reveals += 1; return true },
            pause: { XCTFail("No pause after overrun") }
        )
        XCTAssertNil(result)
        XCTAssertEqual(reveals, 0)
    }

    func testRevealOverrunNeverStartsGestureOrAnotherObservation() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 2, now: { clock })
        var observations = 0
        let result: Bool? = budget.waitForShell(
            observe: { observations += 1; return self.collapsed() },
            resolve: { _ in nil },
            reveal: { _ in clock = 3; return true },
            leadingEdge: { _ in XCTFail("Deadline elapsed"); return true },
            pause: { XCTFail("Deadline elapsed") }
        )
        XCTAssertNil(result)
        XCTAssertEqual(observations, 1)
    }

    func testPersistentPositiveShowSidebarAllowsOnlyOneTapAndOneEdgeGesture() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 5, now: { clock })
        var taps = 0
        var gestures = 0
        let result: Bool? = budget.waitForShell(
            observe: { clock += 0.5; return self.collapsed() },
            resolve: { _ in nil },
            reveal: { _ in taps += 1; return true },
            leadingEdge: { _ in gestures += 1; return true },
            pause: { clock += 0.2 }
        )
        XCTAssertNil(result)
        XCTAssertEqual(taps, 1)
        XCTAssertEqual(gestures, 1)
    }

    func testSnapshotErrorIsPropagatedWithoutFallback() {
        enum SnapshotFailure: Error { case unavailable }
        let budget = UIWaitBudget(timeout: 5)
        XCTAssertThrowsError(try budget.waitForShell(
            observe: { throw SnapshotFailure.unavailable },
            resolve: { _ -> Bool? in XCTFail("No snapshot"); return nil },
            reveal: { _ in XCTFail("No snapshot"); return true },
            leadingEdge: { _ in XCTFail("No snapshot"); return true }
        ))
    }

    func testCompositeOperationsShareOneDeadline() {
        var clock: TimeInterval = 10
        let budget = UIWaitBudget(timeout: 5, now: { clock })
        XCTAssertEqual(budget.perform("initial wait") { clock += 2; return true }, true)
        XCTAssertEqual(budget.remaining, 3)
        XCTAssertEqual(budget.perform("sidebar wait") { clock += 2; return true }, true)
        XCTAssertEqual(budget.remaining, 1)
        clock += 1
        var called = false
        XCTAssertNil(budget.perform("late fallback") { called = true; return true })
        XCTAssertFalse(called)
    }

    func testInFlightOverrunDoesNotStartAnotherQueryOrDiagnostic() {
        var clock: TimeInterval = 0
        let budget = UIWaitBudget(timeout: 2, now: { clock })
        XCTAssertNil(budget.perform("slow query") { clock = 3; return true })
        var queryCount = 0
        XCTAssertNil(budget.perform("fallback") { queryCount += 1 })
        XCTAssertTrue(budget.diagnostic.contains("last operation=slow query"))
        XCTAssertEqual(queryCount, 0)
    }

    func testZeroBudgetNeverStartsRemoteWork() {
        let budget = UIWaitBudget(timeout: 0)
        var called = false
        XCTAssertNil(budget.perform("query") { called = true })
        XCTAssertFalse(called)
        XCTAssertEqual(budget.lastOperation, "none")
    }

    // MARK: - App main-thread heartbeat (#3013)

    private func heartbeat(
        launchedAt: TimeInterval = 100, clock: @escaping () -> TimeInterval, beat: @escaping () -> TimeInterval?
    ) -> AppMainThreadHeartbeat {
        AppMainThreadHeartbeat(launchedAt: launchedAt, now: clock) {
            beat().map { UInt64($0 * 1000) }
        }
    }

    func testFreshHeartbeatAdmitsLaunchSnapshotWithoutWaiting() {
        var clock: TimeInterval = 105
        let budget = UIWaitBudget(timeout: 60, now: { clock })
        let probe = heartbeat(clock: { clock }, beat: { 104.7 })
        XCTAssertNil(probe.awaitResponsive(budget: budget, pause: { XCTFail("No wait"); clock += 1 }))
        XCTAssertEqual(budget.lastOperation, "none", "The heartbeat gate performs no XCUI work")
    }

    func testBeatFromAnEarlierProcessIsNotLaunchReadiness() {
        var clock: TimeInterval = 100.5
        let budget = UIWaitBudget(timeout: 60, now: { clock })
        let probe = heartbeat(clock: { clock }, beat: { 99.9 })
        var pauses = 0
        let failure = probe.awaitResponsive(budget: budget, pause: { pauses += 1; clock += 1 })
        XCTAssertEqual(pauses, 5)
        XCTAssertEqual(clock, 105.5, "Launch grace bounds the wait, not XCTest's 60s snapshot timeout")
        XCTAssertTrue(failure?.contains("no main-run-loop heartbeat since launch") == true, failure ?? "nil")
        XCTAssertEqual(probe.diagnostic, "app main-thread heartbeat: none since launch")
    }

    func testStalledMainRunLoopFailsLaunchReadinessWithinGrace() {
        var clock: TimeInterval = 120
        let budget = UIWaitBudget(timeout: 60, now: { clock })
        let probe = heartbeat(clock: { clock }, beat: { 110 })
        let failure = probe.awaitResponsive(budget: budget, pause: { clock += 0.5 })
        XCTAssertEqual(clock, 125)
        XCTAssertTrue(failure?.contains("has not turned for 15.00s") == true, failure ?? "nil")
    }

    func testResumedMainRunLoopWithinGraceIsResponsive() {
        var clock: TimeInterval = 120
        var beat: TimeInterval = 110
        let budget = UIWaitBudget(timeout: 60, now: { clock })
        let probe = heartbeat(clock: { clock }, beat: { beat })
        XCTAssertNil(probe.awaitResponsive(budget: budget, pause: { clock += 0.5; beat = clock }))
        XCTAssertEqual(clock, 120.5)
    }

    func testHeartbeatGraceNeverExceedsTheRemainingTestBudget() {
        var clock: TimeInterval = 100
        let budget = UIWaitBudget(timeout: 2, now: { clock })
        let probe = heartbeat(clock: { clock }, beat: { nil })
        XCTAssertNotNil(probe.awaitResponsive(budget: budget, pause: { clock += 0.5 }))
        XCTAssertEqual(clock, 102)
    }

    func testSnapshotStallIsAttributedToTheAppWhenItsMainRunLoopStopped() {
        var clock: TimeInterval = 107
        let probe = heartbeat(clock: { clock }, beat: { 107.5 })
        clock = 167.5
        let attribution = probe.snapshotAttribution(startedAt: 107)
        XCTAssertTrue(attribution.contains("last beat was 0.50s after the snapshot started"), attribution)
        XCTAssertTrue(attribution.contains("app main thread was blocked or the app exited"), attribution)
        XCTAssertTrue(attribution.contains("60.50s snapshot"), attribution)
    }

    func testSnapshotStallIsAttributedToXCTestWhenTheAppKeptBeating() {
        var clock: TimeInterval = 107
        let probe = heartbeat(clock: { clock }, beat: { clock - 0.25 })
        clock = 167
        let attribution = probe.snapshotAttribution(startedAt: 107)
        XCTAssertTrue(attribution.contains("last beat 0.25s ago"), attribution)
        XCTAssertTrue(attribution.contains("XCTest automation stalled"), attribution)
    }

    func testRecentBeatFromBeforeTheSnapshotIsReportedWithoutAConclusion() {
        var clock: TimeInterval = 107
        let probe = heartbeat(clock: { clock }, beat: { 106.5 })
        clock = 108
        XCTAssertEqual(
            probe.snapshotAttribution(startedAt: 107),
            "app main-thread heartbeat: last beat 1.50s ago from pid 0; "
                + "its last beat was 0.50s before the snapshot started"
        )
    }

    func testQuickSnapshotFailureWithALiveAppDrawsNoStallConclusion() {
        var clock: TimeInterval = 107
        let probe = heartbeat(clock: { clock }, beat: { clock - 0.25 })
        clock = 107.4
        let attribution = probe.snapshotAttribution(startedAt: 107)
        XCTAssertTrue(attribution.hasSuffix("kept turning during the 0.40s snapshot"), attribution)
    }

    func testSnapshotFailureKeepsTheUnderlyingErrorAndAttribution() {
        struct Stall: Error, CustomStringConvertible { var description: String { "timed out" } }
        let failure = ShellSnapshotFailure(underlying: Stall(), attribution: "app main thread was blocked")
        XCTAssertEqual("\(failure)", "timed out; app main thread was blocked")
    }

    func testHeartbeatNotificationNameMatchesTheAppContract() {
        // Contract with UITestMainThreadHeartbeat.notificationName in the app target.
        XCTAssertEqual(
            AppMainThreadHeartbeat.notificationName, "com.olyforge3d.printfarmer.uitesting.main-heartbeat"
        )
    }

    func testPreviousInstanceBeatingAfterLaunchIsNotReadinessButTheNewInstanceIs() {
        var clock: TimeInterval = 100
        var state = (UInt64(30_978) << 42) | 99_900
        let budget = UIWaitBudget(timeout: 60, now: { clock })
        let probe = AppMainThreadHeartbeat(launchedAt: 100, previousPid: 30_978, now: { clock }) { state }
        var pauses = 0
        let failure = probe.awaitResponsive(budget: budget, pause: {
            pauses += 1
            clock += 1
            state = (UInt64(30_978) << 42) | UInt64(clock * 1000)
        })
        XCTAssertEqual(pauses, 5, "The terminating instance's fresh beats never admit the launch")
        XCTAssertTrue(failure?.contains("no main-run-loop heartbeat since launch") == true, failure ?? "nil")

        state = (UInt64(31_004) << 42) | UInt64(clock * 1000)
        XCTAssertNil(probe.awaitResponsive(budget: budget, pause: { XCTFail("No wait") }))
        XCTAssertEqual(probe.newestBeat?.pid, 31_004)
    }

    func testHeartbeatStateDecodesPidAndUptimeAndNamesThePidInDiagnostics() {
        let state = (UInt64(30_978) << 42) | 104_700
        XCTAssertEqual(AppMainThreadHeartbeat.decode(state), .init(uptime: 104.7, pid: 30_978))
        XCTAssertNil(AppMainThreadHeartbeat.decode(0))
        let probe = AppMainThreadHeartbeat(launchedAt: 100, now: { 105 }) { state }
        XCTAssertEqual(probe.diagnostic, "app main-thread heartbeat: last beat 0.30s ago from pid 30978")
    }

    private final class LaunchClock: @unchecked Sendable {
        var now: TimeInterval = 100
        var state: UInt64?
    }

    private func launchWindow(_ clock: LaunchClock) -> AppLaunchHeartbeatWindow {
        AppLaunchHeartbeatWindow(now: { clock.now }, readState: { clock.state })
    }

    func testLaunchWindowOnlyAnnotatesIssuesRecordedDuringLaunch() {
        let clock = LaunchClock()
        let window = launchWindow(clock)
        XCTAssertNil(window.attribution())
        window.begin()
        XCTAssertNotNil(window.attribution())
        window.end()
        XCTAssertNil(window.attribution())
    }

    func testLaunchStallWithNoRunningAppIsAttributedToXCTestOrTheSimulator() {
        let clock = LaunchClock()
        clock.state = (UInt64(30_978) << 42) | 99_000
        let window = launchWindow(clock)
        window.begin()
        clock.now = 203
        let attribution = window.attribution() ?? "nil"
        XCTAssertTrue(attribution.contains("pid 30978 last beat 1.00s before launch began"), attribution)
        XCTAssertTrue(attribution.contains("during the 103.00s launch"), attribution)
        XCTAssertTrue(attribution.contains("XCTest or the simulator stalled"), attribution)
    }

    func testLaunchStallWhileAnAppKeepsBeatingNamesThatInstance() {
        let clock = LaunchClock()
        let window = launchWindow(clock)
        window.begin()
        clock.now = 203
        clock.state = (UInt64(30_978) << 42) | 202_500
        let attribution = window.attribution() ?? "nil"
        XCTAssertTrue(attribution.contains("pid 30978 beat 102.50s after launch began"), attribution)
        XCTAssertTrue(attribution.contains("0.50s ago"), attribution)
        XCTAssertTrue(attribution.contains("an app main thread was running"), attribution)
    }

    func testLaunchStallWithoutAnyHeartbeatSaysNoAppRan() {
        let clock = LaunchClock()
        let window = launchWindow(clock)
        window.begin()
        clock.now = 110
        let attribution = window.attribution() ?? "nil"
        XCTAssertTrue(attribution.contains("none from any instance during the 10.00s launch"), attribution)
        XCTAssertTrue(attribution.contains("so no app main thread ran"), attribution)
    }

    func testBriefLaunchSilenceIsReportedWithoutAConclusion() {
        let clock = LaunchClock()
        clock.state = (UInt64(97_582) << 42) | 99_970
        let window = launchWindow(clock)
        window.begin()
        clock.now = 101
        XCTAssertEqual(
            window.attribution(),
            "app main-thread heartbeat: pid 97582 last beat 0.03s before launch began "
                + "and no instance beat during the 1.00s launch"
        )
        clock.state = nil
        XCTAssertEqual(
            window.attribution(), "app main-thread heartbeat: none from any instance during the 1.00s launch"
        )
    }

    func testHarnessApplicationCarriesSynchronousLayoutEnvironment() {
        let app = XCUIApplication.printFarmerUITest(arguments: ["--uitesting", "--uitesting-preserve-state"])
        XCTAssertEqual(app.launchEnvironment["AG_ASYNC_LAYOUTS"], "0")
        XCTAssertEqual(app.launchEnvironment["PFARM_UI_TESTING"], "1")
        XCTAssertEqual(app.launchArguments, ["--uitesting", "--uitesting-preserve-state"])
        XCTAssertEqual(UITestLaunchEnvironment.mismatches(in: app.launchEnvironment), [])
    }

    /// Both entry points fail before touching the app when its harness
    /// environment is incomplete; launch never reaches `willLaunch`.
    func testEntryPointsRefuseAnAppWithoutTheHarnessEnvironment() {
        let app = XCUIApplication.printFarmerUITest(arguments: ["--uitesting"])
        app.launchEnvironment["AG_ASYNC_LAYOUTS"] = "1"
        var willLaunchRan = false
        let entryPoints: [(String, () -> Void)] = [
            ("launch", { app.launchForPrintFarmerUITest(willLaunch: { willLaunchRan = true }) }),
            ("activation", { app.activateForPrintFarmerUITest() }),
        ]
        for (action, enter) in entryPoints {
            let options = XCTExpectedFailure.Options()
            options.issueMatcher = {
                $0.compactDescription.contains("UI-test \(action) is missing harness environment [\"AG_ASYNC_LAYOUTS\"]")
            }
            XCTExpectFailure("The \(action) entry point refuses the environment", options: options, failingBlock: enter)
        }
        XCTAssertFalse(willLaunchRan, "willLaunch must not run once the guard fails")
    }

    /// Activation refuses an app that is not running, rather than letting
    /// `activate()` relaunch it outside the launch path.
    func testActivationRefusesAnAppThatIsNotRunning() {
        let app = XCUIApplication.printFarmerUITest(arguments: ["--uitesting"])
        app.terminate()
        XCTAssertEqual(app.state, .notRunning, "The terminated app must start notRunning")
        let options = XCTExpectedFailure.Options()
        options.issueMatcher = { $0.compactDescription.contains("UI-test activation would relaunch a terminated app") }
        XCTExpectFailure("Activation refuses a terminated app", options: options) {
            app.activateForPrintFarmerUITest()
        }
        XCTAssertEqual(app.state, .notRunning, "The refused activation must not relaunch the app")
    }

    func testLaunchGuardRejectsEnvironmentWithoutSynchronousLayouts() {
        XCTAssertEqual(UITestLaunchEnvironment.mismatches(in: [:]), ["AG_ASYNC_LAYOUTS", "PFARM_UI_TESTING"])
        XCTAssertEqual(
            UITestLaunchEnvironment.mismatches(in: ["PFARM_UI_TESTING": "1", "AG_ASYNC_LAYOUTS": "1"]),
            ["AG_ASYNC_LAYOUTS"]
        )
    }

    /// Every launch, relaunch and activation must go through the harness entry
    /// points, so none can start the app with asynchronous AttributeGraph
    /// layouts (#3035).
    /// A lexical guard, not a parser: it strips comments and tolerates
    /// whitespace and line breaks, but not string literals that mimic calls.
    /// It cannot see a bare `launch()` or `activate()` inside an
    /// `XCUIApplication` extension; only the two entry points may use one.
    /// Other apps, such as SpringBoard, are built by bundle identifier and never
    /// launched, so they are out of scope.
    func testEveryUITestLaunchUsesHarnessEntryPoints() throws {
        let directory = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
        let enumerator = try XCTUnwrap(FileManager.default.enumerator(at: directory, includingPropertiesForKeys: nil))
        let sources = enumerator.compactMap { $0 as? URL }.filter { $0.pathExtension == "swift" }
        XCTAssertGreaterThan(sources.count, 1, "UI-test sources not readable at \(directory.path)")
        var launches: [String] = []
        var applicationConstructions: [String] = []
        for source in sources {
            let code = Self.strippingComments(try String(contentsOf: source, encoding: .utf8))
            if source.lastPathComponent == "PrinterDetailPanelsUITests.swift" {
                XCTAssertEqual(
                    Self.isPlainProductionTestClass(code),
                    true,
                    "The production-mode sensor E2E must remain a plain XCTestCase, not use the mock UI-test harness"
                )
                let (productionTest, otherCode) = try Self.isolatingFunction(
                    named: "testLiveSensorsSignalRControlsAndReconnectAgainstBothBackends",
                    in: code
                )
                XCTAssertEqual(
                    try Self.locations(of: Self.rawLaunch, in: productionTest, file: source).count,
                    1,
                    "The production-mode sensor E2E must have exactly one direct launch"
                )
                XCTAssertEqual(
                    try Self.locations(of: Self.rawApplication, in: productionTest, file: source).count,
                    1,
                    "The production-mode sensor E2E must have exactly one direct app construction"
                )
                XCTAssertEqual(try Self.locations(of: Self.rawLaunch, in: otherCode, file: source), [])
                XCTAssertEqual(try Self.locations(of: Self.rawApplication, in: otherCode, file: source), [])
                XCTAssertEqual(
                    Self.productionModeMarkerViolations(in: productionTest),
                    [],
                    "The production-mode sensor E2E must not use the UI-test harness or mocks"
                )
                continue
            }
            launches += try Self.locations(of: Self.rawLaunch, in: code, file: source)
            applicationConstructions += try Self.locations(of: Self.rawApplication, in: code, file: source)
        }
        XCTAssertEqual(
            launches, [], "Launch through launchForPrintFarmerUITest and activate through activateForPrintFarmerUITest"
        )
        XCTAssertEqual(applicationConstructions.count, 1, "Construct apps with printFarmerUITest: \(applicationConstructions)")
    }

    func testProductionModeLaunchExceptionIsScopedToNamedTest() throws {
        let appConstruction = "XCUIApplication" + "()"
        let launch = "." + "launch()"
        let source = [
            "    func testLiveSensorsSignalRControlsAndReconnectAgainstBothBackends() {",
            "        let app = \(appConstruction)",
            "        app\(launch)",
            "    }",
            "    private func anotherMethod() {",
            "        let app = \(appConstruction)",
            "        app\(launch)",
            "    }",
        ].joined(separator: "\n")
        let (productionTest, otherCode) = try Self.isolatingFunction(
            named: "testLiveSensorsSignalRControlsAndReconnectAgainstBothBackends",
            in: source
        )
        let file = URL(fileURLWithPath: "/Probe.swift")
        XCTAssertEqual(try Self.locations(of: Self.rawLaunch, in: productionTest, file: file).count, 1)
        XCTAssertEqual(try Self.locations(of: Self.rawApplication, in: productionTest, file: file).count, 1)
        XCTAssertEqual(try Self.locations(of: Self.rawLaunch, in: otherCode, file: file).count, 1)
        XCTAssertEqual(try Self.locations(of: Self.rawApplication, in: otherCode, file: file).count, 1)

        let additionalRawCalls = "\(productionTest)\nlet other = \(appConstruction)\nother\(launch)"
        XCTAssertEqual(try Self.locations(of: Self.rawLaunch, in: additionalRawCalls, file: file).count, 2)
        XCTAssertEqual(try Self.locations(of: Self.rawApplication, in: additionalRawCalls, file: file).count, 2)
        XCTAssertEqual(
            Self.productionModeMarkerViolations(in: "PFARM_UI_TESTING AG_ASYNC_LAYOUTS MockBackend"),
            ["PFARM_UI_TESTING", "AG_ASYNC_LAYOUTS", "mock"]
        )
        XCTAssertFalse(
            Self.isPlainProductionTestClass(
                "final class PrinterSensorsLiveBackendUITests: PrintFarmerUITestCase {"
            )
        )
    }

    func testLaunchScanStripsCommentsAndSeesSplitCalls() throws {
        // Assembled from pieces so the source scan of this file does not match the probe.
        let (dot, open, close, line) = (".", "/" + "*", "*" + "/", "/" + "/")
        let code = Self.strippingComments([
            "\(open) app\(dot)launch()",
            "   XCUIApplication\("()") \(close) let a = 1 \(line) app\(dot)activate()",
            "app",
            "    \(dot)launch( )",
            "XCUIApplication\("(\n)")"
        ].joined(separator: "\n"))
        let file = URL(fileURLWithPath: "/Probe.swift")
        XCTAssertEqual(try Self.locations(of: Self.rawLaunch, in: code, file: file), ["Probe.swift:4"])
        XCTAssertEqual(try Self.locations(of: Self.rawApplication, in: code, file: file), ["Probe.swift:5"])
    }

    private static func isolatingFunction(named name: String, in source: String) throws -> (String, String) {
        let lines = source.components(separatedBy: .newlines)
        let declaration = "    func \(name)("
        let starts = lines.indices.filter { lines[$0].hasPrefix(declaration) }
        guard starts.count == 1, let start = starts.first,
              let closingBrace = lines.indices.first(where: {
                  $0 > start && $0 < lines.count && lines[$0].hasPrefix("    }")
                      && lines[$0].dropFirst(4).first == "}"
              }) else {
            throw NSError(
                domain: "UITestLaunchSourceInspection",
                code: 1,
                userInfo: [
                    NSLocalizedDescriptionKey:
                        "Expected one class-level declaration with a closing brace for \(name)."
                ]
            )
        }
        let end = closingBrace + 1
        var otherLines = lines
        for index in start..<end {
            otherLines[index] = ""
        }
        return (
            lines[start..<end].joined(separator: "\n"),
            otherLines.joined(separator: "\n")
        )
    }

    private static let productionModeForbiddenMarkers = [
        "PFARM_UI_TESTING", "AG_ASYNC_LAYOUTS", "printFarmerUITest", "uitesting", "mock"
    ]

    private static func productionModeMarkerViolations(in source: String) -> [String] {
        let normalizedSource = source.lowercased()
        return productionModeForbiddenMarkers.filter { normalizedSource.contains($0.lowercased()) }
    }

    private static func isPlainProductionTestClass(_ source: String) -> Bool {
        source.components(separatedBy: .newlines)
            .filter {
                $0.trimmingCharacters(in: .whitespaces)
                    == "final class PrinterSensorsLiveBackendUITests: XCTestCase {"
            }
            .count == 1
    }

    private static let rawLaunch = #"\.\s*(launch|activate)\s*\(\s*\)"#
    private static let rawApplication = #"XCUIApplication\s*\(\s*\)"#

    /// Replaces block and line comments with their newlines, so offsets keep their line numbers.
    private static func strippingComments(_ source: String) -> String {
        guard let comments = try? Regex(#"/\*[\s\S]*?\*/|//[^\n]*"#) else { return source }
        return source.replacing(comments) { match in
            String(repeating: "\n", count: source[match.range].filter { $0 == "\n" }.count)
        }
    }

    private static func locations(of pattern: String, in code: String, file: URL) throws -> [String] {
        try code.matches(of: Regex(pattern)).map { match in
            "\(file.lastPathComponent):\(code[..<match.range.lowerBound].filter { $0 == "\n" }.count + 1)"
        }
    }
}

struct RenderedShellRoot {
    enum Surface {
        case tabBar
        case sidebar
    }

    let title: String
    let identifier: String
    let surface: Surface

    var key: String {
        identifier.isEmpty ? title : identifier
    }
}

/// The live XCUI boundary is injectable so tests exercise the base adapter
/// with the login suite's actual policy, not a second copy of its allowlist.
@MainActor
struct ShellNavigationDriver {
    var observeInterruption: ([String]) throws -> ShellNode?
    var observeApplication: () throws -> ShellObservation
    var reveal: (ShellNode) -> Bool
    var leadingEdge: (ShellNode) -> Bool
    var isDismissalHittable: (ShellNode, ShellNode) -> Bool
    var tapDismissal: (ShellNode, ShellNode) -> Bool
    var revealCompact: (CGPoint, CGPoint) -> Bool = { _, _ in false }
}

#if PFARM_TIMEOUT_DIAGNOSTICS
/// Opt-in failing probes; never compiled into ordinary local or CI test runs.
@MainActor
final class QueryTimeoutDiagnosticUITests: PrintFarmerUITestCase {
    func testDeliberateRunnerStall() {
        executionTimeAllowance = 60
        print("TIMEOUT_PROBE: blocking the runner for 300s; XCTest must interrupt at 60s")
        Thread.sleep(forTimeInterval: 300)
        XCTFail("XCTest watchdog did not interrupt the deliberately stalled runner")
    }

    func testMissingShellDestination() {
        let start = ProcessInfo.processInfo.systemUptime
        print("TIMEOUT_PROBE: missing shell start uptime=\(start); budget=2s")
        _ = shellDestinationButton(tabIdentifier: "tab.timeout-probe-missing", timeout: 2)
        XCTFail("Deliberately missing shell destination")
    }
}
#endif

/// Environment every PrintFarmer UI-test launch carries. Create apps with
/// `XCUIApplication.printFarmerUITest(arguments:)` and launch them with
/// `launchForPrintFarmerUITest()` or activate them with
/// `activateForPrintFarmerUITest()`, so no launch, relaunch or activation can
/// drop a key.
enum UITestLaunchEnvironment {
    /// `AG_ASYNC_LAYOUTS=0` (#3035). iOS 26 AttributeGraph builds type layouts
    /// on a low-priority queue and compares values as unequal until they exist.
    /// On a contended CI runner that queue starves, and the NavigationSplitView
    /// root re-lays out inside one Core Animation commit until it drains, so the
    /// main thread never returns to the run loop. Synchronous layouts keep
    /// equality exact. Test-only; see `mobile/docs/xcui-timeout-diagnosis.md`.
    static let values: [String: String] = [
        "PFARM_UI_TESTING": "1",
        "AG_ASYNC_LAYOUTS": "0"
    ]

    /// Harness keys that are absent from `environment` or hold another value.
    static func mismatches(in environment: [String: String]) -> [String] {
        values.keys.sorted().filter { environment[$0] != values[$0] }
    }
}

extension XCUIApplication {
    static func printFarmerUITest(arguments: [String]) -> XCUIApplication {
        let app = XCUIApplication()
        app.launchEnvironment.merge(UITestLaunchEnvironment.values) { _, harness in harness }
        app.launchArguments = arguments
        return app
    }

    /// The only launch entry point for PrintFarmer UI tests. Fails instead of
    /// launching without the harness environment. `willLaunch` runs only once
    /// the guard passes, immediately before `launch()`.
    func launchForPrintFarmerUITest(
        willLaunch: () -> Void = {}, file: StaticString = #filePath, line: UInt = #line
    ) {
        guard hasHarnessEnvironment(for: "launch", file: file, line: line) else { return }
        willLaunch()
        launch()
    }

    /// The only activation entry point for PrintFarmer UI tests. It returns a
    /// running app to the foreground. Because `activate()` would relaunch a
    /// terminated app outside the launch path (no launch window, and not the
    /// state the caller is testing), it fails instead; relaunch through
    /// `relaunchAppForTest(additionalArguments:)`.
    func activateForPrintFarmerUITest(file: StaticString = #filePath, line: UInt = #line) {
        guard hasHarnessEnvironment(for: "activation", file: file, line: line) else { return }
        guard state != .notRunning else {
            XCTFail("UI-test activation would relaunch a terminated app", file: file, line: line)
            return
        }
        activate()
    }

    private func hasHarnessEnvironment(for action: String, file: StaticString, line: UInt) -> Bool {
        let mismatches = UITestLaunchEnvironment.mismatches(in: launchEnvironment)
        guard mismatches.isEmpty else {
            XCTFail("UI-test \(action) is missing harness environment \(mismatches)", file: file, line: line)
            return false
        }
        return true
    }
}

/// Base class for all PrintFarmer UI tests.
///
/// Launches the app with `--uitesting` so the app switches to the
/// deterministic bootstrap. By default this is the **authenticated**
/// operator-shell mode. Subclasses that need a different deterministic
/// launch mode (e.g. the unauthenticated login flow) override
/// `additionalLaunchArguments`; those are applied before the app launches.
@MainActor
class PrintFarmerUITestCase: XCTestCase {

    var app: XCUIApplication!
    private var testBudget: UIWaitBudget?
    private var appHeartbeat: AppMainThreadHeartbeat?
    nonisolated private let launchWindow = AppLaunchHeartbeatWindow()

    /// Extra launch arguments contributed by a subclass, applied before the
    /// app launches. Base tests run in the authenticated operator-shell
    /// bootstrap; override to select a different explicit launch mode.
    var additionalLaunchArguments: [String] { [] }
    var waitsForNavigationReadiness: Bool { false }
    var navigationReadinessTimeout: TimeInterval { 60 }
    var navigationAlertDismissals: [String: String] { [:] }
    var retryUnchangedNavigationAlertDismissal: Bool { false }

    /// Synchronous on purpose (#3021). Xcode 27 interrupts a failing test by
    /// running tear-down inside the call that recorded the failure. From an
    /// async `@MainActor` setUp, that nested wait holds the main queue, so an
    /// async tearDown can never start and the runner idles.
    ///
    /// The synchronous overrides inherit XCTest's nonisolated signature, but
    /// XCTest calls them on the main thread; `assumeIsolated` traps otherwise.
    /// The unchecked `test` reference only satisfies the static region check
    /// for handing `self` to that main-actor closure.
    override func setUp() {
        super.setUp()
        continueAfterFailure = false
        nonisolated(unsafe) let test = self
        MainActor.assumeIsolated { test.launchForTest() }
    }

    private func launchForTest() {
        testBudget = UIWaitBudget(timeout: executionTimeAllowance)
        app = .printFarmerUITest(arguments: ["--uitesting"] + additionalLaunchArguments)
        launchConfiguredApp()
    }

    /// A scenario relaunch keeps the original test allowance but must establish
    /// readiness and heartbeat identity for the new process before navigation.
    func relaunchAppForTest(additionalArguments: [String]) {
        app.terminate()
        app.launchArguments.append(contentsOf: additionalArguments)
        launchConfiguredApp()
    }

    private func launchConfiguredApp() {
        appHeartbeat = .live(launchedAt: ProcessInfo.processInfo.systemUptime)
        app.launchForPrintFarmerUITest(willLaunch: launchWindow.begin)
        launchWindow.end()
        if waitsForNavigationReadiness {
            waitForAuthenticatedShell()
        }
    }

    override func tearDown() {
        nonisolated(unsafe) let test = self
        MainActor.assumeIsolated {
            test.app = nil
            test.testBudget = nil
            test.appHeartbeat = nil
        }
        launchWindow.end()
        super.tearDown()
    }

    /// Sealed off the main actor so no subclass can reintroduce an async
    /// `@MainActor` setUp or tearDown and with it the #3021 deadlock.
    nonisolated override final func setUp() async throws {
        try await super.setUp()
    }

    nonisolated override final func tearDown() async throws {
        try await super.tearDown()
    }

    /// Annotates failures XCTest records inside `app.launch()` (#3013).
    nonisolated override func record(_ issue: XCTIssue) {
        guard let attribution = launchWindow.attribution() else { return super.record(issue) }
        var issue = issue
        issue.compactDescription += "; \(attribution)"
        super.record(issue)
    }

    // MARK: - Helpers

    func waitForAuthenticatedShell(
        file: StaticString = #filePath,
        line: UInt = #line
    ) {
        guard let testBudget else {
            return XCTFail("Shell readiness requires the existing test allowance", file: file, line: line)
        }
        let budget = testBudget.child(timeout: navigationReadinessTimeout)
        // A blocked main thread would otherwise hold the first snapshot for
        // XCTest's full 60s accessibility timeout (#3013).
        if let appHeartbeat, let failure = appHeartbeat.awaitResponsive(budget: budget) {
            return recordQueryFailure("App launch is not ready: \(failure)", file: file, line: line)
        }
        let ready = waitForObservedShell(budget: budget, file: file, line: line) {
            $0.isLaunchReady ? true : nil
        }
        XCTAssertEqual(
            ready, true,
            "Authenticated shell did not finish launching; \(budget.shellDiagnostic)",
            file: file,
            line: line
        )
    }

    /// Wait for an element to exist with a timeout.
    func waitForElement(_ element: XCUIElement, timeout: TimeInterval = 5) {
        let budget = UIWaitBudget(timeout: timeout)
        let exists = budget.waitFor(element, named: "requested element", upTo: timeout)
        // Interpolating XCUIElement on failure resolves its remote description.
        XCTAssertTrue(exists, "Expected element within \(timeout)s; \(budget.diagnostic)")
    }

    /// Dismiss any system alert (e.g., notification permission).
    func dismissSystemAlertIfNeeded() {
        let springboard = XCUIApplication(bundleIdentifier: "com.apple.springboard")
        let allowButton = springboard.buttons["Allow"]
        if allowButton.waitForExistence(timeout: 2) {
            allowButton.tap()
        }
    }

    /// Coverage facts are disclosed separately from the compact assignment summary.
    func openPrinterFilamentDetails(printerID: String) -> XCUIElement {
        let root = app.descendants(matching: .any)
            .matching(identifier: "printer.detail.root.\(printerID)").firstMatch
        XCTAssertTrue(root.waitForExistence(timeout: 10),
                      "Navigation must reach the exact printer's detail, not a same-name sibling.")
        let overview = root.descendants(matching: .any)
            .matching(identifier: "printer.detail.panel.overview").firstMatch
        XCTAssertTrue(overview.waitForExistence(timeout: 5))
        let heading = overview.descendants(matching: .any)
            .matching(identifier: "printer.filament.heading").firstMatch
        XCTAssertTrue(heading.waitForExistence(timeout: 10))
        let disclosure = overview.buttons["printer.filament.disclosure"]
        XCTAssertTrue(disclosure.waitForExistence(timeout: 5))
        for _ in 0..<3 {
            if disclosure.isHittable { break }
            overview.swipeUp()
        }
        XCTAssertTrue(disclosure.isHittable, "Coverage remains reachable through Filament details.")
        disclosure.tap()
        return overview
    }

    // MARK: - Adaptive shell navigation (iPhone tab bar / iPad sidebar)

    // ContentView's split-view sidebar owns this navigation title; destination
    // buttons are not surface probes because they may not exist on compact UI.
    private var sidebarNavigationBar: XCUIElement {
        app.navigationBars["PrintFarmer"]
    }

    /// Reveal the iPad NavigationSplitView sidebar via the system-provided
    /// nav-bar toggle if it appears to be collapsed. No-op on compact width
    /// (iPhone) or when the sidebar is already visible.
    @discardableResult
    func revealSidebarIfCollapsed(timeout: TimeInterval = 3) -> Bool {
        let budget = UIWaitBudget(timeout: timeout)
        return waitForObservedShell(budget: budget) { observation in
            switch observation.state {
            case .sidebar: true
            case .compact: false
            case .notReady, .collapsed: nil
            }
        } ?? false
    }

    @discardableResult
    func revealSidebarFromLeadingEdge(timeout: TimeInterval = 3) -> Bool {
        revealSidebarFromLeadingEdge(budget: UIWaitBudget(timeout: timeout))
    }

    private func revealSidebarFromLeadingEdge(budget: UIWaitBudget) -> Bool {
        guard performSidebarLeadingEdge(budget: budget) else { return false }
        return budget.waitFor(sidebarNavigationBar, named: "sidebar navigation bar", upTo: budget.remaining)
    }

    private func performSidebarLeadingEdge(budget: UIWaitBudget) -> Bool {
        budget.perform("leading-edge sidebar gesture", {
            let window = app.windows.firstMatch
            let start = window.coordinate(withNormalizedOffset: CGVector(dx: 0.01, dy: 0.5))
            let end = window.coordinate(withNormalizedOffset: CGVector(dx: 0.35, dy: 0.5))
            start.press(forDuration: 0.1, thenDragTo: end)
            return true
        }) == true
    }

    func observedElement(
        _ node: ShellNode, within scope: XCUIElementQuery,
        allowingPromotionTo expectedIdentifier: String? = nil
    ) -> XCUIElement {
        scope.matching(node.liveIdentityPredicate(allowingPromotionTo: expectedIdentifier)).firstMatch
    }

    private func observedToggle(_ node: ShellNode) -> XCUIElement {
        observedElement(node, within: app.navigationBars.descendants(matching: .button))
    }

    private func liveNavigationDriver(budget: UIWaitBudget) -> ShellNavigationDriver {
        ShellNavigationDriver(
            observeInterruption: { titles in
                // Both queries stay in the target application's accessibility
                // context (#2829); iOS 26.5 presents Save Password as a sheet (#3032).
                for title in titles {
                    for (kind, query) in [("alert", self.app.alerts), ("sheet", self.app.sheets)] {
                        let interruption = query[title]
                        guard budget.exists(
                            interruption, named: "target application navigation interruption: \(kind) \(title)"
                        ) else { continue }
                        return try budget.perform("observed \(kind) snapshot") {
                            ShellNode(try interruption.snapshot())
                        }
                    }
                }
                return nil
            },
            observeApplication: {
                let started = ProcessInfo.processInfo.systemUptime
                do {
                    return ShellObservation(
                        ShellNode(try self.app.snapshot()),
                        interruptionSheetTitles: Set(self.navigationAlertDismissals.keys)
                    )
                } catch {
                    guard let heartbeat = self.appHeartbeat else { throw error }
                    throw ShellSnapshotFailure(
                        underlying: error, attribution: heartbeat.snapshotAttribution(startedAt: started)
                    )
                }
            },
            reveal: { node in
                let toggle = self.observedToggle(node)
                guard budget.perform("hittable observed sidebar toggle", {
                    toggle.isHittable
                }) == true else { return false }
                return budget.perform("tap observed sidebar toggle", {
                    toggle.tap()
                    return true
                }) == true
            },
            leadingEdge: { node in
                guard budget.perform("hittable observed Show Sidebar", {
                    self.observedToggle(node).isHittable
                }) == true else { return false }
                return self.performSidebarLeadingEdge(budget: budget)
            },
            isDismissalHittable: { alert, button in
                let container = self.observedElement(alert, within: self.app.descendants(matching: alert.type))
                let dismissal = self.observedElement(button, within: container.buttons)
                return dismissal.isHittable
            },
            tapDismissal: { alert, button in
                let container = self.observedElement(alert, within: self.app.descendants(matching: alert.type))
                self.observedElement(button, within: container.buttons).tap()
                // Grep-able evidence that the live allowlisted dismissal ran (#3032).
                print("note: dismissed live navigation interruption "
                    + "\(alert.type == .sheet ? "sheet" : "alert") '\(alert.label)' via '\(button.label)'")
                return true
            },
            revealCompact: { start, end in
                // Application-relative points from the same snapshot; the drag
                // stays on the custom bar's row and selects nothing.
                let origin = self.app.coordinate(withNormalizedOffset: .zero)
                origin.withOffset(CGVector(dx: start.x, dy: start.y)).press(
                    forDuration: 0.05,
                    thenDragTo: origin.withOffset(CGVector(dx: end.x, dy: end.y))
                )
                return true
            }
        )
    }

    func waitForObservedShell<T>(
        budget: UIWaitBudget,
        driver: ShellNavigationDriver? = nil,
        compactRevealTarget: String? = nil,
        pause: (() -> Void)? = nil,
        file: StaticString = #filePath,
        line: UInt = #line,
        resolve: (ShellObservation) -> T?
    ) -> T? {
        let driver = driver ?? liveNavigationDriver(budget: budget)
        do {
            return try budget.waitForShell(
                observe: {
                    try budget.observeShell(
                        observeInterruption: {
                            try driver.observeInterruption(self.navigationAlertDismissals.keys.sorted())
                        },
                        observeApplication: driver.observeApplication
                    )
                },
                resolve: resolve,
                reveal: driver.reveal,
                leadingEdge: driver.leadingEdge,
                revealCompactDestination: { observation in
                    guard let compactRevealTarget,
                          let reveal = observation.compactReveal(tab: compactRevealTarget) else { return nil }
                    return { driver.revealCompact(reveal.start, reveal.end) }
                },
                dismissInterruption: { alert in
                    guard let button = alert.dismissalButton(allowedTitles: self.navigationAlertDismissals) else {
                        return budget.rejectInterruption("interruption rejected by dismissal allowlist")
                    }
                    guard budget.perform("hittable observed alert dismissal", {
                        driver.isDismissalHittable(alert, button)
                    }) == true else {
                        return budget.rejectInterruption("interruption dismissal is not hittable")
                    }
                    return budget.perform("tap observed alert dismissal", {
                        driver.tapDismissal(alert, button)
                    }) == true
                },
                retryUnchangedInterruption: retryUnchangedNavigationAlertDismissal,
                pause: pause
            )
        } catch {
            recordQueryFailure(
                "Shell snapshot failed: \(error); \(budget.shellDiagnostic)",
                file: file, line: line
            )
            return nil
        }
    }

    func lookupShellDestination(
        tabIdentifier: String,
        sidebarIdentifier: String,
        budget: UIWaitBudget,
        driver: ShellNavigationDriver? = nil,
        pause: (() -> Void)? = nil,
        file: StaticString = #filePath,
        line: UInt = #line
    ) -> ShellObservation.Destination? {
        waitForObservedShell(
            budget: budget, driver: driver, compactRevealTarget: tabIdentifier,
            pause: pause, file: file, line: line
        ) {
            $0.destination(tab: tabIdentifier, sidebar: sidebarIdentifier, title: self.tabTitle(for: tabIdentifier))
        }
    }

    /// Adaptive locator for a shell destination using its shipped identifier.
    /// Returns the compact tab button when a tab bar is on screen,
    /// otherwise the `NavigationSplitView` sidebar button — revealing a
    /// collapsed sidebar via the system toggle if needed. A stable-ID tab
    /// scrolled beside the accessibility-size compact bar is scrolled toward
    /// view at most twice, then must appear in a fresh snapshot.
    ///
    /// Resolve layout and ID/title compatibility from one public snapshot.
    /// Startup is not evidence of a collapsed sidebar; only a positively
    /// observed toggle can initiate reveal work.
    ///
    /// - Parameters:
    ///   - tabIdentifier: The compact tab identifier (e.g. `tab.farm`).
    ///     The matching sidebar identifier is derived as `sidebar.farm`.
    ///   - timeout: Maximum time to wait for either surface.
    /// - Returns: The located `XCUIElement`. Failure is recorded here without
    ///   resolving another remote element or hierarchy after the deadline.
    func shellDestinationButton(
        tabIdentifier: String,
        sidebarIdentifier: String? = nil,
        timeout: TimeInterval = 5,
        file: StaticString = #filePath,
        line: UInt = #line
    ) -> XCUIElement {
        let budget = testBudget?.child(timeout: timeout) ?? UIWaitBudget(timeout: timeout)
        let sidebarIdentifier = sidebarIdentifier ?? tabIdentifier.replacingOccurrences(
            of: "tab.",
            with: "sidebar."
        )
        if let destination = lookupShellDestination(
            tabIdentifier: tabIdentifier, sidebarIdentifier: sidebarIdentifier,
            budget: budget, file: file, line: line
        ) {
            let scope = destination.surface == .tabBar
                ? self.app.buttons
                : self.app.descendants(matching: destination.node.type)
            let element = self.observedElement(
                destination.node, within: scope, allowingPromotionTo: destination.promotionIdentifier
            )
            // The snapshot admission rule already requires a visible, enabled button.
            // A second remote hit test can exhaust this shared deadline on iPad.
            if destination.titleFallback {
                self.recordTabIdentifierCompatibilityFallback(tabIdentifier)
            }
            return element
        }
        recordQueryFailure(
            "Missing \(tabIdentifier) or \(sidebarIdentifier); \(budget.shellDiagnostic)",
            file: file,
            line: line
        )
        return app.tabBars.buttons[tabIdentifier]
    }

    /// Snapshot of a shell destination that carries its stable identifier.
    /// Unlike `shellDestinationButton`, this never accepts the title fallback:
    /// SwiftUI can publish a compact tab by title before it attaches `tab.*`
    /// (#3033), so callers whose identity contract needs the stable ID keep
    /// observing within the same bounded shell loop until it is exposed.
    func identifiedShellDestination(
        tabIdentifier: String,
        sidebarIdentifier: String? = nil,
        timeout: TimeInterval = 5,
        file: StaticString = #filePath,
        line: UInt = #line
    ) -> ShellNode? {
        let budget = testBudget?.child(timeout: timeout) ?? UIWaitBudget(timeout: timeout)
        let sidebarIdentifier = sidebarIdentifier ?? tabIdentifier.replacingOccurrences(
            of: "tab.",
            with: "sidebar."
        )
        if let node = waitForObservedShell(budget: budget, file: file, line: line, resolve: {
            $0.identifiedDestination(tab: tabIdentifier, sidebar: sidebarIdentifier)?.node
        }) { return node }
        recordQueryFailure(
            "\(tabIdentifier) or \(sidebarIdentifier) never exposed its stable identifier; "
                + budget.shellDiagnostic,
            file: file,
            line: line
        )
        return nil
    }

    private func recordQueryFailure(
        _ message: String,
        file: StaticString = #filePath,
        line: UInt = #line
    ) {
        let attachment = XCTAttachment(string: message)
        attachment.name = "Bounded query diagnostic"
        attachment.lifetime = .keepAlways
        add(attachment)
        XCTFail(message, file: file, line: line)
    }

    private func recordTabIdentifierCompatibilityFallback(_ identifier: String) {
        let message = "SwiftUI did not expose \(identifier) on the tab-bar "
            + "accessibility tree; using its documented title as an OS compatibility fallback."
        XCTContext.runActivity(named: "Warning: \(message)") { _ in
            print("warning: \(message)")
        }
    }

    /// Checks whether a compact tab is rendered without treating a
    /// label-only SwiftUI accessibility node as a positive-navigation
    /// compatibility fallback.
    func compactTabExists(tabIdentifier: String) -> Bool {
        let tabBar = app.tabBars.firstMatch
        if app.buttons[tabIdentifier].exists { return true }
        guard tabBar.exists else { return false }

        let identifierMatch = tabBar.descendants(matching: .any)
            .matching(identifier: tabIdentifier)
            .firstMatch
        return identifierMatch.exists
            || tabBar.buttons[tabTitle(for: tabIdentifier)].exists
    }

    private func tabTitle(for identifier: String) -> String {
        switch identifier {
        case "tab.attention": "Attention"
        case "tab.farm": "Farm"
        case "tab.queue": "Queue"
        case "tab.filament": "Filament"
        case "tab.oversight": "Oversight"
        case "tab.overview": "Overview"
        case "tab.fleet": "Fleet"
        case "tab.jobs": "Jobs"
        case "tab.upkeep": "Upkeep"
        case "tab.reports": "Reports"
        case "tab.notifications": "Notifications"
        case "tab.settings": "Settings"
        case "tab.scan": "Scan"
        default: identifier
        }
    }

    func renderedShellRoots(timeout: TimeInterval = 8) -> [RenderedShellRoot] {
        let budget = UIWaitBudget(timeout: timeout)
        if let roots = waitForObservedShell(budget: budget, resolve: { observation in
            let roots = observation.roots
            return roots.isEmpty ? nil : roots
        }) { return roots }
        recordQueryFailure(
            "No rendered shell roots; \(budget.diagnostic); last snapshot: \(budget.lastShellObservation)"
        )
        return []
    }

    func selectRoot(_ root: RenderedShellRoot) {
        let button: XCUIElement
        switch root.surface {
        case .tabBar:
            button = root.identifier.isEmpty
                ? app.buttons[root.title]
                : app.buttons[root.identifier]
        case .sidebar:
            revealSidebarIfCollapsed()
            button = app.buttons[root.identifier]
        }
        XCTAssertTrue(button.waitForExistence(timeout: 5), "Missing rendered root \(root.title)")
        button.tap()
    }

    func requireCompactAdaptiveShell() throws {
        guard app.descendants(matching: .any)["navigation.tabBar"].waitForExistence(timeout: 8)
                || app.tabBars.firstMatch.waitForExistence(timeout: 8) else {
            throw XCTSkip("Two Modes is intentionally compact-width only")
        }
    }

    func assertCanonicalRootChrome(
        expectsModeControl: Bool,
        root: RenderedShellRoot,
        file: StaticString = #filePath,
        line: UInt = #line
    ) {
        let server = app.buttons["navigation.serverSwitcher"]
        let account = app.buttons["navigation.account"]
        XCTAssertTrue(
            server.waitForExistence(timeout: 5),
            "\(root.title) must show the leading server chip",
            file: file,
            line: line
        )
        XCTAssertTrue(
            account.waitForExistence(timeout: 5),
            "\(root.title) must show the trailing account button",
            file: file,
            line: line
        )
        XCTAssertLessThan(
            server.frame.midX,
            account.frame.midX,
            "\(root.title) must keep server leading and account trailing",
            file: file,
            line: line
        )

        let systemToolbarButtonLabels = Set([
            "Search",
            "Sidebar",
            "Toggle Sidebar",
            "Show Sidebar",
            "Hide Sidebar"
        ])
        let toolbarButtons = app.navigationBars.buttons.allElementsBoundByIndex.filter {
            $0.exists
                && !$0.frame.isEmpty
                && abs($0.frame.midY - account.frame.midY) < 12
                && $0.identifier != "navigation.account"
                && !systemToolbarButtonLabels.contains($0.label)
        }
        XCTAssertTrue(
            toolbarButtons.allSatisfy { $0.frame.midX < account.frame.midX },
            "\(root.title) must keep Account as the trailing-last toolbar action",
            file: file,
            line: line
        )

        let modeControls = app.segmentedControls
            .matching(identifier: "navigation.modeControl")
        let modeControl = modeControls.firstMatch
        if expectsModeControl {
            XCTAssertTrue(
                modeControl.waitForExistence(timeout: 5),
                "\(root.title) must show the Two Modes control",
                file: file,
                line: line
            )
            XCTAssertEqual(
                modeControls.count,
                1,
                "\(root.title) must render exactly one Floor/Oversight control",
                file: file,
                line: line
            )
            XCTAssertTrue(modeControl.buttons["Floor"].exists, file: file, line: line)
            XCTAssertTrue(modeControl.buttons["Oversight"].exists, file: file, line: line)
        } else {
            XCTAssertEqual(
                modeControls.count,
                0,
                "\(root.title) must not show a mode control in Simple",
                file: file,
                line: line
            )
        }
    }

    func assertEveryRenderedRootHasCanonicalChrome(
        expectsModeControl: Bool,
        file: StaticString = #filePath,
        line: UInt = #line
    ) {
        let roots = renderedShellRoots()
        XCTAssertFalse(
            roots.isEmpty,
            "The rendered shell definition must expose at least one root",
            file: file,
            line: line
        )
        guard !roots.isEmpty else { return }

        XCTAssertEqual(
            Set(roots.map(\.key)).count,
            roots.count,
            "The rendered shell definition must expose unique roots",
            file: file,
            line: line
        )

        for root in roots {
            selectRoot(root)
            assertCanonicalRootChrome(
                expectsModeControl: expectsModeControl,
                root: root,
                file: file,
                line: line
            )
        }
    }
}

extension PrintFarmerUITestCase {
    /// Scrolls a horizontally scrolling filter row, such as Filament's from
    /// large text (#3595), until `element` is wholly inside the visible row and
    /// hittable.
    ///
    /// Each step drags slowly by about the distance still needed and holds
    /// before lifting, so the row does not fling past a chip at the edge and
    /// bounce back to it on the next step.
    func revealInFilters(_ element: XCUIElement, in filters: XCUIElement) {
        let window = app.windows.firstMatch.frame
        func visibleRow() -> CGRect { filters.frame.intersection(window) }
        func shown() -> Bool {
            let frame = element.frame
            let row = visibleRow()
            return window.contains(frame) && frame.minX >= row.minX - 1 && frame.maxX <= row.maxX + 1
                && element.isHittable
        }
        for _ in 0..<6 where !shown() {
            let frame = element.frame
            let row = visibleRow()
            let towardEnd = frame.midX > row.midX
            let needed = towardEnd ? frame.maxX - row.maxX : row.minX - frame.minX
            let distance = min(max(needed + 16, 24), row.width * 0.45)
            let origin = app.coordinate(withNormalizedOffset: .zero)
            let start = origin.withOffset(CGVector(dx: row.midX, dy: row.midY))
            let end = start.withOffset(CGVector(dx: towardEnd ? -distance : distance, dy: 0))
            start.press(forDuration: 0.05, thenDragTo: end, withVelocity: .slow, thenHoldForDuration: 0.3)
        }
        XCTAssertTrue(
            shown(),
            "\(element.identifier) must be reachable in the filter row \(visibleRow()): \(element.frame)"
        )
    }
}
