import SwiftUI

/// A custom button style that provides Apple HIG-compliant touch targets for full-width action buttons.
/// Minimum 44pt height per Apple Human Interface Guidelines, with options for prominent actions.
struct ActionButtonStyle: ButtonStyle {
    enum Size {
        case standard  // 44pt - minimum HIG compliance
        case prominent // 50pt - for primary actions that need extra emphasis
        
        var height: CGFloat {
            switch self {
            case .standard: return 44
            case .prominent: return 50
            }
        }
    }
    
    let size: Size
    
    init(size: Size = .standard) {
        self.size = size
    }
    
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .frame(minHeight: size.height)
            .opacity(configuration.isPressed ? 0.7 : 1.0)
    }
}

/// View modifier to apply full-width action button styling with proper touch targets
struct FullWidthActionButton: ViewModifier {
    enum Prominence {
        case standard  // 44pt height
        case prominent // 50pt height for primary actions
    }
    
    let prominence: Prominence
    
    func body(content: Content) -> some View {
        content
            .frame(maxWidth: .infinity)
            .frame(minHeight: prominence == .prominent ? 50 : 44)
    }
}

extension View {
    /// Applies full-width action button styling with Apple HIG-compliant touch targets.
    /// - Parameter prominence: Use `.prominent` for primary actions (50pt), `.standard` for secondary (44pt)
    func fullWidthActionButton(prominence: FullWidthActionButton.Prominence = .standard) -> some View {
        modifier(FullWidthActionButton(prominence: prominence))
    }
}

/// #4160: an ordinary navigation-bar dismiss action drawn on its own opaque,
/// adaptive fill, so its label contrast never depends on the glass or content
/// behind the bar. The fill is close to grouped backgrounds, so a 1 pt edge
/// keeps the control's shape visible. It keeps the standard cancellation
/// placement, the label as its accessibility name and a 44 × 44 pt target,
/// and is present only while `isPresented`.
struct OpaqueDismissToolbarItem: ViewModifier {
    let title: LocalizedStringKey
    let isPresented: Bool
    let action: () -> Void

    @ViewBuilder
    func body(content: Content) -> some View {
        if #available(iOS 26.0, *) {
            // The fill replaces the shared glass rather than sitting inside it.
            content.toolbar {
                if isPresented {
                    ToolbarItem(placement: .cancellationAction) { button }
                        .sharedBackgroundVisibility(.hidden)
                }
            }
        } else {
            content.toolbar {
                if isPresented {
                    ToolbarItem(placement: .cancellationAction) { button }
                }
            }
        }
    }

    private var button: some View {
        Button(action: action) {
            Text(title)
                .font(.body)
                .fixedSize(horizontal: true, vertical: false)
        }
        .buttonStyle(OpaqueDismissButtonStyle())
        .hoverEffect(.highlight)
        // iOS 27 otherwise proposes a 44 × 44 bar-item square, clipping the capsule.
        .fixedSize()
    }
}

/// Keeps the capsule opaque while pressed, so content under the bar never shows
/// through the label, and strengthens the edge under Increase Contrast.
struct OpaqueDismissButtonStyle: ButtonStyle {
    static func fill(isPressed: Bool) -> Color {
        isPressed ? .pfBorder : .pfBackgroundTertiary
    }

    static func edge(contrast: ColorSchemeContrast) -> Color {
        contrast == .increased ? .pfTextSecondary : .pfBorderLight
    }

    func makeBody(configuration: Configuration) -> some View {
        OpaqueDismissButtonBody(label: configuration.label, isPressed: configuration.isPressed)
    }
}

private struct OpaqueDismissButtonBody<Label: View>: View {
    let label: Label
    let isPressed: Bool
    @Environment(\.colorSchemeContrast) private var contrast

    var body: some View {
        label
            .foregroundStyle(Color.pfTextPrimary)
            .padding(.horizontal, 12)
            .frame(minWidth: 44, minHeight: 44)
            .background(OpaqueDismissButtonStyle.fill(isPressed: isPressed), in: Capsule())
            .overlay(Capsule().strokeBorder(OpaqueDismissButtonStyle.edge(contrast: contrast), lineWidth: 1))
            .contentShape([.interaction, .hoverEffect], Capsule())
    }
}

extension View {
    /// Adds an ordinary cancellation-placement dismiss action on an opaque fill (#4160).
    func opaqueDismissToolbarItem(
        _ title: LocalizedStringKey,
        isPresented: Bool = true,
        action: @escaping () -> Void
    ) -> some View {
        modifier(OpaqueDismissToolbarItem(title: title, isPresented: isPresented, action: action))
    }
}
