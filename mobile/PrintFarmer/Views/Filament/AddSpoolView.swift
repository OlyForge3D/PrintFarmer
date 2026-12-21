import SwiftUI

struct AddSpoolView: View {
    @Environment(ServiceContainer.self) private var services
    @Environment(\.dismiss) private var dismiss
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @State private var viewModel = AddSpoolViewModel()
    @State private var saveTask: Task<Void, Never>?

    var scannedData: ScannedSpoolData?
    var onSpoolCreated: ((SpoolmanSpool) async throws -> Void)?
    /// Called when the operator taps Save or Retry Link, before any request.
    var onSaveRequested: (() -> Void)?

    var body: some View {
        NavigationStack {
            VStack(spacing: 0) {
                formHeader
                Form {
                    if viewModel.isPrefilledFromScan {
                        Section {
                            Label("Pre-filled from NFC tag scan", systemImage: "wave.3.right")
                                .font(.subheadline)
                                .foregroundStyle(Color.pfAccent)
                        }
                    }

                    if viewModel.isLoading {
                        Section {
                            HStack {
                                Spacer()
                                ProgressView("Loading options…")
                                Spacer()
                            }
                        }
                    } else {
                        Group {
                            filamentSection
                            if viewModel.isCreatingFilament && !viewModel.isFilamentSelectionLocked {
                                let suggestions = viewModel.filamentSuggestionList
                                newFilamentSection(suggestions)
                                materialSection
                                vendorSection
                                suggestionsSection(suggestions)
                                colorSection
                                filamentPropertiesSection
                            }
                            weightSection
                        }
                        .disabled(viewModel.isSaving || viewModel.createdSpool != nil || viewModel.uncertainCreation != nil)

                        if let error = viewModel.errorMessage {
                            Section {
                                Text(error)
                                    .foregroundStyle(Color.pfError)
                                    .font(.caption)
                            }
                            if !viewModel.hasLoadedReferenceData {
                                Button("Retry Loading Options") {
                                    Task { await viewModel.loadReferenceData() }
                                }
                            }
                        }
                    }
                }
            }
            .toolbar(.hidden, for: .navigationBar)
            .task {
                viewModel.isViewActive = true
                viewModel.configure(spoolService: services.spoolService)
                if let scannedData {
                    viewModel.prefill(from: scannedData)
                }
                await viewModel.loadReferenceData()
            }
            .onChange(of: viewModel.didSave) { _, saved in
                if saved { dismiss() }
            }
            .onDisappear {
                viewModel.isViewActive = false
                saveTask?.cancel()
            }
            .interactiveDismissDisabled(viewModel.isSaving)
        }
    }

    @ViewBuilder
    private var formHeader: some View {
        Group {
            if dynamicTypeSize.isAccessibilitySize {
                VStack(alignment: .leading, spacing: 8) {
                    formTitle
                    HStack {
                        cancelButton
                        Spacer()
                        saveButton
                    }
                }
            } else {
                HStack(spacing: 8) {
                    cancelButton
                    Spacer(minLength: 0)
                    formTitle
                    Spacer(minLength: 0)
                    saveButton
                }
            }
        }
        .padding(.horizontal)
        .padding(.vertical, 8)
        .background(.bar)
    }

    private var formTitle: some View {
        Text("Add Spool")
            .font(dynamicTypeSize.isAccessibilitySize ? .largeTitle.weight(.bold) : .headline)
            .accessibilityAddTraits(.isHeader)
            .accessibilityIdentifier("addSpool.title")
    }

    private var cancelButton: some View {
        Button("Cancel") { dismiss() }
            .buttonStyle(ActionButtonStyle())
            .disabled(viewModel.isSaving)
            .accessibilityIdentifier("addSpool.cancel")
    }

