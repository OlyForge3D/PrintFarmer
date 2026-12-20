import SwiftUI

struct ServersView: View {
    @Environment(ServerRegistry.self) private var registry
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @State private var viewModel: ServerManagementViewModel?
    @State private var showingAddServer = false
    @State private var editingServer: RegisteredServer?
    @State private var deletingServer: RegisteredServer?

    var body: some View {
        Group {
            if let viewModel {
                serverList(viewModel)
            } else {
                ProgressView()
            }
        }
        .navigationTitle("Servers")
        #if os(iOS)
        .navigationBarTitleDisplayMode(titleDisplayMode)
        #endif
        .toolbar {
            ToolbarItem(placement: .topBarTrailing) {
                Button {
                    showingAddServer = true
                } label: {
                    Label("Add Server", systemImage: "plus")
                }
            }
        }
        .task {
            if viewModel == nil {
                viewModel = ServerManagementViewModel(registry: registry)
            }
        }
        .tabFullScreenSheet(isPresented: $showingAddServer, onDismiss: {
            viewModel?.resetTransientEditorState()
        }) {
            NavigationStack {
                if let viewModel {
                    ServerEditorView(viewModel: viewModel, mode: .add)
                }
            }
        }
        .tabSheet(item: $editingServer, fullScreenOnPad: true, onDismiss: {
            viewModel?.resetTransientEditorState()
        }) { server in
            NavigationStack {
                if let viewModel {
                    ServerEditorView(viewModel: viewModel, mode: .edit(server))
                }
            }
        }
        .confirmationDialog(
            "Delete Server?",
            isPresented: Binding(
                get: { deletingServer != nil },
                set: { if !$0 { deletingServer = nil } }
            ),
            titleVisibility: .visible,
            presenting: deletingServer
        ) { server in
            Button("Delete \(server.displayName)", role: .destructive) {
                Task { await viewModel?.delete(server) }
                deletingServer = nil
            }
            Button("Cancel", role: .cancel) { deletingServer = nil }
        } message: { server in
            Text(deleteMessage(for: server))
        }
    }

    #if os(iOS)
    private var titleDisplayMode: NavigationBarItem.TitleDisplayMode {
        // On iOS 27.2, changing title modes during live text resizing shifts the List.
        if #available(iOS 27.2, *) {
            return .inline
        }
        return dynamicTypeSize.isAccessibilitySize ? .large : .inline
    }
    #endif

    @ViewBuilder
    private func serverList(_ viewModel: ServerManagementViewModel) -> some View {
        if viewModel.servers.isEmpty {
            ContentUnavailableView {
                Label("No Servers", systemImage: "server.rack")
            } description: {
                Text("Add a PrintFarmer server before signing in.")
            } actions: {
                Button("Add Server") { showingAddServer = true }
                    .buttonStyle(.borderedProminent)
            }
            .accessibilityIdentifier("serversEmptyState")
        } else {
            List {
                Section {
                    ForEach(viewModel.servers) { server in
                        ServerRow(
                            server: server,
                            isActive: server.id == viewModel.activeServerID,
                            lastCheckedText: viewModel.lastCheckedText(for: server)
                        )
                        .swipeActions(edge: .trailing, allowsFullSwipe: false) {
                            Button(role: .destructive) {
                                deletingServer = server
                            } label: {
                                Label("Delete", systemImage: "trash")
                            }

                            Button {
                                editingServer = server
                            } label: {
                                Label("Edit", systemImage: "pencil")
                            }
                            .tint(.blue)
                        }
                        .swipeActions(edge: .leading, allowsFullSwipe: true) {
                            if server.id != viewModel.activeServerID {
                                Button {
                                    viewModel.switchToServer(server)
                                } label: {
                                    Label("Switch", systemImage: "checkmark.circle")
                                }
                                .tint(.green)
                            }
                        }
                        .contextMenu {
                            if server.id != viewModel.activeServerID {
                                Button {
                                    viewModel.switchToServer(server)
                                } label: {
                                    Label("Switch to Server", systemImage: "checkmark.circle")
                                }
                            }
                            Button {
                                editingServer = server
                            } label: {
                                Label("Edit", systemImage: "pencil")
                            }
                            Button(role: .destructive) {
                                deletingServer = server
                            } label: {
                                Label("Delete", systemImage: "trash")
                            }
                        }
                    }
                } footer: {
                    Text("Switching changes the active server selection. Runtime service rebinding is handled by the multi-server runtime layer.")
                        .font(.body)
                        .foregroundStyle(Color.pfTextPrimary)
                        .fixedSize(horizontal: false, vertical: true)
                }

                if let errorMessage = viewModel.errorMessage {
                    Section {
                        Label(errorMessage, systemImage: "exclamationmark.triangle")
                            .foregroundStyle(Color.pfError)
                            .accessibilityIdentifier("serverManagementError")
                    }
                }
            }
            .accessibilityIdentifier("serversList")
        }
    }

    private func deleteMessage(for server: RegisteredServer) -> String {
        if server.id == viewModel?.activeServerID {
            if (viewModel?.servers.count ?? 0) > 1 {
                return "This is the active server. Deleting it will switch to another registered server."
            }
            return "This is the only server. Deleting it will return you to the add-server screen before login."
        }
        return "This server will be removed from this device."
    }
}

