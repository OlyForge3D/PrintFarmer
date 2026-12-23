import SwiftUI

struct BarcodeIntakeView: View {
    @Environment(ServiceContainer.self) private var services
    @Environment(\.dismiss) private var dismiss
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @ScaledMetric(relativeTo: .largeTitle) private var barcodeIconSize = 48
    @State private var viewModel = BarcodeIntakeViewModel()

    /// A code handed off by the shared scanner — a valid GTIN (known or not)
    /// or a non-GTIN code such as an Amazon FNSKU that can be remembered. When set, this view
    /// auto-processes it once on appearance: known barcodes import a spool,
    /// and unknown ones present the mapping flow so the operator chooses (or
    /// creates) the filament before the barcode is saved and a spool imported.
    /// This reuses the intake flow rather than duplicating it in `ScanViewModel`.
    var initialBarcode: String?

    init(initialBarcode: String? = nil) {
        self.initialBarcode = initialBarcode
    }

    var body: some View {
        NavigationStack {
            List {
                Section {
                    VStack(spacing: 16) {
                        Image(systemName: "barcode.viewfinder")
                            .font(.system(size: barcodeIconSize))
                            .foregroundStyle(Color.pfAccent)

                        Text("Scan spool barcodes")
                            .font(.headline)
                            .foregroundStyle(Color.pfTextPrimary)
                            .fixedSize(horizontal: false, vertical: true)

                        Text("Known barcodes import instantly. For a new code, choose or create its filament once; later scans of the same code add another spool of it.")
                            .foregroundStyle(Color.pfTextPrimary)
                            .multilineTextAlignment(.center)
                            .fixedSize(horizontal: false, vertical: true)

                        Button {
                            viewModel.scanNext()
                        } label: {
                            HStack(spacing: 8) {
                                Image(systemName: "barcode.viewfinder")
                                    .accessibilityHidden(true)
                                Text(viewModel.importedThisSession.isEmpty ? "Start Scanning" : "Scan Next")
                                    .multilineTextAlignment(.center)
                                    .fixedSize(horizontal: false, vertical: true)
                            }
                            .fontWeight(.semibold)
                            .frame(maxWidth: .infinity, minHeight: 44)
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.borderedProminent)
                        .tint(Color.pfButtonPrimary)
                        .foregroundStyle(Color.pfButtonPrimaryText)
                        .disabled(viewModel.isScanning || viewModel.isBusy)
                        .accessibilityLabel("Scan next barcode")
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 12)
                }

                if let barcode = viewModel.lastScannedBarcode {
                    Section("Last Scan") {
                        LabeledContent("Scanned Barcode") {
                            Text(barcode)
                                .font(.body.monospaced())
                        }
                        if let gtin = viewModel.lastResolvedBarcode, !gtin.isEmpty {
                            LabeledContent("GTIN") {
                                Text(gtin)
                                    .font(.body.monospaced())
                            }
                        }
                        if let sku = viewModel.lastResolvedVendorSKU, !sku.isEmpty {
                            LabeledContent("Vendor SKU", value: sku)
                        }
                    }
                }

                if let match = viewModel.pendingAliasMatch {
                    Section("Remembered Code") {
                        LabeledContent("Code") {
                            Text(match.code)
                                .font(.body.monospaced())
                        }
                        LabeledContent("Filament", value: match.filament.name ?? match.filament.material ?? "Filament #\(match.filament.id)")
                        Button {
                            Task { await viewModel.confirmAliasMatch() }
                        } label: {
                            Label("Add Spool", systemImage: "plus.circle.fill")
                                .frame(maxWidth: .infinity)
                        }
                        .buttonStyle(.borderedProminent)
                        .tint(Color.pfButtonPrimary)
                        .foregroundStyle(Color.pfButtonPrimaryText)
                        .disabled(viewModel.isBusy)
                        .accessibilityIdentifier("barcodeIntake.aliasAddSpool")
                        .accessibilityLabel("Add another spool of \(match.filament.name ?? "this filament")")
                        Button("Not Now", role: .cancel) { viewModel.cancelAliasMatch() }
                            .disabled(viewModel.isBusy)
                            .accessibilityIdentifier("barcodeIntake.aliasCancel")
                    }
                }

                Section {
                    if viewModel.importedThisSession.isEmpty {
                        VStack(spacing: 8) {
                            Group {
                                if dynamicTypeSize.isAccessibilitySize {
                                    Image(systemName: "tray")
                                        .accessibilityHidden(true)
                                    Text("No Imports Yet")
                                        .font(.headline)
                                        .fixedSize(horizontal: false, vertical: true)
                                } else {
                                    Label("No Imports Yet", systemImage: "tray")
                                        .font(.headline)
                                }
                            }
                            .foregroundStyle(Color.pfTextPrimary)
                            DynamicTypeText(
                                text: "Scanned spools will appear here and can be edited later from inventory.",
                                textColor: UIColor(Color.pfTextPrimary),
                                alignment: .center
                            )
                        }
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 12)
                    } else {
                        ForEach(viewModel.importedThisSession) { spool in
                            SpoolInventoryRowView(spool: spool)
                        }
                    }
                } header: {
                    DynamicTypeText(
                        text: "Imported This Session (\(viewModel.importedCount))",
                        weight: .semibold,
                        textColor: UIColor(Color.pfTextPrimary)
                    )
                        .accessibilityAddTraits(.isHeader)
                }
            }
            .accessibilityIdentifier("barcodeIntake.list")
            .navigationTitle("Barcode Intake")
            #if os(iOS)
            .accessibilitySizedTitleDisplayMode()
            #endif
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button { dismiss() } label: {
                        Text("Done")
                            .font(.body)
                    }
                        .tint(Color.pfTextPrimary)
                        .accessibilityLabel("Done with barcode intake")
                }
            }
            .overlay {
                if viewModel.isScanning || viewModel.isBusy {
                    ProgressView(viewModel.isScanning ? "Scanning…" : "Importing…")
                        .padding()
                        .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 12))
                }
            }
            .alert("Barcode Intake Error", isPresented: .constant(viewModel.errorMessage != nil && viewModel.pendingUnknownBarcode == nil)) {
                if viewModel.retryAction != nil {
                    Button("Retry") { Task { await viewModel.retry() } }
                    Button("Cancel", role: .cancel) { viewModel.clearError() }
                } else {
                    Button("OK") { viewModel.clearError() }
                }
            } message: {
                if let error = viewModel.errorMessage {
                    Text(error)
                }
            }
            .sheet(isPresented: Binding(
                get: { viewModel.pendingUnknownBarcode != nil },
                set: { if !$0 { viewModel.skipUnknownBarcode() } }
            )) {
                if let barcode = viewModel.pendingUnknownBarcode {
                    UnknownBarcodeView(
                        barcode: barcode,
                        remembersCode: viewModel.pendingCodeIsAlias,
                        spoolService: services.spoolService,
                        onSelectFilament: { filament in
                            let succeeded = await viewModel.importUnknownBarcode(with: filament)
                            guard !succeeded else { return nil }
                            return SelectionFailure(
                                message: viewModel.errorMessage ?? "Import failed. Please try again.",
                                canRetry: !viewModel.spoolOutcomeUncertain
                            )
                        }
                    )
                    .interactiveDismissDisabled(viewModel.isBusy)
                }
            }
            .task {
                viewModel.configure(
                    barcodeService: services.barcodeIntakeService,
                    scanner: services.barcodeScannerService
                )
                if let initialBarcode {
                    await viewModel.handleScannedBarcode(initialBarcode)
                }
            }
            .onAppear { viewModel.isViewActive = true }
            .onDisappear { viewModel.isViewActive = false }
        }
    }
}