    private var saveButton: some View {
        Button {
            UIImpactFeedbackGenerator(style: .medium).impactOccurred()
            onSaveRequested?()
            saveTask = Task { await viewModel.saveSpool(afterCreate: onSpoolCreated) }
        } label: {
            Text(viewModel.createdSpool == nil ? "Save" : "Retry Link")
                .foregroundStyle(isSaveDisabled ? Color.pfTextSecondary : Color.pfAccent)
                .frame(minWidth: 44, minHeight: 44)
        }
        .buttonStyle(ActionButtonStyle())
        .disabled(isSaveDisabled)
        .accessibilityIdentifier("addSpool.save")
    }

    private var isSaveDisabled: Bool {
        !viewModel.isFormValid || viewModel.isSaving || viewModel.didSave
    }

    private var filamentSection: some View {
        Section {
            if viewModel.isFilamentSelectionLocked {
                if let filament = viewModel.createdFilament {
                    Text("Created filament #\(filament.id): \(filament.name ?? filament.material ?? "Filament")")
                } else {
                    Text("Using scanned filament #\(viewModel.selectedFilamentId ?? 0)")
                }
            } else {
                Toggle("Create New Filament", isOn: $viewModel.isCreatingFilament)
                    .accessibilityIdentifier("addSpool.createFilament")
                if !viewModel.isCreatingFilament {
                    Picker(selection: $viewModel.selectedFilamentId) {
                        Text("Select a filament").tag(Optional<Int>.none)
                        ForEach(viewModel.filaments.filter { $0.id > 0 }) { filament in
                            Text([
                                "#\(filament.id)", filament.name, filament.material,
                                filament.vendor, filament.colorHex
                            ].compactMap { $0 }.joined(separator: " · "))
                                .tag(Optional(filament.id))
                        }
                    } label: {
                        Text("Existing Filament")
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    .pickerStyle(.navigationLink)
                    .accessibilityValue(selectedFilamentTitle)
                    .accessibilityIdentifier("addSpool.filament")
                    if let message = viewModel.filamentInventoryMessage {
                        Text(message)
                            .font(.caption)
                            .foregroundStyle(Color.pfTextSecondary)
                        Button("Reload Filament Options") {
                            Task { await viewModel.loadReferenceData() }
                        }
                    }
                }
            }
        } header: {
            Text("Filament")
        } footer: {
            DynamicTypeText(
                text: "Choose the exact filament product, not an existing physical spool. Saving adds a new spool.",
                textColor: .secondaryLabel
            )
        }
    }

    private func newFilamentSection(_ suggestions: FilamentSuggestionList) -> some View {
        Section("New Filament") {
            TextField("Filament Name", text: $viewModel.filamentName)
                .accessibilityIdentifier("addSpool.newFilamentName")
            if suggestions.hasSameName {
                Label(
                    "An existing \(trimmedMaterial) filament already has this name. See Existing Matches below.",
                    systemImage: "exclamationmark.triangle"
                )
                .font(.caption)
                .foregroundStyle(Color.pfWarning)
            }
        }
    }

    // MARK: - Existing filament suggestions

    @ViewBuilder
    private func suggestionsSection(_ suggestions: FilamentSuggestionList) -> some View {
        if !viewModel.selectedMaterial.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            Section {
                if suggestions.visible.isEmpty {
                    Text(noSuggestionsText)
                        .font(.caption)
                        .foregroundStyle(Color.pfTextSecondary)
                } else {
                    ForEach(suggestions.visible) { suggestion in
                        suggestionRow(suggestion)
                    }
                    if suggestions.hiddenCount > 0 {
                        Text("\(suggestions.hiddenCount) more. \(refineText)")
                            .font(.caption)
                            .foregroundStyle(Color.pfTextSecondary)
                    }
                }
            } header: {
                Text("Existing Matches")
            } footer: {
                Text("Tap a filament to add this spool to it instead. Nothing is chosen automatically; "
                    + "keep filling in the form to create a new filament. Your entries here are kept if you switch back.")
            }
        }
    }

    private var refineText: String {
        viewModel.selectedVendor.isEmpty
            ? "Refine the name or choose a vendor to narrow the list."
            : "Refine the name to narrow the list."
    }

