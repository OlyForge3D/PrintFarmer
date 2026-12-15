import SwiftUI

enum RootNavigationChrome {
    static let minimumTouchTarget: CGFloat = 44
    static let serverSwitcherIdentifier = "navigation.serverSwitcher"
    static let accountButtonIdentifier = "navigation.account"
    static let accountContainerIdentifier = "account.root"
}

/// Only the outermost sheet inside a retained tab owns the route barrier.
/// Global Scan and regular-width presentations have no compact sheet router.
private struct TabSheetHost<Presented: View>: View {
    @Environment(\.compactSheetRouter) private var router
    @State private var id = UUID()
    let presentation: (@escaping () -> Void, @escaping () -> Void) -> Presented

    var body: some View {
        presentation({ router?.tabSheetPresented(id) }, { router?.tabSheetDismissed(id) })
    }
}

extension View {
    @MainActor
    @ViewBuilder
    func iPadFullScreenSheet<SheetContent: View>(
        isPresented: Binding<Bool>,
        onDismiss: (() -> Void)? = nil,
        @ViewBuilder content: @escaping () -> SheetContent
    ) -> some View {
        if UIDevice.current.userInterfaceIdiom == .pad {
            fullScreenCover(isPresented: isPresented, onDismiss: onDismiss, content: content)
        } else {
            sheet(isPresented: isPresented, onDismiss: onDismiss, content: content)
        }
    }

    @MainActor
    @ViewBuilder
    func iPadFullScreenSheet<Item: Identifiable, SheetContent: View>(
        item: Binding<Item?>,
        onDismiss: (() -> Void)? = nil,
        @ViewBuilder content: @escaping (Item) -> SheetContent
    ) -> some View {
        if UIDevice.current.userInterfaceIdiom == .pad {
            fullScreenCover(item: item, onDismiss: onDismiss, content: content)
        } else {
            sheet(item: item, onDismiss: onDismiss, content: content)
        }
    }

    @MainActor
    func tabFullScreenSheet<SheetContent: View>(
        isPresented: Binding<Bool>,
        onDismiss: (() -> Void)? = nil,
        @ViewBuilder content: @escaping () -> SheetContent
    ) -> some View {
        TabSheetHost { appeared, dismissed in
            self.iPadFullScreenSheet(isPresented: isPresented, onDismiss: {
                onDismiss?()
                dismissed()
            }) {
                content().environment(\.compactSheetRouter, nil).onAppear(perform: appeared)
            }
        }
    }

    @MainActor
    @ViewBuilder
    func tabSheet<Item: Identifiable, SheetContent: View>(
        item: Binding<Item?>,
        fullScreenOnPad: Bool = false,
        onDismiss: (() -> Void)? = nil,
        @ViewBuilder content: @escaping (Item) -> SheetContent
    ) -> some View {
        TabSheetHost { appeared, dismissed in
            let finish = {
                onDismiss?()
                dismissed()
            }
            let presented = { (value: Item) in
                content(value).environment(\.compactSheetRouter, nil).onAppear(perform: appeared)
            }
            return Group {
                if fullScreenOnPad {
                    self.iPadFullScreenSheet(item: item, onDismiss: finish, content: presented)
                } else {
                    self.sheet(item: item, onDismiss: finish, content: presented)
                }
            }
        }
    }

    func rootNavigationChrome(
        for tab: AppTab
    ) -> some View {
        modifier(
            RootNavigationChromeModifier(
                tab: tab,
                screenActions: EmptyView()
            )
        )
    }

    func rootNavigationChrome<ScreenActions: View>(
        for tab: AppTab,
        @ViewBuilder screenActions: () -> ScreenActions
    ) -> some View {
        modifier(
            RootNavigationChromeModifier(
                tab: tab,
                screenActions: screenActions()
            )
        )
    }
}

private struct RootNavigationChromeModifier<ScreenActions: View>: ViewModifier {
    @Environment(AppRouter.self) private var router
    @Environment(\.horizontalSizeClass) private var sizeClass

    let tab: AppTab
    let screenActions: ScreenActions

    func body(content: Content) -> some View {
        navigationContent(content)
            .toolbar {
                if sizeClass == .regular && router.isAtRoot(tab) {
                    ToolbarItem(placement: .topBarTrailing) {
                        screenActions
                    }
                    ToolbarItem(placement: .topBarTrailing) {
                        accountButton
                    }
                }
            }
            .toolbarBackground(Color.pfBackground, for: .navigationBar)
            .toolbarBackground(.visible, for: .navigationBar)
    }

    @ViewBuilder
    private func navigationContent<Content: View>(_ content: Content) -> some View {
        if sizeClass == .compact && router.isAtRoot(tab) {
            content
                .toolbar(.hidden, for: .navigationBar)
                .safeAreaInset(edge: .top, spacing: 0) {
                    compactHeader
                }
        } else {
            content
        }
    }

    private var compactHeader: some View {
        HStack(spacing: 12) {
            Text(tab.title)
                .font(.title2.weight(.semibold))
                .fixedSize(horizontal: false, vertical: true)
                .foregroundStyle(Color.pfTextPrimary)
                .accessibilityAddTraits(.isHeader)
                .accessibilityIdentifier("navigation.title")
            Spacer(minLength: 8)
            screenActions
            accountButton
        }
        .padding(.horizontal, 16)
        .frame(minHeight: 52)
        .background(Color.pfBackground)
    }

    private var accountButton: some View {
        NavigationLink(value: AppDestination.account) {
            Image(systemName: "person.crop.circle")
                .font(.system(size: 18))
                .foregroundStyle(Color.pfTextSecondary)
                .frame(width: 32, height: 32)
                .background(Color.pfBackgroundTertiary, in: Circle())
                .overlay {
                    Circle().strokeBorder(Color.pfBorder, lineWidth: 1)
                }
                .frame(
                    width: RootNavigationChrome.minimumTouchTarget,
                    height: RootNavigationChrome.minimumTouchTarget
                )
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel("Account")
        .accessibilityHint("Opens notifications, settings, servers, and offline activity.")
        .accessibilityIdentifier(RootNavigationChrome.accountButtonIdentifier)
    }
}
