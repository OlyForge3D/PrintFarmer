import SwiftUI

/// Full-screen placeholder when a list is empty.
struct EmptyStateView: View {
    let icon: String
    let title: String
    let message: String

    var body: some View {
        ContentUnavailableView {
            Label(title, systemImage: icon)
        } description: {
            Text(message)
        }
        .unavailableContentScrollHost()
    }
}

extension View {
    /// ContentUnavailableView fits itself to the height it is offered: in a
    /// bounded container it drops its image at the largest text sizes, which the
    /// Dynamic Type audit reports as partially unsupported. A scroll view offers
    /// it the full height it needs; smaller sizes still fill and centre as before.
    /// Use it only where the parent bounds the height, never inside a List row
    /// or another ScrollView: the host takes its minimum height from the parent.
    func unavailableContentScrollHost() -> some View {
        modifier(UnavailableContentScrollHost())
    }
}

private struct UnavailableContentScrollHost: ViewModifier {
    func body(content: Content) -> some View {
        GeometryReader { proxy in
            ScrollView {
                content.frame(maxWidth: .infinity, minHeight: proxy.size.height)
            }
            .scrollBounceBehavior(.basedOnSize)
        }
    }
}