private struct SelectionFailure {
    let message: String
    /// False when the spool may already exist, so retrying could duplicate it.
    let canRetry: Bool
}

private struct UnknownBarcodeView: View {
    let barcode: String
    /// True for a non-GTIN code (e.g. an FNSKU) that is remembered in
    /// PrintFarmer rather than written to the filament's GTIN.
    let remembersCode: Bool
    let spoolService: any SpoolServiceProtocol
    let onSelectFilament: @MainActor (SpoolmanFilament) async -> SelectionFailure?

    @Environment(\.dismiss) private var dismiss
    @State private var selection = FilamentCatalogSelection()
    @State private var materials: [SpoolmanMaterial] = []
    @State private var vendors: [SpoolmanVendor] = []
    @State private var isLoading = false
    @State private var filamentsLoaded = false
    @State private var isSaving = false
    @State private var loadErrorMessage: String?
    @State private var errorMessage: String?
    /// The existing filament whose remember/import failed; offered for Retry.
    @State private var failedSelection: SpoolmanFilament?
    /// Set when the spool may already have been added; selection and Retry
    /// are disabled so a second tap can't create a duplicate.
    @State private var outcomeUncertain = false
    @State private var showCreateForm = false
    /// A filament already created in this sheet; reused on retry so a failed
    /// remember/import never creates a duplicate filament.
    @State private var createdFilament: SpoolmanFilament?
    @State private var filamentName = ""
    @State private var selectedMaterial = ""
    @State private var selectedVendorId: Int?
    @State private var colorHex = "#10b981"
    @State private var totalWeightG: Double = 1000
    @State private var spoolWeightG: Double = 200
    @State private var densityGPerCm3: Double = SpoolmanFilamentRequest.defaultDensityGramsPerCubicCentimeter
    @State private var diameterMm: Double = SpoolmanFilamentRequest.defaultDiameterMillimeters

