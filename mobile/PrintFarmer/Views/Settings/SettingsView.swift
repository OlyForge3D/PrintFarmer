import SwiftUI

struct SettingsView: View {
    @Environment(AuthViewModel.self) private var authViewModel
    @Environment(ServiceContainer.self) private var services
    @Environment(ServerRegistry.self) private var serverRegistry
    @Environment(ThemeManager.self) private var themeManager
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @Environment(\.layoutDirection) private var layoutDirection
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

        let themePicker = Picker(selection: $themeManager.themeMode) {
            ForEach(ThemeMode.allCases) { mode in
                Label(mode.displayName, systemImage: mode.icon)
                    .tag(mode)
            }
        } label: {
            DynamicTypeText(text: "Theme")
        }
        .accessibilityLabel("Theme")
        .accessibilityValue(themeManager.themeMode.displayName)
        let formatPicker = Picker(selection: $nfcTagFormat) {
            ForEach(NFCTagFormat.allCases) { format in
                Text(format.rawValue).tag(format)
            }
        } label: {
            DynamicTypeText(text: "Write Format")
        }
        .accessibilityLabel("Write Format")
        .accessibilityValue(nfcTagFormat.rawValue)
        return List {
                Section {
                    if dynamicTypeSize.isAccessibilitySize {
                        themePicker.pickerStyle(.navigationLink)
                    } else {
                        themePicker
                    }
                } header: {
                    Text("Appearance").foregroundStyle(Color.pfTextSecondary)
                }

                Section {
                    if dynamicTypeSize.isAccessibilitySize {
                        formatPicker.pickerStyle(.navigationLink)
                    } else {
                        formatPicker
                    }

                    DynamicTypeText(text: nfcTagFormat.description, textColor: UIColor(Color.pfTextPrimary))
                } header: {
                    Text("NFC Tags").foregroundStyle(Color.pfTextSecondary)
                }

                Section {
                    if let user = authViewModel.currentUser {
                        setting("Username", value: user.username)
                        setting("Email", value: user.email)

                        if !user.roles.isEmpty {
                            setting("Roles", value: user.roles.joined(separator: ", "))
                        }
                    }

                    Button("Sign Out", role: .destructive) {
                        showLogoutConfirmation = true
                    }
                    .foregroundStyle(Color.pfError)
                } header: {
                    Text("Account").foregroundStyle(Color.pfTextSecondary)
                }

                Section {
                    if let activeServer = serverRegistry.activeServer {
                        setting("Active", value: activeServer.displayName)
                        setting("API URL", value: activeServer.normalizedURLString)
                    } else {
                        setting("API URL", value: "Not configured")
                    }
                } header: {
                    Text("Server").foregroundStyle(Color.pfTextSecondary)
                }

                Section {
                    setting("Version", value: AppConfig.appVersion)
                    setting("Build", value: AppConfig.buildNumber)
                    Link(destination: URL(string: "https://olyforge3d.github.io/PrintFarmer/privacy/")!) {
                        DynamicTypeText(text: "Privacy Policy", textColor: UIColor(Color.pfTabSelected))
                    }
                } header: {
                    Text("About").foregroundStyle(Color.pfTextSecondary)
                }

                #if DEBUG
                if CommandLine.arguments.contains("--uitesting-edge-contrast-fixture") {
                    // UI tests only (#4277): a deliberately low-contrast row the edge-aware audit must
                    // still fail, below a spacer so it can straddle the screen edge on every device.
                    Section {
                        Color.clear.frame(height: 1_200).accessibilityHidden(true)
                        Text("Edge contrast fixture").foregroundStyle(Color(white: 0.85))
                            .accessibilityIdentifier("settings.edgeContrastFixture")
                    }
                }
                #endif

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
        .accessibilityIdentifier("settings.list")
        .font(.body)
        .tint(Color.pfTabSelected)
        .navigationTitle("Settings")
        #if os(iOS)
        .contentMargins(.top, 20, for: .scrollContent)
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
    }

    private func setting(_ title: String, value: String) -> some View {
        LabeledContent {
            DynamicTypeText(
                text: value, textColor: UIColor(Color.pfTextSecondary),
                alignment: dynamicTypeSize.isAccessibilitySize ? .natural : (layoutDirection == .rightToLeft ? .left : .right)
            )
        } label: {
            DynamicTypeText(text: title)
        }
        .accessibilityElement(children: .combine)
        .accessibilityLabel(title)
        .accessibilityValue(value)
    }
}