    private var trimmedMaterial: String {
        viewModel.selectedMaterial.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private var selectedFilamentTitle: String {
        guard let id = viewModel.selectedFilamentId,
              let filament = viewModel.filaments.first(where: { $0.id == id }) else {
            return "Select a filament"
        }
        return [
            "#\(filament.id)", filament.name, filament.material,
            filament.vendor, filament.colorHex
        ].compactMap { $0 }.joined(separator: " · ")
    }

    private var noSuggestionsText: String {
        viewModel.selectedVendor.isEmpty
            ? "No existing \(trimmedMaterial) filaments."
            : "No existing \(trimmedMaterial) filaments from \(viewModel.selectedVendor)."
    }

    private func suggestionRow(_ suggestion: FilamentSuggestion) -> some View {
        let filament = suggestion.filament
        let title = filament.name ?? "Filament #\(filament.id)"
        let color = FilamentSuggestionMatcher.colorDescription(filament.colorHex)
        let detail = ["#\(filament.id)", filament.material, filament.vendor, color]
            .compactMap { $0 }.joined(separator: " · ")
        let matchText: String? = switch suggestion.match {
        case .sameName: "Same name"
        case .similarName: "Similar name"
        case .materialVendor: nil
        }
        return Button {
            viewModel.useSuggestedFilament(id: filament.id)
            if !viewModel.isCreatingFilament, viewModel.selectedFilamentId == filament.id {
                UIAccessibility.post(notification: .announcement, argument: "Using existing filament #\(filament.id), \(title)")
            }
        } label: {
            HStack(spacing: 12) {
                swatch(filament.colorHex)
                VStack(alignment: .leading, spacing: 2) {
                    Text(title)
                        .foregroundStyle(Color.pfTextPrimary)
                    Text(detail)
                        .font(.caption)
                        .foregroundStyle(Color.pfTextSecondary)
                    if dynamicTypeSize.isAccessibilitySize, let matchText {
                        matchBadge(matchText, match: suggestion.match)
                    }
                }
                Spacer(minLength: 8)
                if !dynamicTypeSize.isAccessibilitySize, let matchText {
                    matchBadge(matchText, match: suggestion.match)
                }
            }
            .contentShape(Rectangle())
        }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel([matchText, title, detail].compactMap { $0 }.joined(separator: ", "))
        .accessibilityHint("Uses this existing filament instead of creating a new one")
        .accessibilityAddTraits(.isButton)
        .accessibilityIdentifier("addSpool.suggestion.\(filament.id)")
    }

    @ViewBuilder
    private func swatch(_ colorHex: String?) -> some View {
        if let hex = FilamentSuggestionMatcher.normalizedHex(colorHex) {
            Circle()
                .fill(Color(hex: hex))
                .frame(width: 20, height: 20)
                .overlay(Circle().strokeBorder(Color.pfBorder, lineWidth: 1))
                .accessibilityHidden(true)
        } else {
            Circle()
                .strokeBorder(Color.pfBorder, lineWidth: 1)
                .frame(width: 20, height: 20)
                .accessibilityHidden(true)
        }
    }

    private func matchBadge(_ text: String, match: FilamentSuggestion.Match) -> some View {
        Text(text)
            .font(.caption2.weight(.semibold))
            .foregroundStyle(match == .sameName ? Color.pfWarning : Color.pfTextSecondary)
            .fixedSize()
    }

    // MARK: - Material

    private var materialSection: some View {
        Section("Material") {
            if viewModel.materials.isEmpty {
                TextField("Material (e.g. PLA, PETG, ASA)", text: $viewModel.selectedMaterial)
            } else {
                Picker("Material", selection: $viewModel.selectedMaterial) {
                    Text("Select…").tag("")
                    ForEach(viewModel.materials, id: \.name) { mat in
                        Text(mat.name).tag(mat.name)
                    }
                    if !viewModel.selectedMaterial.isEmpty,
                       !viewModel.materials.contains(where: { $0.name == viewModel.selectedMaterial }) {
                        Text(viewModel.selectedMaterial).tag(viewModel.selectedMaterial)
                    }
                }
            }
        }
    }

    // MARK: - Vendor

    private var vendorSection: some View {
        Section("Vendor") {
            Picker("Vendor", selection: $viewModel.selectedVendor) {
                Text("None").tag("")
                ForEach(viewModel.vendors, id: \.name) { vendor in
                    Text(vendor.name).tag(vendor.name)
                }
                if !viewModel.selectedVendor.isEmpty,
                   !viewModel.vendors.contains(where: { $0.name == viewModel.selectedVendor }) {
                    Text("\(viewModel.selectedVendor) (unavailable)").tag(viewModel.selectedVendor)
                }
            }
            if !viewModel.selectedVendor.isEmpty,
               !viewModel.vendors.contains(where: { $0.name == viewModel.selectedVendor }) {
                Text("Choose a listed vendor or None. The scanned vendor is not available on this server.")
                    .font(.caption)
                    .foregroundStyle(Color.pfError)
            }
        }
    }

    private var filamentPropertiesSection: some View {
        Section("New Filament Properties") {
            MeasurementEntryRow(
                title: "Density",
                accessibilityLabel: "Filament density in grams per cubic centimeter",
                value: $viewModel.densityGPerCm3,
                unit: "g/cm³",
                placeholder: "Required",
                message: viewModel.densityMessage,
                identifier: "addSpool.density"
            )
            MeasurementEntryRow(
                title: "Diameter",
                accessibilityLabel: "Filament diameter in millimeters",
                value: $viewModel.diameterMm,
                unit: "mm",
                placeholder: "Required",
                message: viewModel.diameterMessage,
                identifier: "addSpool.diameter"
            )
            Text("Confirm the name, material, color, density and diameter before saving. A new filament will be created first.")
                .font(.caption)
                .foregroundStyle(Color.pfTextSecondary)
        }
    }

    // MARK: - Color

    private var colorSection: some View {
        Section("Color") {
            ScrollView(.horizontal, showsIndicators: false) {
                HStack(spacing: 10) {
                    ForEach(AddSpoolViewModel.colorSwatches, id: \.hex) { swatch in
                        Button {
                            viewModel.colorHex = swatch.hex
                        } label: {
                            Circle()
                                .fill(Color(hex: swatch.hex))
                                .frame(width: 36, height: 36)
                                .overlay(
                                    Circle()
                                        .strokeBorder(
                                            viewModel.colorHex.lowercased() == swatch.hex.lowercased()
                                                ? Color.pfAccent : Color.pfBorder,
                                            lineWidth: viewModel.colorHex.lowercased() == swatch.hex.lowercased() ? 3 : 1
                                        )
                                )
                                .frame(width: 44, height: 44)
                                .contentShape(Rectangle())
                        }
                        .accessibilityLabel(swatch.name)
                        .accessibilityAddTraits(
                            viewModel.colorHex.lowercased() == swatch.hex.lowercased() ? [.isSelected] : []
                        )
                    }
                }
                .padding(.vertical, 4)
            }

            HStack {
                Text("Hex")
                    .foregroundStyle(Color.pfTextSecondary)
                TextField("#RRGGBB", text: $viewModel.colorHex)
                    #if os(iOS)
                    .textInputAutocapitalization(.never)
                    #endif
                    .autocorrectionDisabled()

                Circle()
                    .fill(Color(hex: viewModel.colorHex))
                    .frame(width: 24, height: 24)
                    .overlay(
                        Circle()
                            .strokeBorder(Color.pfBorder, lineWidth: 1)
                    )
            }
        }
    }

    // MARK: - Weight

    private var weightSection: some View {
        Section("Weight") {
            MeasurementEntryRow(
                title: "Total Weight",
                accessibilityLabel: "Total weight in grams",
                value: $viewModel.totalWeightG,
                message: viewModel.totalWeightMessage,
                identifier: "addSpool.totalWeight"
            )
            MeasurementEntryRow(
                title: "Spool Weight",
                accessibilityLabel: "Spool weight in grams",
                value: $viewModel.spoolWeightG,
                message: viewModel.spoolWeightMessage,
                identifier: "addSpool.spoolWeight"
            )
        }
    }
}

/// A numeric field whose correction sits inside the field's own row, so showing or
/// clearing it never inserts a Form row that could take keyboard focus from the field
/// (#4126). At accessibility sizes the title stacks above a full-width field. Shared by
/// Add Spool and Barcode Intake (#4289).
struct MeasurementEntryRow: View {
    let title: String
    let accessibilityLabel: String
    @Binding var value: Double
    var unit = "g"
    var placeholder = "grams"
    let message: String?
    let identifier: String

    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @Environment(\.isEnabled) private var isEnabled