    private let selectionTint = Color.adaptive(light: "#047857", dark: "#6ee7b7")

    private var totalWeightMessage: String? { FilamentEntryRules.totalWeightMessage(for: totalWeightG) }

    private var spoolWeightMessage: String? { FilamentEntryRules.spoolWeightMessage(for: spoolWeightG) }

    private var densityMessage: String? { FilamentEntryRules.densityMessage(for: densityGPerCm3) }

    private var diameterMessage: String? { FilamentEntryRules.diameterMessage(for: diameterMm) }

    private var canCreateFilament: Bool {
        !filamentName.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
            && !selectedMaterial.isEmpty
            && densityMessage == nil
            && diameterMessage == nil
            && totalWeightMessage == nil
            && spoolWeightMessage == nil
    }

    /// Entries are fixed while saving and once the filament exists: a retry reuses that
    /// filament, so later edits would be ignored or could block the retry.
    private var isNewFilamentLocked: Bool { isSaving || createdFilament != nil }

    /// Locked for a retry rather than only while saving; shown with a lock and explained.
    private var isCreatedFilamentLocked: Bool { createdFilament != nil }

    var body: some View {
        NavigationStack {
            List {
                Section {
                    VStack(alignment: .leading, spacing: 8) {
                        Text(remembersCode ? "New code" : "Unknown barcode")
                            .font(.headline)
                        Text(barcode)
                            .font(.body.monospaced())
                            .foregroundStyle(Color.pfTextSecondary)
                            .accessibilityIdentifier("mapBarcode.code")
                        Text(remembersCode
                             ? "Choose an existing filament or create a new one. PrintFarmer remembers this code for that filament and adds a spool; later scans add another spool of it."
                             : "Choose an existing filament or create a new filament to remember this barcode, then import the spool.")
                            .font(.caption)
                            .foregroundStyle(Color.pfTextSecondary)
                    }
                }

                if let loadErrorMessage, !outcomeUncertain {
                    Section {
                        Text(loadErrorMessage)
                            .font(.caption)
                            .foregroundStyle(Color.pfError)
                            .accessibilityIdentifier("mapBarcode.loadError")
                        Button("Retry loading filaments") {
                            guard !isLoading && !isSaving else { return }
                            isLoading = true
                            Task { await loadReferenceData() }
                        }
                        .tint(selectionTint)
                        .disabled(isLoading || isSaving)
                        .accessibilityIdentifier("mapBarcode.retryLoad")
                    }
                }

                if let errorMessage {
                    Section {
                        Text(errorMessage)
                            .font(.caption)
                            .foregroundStyle(Color.pfError)
                            .accessibilityIdentifier("mapBarcode.error")
                        if outcomeUncertain {
                            Button("Done") { dismiss() }
                                .tint(selectionTint)
                                .accessibilityIdentifier("mapBarcode.uncertainDone")
                        } else if let failedSelection, !showCreateForm {
                            Button {
                                selectFilament(failedSelection)
                            } label: {
                                Label("Retry", systemImage: "arrow.clockwise")
                            }
                            .disabled(isSaving)
                            .accessibilityLabel("Retry adding spool")
                            .accessibilityIdentifier("mapBarcode.retry")
                        }
                    }
                }

                if outcomeUncertain {
                    EmptyView()
                } else if isLoading {
                    Section { ProgressView("Loading filaments…") }
                } else if showCreateForm {
                    createFilamentSection
                } else {
                    Section {
                        Button {
                            showCreateForm = true
                        } label: {
                            Label("Create New Filament", systemImage: "plus.circle")
                        }
                        .accessibilityLabel("Create new filament for barcode")
                        .accessibilityIdentifier("mapBarcode.showCreate")
                    }

                    Section("Choose Existing Filament") {
                        if !filamentsLoaded {
                            Text("Filaments could not be loaded. Retry to choose an existing filament.")
                                .foregroundStyle(Color.pfTextSecondary)
                        } else if selection.materials.isEmpty {
                            ContentUnavailableView("No Filaments", systemImage: "tray")
                        } else {
                            Picker("Material", selection: $selection.material) {
                                Text("Select…").tag(Optional<FilamentCatalogSelection.Option>.none)
                                ForEach(selection.materials, id: \.self) { material in
                                    Text(material.label).tag(Optional(material))
                                }
                            }
                            .tint(selectionTint)
                            .accessibilityIdentifier("mapBarcode.selectMaterial")
                            Picker("Vendor", selection: $selection.vendor) {
                                Text("Select…").tag(Optional<FilamentCatalogSelection.Option>.none)
                                ForEach(selection.vendors, id: \.self) { vendor in
                                    Text(vendor.label).tag(Optional(vendor))
                                }
                            }
                            .tint(selectionTint)
                            .disabled(selection.material == nil)
                            .accessibilityIdentifier("mapBarcode.selectVendor")
                            Picker("Filament name", selection: $selection.filamentId) {
                                Text("Select…").tag(Optional<Int>.none)
                                ForEach(selection.matchingFilaments) { filament in
                                    Text("\(filament.name ?? "Not specified") (#\(filament.id))")
                                        .tag(Optional(filament.id))
                                }
                            }
                            .tint(selectionTint)
                            .disabled(selection.vendor == nil)
                            .accessibilityIdentifier("mapBarcode.selectFilament")
                            if let filament = selection.selectedFilament {
                                Button {
                                    selectFilament(filament)
                                } label: {
                                    Label("Add Spool", systemImage: "plus.circle")
                                }
                                .tint(selectionTint)
                                .disabled(isSaving)
                                .accessibilityLabel("\(remembersCode ? "Add spool of" : "Import spool of") \(filament.name ?? "filament #\(filament.id)")")
                                .accessibilityIdentifier("mapBarcode.addSpool")
                                filamentRow(filament)
                            }
                        }
                    }
                    .disabled(isSaving)
                }
            }
            .accessibilityIdentifier("mapBarcode.list")
            .revealsMeasurementCorrections()
            .navigationTitle(remembersCode ? "Remember Code" : "Map Barcode")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.inline)
            #endif
            .onChange(of: selection.material) { _, _ in clearFailedSelection() }
            .onChange(of: selection.vendor) { _, _ in clearFailedSelection() }
            .onChange(of: selection.filamentId) { _, _ in clearFailedSelection() }
            .opaqueDismissToolbarItem("Skip", isEnabled: !isSaving) { dismiss() }
            .task {
                guard !isLoading else { return }
                isLoading = true
                await loadReferenceData()
            }
        }
    }

