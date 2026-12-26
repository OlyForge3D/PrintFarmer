import SwiftUI

// Bundles spool + filament so the sheet always receives both values atomically.
private struct NFCWriteTarget: Identifiable {
    let spool: SpoolmanSpool
    let filament: SpoolmanFilament?
    var id: Int { spool.id }
}

struct SpoolInventoryView: View {
    @Environment(ServiceContainer.self) private var services
    @Environment(AppRouter.self) private var router
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @Environment(\.horizontalSizeClass) private var horizontalSizeClass
    @Environment(\.verticalSizeClass) private var verticalSizeClass
    @State private var viewModel = SpoolInventoryViewModel()
    @State private var showAddSpool = false
    @State private var showBarcodeIntake = false
    @State private var nfcWriteTarget: NFCWriteTarget?
    @State private var activeTasks: [Task<Void, Never>] = []
    @State private var showMoreFilters = false

    var body: some View {
        @Bindable var router = router

        NavigationStack(path: $router.inventoryPath) {
            Group {
                if let error = viewModel.errorMessage, viewModel.spools.isEmpty {
                    ContentUnavailableView {
                        Label("Error", systemImage: "exclamationmark.triangle")
                    } description: {
                        Text(error)
                    } actions: {
                        Button("Retry") {
                            let task = Task { await reloadInventory() }
                            activeTasks.append(task)
                        }
                    }
                    .unavailableContentScrollHost()
                } else if viewModel.spools.isEmpty && !viewModel.isLoading {
                    ContentUnavailableView {
                        Label("No Spools", systemImage: "cylinder")
                    } description: {
                        Text("Add your filament spools to track inventory and assign them to printers.")
                    } actions: {
                        Button("Add Spool") {
                            showAddSpool = true
                        }
                        .buttonStyle(.borderedProminent)
                        .tint(Color.pfAccent)
                    }
                    .unavailableContentScrollHost()
                } else if viewModel.hasActiveSearch && viewModel.filteredSpools.isEmpty {
                    VStack(spacing: 0) {
                        inventoryFilters
                        ContentUnavailableView {
                            Label("No Matching Spools", systemImage: "line.3.horizontal.decrease.circle")
                        } description: {
                            Text(viewModel.activeFilterDescription)
                        } actions: {
                            Button("Reset") {
                                withAnimation {
                                    viewModel.clearFilters()
                                }
                            }
                            .buttonStyle(.borderedProminent)
                            .tint(Color.pfAccent)
                        }
                        .unavailableContentScrollHost()
                    }
                } else {
                    VStack(spacing: 0) {
                        inventoryFilters
                        spoolList
                    }
                }
            }
            .navigationTitle("Filament")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.inline)
            #endif
            .rootNavigationChrome(for: .filament)
            .refreshable {
                await reloadInventory()
            }
            .navigationDestination(for: AppDestination.self) { destination in
                destinationView(for: destination)
            }
            .overlay {
                if viewModel.isLoading && viewModel.spools.isEmpty {
                    ProgressView("Loading inventory…")
                }
                if viewModel.isScanning {
                    ProgressView("Scanning…")
                        .padding()
                        .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 12))
                }
            }
            .alert("Scan Error", isPresented: .constant(viewModel.scanError != nil)) {
                Button("OK") { viewModel.scanError = nil }
            } message: {
                if let error = viewModel.scanError {
                    Text(error)
                }
            }
            .tabFullScreenSheet(isPresented: $showAddSpool) {
                AddSpoolView()
                    .onDisappear {
                        let task = Task { await reloadInventory() }
                        activeTasks.append(task)
                    }
            }
            .tabFullScreenSheet(isPresented: $showBarcodeIntake) {
                BarcodeIntakeView()
                    .onDisappear {
                        let task = Task { await reloadInventory() }
                        activeTasks.append(task)
                    }
            }
            .tabFullScreenSheet(isPresented: $viewModel.showScannedDataSheet) {
                if let data = viewModel.scannedSpoolData {
                    AddSpoolView(scannedData: data)
                        .onDisappear {
                            let task = Task { await reloadInventory() }
                            activeTasks.append(task)
                        }
                }
            }
            .tabSheet(item: $viewModel.pendingNFCTagLink) { tag in
                NFCTagLinkView(
                        uid: tag.uid,
                        scannedData: viewModel.nfcTagLinkData,
                        spoolService: services.spoolService
                ) { spool in
                        viewModel.completeNFCTagLink(to: spool)
                }
            }
            .tabSheet(item: $nfcWriteTarget, fullScreenOnPad: true) { target in
                NFCWriteView(spool: target.spool, filament: target.filament) {
                    await viewModel.writeNFCTag(for: target.spool)
                }
            }
            .task(id: inventoryLoadEpoch) {
                guard inventoryLoadEpoch != nil else { return }
                viewModel.configure(spoolService: services.spoolService)
                viewModel.configure(printerService: services.printerService)
                #if canImport(UIKit)
                if let nfc = services.nfcService {
                    viewModel.configureNFC(scanner: nfc)
                }
                #endif
                await reloadInventory()
            }
            .onAppear { viewModel.isViewActive = true }
            .onDisappear {
                viewModel.isViewActive = false
                viewModel.invalidateHighlightOwnership()
                activeTasks.forEach { $0.cancel() }
            }
        }
    }

    // A failed lookup can present an alert only after the scan sheet is gone.
    private var inventoryLoadEpoch: Int? {
        router.selectedTab == .filament && !router.isScanSheetCovering && !router.hasDeferredRoute
            ? router.navigationEpoch : nil
    }

    private func reloadInventory() async {
        await Self.reloadInventory(viewModel: viewModel, router: router)
    }

    static func reloadInventory(viewModel: SpoolInventoryViewModel, router: AppRouter) async {
        viewModel.inventoryRouter = router
        let epoch = router.navigationEpoch
        func isCurrent() -> Bool {
            !Task.isCancelled && router.selectedTab == .filament && !router.hasDeferredRoute && !router.isScanSheetCovering
                && router.navigationEpoch == epoch
        }
        guard isCurrent() else { return }
        await viewModel.loadSpools(revealing: router.pendingSpoolHighlightId, isCurrent: isCurrent)
        guard isCurrent(), !viewModel.isLoading else { return }
        if viewModel.errorMessage == nil { router.pendingSpoolHighlightId = nil }
        await viewModel.presentPendingScan()
    }

    private var inventoryFilters: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 8) {
                inventoryFilterButtons
            }
            .padding(.horizontal)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.vertical, 8)
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("inventory.filters")
    }

    @ViewBuilder
    private var inventoryFilterButtons: some View {
        inventoryFilter(
            title: "All \(viewModel.count(for: nil))",
            identifier: "inventory.filter.all",
            selected: viewModel.selectedStatus == nil
                && viewModel.selectedMaterial == nil
                && !viewModel.showOnlyMissingNFC
        ) {
            withAnimation { viewModel.clearFilters() }
        }
        inventoryFilter(
            title: "Loaded \(viewModel.count(for: .inUse))",
            identifier: "inventory.filter.loaded",
            selected: viewModel.selectedStatus == .inUse
        ) {
            withAnimation {
                viewModel.selectedStatus = viewModel.selectedStatus == .inUse ? nil : .inUse
            }
        }
        inventoryFilter(
            title: "Low \(viewModel.count(for: .low))",
            identifier: "inventory.filter.low",
            selected: viewModel.selectedStatus == .low
        ) {
            withAnimation {
                viewModel.selectedStatus = viewModel.selectedStatus == .low ? nil : .low
            }
        }

        ForEach(primaryInventoryMaterials, id: \.self) { material in
            materialFilter(material)
        }

        moreFilter
    }

    /// More holds the materials without a chip, then No NFC. A native menu
    /// cannot show that rows lie below its fold, and at accessibility sizes its
    /// tall rows hide whole choices there (#4257), so at those sizes More opens
    /// a scrolling list instead.
    private var moreFilter: some View {
        Group {
            if dynamicTypeSize.isAccessibilitySize {
                Button { showMoreFilters = true } label: { moreFilterLabel }
                    .buttonStyle(.plain)
            } else {
                moreFilterMenu
            }
        }
        .accessibilityLabel(
            viewModel.showOnlyMissingNFC
                ? "More spool filters, including no NFC"
                : "More spool filters"
        )
        .accessibilityValue(
            viewModel.selectedMaterial.map(additionalInventoryMaterials.contains) == true
                ? "A material filter is active"
                : viewModel.showOnlyMissingNFC ? "No NFC filter is active" : ""
        )
        .accessibilityIdentifier("inventory.filter.more")
        // Outside the size switch, so an open list stays bound to `showMoreFilters`
        // when the text size changes.
        .popover(isPresented: $showMoreFilters) {
            InventoryMoreFiltersList(
                materials: additionalInventoryMaterials,
                viewModel: viewModel,
                isPresented: $showMoreFilters
            )
        }
    }

    private var moreFilterMenu: some View {
        Menu {
            // Unsectioned: iOS 27.2 drops the identifiers of buttons inside any
            // menu Section, titled or not (#4165, #4337), so each material stays
            // a directly addressable choice, in order, ahead of No NFC. An
            // untitled divider still sets the independent No NFC filter apart.
            ForEach(additionalInventoryMaterials, id: \.self) { material in
                materialMenuFilter(material)
            }

            if !additionalInventoryMaterials.isEmpty {
                Divider()
            }

            Button {
                withAnimation { viewModel.showOnlyMissingNFC.toggle() }
            } label: {
                Label(
                    InventoryMenuChoice.title(
                        "No NFC",
                        isSelected: viewModel.showOnlyMissingNFC,
                        accessibilityTextSize: dynamicTypeSize.isAccessibilitySize
                    ),
                    systemImage: viewModel.showOnlyMissingNFC ? "checkmark" : "wave.3.right.circle"
                )
            }
            .accessibilityIdentifier("inventory.filter.no-nfc")
        } label: {
            moreFilterLabel
        }
    }

    private var moreFilterLabel: some View {
        let activeCount = (viewModel.selectedMaterial.map(additionalInventoryMaterials.contains) == true ? 1 : 0)
            + (viewModel.showOnlyMissingNFC ? 1 : 0)
        return Text(activeCount == 0 ? "More" : "More \(activeCount)")
            .font(.body.weight(.medium))
            .fixedSize(horizontal: true, vertical: false)
            .foregroundStyle(activeCount > 0 ? .white : Color.pfTextPrimary)
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
            .frame(minWidth: 44, minHeight: 44)
            .background(
                activeCount > 0 ? Color.pfButtonPrimary : Color.pfBackgroundTertiary,
                in: Capsule()
            )
    }

    /// The row keeps a chip for PLA, then PETG, then other materials.
    private var primaryInventoryMaterials: [String] {
        let preferred = ["PLA", "PETG"].compactMap { material in
            viewModel.availableMaterials.first {
                $0.localizedCaseInsensitiveCompare(material) == .orderedSame
            }
        }
        let visibleCount = InventoryFilterRow.materialChipCount(
            horizontalSizeClass: horizontalSizeClass,
            verticalSizeClass: verticalSizeClass,
            dynamicTypeSize: dynamicTypeSize
        )
        return Array((preferred + viewModel.availableMaterials.filter { material in
            !preferred.contains { $0.localizedCaseInsensitiveCompare(material) == .orderedSame }
        }).prefix(visibleCount))
    }

    private var additionalInventoryMaterials: [String] {
        viewModel.availableMaterials.filter { material in
            !primaryInventoryMaterials.contains {
                $0.localizedCaseInsensitiveCompare(material) == .orderedSame
            }
        }
    }

    private func materialFilter(_ material: String) -> some View {
        inventoryFilter(
            title: material,
            identifier: "inventory.filter.material.\(material)",
            selected: viewModel.selectedMaterial == material
        ) {
            withAnimation {
                viewModel.selectedMaterial = viewModel.selectedMaterial == material ? nil : material
            }
        }
    }

    private func materialMenuFilter(_ material: String) -> some View {
        Button {
            withAnimation {
                viewModel.selectedMaterial = viewModel.selectedMaterial == material ? nil : material
            }
        } label: {
            if viewModel.selectedMaterial == material {
                Label(
                    InventoryMenuChoice.title(
                        material,
                        isSelected: true,
                        accessibilityTextSize: dynamicTypeSize.isAccessibilitySize
                    ),
                    systemImage: "checkmark"
                )
            } else {
                Text(material)
            }
        }
        .accessibilityIdentifier("inventory.filter.material.\(material)")
    }

    private func inventoryFilter(
        title: String,
        identifier: String,
        selected: Bool,
        action: @escaping () -> Void
    ) -> some View {
        Button(action: action) {
            Text(title)
                .font(.body.weight(.medium))
                .fixedSize(horizontal: true, vertical: false)
                .foregroundStyle(selected ? .white : Color.pfTextPrimary)
                .padding(.horizontal, 10)
                .padding(.vertical, 6)
                .frame(minHeight: 44)
                .background(
                    selected ? Color.pfButtonPrimary : Color.pfBackgroundTertiary,
                    in: Capsule()
                )
        }
        .accessibilityValue(selected ? "Selected" : "Not selected")
        .accessibilityAddTraits(selected ? .isSelected : [])
        .accessibilityIdentifier(identifier)
    }

    private var spoolList: some View {
        ScrollViewReader { proxy in
            VStack(spacing: 0) {
                HStack(spacing: 8) {
                    Button {
                        showAddSpool = true
                    } label: {
                        Label("Add spool", systemImage: "plus")
                            .font(.body.weight(.semibold))
                            .fixedSize(horizontal: false, vertical: true)
                            .padding(.vertical, 8)
                            .frame(maxWidth: .infinity, minHeight: 48)
                            .foregroundStyle(Color.pfTextPrimary)
                            .background(Color.pfCard, in: RoundedRectangle(cornerRadius: 12))
                            .overlay {
                                RoundedRectangle(cornerRadius: 12)
                                    .strokeBorder(
                                        Color.pfAccent,
                                        style: StrokeStyle(lineWidth: 1.5, dash: [6, 4])
                                    )
                            }
                    }
                    .buttonStyle(.plain)
                    .accessibilityHint("Opens the form to register a filament spool.")
                    .accessibilityIdentifier("inventory.addSpool")

                    inventoryActions
                }
                .padding(.horizontal)
                .padding(.top, 8)
                .padding(.bottom, horizontalSizeClass == .compact && dynamicTypeSize <= .large ? 7 : 8)

                List {
                    ForEach(viewModel.filteredSpools) { spool in
                        spoolRow(spool)
                    }
                    .onDelete { indexSet in
                        let spoolsToDelete = indexSet.map { viewModel.filteredSpools[$0] }
                        for spool in spoolsToDelete {
                            let task = Task { await viewModel.deleteSpool(spool) }
                            activeTasks.append(task)
                        }
                    }

                }
                .listStyle(.plain)
                .scrollContentBackground(.hidden)
                .accessibilityIdentifier("inventory.spoolList")
            }
            .onChange(of: viewModel.highlightGeneration, initial: true) {
                // Scroll animation only. Highlight expiry is owned synchronously
                // by the view model inside `setHighlight`, so no expiry task is
                // spawned here — this avoids the assignment-to-authority gap
                // that previously let a stale timer clear a newer highlight.
                if let newId = viewModel.highlightedSpoolId {
                    withAnimation {
                        proxy.scrollTo(newId, anchor: .center)
                    }
                }
            }

        }
    }

    private func spoolRow(_ spool: SpoolmanSpool) -> some View {
        SpoolInventoryRowView(
            spool: spool,
            assignedPrinterName: viewModel.assignedPrinterName(for: spool.id),
            assignmentsLoaded: viewModel.printerAssignmentsLoaded
        )
        .listRowBackground(spoolRowBackground(for: spool))
        .listRowSeparator(.hidden)
        .listRowInsets(EdgeInsets(top: 4, leading: 16, bottom: 4, trailing: 16))
        .id(spool.id)
        .contextMenu {
            spoolContextMenu(for: spool)
        }
    }

    @ViewBuilder
    private func spoolRowBackground(for spool: SpoolmanSpool) -> some View {
        if viewModel.highlightedSpoolId == spool.id {
            Color.pfAccent.opacity(0.15)
        } else {
            RoundedRectangle(cornerRadius: 12).fill(Color.pfCard)
        }
    }

    @ViewBuilder
    private func spoolContextMenu(for spool: SpoolmanSpool) -> some View {
        if spool.hasNfcTag != true {
            Button {
                let task = Task {
                    let filament = await viewModel.matchingFilamentForTagPreview(for: spool)
                    nfcWriteTarget = NFCWriteTarget(spool: spool, filament: filament)
                }
                activeTasks.append(task)
            } label: {
                Label("Write NFC Tag", systemImage: "wave.3.right")
            }
        }
    }

    private var inventoryActions: some View {
        Menu {
            Button {
                viewModel.handleNFCScan()
            } label: {
                Label("Scan NFC tag", systemImage: "wave.3.right")
            }
            .accessibilityIdentifier("inventory.scan.nfc")

            Button {
                showBarcodeIntake = true
            } label: {
                Label("Log new spools", systemImage: "cylinder")
            }
            .accessibilityIdentifier("inventory.scan.barcodeIntake")
        } label: {
            Image(systemName: "ellipsis")
                .frame(width: 44, height: 44)
                .background(Color.pfCard, in: Circle())
                .overlay(Circle().strokeBorder(Color.pfBorder, lineWidth: 1))
                .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel("More inventory actions")
        .accessibilityHint("Opens NFC intake and barcode intake.")
        .accessibilityIdentifier("inventory.actions")
    }
}

/// Titles for the Filament More menu's choices. iOS 27.2 drops menu item
/// images at accessibility text sizes (#4199), so the checkmark alone cannot
/// mark the active choice there; the title carries the state in text, which
/// VoiceOver also reads.
enum InventoryMenuChoice {
    static func title(_ name: String, isSelected: Bool, accessibilityTextSize: Bool) -> String {
        isSelected && accessibilityTextSize ? "Selected: \(name)" : name
    }
}

/// How many material chips the Filament filter row shows before More. A
/// compact-width, regular-height row (an iPhone held upright, or a narrow iPad
/// window) keeps one, so More fits beside it at the default text size (#4418),
/// as does any compact-width row from XXXL up. Regular width and iPhone
/// landscape keep two, as does an unknown width class.
enum InventoryFilterRow {
    static func materialChipCount(
        horizontalSizeClass: UserInterfaceSizeClass?,
        verticalSizeClass: UserInterfaceSizeClass?,
        dynamicTypeSize: DynamicTypeSize
    ) -> Int {
        guard horizontalSizeClass == .compact else { return 2 }
        return verticalSizeClass == .regular || dynamicTypeSize >= .xxxLarge ? 1 : 2
    }
}