private struct ServerRow: View {
    let server: RegisteredServer
    let isActive: Bool
    let lastCheckedText: String
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize

    var body: some View {
        let layout = dynamicTypeSize.isAccessibilitySize
            ? AnyLayout(VStackLayout(alignment: .leading, spacing: 8))
            : AnyLayout(HStackLayout(alignment: .top, spacing: 12))
        layout {
            Image(systemName: isActive ? "checkmark.circle.fill" : "server.rack")
                .foregroundStyle(isActive ? Color.pfSuccess : .secondary)
                .imageScale(.large)
                .accessibilityHidden(true)

            VStack(alignment: .leading, spacing: 6) {
                let titleLayout = dynamicTypeSize.isAccessibilitySize
                    ? AnyLayout(VStackLayout(alignment: .leading, spacing: 4))
                    : AnyLayout(HStackLayout(alignment: .firstTextBaseline, spacing: 8))
                titleLayout {
                    Text(server.displayName)
                        .font(.headline)
                        .fixedSize(horizontal: false, vertical: true)
                    if isActive {
                        Text("Active")
                            .font(.body.weight(.semibold))
                            .padding(.horizontal, 8)
                            .padding(.vertical, 3)
                            .background(Color.pfSuccess.opacity(0.15), in: Capsule())
                            .foregroundStyle(Color.pfTextPrimary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }

                Text(server.normalizedURLString)
                    .font(.body)
                    .foregroundStyle(Color.pfTextPrimary)
                    .textSelection(.enabled)
                    .fixedSize(horizontal: false, vertical: true)

                HStack(spacing: 6) {
                    Image(systemName: healthIcon)
                        .foregroundStyle(healthColor)
                        .accessibilityHidden(true)
                    Text(lastCheckedText)
                        .font(.body)
                        .foregroundStyle(Color.pfTextPrimary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
        .accessibilityElement(children: .combine)
        .accessibilityLabel(accessibilityLabel)
    }

    private var healthIcon: String {
        switch server.lastKnownStatus {
        case "Reachable": "checkmark.seal"
        case "Unreachable": "exclamationmark.triangle"
        default: "clock"
        }
    }

    private var healthColor: Color {
        switch server.lastKnownStatus {
        case "Reachable": Color.pfSuccess
        case "Unreachable": Color.pfWarning
        default: .secondary
        }
    }

    private var accessibilityLabel: String {
        "\(server.displayName), \(server.normalizedURLString), \(isActive ? "active server" : "inactive server"), \(lastCheckedText)"
    }
}

struct ServerEditorView: View {
    enum PresentationMode {
        case add
        case edit(RegisteredServer)
    }

    @Environment(\.dismiss) private var dismiss
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @Bindable var viewModel: ServerManagementViewModel
    let mode: PresentationMode
    let showsCancel: Bool
    let showsNavigationTitle: Bool
    let showsIntroduction: Bool
    @State private var saveTask: Task<Void, Never>?
    @State private var healthTask: Task<Void, Never>?
    @State private var pinRecord: CertificatePinRecord?
    @State private var showingForgetCertificate = false
    @FocusState private var focusedField: Field?

    init(
        viewModel: ServerManagementViewModel,
        mode: PresentationMode,
        showsCancel: Bool = true,
        showsNavigationTitle: Bool = true,
        showsIntroduction: Bool = false
    ) {
        self.viewModel = viewModel
        self.mode = mode
        self.showsCancel = showsCancel
        self.showsNavigationTitle = showsNavigationTitle
        self.showsIntroduction = showsIntroduction
    }

    private enum Field: Hashable {
        case name, url
    }

    var body: some View {
        Form {
            if showsCancel && dynamicTypeSize.isAccessibilitySize {
                Section {
                    Button { dismiss() } label: {
                        Text("Cancel")
                            .font(.body)
                            .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
                    }
                    .buttonStyle(.bordered)
                    .tint(Color.pfTextPrimary)
                    .accessibilityIdentifier("serverEditor.cancel")
                }
            }
            if showsIntroduction {
                Section {
                    Image(systemName: "server.rack")
                        .font(.system(size: 48))
                        .foregroundStyle(Color.pfAccent)
                        .accessibilityHidden(true)
                        .frame(maxWidth: .infinity)
                    Text("Add Your First Server")
                        .font(.title.bold())
                        .multilineTextAlignment(.center)
                        .fixedSize(horizontal: false, vertical: true)
                        .frame(maxWidth: .infinity)
                    Text("Register a PrintFarmer server before signing in. You can add more servers later from Settings.")
                        .font(.body)
                        .foregroundStyle(.secondary)
                        .multilineTextAlignment(.center)
                        .fixedSize(horizontal: false, vertical: true)
                        .frame(maxWidth: .infinity)
                }
                .listRowSeparator(.hidden)
                .listRowBackground(Color.clear)
            }
            Section {
                TextField("Display Name", text: $viewModel.displayName)
                    .textContentType(.organizationName)
                    .focused($focusedField, equals: .name)
                    .submitLabel(.next)
                    .onSubmit { focusedField = .url }
                    .accessibilityIdentifier("serverNameField")

                TextField("Server URL", text: $viewModel.serverURL)
                    .textContentType(.URL)
                    .autocorrectionDisabled()
                    #if os(iOS)
                    .textInputAutocapitalization(.never)
                    .keyboardType(.URL)
                    #endif
                    .focused($focusedField, equals: .url)
                    .submitLabel(.done)
                    .onSubmit { focusedField = nil }
                    .accessibilityIdentifier("serverURLField")
            } header: {
                Text("Server")
            } footer: {
                if let error = viewModel.formValidationError {
                    if showsIntroduction {
                        DynamicTypeText(text: error, textColor: UIColor(Color.pfError))
                    } else {
                        Text(error)
                            .foregroundStyle(Color.pfError)
                    }
                } else {
                    Text("Example: https://print.example.com")
                        .fixedSize(horizontal: false, vertical: true)
                    if let normalized = viewModel.normalizedURLString {
                        Text("Will connect to \(normalized).")
                    }
                }
            }

            Section {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Reachability")
                        .font(.headline)
                    let layout = dynamicTypeSize.isAccessibilitySize
                        ? AnyLayout(VStackLayout(alignment: .leading, spacing: 8))
                        : AnyLayout(HStackLayout(spacing: 8))
                    layout {
                        healthStatusLabel
                        Button {
                            healthTask?.cancel()
                            healthTask = Task { await viewModel.checkHealth() }
                        } label: {
                            Text("Check")
                                .foregroundStyle(
                                    viewModel.formValidationError == nil && viewModel.healthState != .checking
                                        ? Color.pfTextPrimary : Color.pfTextSecondary
                                )
                                .frame(
                                    minWidth: 44,
                                    maxWidth: dynamicTypeSize.isAccessibilitySize ? .infinity : nil,
                                    minHeight: 44
                                )
                        }
                        .buttonStyle(ServerSaveButtonStyle())
                        .disabled(viewModel.formValidationError != nil || viewModel.healthState == .checking)
                        .accessibilityIdentifier("checkServerHealthButton")
                    }
                    Text("PrintFarmer checks /health and /healthz. Any server HTTP response counts as reachable; network failures are shown here.")
                        .font(.body)
                        .foregroundStyle(Color.pfTextPrimary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }

            if let pinRecord {
                Section {
                    Text(CertificateFingerprint.display(pinRecord.spkiSHA256))
                        .font(.system(.body, design: .monospaced))
                        .textSelection(.enabled)
                        .speechSpellsOutCharacters()
                        .accessibilityLabel("SHA-256 public-key fingerprint \(CertificateFingerprint.display(pinRecord.spkiSHA256))")
                    LabeledContent("Confirmed") {
                        Text(pinRecord.confirmedAt.formatted(date: .abbreviated, time: .shortened))
                    }
                    Button("Forget Trusted Certificate", role: .destructive) {
                        showingForgetCertificate = true
                    }
                    .accessibilityIdentifier("forgetTrustedCertificateButton")
                } header: {
                    Text("Trusted Certificate")
                } footer: {
                    Text("Forget this certificate only after independently verifying that the server certificate was intentionally replaced. The next connection will require confirmation.")
                }
            }

            if let errorMessage = viewModel.errorMessage {
                Section {
                    Label(errorMessage, systemImage: "exclamationmark.triangle")
                        .foregroundStyle(Color.pfError)
                        .accessibilityIdentifier("serverEditorError")
                }
            }
        }
        .safeAreaInset(edge: .bottom, spacing: 0) {
            Button {
                focusedField = nil
                saveTask?.cancel()
                saveTask = Task {
                    if await viewModel.save() {
                        dismiss()
                    }
                }
            } label: {
                Text("Save")
                    .font(.body.weight(.semibold))
                    .fullWidthActionButton(prominence: .prominent)
                    .foregroundStyle(viewModel.canSave ? Color.white : Color.pfTextSecondary)
                    .background(
                        viewModel.canSave ? Color.pfButtonPrimary : Color.pfBackgroundTertiary,
                        in: RoundedRectangle(cornerRadius: 10)
                    )
            }
            .buttonStyle(ServerSaveButtonStyle())
            .disabled(!viewModel.canSave)
            .accessibilityIdentifier("saveServerButton")
            .padding()
            .background(Color.pfBackground)
        }
        .navigationTitle(showsNavigationTitle ? title : "")
        .navigationBarTitleDisplayMode(dynamicTypeSize.isAccessibilitySize ? .large : .inline)
        .toolbar {
            if showsCancel && !dynamicTypeSize.isAccessibilitySize {
                ToolbarItem(placement: .cancellationAction) {
                    Button { dismiss() } label: {
                        Text("Cancel")
                            .font(.body)
                    }
                }
            }
        }
        .onAppear(perform: prepare)
        .onDisappear {
            saveTask?.cancel()
            healthTask?.cancel()
            viewModel.resetTransientEditorState()
        }
        .alert("Forget Trusted Certificate?", isPresented: $showingForgetCertificate) {
            Button("Forget Certificate", role: .destructive) {
                guard let endpoint = pinRecord?.endpoint,
                      CertificatePinStore().delete(endpoint: endpoint) else {
                    viewModel.errorMessage = "The trusted certificate could not be removed."
                    return
                }
                pinRecord = nil
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("Only continue if you intend to verify a replacement certificate on the next connection.")
        }
    }

    @ViewBuilder
    private var healthStatusLabel: some View {
        switch viewModel.healthState {
        case .notChecked:
            reachabilityLabel("Not checked", systemImage: "clock", color: .pfTextSecondary)
        case .checking:
            Label {
                Text("Checking…")
                    .font(.body)
                    .foregroundStyle(Color.pfTextPrimary)
            } icon: {
                ProgressView()
            }
        case .reachable(let message):
            reachabilityLabel(message, systemImage: "checkmark.seal", color: .pfSuccess)
        case .unreachable(let message):
            reachabilityLabel(message, systemImage: "exclamationmark.triangle", color: .pfWarning)
        }
    }

    private func reachabilityLabel(_ text: String, systemImage: String, color: Color) -> some View {
        Label {
            Text(text)
                .font(.body)
                .foregroundStyle(Color.pfTextPrimary)
                .fixedSize(horizontal: false, vertical: true)
        } icon: {
            Image(systemName: systemImage)
                .foregroundStyle(color)
                .accessibilityHidden(true)
        }
    }

    private var title: String {
        switch mode {
        case .add: "Add Server"
        case .edit: "Edit Server"
        }
    }

    private func prepare() {
        switch mode {
        case .add:
            viewModel.prepareForAdd()
        case .edit(let server):
            viewModel.prepareForEdit(server)
            if server.baseURL.scheme?.lowercased() == "https",
               let host = server.baseURL.host,
               let endpoint = NetworkHostClassifier.endpointKey(host: host, port: server.baseURL.port) {
                pinRecord = CertificatePinStore().load(endpoint: endpoint)
            }
        }
    }
}

private struct ServerSaveButtonStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .opacity(configuration.isPressed ? 0.7 : 1)
    }
}

struct AddFirstServerView: View {
    @Environment(ServerRegistry.self) private var registry
    @State private var viewModel: ServerManagementViewModel?

    var body: some View {
        NavigationStack {
            Group {
                if let viewModel {
                    ServerEditorView(
                        viewModel: viewModel,
                        mode: .add,
                        showsCancel: false,
                        showsNavigationTitle: false,
                        showsIntroduction: true
                    )
                } else {
                    ProgressView()
                }
            }
            .navigationTitle("Server Setup")
            .navigationBarTitleDisplayMode(.inline)
            .task {
                if viewModel == nil {
                    viewModel = ServerManagementViewModel(registry: registry)
                }
            }
        }
        .accessibilityIdentifier("addFirstServerView")
    }
}