    private var createFilamentSection: some View {
        Section("New Filament") {
            if isCreatedFilamentLocked {
                Label("Filament created. These entries are locked so Retry adds a spool of it.",
                      systemImage: "lock.fill")
                    .font(.footnote)
                    .foregroundStyle(Color.pfTextSecondary)
                    .accessibilityIdentifier("mapBarcode.lockedNotice")
            }
            if materials.isEmpty {
                TextField("Material (e.g. PLA, PETG)", text: $selectedMaterial)
                    .disabled(isNewFilamentLocked)
                    .accessibilityIdentifier("mapBarcode.material")
            } else {
                Picker("Material", selection: $selectedMaterial) {
                    Text("Select…").tag("")
                    ForEach(materials.sorted {
                        $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending
                    }, id: \.name) { material in
                        Text(material.name).tag(material.name)
                    }
                }
                .onChange(of: selectedMaterial) { _, newMaterial in
                    applyMaterialDensity(for: newMaterial)
                }
                .disabled(isNewFilamentLocked)
                .accessibilityIdentifier("mapBarcode.material")
            }

            if vendors.isEmpty {
                Text("No vendors available")
                    .foregroundStyle(Color.pfTextSecondary)
            } else {
                Picker("Vendor", selection: $selectedVendorId) {
                    Text("None").tag(Optional<Int>.none)
                    ForEach(vendors.sorted {
                        $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending
                    }) { vendor in
                        Text(vendor.name).tag(Optional(vendor.id))
                    }
                }
                .disabled(isNewFilamentLocked)
            }

            // A locked value keeps primary text: dimmed, it read as placeholder text.
            HStack {
                TextField("Filament Name", text: $filamentName)
                    .disabled(isNewFilamentLocked)
                if isCreatedFilamentLocked { LockedEntryGlyph() }
            }
            HStack {
                TextField("Color Hex", text: $colorHex)
                    #if os(iOS)
                    .textInputAutocapitalization(.never)
                    #endif
                    .autocorrectionDisabled()
                    .disabled(isNewFilamentLocked)
                if isCreatedFilamentLocked { LockedEntryGlyph() }
            }

            MeasurementEntryRow(
                title: "Total Weight",
                accessibilityLabel: "Total weight in grams",
                value: $totalWeightG,
                message: totalWeightMessage,
                identifier: "mapBarcode.totalWeight",
                isLocked: isCreatedFilamentLocked
            )
            .disabled(isNewFilamentLocked)

            MeasurementEntryRow(
                title: "Spool Weight",
                accessibilityLabel: "Spool weight in grams",
                value: $spoolWeightG,
                message: spoolWeightMessage,
                identifier: "mapBarcode.spoolWeight",
                isLocked: isCreatedFilamentLocked
            )
            .disabled(isNewFilamentLocked)

            // Spoolman requires both of these on create and rejects the filament with
            // HTTP 422 when either is missing, so they are always sent.
            MeasurementEntryRow(
                title: "Diameter",
                accessibilityLabel: "Filament diameter in millimeters",
                value: $diameterMm,
                unit: "mm",
                placeholder: "Required",
                message: diameterMessage,
                identifier: "mapBarcode.diameter",
                isLocked: isCreatedFilamentLocked
            )
            .disabled(isNewFilamentLocked)

            MeasurementEntryRow(
                title: "Density",
                accessibilityLabel: "Filament density in grams per cubic centimeter",
                value: $densityGPerCm3,
                unit: "g/cm³",
                placeholder: "Required",
                message: densityMessage,
                identifier: "mapBarcode.density",
                isLocked: isCreatedFilamentLocked
            )
            .disabled(isNewFilamentLocked)

            Button {
                createAndSelectFilament()
            } label: {
                if isSaving {
                    ProgressView()
                } else {
                    Label(createButtonTitle, systemImage: "checkmark.circle")
                }
            }
            .disabled(!canCreateFilament || isSaving)
            .accessibilityLabel(createButtonAccessibilityLabel)
            .accessibilityIdentifier("mapBarcode.create")

            Button("Choose Existing Instead") {
                showCreateForm = false
            }
            .disabled(isSaving)
        }
    }

