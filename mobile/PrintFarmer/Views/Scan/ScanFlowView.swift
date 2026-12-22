import SwiftUI
import UIKit

/// Shared scanner presented from every farm-floor tab.
///
/// The underlying dispatcher and scanner service are unchanged, so camera
/// permission is still requested only after the operator taps the primary Scan
/// control. The mobile app manages spools only, so every scan resolves to a
/// spool: existing spools dismiss this sheet and open in the Filament tab,
/// while product barcodes and unrecognized codes remain in-place sheets.
/// Spool creation is full-screen on iPad and a sheet on iPhone.
struct ScanFlowView: View {
    let externalScanRequestID: UUID?

    @Environment(AppRouter.self) private var router
    @Environment(ServiceContainer.self) private var services
    @Environment(\.dismiss) private var dismiss
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @State private var viewModel = ScanViewModel()
    @State private var isErrorAlertPresented = false

    init(externalScanRequestID: UUID? = nil) {
        self.externalScanRequestID = externalScanRequestID
    }

    private let scanDescription = "Scan a spool label or filament barcode. New barcodes can be added as spools."
    private let scanHint = "Scans a spool label or filament barcode and opens the spool, or offers to add a new spool."

    var body: some View {
        NavigationStack {
            List {
                scanSection
                nfcHintSection
                if !viewModel.recentScans.isEmpty {
                    recentScansSection
                }
                if dynamicTypeSize.isAccessibilitySize {
                    Section {
                        Button { dismiss() } label: {
                            Text("Done")
                                .font(.body)
                                .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
                        }
                        .buttonStyle(.bordered)
                        .tint(Color.pfTextPrimary)
                        .accessibilityIdentifier("scan.done")
                    }
                }
            }
            .navigationTitle("Scan")
            #if os(iOS)
            .accessibilitySizedTitleDisplayMode()
            #endif
            .opaqueDismissToolbarItem("Done", isPresented: !dynamicTypeSize.isAccessibilitySize) { dismiss() }
            .overlay {
                if viewModel.isScanning {
                    ProgressView("Scanning…")
                        .padding()
                        .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 12))
                }
            }
            .alert("Scan Error", isPresented: $isErrorAlertPresented) {
                Button("OK") {}
            } message: {
                if let error = viewModel.errorMessage {
                    Text(error)
                }
            }
            .onChange(of: viewModel.errorMessage, initial: true) { _, error in
                isErrorAlertPresented = error != nil
            }
            .onChange(of: isErrorAlertPresented) { _, isPresented in
                if !isPresented {
                    acknowledgePresentationDismissal(viewModel.clearError)
                }
            }
            .sheet(
                item: outcomeBinding(forSpoolCreation: false),
                onDismiss: resultPresentationDidDismiss,
                content: outcomeContent
            )
            .iPadFullScreenSheet(
                item: outcomeBinding(forSpoolCreation: true),
                onDismiss: resultPresentationDidDismiss,
                content: outcomeContent
            )
            .iPadFullScreenSheet(isPresented: Binding(
                get: { viewModel.pendingSpoolBarcode != nil },
                set: { if !$0 { viewModel.pendingSpoolBarcode = nil } }
            ), onDismiss: resultPresentationDidDismiss, content: {
                if let barcode = viewModel.pendingSpoolBarcode {
                    BarcodeIntakeView(initialBarcode: barcode)
                        .onAppear { viewModel.resultPresentationDidAppear() }
                }
            })
            .onChange(of: viewModel.pendingDeepLinkDestination) { _, destination in
                guard let destination else { return }
                let readIntent = viewModel.pendingDeepLinkReadIntent
                router.beginScanFlowDismissal(
                    queuedExternalRequestID: viewModel.finishNavigation()
                )
                router.routeScannerResult(
                    destination,
                    readIntent: readIntent,
                    capabilities: services.capabilitiesService.resolved
                )
                dismiss()
            }
            .task {
                viewModel.configure(
                    scanner: services.barcodeScannerService,
                    barcodeIntakeService: services.barcodeIntakeService,
                    spoolService: services.spoolService,
                    waitForScannerPresentation: {
                        #if canImport(UIKit)
                        await ScanPresentationReadiness.waitUntilReady()
                        #else
                        true
                        #endif
                    },
                    navigationIntent: { [router] in router.navigationIntent }
                )
                #if canImport(UIKit)
                if let nfc = services.nfcService {
                    viewModel.configureNFC(scanner: nfc)
                }
                #endif
                startExternalScanIfNeeded()
                await services.capabilitiesService.refresh()
            }
            .onChange(of: externalScanRequestID) {
                startExternalScanIfNeeded()
            }
            .onAppear { viewModel.isViewActive = true }
            .onDisappear { viewModel.isViewActive = false }
        }
    }

    private func outcomeBinding(forSpoolCreation spoolCreation: Bool) -> Binding<ScanViewModel.ScanOutcome?> {
        Binding(
            get: {
                guard let outcome = viewModel.pendingOutcome,
                      outcome.isSpoolCreation == spoolCreation else { return nil }
                return outcome
            },
            set: { outcome in
                // A retiring presenter must not clear the other presenter's deferred outcome.
                guard viewModel.pendingOutcome?.isSpoolCreation == spoolCreation else { return }
                viewModel.pendingOutcome = outcome
            }
        )
    }

    private func outcomeContent(_ outcome: ScanViewModel.ScanOutcome) -> some View {
        Group {
            switch outcome {
            case .unknownCode(let code):
                UnrecognizedScanView(code: code) {
                    viewModel.addSpool(fromUnrecognized: code)
                }
            case .newSpool(let data):
                AddSpoolView(scannedData: data)
            case .missingSpool(let id, let code):
                UnrecognizedScanView(
                    code: code,
                    title: "Spool Not Found",
                    message: "Spool #\(id) isn't on this server. You can add a new spool for this label."
                ) {
                    viewModel.addSpool(fromUnrecognized: code)
                }
            case .addSpoolManually:
                AddSpoolView()
            case .unknownNFCTag(let tag, let data):
                NFCTagLinkView(
                    uid: tag.uid,
                    scannedData: data,
                    spoolService: services.spoolService,
                    onLinked: { viewModel.completeNFCTagLink(uid: tag.uid, to: $0) },
                    onLinkConfirmed: { viewModel.confirmNFCTagLink(uid: tag.uid) }
                )
            case .staleNFCLink(let tag, let spoolID):
                NFCTagLinkView(
                    uid: tag.uid,
                    scannedData: nil,
                    spoolService: services.spoolService,
                    staleSpoolID: spoolID,
                    onLinked: { viewModel.completeNFCTagLink(uid: tag.uid, to: $0) },
                    onLinkConfirmed: { viewModel.confirmNFCTagLink(uid: tag.uid) }
                )
            }
        }
        .onAppear { viewModel.resultPresentationDidAppear() }
    }

    private func resultPresentationDidDismiss() {
        acknowledgePresentationDismissal(viewModel.resultPresentationDidDismiss)
    }

    private func acknowledgePresentationDismissal(_ acknowledge: @escaping @MainActor () -> Void) {
        Task { @MainActor in
            #if canImport(UIKit)
            guard await ScanPresentationReadiness.waitUntilReady() else { return }
            #endif
            acknowledge()
        }
    }

    private func startExternalScanIfNeeded() {
        guard let externalScanRequestID else { return }
        viewModel.requestExternalScan(externalScanRequestID)
        if viewModel.hasFinishedNavigation, let requestID = viewModel.finishNavigation() {
            router.beginScanFlowDismissal(queuedExternalRequestID: requestID)
        }
    }

    private var scanSection: some View {
        Section {
            Button {
                viewModel.scan()
            } label: {
                VStack(spacing: 12) {
                    Image(systemName: "barcode.viewfinder")
                        .font(.system(size: 44))
                        .foregroundStyle(Color.pfAccent)
                        .accessibilityHidden(true)

                    Text("Scan")
                        .font(.headline)
                        .foregroundStyle(Color.pfTextPrimary)

                    Text(scanDescription)
                        .font(.body)
                        .foregroundStyle(Color.pfTextPrimary)
                        .multilineTextAlignment(.center)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .frame(maxWidth: .infinity)
                .padding(.vertical, 20)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .disabled(viewModel.isScanning || !viewModel.isScannerAvailable)
            .accessibilityIdentifier("scan.primary")
            .accessibilityLabel("Scan")
            .accessibilityHint(scanHint)
            .accessibilityAddTraits(.isButton)
        }
    }

    private var nfcHintSection: some View {
        Section {
            Button {
                viewModel.scanNFC()
            } label: {
                Label("Scan NFC tag", systemImage: "wave.3.right")
                    .frame(minHeight: 44)
            }
            .disabled(viewModel.isScanning)
            .accessibilityLabel("Scan NFC tag")
            .accessibilityHint("Reads a filament spool tag.")
            .accessibilityIdentifier("scan.nfc")
            HStack(alignment: .top) {
                Image(systemName: "wave.3.right")
                    .accessibilityHidden(true)
                DynamicTypeText(
                    text: "Read a spool tag to open the spool or add a new one.",
                    textColor: UIColor(Color.pfTextPrimary)
                )
                    .accessibilityIdentifier("scan.nfc.hint")
            }
            .font(.body)
            .foregroundStyle(Color.pfTextPrimary)
        } header: {
            Text("NFC Tags")
        }
    }

    private var recentScansSection: some View {
        Section {
            ForEach(viewModel.recentScans) { scan in
                HStack(spacing: 12) {
                    Image(systemName: scan.icon)
                        .foregroundStyle(Color.pfAccent)
                        .frame(width: 24)
                        .accessibilityHidden(true)

                    VStack(alignment: .leading, spacing: 2) {
                        Text(scan.title)
                            .font(.subheadline)
                            .foregroundStyle(Color.pfTextPrimary)
                        Text(scan.subtitle)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }

                    Spacer()

                    Text(scan.scannedAt.formatted(date: .omitted, time: .shortened))
                        .font(.caption2)
                        .foregroundStyle(.tertiary)
                }
                .accessibilityElement(children: .combine)
            }
        } header: {
            Text("Recent Scans")
        } footer: {
            Text("Recent scans are kept for this session only.")
        }
    }
}

private struct UnrecognizedScanView: View {
    let code: String
    var title = "Unrecognized Code"
    var message: String?
    let onAddSpool: () -> Void

    @Environment(\.dismiss) private var dismiss
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize

    private var description: String {
        message ?? "\"\(code)\" isn't a spool label, a filament barcode, or a code PrintFarmer can remember. "
            + "You can still add the spool manually."
    }

    var body: some View {
        NavigationStack {
            Group {
                if dynamicTypeSize.isAccessibilitySize {
                    accessibilitySizeContent
                } else {
                    ContentUnavailableView {
                        Label(title, systemImage: "questionmark.circle")
                    } description: {
                        Text(description)
                    } actions: {
                        addSpoolButton {
                            Label("Add Spool", systemImage: "plus.circle")
                        }
                    }
                    .unavailableContentScrollHost()
                }
            }
            .navigationTitle(message == nil ? "Unrecognized" : "Not Found")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.inline)
            #endif
            .opaqueDismissToolbarItem("Done", isPresented: !dynamicTypeSize.isAccessibilitySize) { dismiss() }
        }
    }

    /// At accessibility sizes the explanation can run past the screen, so the
    /// actions can't follow it: Add Spool comes right after the title, and
    /// Done stays pinned in an opaque footer while the explanation scrolls.
    /// The decorative icon is dropped to keep both on the first screen.
    private var accessibilitySizeContent: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                Text(title)
                    .font(.title2.bold())
                    .foregroundStyle(Color.pfTextPrimary)
                    .accessibilityAddTraits(.isHeader)
                addSpoolButton {
                    Label("Add Spool", systemImage: "plus.circle")
                        .frame(maxWidth: .infinity, minHeight: 44)
                }
                Text(description)
                    .foregroundStyle(Color.pfTextSecondary)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding()
        }
        .scrollBounceBehavior(.basedOnSize)
        .safeAreaInset(edge: .bottom, spacing: 0) {
            Button { dismiss() } label: {
                Text("Done")
                    .font(.body)
                    .frame(maxWidth: .infinity, minHeight: 44)
            }
            .buttonStyle(.bordered)
            .tint(Color.pfTextPrimary)
            .accessibilityIdentifier("scan.unrecognized.done")
            .padding()
            .background(.background)
            .overlay(alignment: .top) { Divider() }
        }
    }

    private func addSpoolButton<Content: View>(@ViewBuilder label: () -> Content) -> some View {
        Button(action: onAddSpool, label: label)
            .buttonStyle(.borderedProminent)
            .tint(Color.pfButtonPrimary)
            .foregroundStyle(Color.pfButtonPrimaryText)
            .accessibilityIdentifier("scan.unrecognized.addSpool")
    }
}