    var body: some View {
        let layout = dynamicTypeSize.isAccessibilitySize
            ? AnyLayout(VStackLayout(alignment: .leading, spacing: 4))
            : AnyLayout(HStackLayout())
        return VStack(alignment: .leading, spacing: 4) {
            layout {
                DynamicTypeText(text: title)
                if !dynamicTypeSize.isAccessibilitySize { Spacer() }
                HStack {
                    TextField(placeholder, value: $value.weightEntry, format: WeightEntryFormat())
                        #if os(iOS)
                        .keyboardType(.decimalPad)
                        #endif
                        .multilineTextAlignment(.trailing)
                        // A disabled field keeps primary text, so show a locked value as dimmed.
                        .foregroundStyle(isEnabled ? Color.primary : Color.pfTextSecondary)
                        .frame(maxWidth: dynamicTypeSize.isAccessibilitySize ? .infinity : 100, minHeight: 44)
                        // VoiceOver reads the correction whenever the field is revisited.
                        .accessibilityLabel(message.map { "\(accessibilityLabel), \($0)" } ?? accessibilityLabel)
                        .accessibilityIdentifier(identifier)
                    DynamicTypeText(text: unit, textColor: .secondaryLabel)
                        .fixedSize(horizontal: true, vertical: false)
                        .accessibilityHidden(true)
                }
            }
            if let message {
                // A word joiner keeps a unit such as "g/cm³" from breaking after its slash.
                Text(message.replacingOccurrences(of: "/", with: "/\u{2060}"))
                    .font(.footnote)
                    .foregroundStyle(Color.pfError)
                    .fixedSize(horizontal: false, vertical: true)
                    // The field's label already carries the correction; avoid a second reading.
                    .accessibilityHidden(true)
            }
        }
    }
}

/// Measurement entry (weights, density, diameter) that never leaves a stale value behind
/// its text (#4126, #4289). A numeric field keeps its last parsed value when emptied or
/// given unparseable text; this style parses both to nil, which `weightEntry` stores as
/// an invalid NaN value.
struct WeightEntryFormat: ParseableFormatStyle {
    var parseStrategy: Strategy { Strategy() }

    func format(_ value: Double?) -> String {
        value.map { $0.formatted(.number) } ?? ""
    }

    struct Strategy: ParseStrategy {
        func parse(_ value: String) throws -> Double? {
            let text = value.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !text.isEmpty else { return nil }
            // Unlike the number format style, NumberFormatter rejects trailing text
            // such as "1.2.3" or "12g" instead of keeping a parsed prefix.
            let formatter = NumberFormatter()
            formatter.numberStyle = .decimal
            formatter.locale = .autoupdatingCurrent
            return formatter.number(from: text)?.doubleValue
        }
    }
}

extension Binding where Value == Double {
    /// Presents NaN as an empty entry and stores a missing entry as NaN.
    var weightEntry: Binding<Double?> {
        Binding<Double?>(
            get: { wrappedValue.isNaN ? nil : wrappedValue },
            set: { wrappedValue = $0 ?? .nan }
        )
    }
}