    private var createButtonTitle: String {
        if createdFilament != nil { return remembersCode ? "Retry Add Spool" : "Retry Import" }
        return remembersCode ? "Create and Add Spool" : "Create and Import"
    }

    private var createButtonAccessibilityLabel: String {
        if createdFilament != nil { return remembersCode ? "Retry adding spool" : "Retry importing spool" }
        return remembersCode ? "Create filament and add spool" : "Create filament and import spool"
    }

    private func filamentRow(_ filament: SpoolmanFilament) -> some View {
        HStack(spacing: 12) {
            Circle()
                .fill(Color(hex: filament.colorHex ?? "#808080"))
                .frame(width: 28, height: 28)
                .overlay(Circle().strokeBorder(Color.pfBorder, lineWidth: 1))

            VStack(alignment: .leading, spacing: 3) {
                Text(filament.name ?? filament.material ?? "Filament #\(filament.id)")
                    .foregroundStyle(Color.pfTextPrimary)
                HStack(spacing: 6) {
                    if let material = filament.material {
                        Text(material)
                    }
                    if let vendor = filament.vendor {
                        Text(vendor)
                    }
                }
                .font(.caption)
                .foregroundStyle(Color.pfTextSecondary)
                if let gtin = filament.gtin, !gtin.isEmpty {
                    Text("GTIN \(gtin)")
                        .font(.caption.monospaced())
                        .foregroundStyle(Color.pfTextSecondary)
                }
                if let sku = filament.articleNumber, !sku.isEmpty {
                    Text("SKU \(sku)")
                        .font(.caption)
                        .foregroundStyle(Color.pfTextSecondary)
                }
            }
            Spacer()
        }
    }

