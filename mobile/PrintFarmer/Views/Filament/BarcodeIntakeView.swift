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
                        textColor: UIColor(Color.pfTextPrimary),
                        accessibilityTraits: [.staticText, .header]
                    )
                }
            }
            .accessibilityIdentifier("barcodeIntake.list")
            .navigationTitle("Barcode Intake")
            #if os(iOS)
            .navigationBarTitleDisplayMode(dynamicTypeSize.isAccessibilitySize ? .large : .inline)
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
