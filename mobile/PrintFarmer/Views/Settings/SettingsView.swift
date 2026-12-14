import SwiftUI
import os

struct SettingsView: View {
    @Environment(AuthViewModel.self) private var authViewModel
    @Environment(ServiceContainer.self) private var services
    @Environment(ServerRegistry.self) private var serverRegistry
    @Environment(ThemeManager.self) private var themeManager
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    private let ownsNavigationStack: Bool
    @AppStorage("nfcTagFormat") private var nfcTagFormat: NFCTagFormat = .openPrintTag
    @State private var showLogoutConfirmation = false
    @State private var logoutTask: Task<Void, Never>?

    init(ownsNavigationStack: Bool = true) {
        self.ownsNavigationStack = ownsNavigationStack
    }

    var body: some View {
        Group {
            if ownsNavigationStack {
                NavigationStack {
                    screenContent
                        .navigationDestination(for: AppDestination.self) { destination in
                            destinationView(for: destination)
                        }
                }
            } else {
                screenContent
            }
        }
    }

    private var screenContent: some View {
        @Bindable var themeManager = themeManager

        let themePicker = Picker("Theme", selection: $themeManager.themeMode) {
            ForEach(ThemeMode.allCases) { mode in
                Label(mode.displayName, systemImage: mode.icon)
                    .tag(mode)
            }
        }
        let formatPicker = Picker("Write Format", selection: $nfcTagFormat) {
            ForEach(NFCTagFormat.allCases) { format in
                Text(format.rawValue).tag(format)
            }
        }
        return List {
                Section("Appearance") {
                    if dynamicTypeSize.isAccessibilitySize {
                        themePicker.pickerStyle(.navigationLink)
                    } else {
                        themePicker
                    }
                }

                Section {
                    if dynamicTypeSize.isAccessibilitySize {
                        formatPicker.pickerStyle(.navigationLink)
                    } else {
                        formatPicker
                    }

                    Text(nfcTagFormat.description)
                        .font(.body)
                        .foregroundStyle(Color.pfTextPrimary)
                } header: {
                    Text("NFC Tags")
                }

                Section("Account") {
                    if let user = authViewModel.currentUser {
                        LabeledContent("Username", value: user.username)
                        LabeledContent("Email", value: user.email)

                        if !user.roles.isEmpty {
                            LabeledContent("Roles", value: user.roles.joined(separator: ", "))
                        }
                    }

                    Button("Sign Out", role: .destructive) {
                        showLogoutConfirmation = true
                    }
                }

                Section("Server") {
                    if let activeServer = serverRegistry.activeServer {
                        LabeledContent("Active", value: activeServer.displayName)
                        LabeledContent("API URL", value: activeServer.normalizedURLString)
                    } else {
                        LabeledContent("API URL", value: "Not configured")
                    }

                }

                Section("About") {
                    LabeledContent("Version", value: AppConfig.appVersion)
                    LabeledContent("Build", value: AppConfig.buildNumber)
                    Link("Privacy Policy", destination: URL(string: "https://olyforge3d.github.io/PrintFarmer/privacy/")!)
                }

                if DemoMode.shared.isActive {
                    Section {
                        Button(role: .destructive) {
                            logoutTask = Task { await authViewModel.exitDemoMode() }
                        } label: {
                            Label("Exit Demo Mode", systemImage: "arrow.left.circle")
                        }
                    } footer: {
                        Text("Return to login and connect with real credentials.")
                    }
                }
        }
        .font(.body)
        .navigationTitle("Settings")
        #if os(iOS)
        .navigationBarTitleDisplayMode(dynamicTypeSize.isAccessibilitySize ? .large : .inline)
        #endif
        .task {
            await services.capabilitiesService.refresh()
        }
        .confirmationDialog("Sign Out?", isPresented: $showLogoutConfirmation, titleVisibility: .visible) {
            Button("Sign Out", role: .destructive) {
                logoutTask = Task { await authViewModel.logout() }
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("You will need to sign in again to access your print farm.")
        }
        .onDisappear { logoutTask?.cancel() }
        .onAppear { traceSettingsTypography("appear") }
        .onChange(of: dynamicTypeSize) { _, _ in traceSettingsTypography("environment-change") }
        .onReceive(NotificationCenter.default.publisher(for: UIContentSizeCategory.didChangeNotification)) { event in
            traceSettingsTypography("notification \(String(describing: event.userInfo))")
        }
    }

    private func traceSettingsTypography(_ stage: String) {
        guard ProcessInfo.processInfo.arguments.contains("--uitesting-settings-diagnostic") else { return }
        let logger = Logger(subsystem: "com.olyforge3d.printfarmer.settings-diagnostic", category: "Typography")
        logger.notice("stage=\(stage, privacy: .public) swiftUI=\(String(describing: dynamicTypeSize), privacy: .public)")
        func visit(_ view: UIView) {
            if let parent = view.superview,
               parent.traitCollection.preferredContentSizeCategory != view.traitCollection.preferredContentSizeCategory {
                let boundary = "trait-boundary parent=\(type(of: parent)) category=\(parent.traitCollection.preferredContentSizeCategory.rawValue) child=\(type(of: view)) category=\(view.traitCollection.preferredContentSizeCategory.rawValue)"
                logger.notice("\(boundary, privacy: .public)")
            }
            if let label = view as? UILabel, let text = label.text {
                let details = "text=\(text) frame=\(label.convert(label.bounds, to: nil)) font=\(label.font.pointSize) adjusts=\(label.adjustsFontForContentSizeCategory) trait=\(label.traitCollection.preferredContentSizeCategory.rawValue) hidden=\(label.isHidden) alpha=\(label.alpha)"
                logger.notice("\(details, privacy: .public)")
            }
            for child in view.subviews { visit(child) }
        }
        for scene in UIApplication.shared.connectedScenes.compactMap({ $0 as? UIWindowScene }) {
            logger.notice("scene-category=\(scene.traitCollection.preferredContentSizeCategory.rawValue, privacy: .public) body-font=\(UIFont.preferredFont(forTextStyle: .body, compatibleWith: scene.traitCollection).pointSize)")
            for window in scene.windows {
                logger.notice("window-category=\(window.traitCollection.preferredContentSizeCategory.rawValue, privacy: .public)")
                visit(window)
            }
        }
    }
}
