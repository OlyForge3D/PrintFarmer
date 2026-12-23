import SwiftUI
import XCTest
@testable import PrintFarmer

/// DynamicTypeText sets accessibility traits on its UILabel itself, because
/// SwiftUI accessibility modifiers on the representable are not guaranteed to
/// reach it (DR-4277D-02).
@MainActor
final class DynamicTypeTextTests: XCTestCase {
    func testLabelIsStaticTextByDefault() throws {
        let label = try hostedLabel(DynamicTypeText(text: "Material"))
        XCTAssertEqual(label.accessibilityTraits, .staticText)
        XCTAssertEqual(label.accessibilityLabel, "Material")
        XCTAssertTrue(label.isAccessibilityElement)
    }

    func testHeaderTraitReachesTheLabel() throws {
        let label = try hostedLabel(
            DynamicTypeText(text: "Choose Existing Filament", accessibilityTraits: [.staticText, .header])
        )
        XCTAssertEqual(label.accessibilityTraits, [.staticText, .header])
        XCTAssertEqual(label.accessibilityLabel, "Choose Existing Filament")
    }

    private func hostedLabel(_ text: DynamicTypeText) throws -> UILabel {
        let host = UIHostingController(rootView: text.frame(width: 320))
        let window = UIWindow(frame: CGRect(x: 0, y: 0, width: 320, height: 200))
        window.windowScene = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }.first
        window.rootViewController = host
        window.makeKeyAndVisible()
        defer { window.isHidden = true }
        host.view.layoutIfNeeded()
        return try XCTUnwrap(labels(in: host.view).first { $0.text == text.text }, "The UILabel must be hosted")
    }

    private func labels(in view: UIView) -> [UILabel] {
        let own = (view as? UILabel).map { [$0] } ?? []
        return own + view.subviews.flatMap { labels(in: $0) }
    }
}
