import SwiftUI
import UIKit
import XCTest
@testable import PrintFarmer

/// #4160: the toolbar dismiss capsule must stay legible while pressed and keep a
/// visible edge under Increase Contrast; the hosted render covers the resting state.
@MainActor
final class OpaqueDismissToolbarItemTests: XCTestCase {
    func test_pressedFillKeepsLabelAboveTextContrastFloor() {
        for style in [UIUserInterfaceStyle.light, .dark] {
            let ratio = contrast(Color.pfTextPrimary, on: OpaqueDismissButtonStyle.fill(isPressed: true), style: style)
            XCTAssertGreaterThanOrEqual(ratio, 4.5, "pressed label in \(style == .dark ? "dark" : "light") mode")
        }
    }

    func test_increasedContrastEdgeMeetsNonTextContrastFloor() {
        for style in [UIUserInterfaceStyle.light, .dark] {
            let edge = OpaqueDismissButtonStyle.edge(contrast: .increased)
            let ratio = contrast(edge, on: OpaqueDismissButtonStyle.fill(isPressed: false), style: style)
            XCTAssertGreaterThanOrEqual(ratio, 3, "Increase Contrast edge in \(style == .dark ? "dark" : "light") mode")
        }
    }

    private func contrast(_ foreground: Color, on background: Color, style: UIUserInterfaceStyle) -> Double {
        let lighter = max(luminance(foreground, style), luminance(background, style))
        let darker = min(luminance(foreground, style), luminance(background, style))
        return (lighter + 0.05) / (darker + 0.05)
    }

    private func luminance(_ color: Color, _ style: UIUserInterfaceStyle) -> Double {
        let resolved = UIColor(color).resolvedColor(with: UITraitCollection(userInterfaceStyle: style))
        var red: CGFloat = 0, green: CGFloat = 0, blue: CGFloat = 0, alpha: CGFloat = 0
        XCTAssertTrue(resolved.getRed(&red, green: &green, blue: &blue, alpha: &alpha))
        func linear(_ value: CGFloat) -> Double {
            let channel = Double(value)
            return channel <= 0.04045 ? channel / 12.92 : pow((channel + 0.055) / 1.055, 2.4)
        }
        return 0.2126 * linear(red) + 0.7152 * linear(green) + 0.0722 * linear(blue)
    }
}