    private func loadReferenceData() async {
        loadErrorMessage = nil
        async let loadedFilaments = spoolService.listFilaments()
        async let loadedMaterials = spoolService.listMaterials()
        async let loadedVendors = spoolService.listVendors()
        var failures: [String] = []
        do {
            selection.filaments = try await loadedFilaments
            filamentsLoaded = true
        } catch {
            selection.filaments = []
            filamentsLoaded = false
            failures.append("Filaments: \(error.localizedDescription)")
        }
        do {
            materials = try await loadedMaterials
        } catch {
            materials = []
            failures.append("Materials: \(error.localizedDescription)")
        }
        do {
            vendors = try await loadedVendors
        } catch {
            vendors = []
            failures.append("Vendors: \(error.localizedDescription)")
        }
        loadErrorMessage = failures.isEmpty ? nil : failures.joined(separator: "\n")
        isLoading = false
    }

    private func clearFailedSelection() {
        failedSelection = nil
        errorMessage = nil
    }

    private func selectFilament(_ filament: SpoolmanFilament) {
        guard !isSaving else { return }
        isSaving = true
        errorMessage = nil
        Task { @MainActor in
            if let failure = await onSelectFilament(filament) {
                errorMessage = failure.message
                outcomeUncertain = !failure.canRetry
                failedSelection = failure.canRetry ? filament : nil
                isSaving = false
            } else {
                isSaving = false
                dismiss()
            }
        }
    }

    private func applyMaterialDensity(for materialName: String) {
        guard let match = materials.first(where: { $0.name == materialName }),
              let density = match.density,
              density > 0 else {
            return
        }
        densityGPerCm3 = density
    }

    private func createAndSelectFilament() {
        guard canCreateFilament, !isSaving else { return }
        // Build the request from the entries that were validated, before the save starts.
        let request = SpoolmanFilamentRequest.newFilament(
            name: filamentName.trimmingCharacters(in: .whitespacesAndNewlines),
            material: selectedMaterial,
            vendorId: selectedVendorId,
            colorHex: colorHex.isEmpty ? nil : colorHex,
            density: densityGPerCm3,
            diameter: diameterMm,
            weight: totalWeightG,
            spoolWeight: spoolWeightG,
            // The server's GTIN normalizer strips non-digits, so a
            // remembered non-GTIN code must never be written as a GTIN.
            gtin: remembersCode ? nil : barcode
        )
        isSaving = true
        errorMessage = nil
        Task { @MainActor in
            do {
                if let createdFilament {
                    await finishSelecting(createdFilament)
                    return
                }
                let filament = try await spoolService.createFilament(request)
                createdFilament = filament
                await finishSelecting(filament)
            } catch {
                errorMessage = error.localizedDescription
                isSaving = false
            }
        }
    }

    private func finishSelecting(_ filament: SpoolmanFilament) async {
        if let failure = await onSelectFilament(filament) {
            errorMessage = failure.message
            outcomeUncertain = !failure.canRetry
            isSaving = false
        } else {
            isSaving = false
            dismiss()
        }
    }
}
