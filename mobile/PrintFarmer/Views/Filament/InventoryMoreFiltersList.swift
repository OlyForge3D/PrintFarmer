import SwiftUI

/// The Filament More list at accessibility sizes (#4257): the materials without
/// a chip, then No NFC in its own group. Rows toggle in place and mark their
/// state in text, and Done is pinned in an opaque footer (DESIGN.md, sheet
/// dismissal at accessibility sizes). Regular width shows it as a popover from
/// More; compact sizes use the system's default popover adaptation, a sheet,
/// which fills the screen in compact height on iOS 27.2.
struct InventoryMoreFiltersList: View {
    let materials: [String]
    let viewModel: SpoolInventoryViewModel
    @Binding var isPresented: Bool
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize

    var body: some View {
        NavigationStack {
            List {
                if !materials.isEmpty {
                    Section {
                        ForEach(materials, id: \.self) { material in
                            choice(
                                material,
                                identifier: "inventory.filter.material.\(material)",
                                isSelected: viewModel.selectedMaterial == material
                            ) {
                                viewModel.selectedMaterial = viewModel.selectedMaterial == material ? nil : material
                            }
                        }
                    }
                }
                Section {
                    choice(
                        "No NFC",
                        identifier: "inventory.filter.no-nfc",
                        isSelected: viewModel.showOnlyMissingNFC
                    ) {
                        viewModel.showOnlyMissingNFC.toggle()
                    }
                }
            }
            .accessibilityIdentifier("inventory.filter.more.list")
            .navigationTitle("More Filters")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.inline)
            #endif
            .safeAreaInset(edge: .bottom, spacing: 0) {
                Button { isPresented = false } label: {
                    Text("Done")
                        .font(.body)
                        .frame(maxWidth: .infinity, minHeight: 44)
                }
                .buttonStyle(.bordered)
                .tint(Color.pfTextPrimary)
                .accessibilityIdentifier("inventory.filter.more.done")
                .padding()
                // A system colour, not `.background`, which a popover leaves translucent.
                .background(Color(.systemBackground))
                .overlay(alignment: .top) { Divider() }
                .accessibilityElement(children: .contain)
                .accessibilityIdentifier("inventory.filter.more.footer")
            }
        }
        .frame(idealWidth: 420, idealHeight: 640)
    }

    private func choice(
        _ name: String,
        identifier: String,
        isSelected: Bool,
        toggle: @escaping () -> Void
    ) -> some View {
        Button {
            withAnimation { toggle() }
        } label: {
            HStack(spacing: 8) {
                Text(
                    InventoryMenuChoice.title(
                        name,
                        isSelected: isSelected,
                        accessibilityTextSize: dynamicTypeSize.isAccessibilitySize
                    )
                )
                .foregroundStyle(Color.pfTextPrimary)
                .frame(maxWidth: .infinity, alignment: .leading)
                if isSelected {
                    Image(systemName: "checkmark")
                        .foregroundStyle(Color.pfActionTint)
                        .accessibilityHidden(true)
                }
            }
            .frame(minHeight: 44)
            .contentShape(Rectangle())
        }
        .accessibilityAddTraits(isSelected ? .isSelected : [])
        .accessibilityIdentifier(identifier)
    }
}
