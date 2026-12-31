import SwiftUI
import OSLog

extension EnvironmentValues {
    @Entry var shellTab: AppTab = .farm
    @Entry var compactSheetRouter: AppRouter? = nil
    @Entry var isShellTabSelected = true
}

private struct CompactPagePosition: PreferenceKey, Equatable {
    let width: CGFloat
    let alignedTab: AppTab?
    static let defaultValue = CompactPagePosition(width: 0, alignedTab: nil)

    static func reduce(value: inout Self, nextValue: () -> Self) {
        let next = nextValue()
        if next.alignedTab != nil || value.width == 0 { value = next }
    }
}

/// A swipe owns selection only until the next tap or explicit route,
/// including a route back to the same tab while the pager decelerates.
struct CompactTabPaging {
    private var alignedTab: AppTab?
    private var pageWidth: CGFloat?
    private var swipeRevision: Int?

    @MainActor
    mutating func align(_ tab: AppTab?, width: CGFloat, router: AppRouter) -> AppTab? {
        guard width > 0 else { return nil }
        defer {
            alignedTab = tab
            pageWidth = width
        }
        if width != pageWidth {
            swipeRevision = nil
            return tab == router.selectedTab ? nil : router.selectedTab
        }
        guard let tab else {
            swipeRevision = alignedTab == router.selectedTab ? router.tabSelectionRevision : nil
            return nil
        }
        defer { swipeRevision = nil }
        guard tab != router.selectedTab else { return nil }
        guard swipeRevision == router.tabSelectionRevision else { return router.selectedTab }
        router.selectedTab = tab
        return nil
    }
}

struct ContentView: View {
    private static let logger = Logger(subsystem: "com.printfarmer.ios", category: "SidebarCounts")
    static let sidebarRowMinimumHeight: CGFloat = 44

    @Environment(AppRouter.self) private var router
    @Environment(ServiceContainer.self) private var services
    @Environment(ServerRegistry.self) private var serverRegistry
    @Environment(\.horizontalSizeClass) private var sizeClass
    @Environment(\.displayScale) private var displayScale
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @Environment(\.scenePhase) private var scenePhase
    @State private var mountedTabs: Set<AppTab> = []
    @State private var paging = CompactTabPaging()
    @State private var showScan = false
    @State private var scanSessionActive = false
    @State private var externalScanRequestID: UUID?
    // Lets the router tell this shell's Scan sheet from a replaced shell's.
    @State private var scanSheetID = UUID()
    @State private var sidebarCounts: [AppTab: Int] = [:]

    // Replacing the navigation container would tear down the active sheet
    // or its submitting detail before the operator sees the outcome.
    private var useSidebar: Bool { router.shouldUseSidebar(for: sizeClass) }

    var body: some View {
        @Bindable var router = router

        Group {
            if useSidebar {
                NavigationSplitView(columnVisibility: $router.sidebarVisibility) {
                    List {
                        ForEach(AppTab.allCases, id: \.self) { tab in
                            Button {
                                router.selectedTab = tab
                            } label: {
                                if dynamicTypeSize.isAccessibilitySize {
                                    VStack(alignment: .leading, spacing: 4) {
                                        Text(tab.title)
                                            .font(.subheadline)
                                            .fixedSize(horizontal: true, vertical: false)
                                        sidebarCountBadge(for: tab)
                                    }
                                    .frame(maxWidth: .infinity, minHeight: Self.sidebarRowMinimumHeight, alignment: .leading)
                                    .foregroundStyle(Color.pfTextPrimary)
                                } else {
                                    HStack(spacing: 10) {
                                        Image(systemName: tab.systemImage)
                                            .font(.system(size: 18, weight: .semibold))
                                            .frame(width: 24)
                                        Text(tab.title)
                                            .font(.subheadline.weight(tab == .queue || router.selectedTab == tab ? .semibold : .regular))
                                            .fixedSize(horizontal: false, vertical: true)
                                            .frame(minHeight: Self.sidebarRowMinimumHeight, alignment: .leading)
                                        Spacer(minLength: 8)
                                        sidebarCountBadge(for: tab)
                                    }
                                    .foregroundStyle(Color.pfTextPrimary)
                                }
                            }
                            .listRowBackground(router.selectedTab == tab ? Color.pfAccent.opacity(0.15) : nil)
                            .accessibilityLabel(tab.title)
                            .accessibilityHint("Opens \(tab.title).")
                            .accessibilityAddTraits(router.selectedTab == tab ? [.isSelected] : [])
                            .accessibilityIdentifier(tab.sidebarAccessibilityIdentifier)
                        }
                    }
                    .listStyle(.sidebar)
                    .scrollContentBackground(.hidden)
                    .background(Color.pfBackground)
                    .navigationTitle("PrintFarmer")
                    .safeAreaInset(edge: .bottom, spacing: 0) {
                        Button {
                            switch router.selectedTab {
                            case .farm: router.printersPath.append(AppDestination.account)
                            case .queue: router.jobsPath.append(AppDestination.account)
                            case .filament: router.inventoryPath.append(AppDestination.account)
                            }
                        } label: {
                            HStack(spacing: 10) {
                                Image(systemName: "person.crop.circle.fill")
                                    .font(.system(size: dynamicTypeSize.isAccessibilitySize ? 18 : 20))
                                    .foregroundStyle(Color.pfTextSecondary)
                                Text("Settings")
                                    .font(.subheadline)
                                    .fixedSize(horizontal: false, vertical: true)
                                    .foregroundStyle(Color.pfTextPrimary)
                                if !dynamicTypeSize.isAccessibilitySize {
                                    Text("& servers")
                                        .font(.subheadline)
                                        .foregroundStyle(Color.pfTextSecondary)
                                }
                                Spacer()
                            }
                            .frame(minHeight: Self.sidebarRowMinimumHeight)
                            .padding(.horizontal, 16)
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("sidebar.settings")
                        .background(Color.pfBackground)
                    }
                } detail: {
                    tabContentView(for: router.selectedTab)
                        .environment(\.shellTab, router.selectedTab)
                        .safeAreaInset(edge: .bottom, alignment: .trailing) {
                            if router.isAtRoot(router.selectedTab) { scanFooter }
                        }
                        .toolbarBackground(Color.pfBackground, for: .tabBar)
                        .toolbarBackground(.visible, for: .tabBar)
                }
                .navigationSplitViewStyle(.balanced)
            } else {
                // A page-style TabView around the navigation stacks stops
                // forwarding live Dynamic Type changes to their destinations.
                VStack(spacing: 0) {
                    GeometryReader { viewport in
                        // Paging snaps to the full scroll viewport. Inset the
                        // stacks, not the page stride, around a landscape cutout.
                        compactPages(insets: viewport.safeAreaInsets)
                            .ignoresSafeArea(.container, edges: .horizontal)
                    }
                    if router.isAtRoot(router.selectedTab) {
                        compactShellDock
                    }
                }
                .onChange(of: router.selectedTab) {
                    UIApplication.shared.sendAction(
                        #selector(UIResponder.resignFirstResponder), to: nil, from: nil, for: nil
                    )
                }
            }
        }
        .onAppear { router.scanSheetHostAppeared(scanSheetID) }
        .task { presentPendingExternalScan() }
        .onChange(of: useSidebar) { _, regular in
            if regular { router.compactShellRemoved() }
        }
        .task(id: sidebarCountTaskKey) {
            guard useSidebar else { return }
            await loadSidebarCounts()
        }
        .onChange(of: router.pendingExternalScanRequestID) { presentPendingExternalScan() }
        .onChange(of: router.isScanFlowDismissing) { presentPendingExternalScan() }
        .onChange(of: services.capabilitiesService.resolved) { _, capabilities in
            router.reconcileCapabilities(capabilities)
        }
        .iPadFullScreenSheet(isPresented: $showScan, onDismiss: {
            scanSessionActive = false
            externalScanRequestID = nil
            router.completeScanFlowDismissal(capabilities: services.capabilitiesService.resolved)
            presentPendingExternalScan()
            // An immediate re-presentation keeps routes waiting for its dismissal.
            if !showScan { router.scanSheetDismissed(scanSheetID) }
        }) {
            ScanFlowView(externalScanRequestID: externalScanRequestID)
        }
    }

    private func compactPages(insets: EdgeInsets) -> some View {
        ScrollViewReader { proxy in
            ScrollView(.horizontal, showsIndicators: false) {
                HStack(spacing: 0) {
                    ForEach(AppTab.allCases, id: \.self) { tab in
                        GeometryReader { page in
                            let x = page.frame(in: .scrollView(axis: .horizontal)).minX
                            let selected = tab == router.selectedTab
                            let visible = selected || abs(x) < page.size.width
                            let aligned = page.size.width > 0 && abs(x * displayScale) <= 1
                            // Keep each visited stack and pending command, even on a cancelled swipe.
                            if visible || mountedTabs.contains(tab) {
                                tabContentView(for: tab)
                                    .padding(.leading, insets.leading)
                                    .padding(.trailing, insets.trailing)
                                    .environment(\.compactSheetRouter, router)
                                    .environment(\.shellTab, tab)
                                    .environment(\.isShellTabSelected, selected)
                                    .environment(\.scenePhase, !selected && scenePhase == .active ? .inactive : scenePhase)
                                    .opacity(visible ? 1 : 0)
                                    .accessibilityHidden(!selected)
                                    .allowsHitTesting(selected)
                                    .onAppear { mountedTabs.insert(tab) }
                                    .preference(key: CompactPagePosition.self, value: CompactPagePosition(
                                        width: page.size.width, alignedTab: aligned ? tab : nil
                                    ))
                            }
                        }
                        .containerRelativeFrame(.horizontal)
                        .id(tab)
                    }
                }
                .scrollTargetLayout()
            }
            .scrollTargetBehavior(.paging)
            .onChange(of: router.tabSelectionRevision, initial: true) {
                proxy.scrollTo(router.selectedTab, anchor: .center)
            }
            // scrollPosition can omit the ID when the destination mounts mid-swipe.
            .onPreferenceChange(CompactPagePosition.self) { position in
                if let target = paging.align(position.alignedTab, width: position.width, router: router) {
                    proxy.scrollTo(target, anchor: .center)
                }
            }
        }
    }

    private var scanButton: some View {
        Button {
            presentScan()
        } label: {
            Label("Scan", systemImage: "barcode.viewfinder")
                .font(.body.weight(.semibold))
                .fixedSize(horizontal: false, vertical: true)
                .padding(.horizontal, 14)
                .frame(minHeight: 44)
        }
        .buttonStyle(.plain)
        .foregroundStyle(.white)
        .background(Color.pfButtonPrimary, in: Capsule())
        .accessibilityLabel("Scan")
        .accessibilityHint("Opens barcode and NFC scanning for spools.")
        .accessibilityIdentifier("navigation.scan")
    }

    private var scanFooter: some View {
        HStack {
            Spacer()
            scanButton
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 8)
        .background(Color.pfBackground)
        .overlay(alignment: .top) {
            Rectangle()
                .fill(Color.pfBorder)
                .frame(height: 1)
        }
    }

    private var compactShellDock: some View {
        VStack(spacing: 0) {
            scanFooter

            compactShellTabs
            .padding(.horizontal, 8)
            .padding(.top, 4)
            .padding(.bottom, 2)
            .background(Color.pfBackground)
            .overlay(alignment: .top) {
                Rectangle()
                    .fill(Color.pfBorder)
                    .frame(height: 1)
            }
            .accessibilityElement(children: .contain)
            .accessibilityLabel("Tab bar")
            .accessibilityAddTraits(.isTabBar)
            .accessibilityIdentifier("navigation.tabBar")
        }
    }

    private var compactShellTabs: some View {
        // At accessibility sizes even one label overflows a third of the bar, so the bar
        // keeps three fixed icons and the Large Content Viewer names each on a long press.
        let showsIconsOnly = dynamicTypeSize.isAccessibilitySize
        return HStack(spacing: 0) {
            ForEach(AppTab.allCases, id: \.self) { tab in
                let isSelected = router.selectedTab == tab
                Button {
                    router.selectedTab = tab
                } label: {
                    VStack(spacing: 3) {
                        Image(systemName: tab.systemImage)
                            .font(.system(size: 18, weight: .semibold))
                            .frame(height: 21)
                            .padding(.horizontal, showsIconsOnly ? 16 : 0)
                            .padding(.vertical, showsIconsOnly ? 6 : 0)
                            .background {
                                if showsIconsOnly, isSelected {
                                    // Like the selected filter chip, selection doesn't rely on colour alone.
                                    Capsule().fill(Color.pfTabSelected.opacity(0.18))
                                    Capsule().strokeBorder(Color.pfTabSelected, lineWidth: 1.5)
                                }
                            }
                        if !showsIconsOnly {
                            Text(tab.title)
                                .font(.caption.weight(isSelected ? .semibold : .regular))
                                .multilineTextAlignment(.center)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }
                    .foregroundStyle(
                        isSelected
                            ? Color.pfTabSelected
                            : Color.pfTextSecondary
                    )
                    .frame(maxWidth: .infinity, minHeight: 50)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityShowsLargeContentViewer {
                    Label(tab.title, systemImage: tab.systemImage)
                }
                .badge(tab == .farm ? router.pendingReadyCount : 0)
                .accessibilityLabel(tab.title)
                .accessibilityAddTraits(isSelected ? .isSelected : [])
                .accessibilityIdentifier(tab.tabAccessibilityIdentifier)
            }
        }
    }

    private func presentPendingExternalScan() {
        guard !scanSessionActive || showScan else { return }
        let requestID = router.pendingExternalScanRequestID
        guard router.consumeExternalScanRequest() else { return }
        externalScanRequestID = requestID
        presentScan()
    }

    private func presentScan() {
        scanSessionActive = true
        showScan = true
        router.scanSheetPresented(scanSheetID)
    }

    private var sidebarCountTaskKey: String {
        let layout = useSidebar ? "regular" : "compact"
        return "\(layout):\(services.activeServerGeneration)"
    }

    @ViewBuilder
    private func sidebarCountBadge(for tab: AppTab) -> some View {
        if let count = sidebarCounts[tab] {
            Text("\(count)")
                .font(.caption.monospacedDigit())
                .foregroundStyle(Color.pfTextSecondary)
                .padding(.horizontal, 8)
                .padding(.vertical, 3)
                .background(Color.pfBackgroundTertiary, in: Capsule())
                .accessibilityLabel("\(tab.title) count \(count)")
                .accessibilityIdentifier("sidebar.count.\(tab.rawValue)")
        }
    }

    private func loadSidebarCounts() async {
        let generation = services.activeServerGeneration
        await services.awaitActiveServerSettled()
        guard !Task.isCancelled, services.isActiveGeneration(generation) else { return }
        sidebarCounts = [:]

        if let serverID = serverRegistry.activeServerID {
            await services.farmShapeService.refreshLatest(serverID: serverID)
            guard !Task.isCancelled, services.isActiveGeneration(generation) else { return }
            if let count = services.farmShapeService.latestShape?.printerCount {
                sidebarCounts[.farm] = count
            }
        }

        do {
            let stats = try await services.jobAnalyticsService.getStats()
            guard !Task.isCancelled, services.isActiveGeneration(generation) else { return }
            sidebarCounts[.queue] = stats.totalQueued + stats.totalPrinting + stats.totalPaused
        } catch {
            Self.logger.warning("Queue sidebar count is unavailable.")
        }

        do {
            let spoolCount = try await services.spoolService.listSpools(limit: 1).totalCount
            guard !Task.isCancelled, services.isActiveGeneration(generation) else { return }
            sidebarCounts[.filament] = spoolCount
        } catch {
            Self.logger.warning("Filament sidebar count is unavailable.")
        }
    }

    @ViewBuilder
    private func tabContentView(for tab: AppTab) -> some View {
        switch tab {
        case .farm: DashboardView()
        case .queue: JobListView()
        case .filament: SpoolInventoryView()
        }
    }
}
