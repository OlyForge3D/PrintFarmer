import SwiftUI
import UIKit

struct DynamicTypeText: UIViewRepresentable {
    let text: String
    var weight: UIFont.Weight = .regular
    var textColor: UIColor = .label
    var alignment: NSTextAlignment = .natural
    var textStyle: UIFont.TextStyle = .body
    var numberOfLines = 0
    var lineBreakMode: NSLineBreakMode = .byTruncatingTail
    /// Set on the UILabel itself: SwiftUI accessibility modifiers on this
    /// representable are not guaranteed to reach it.
    var accessibilityTraits: UIAccessibilityTraits = .staticText

    func makeUIView(context: Context) -> UILabel {
        let label = UILabel()
        label.adjustsFontForContentSizeCategory = true
        label.numberOfLines = numberOfLines
        label.lineBreakMode = lineBreakMode
        label.textColor = textColor
        label.isAccessibilityElement = true
        return label
    }

    func updateUIView(_ label: UILabel, context: Context) {
        label.text = text
        label.accessibilityLabel = text
        label.accessibilityTraits = accessibilityTraits
        label.textColor = textColor
        label.textAlignment = alignment
        label.numberOfLines = numberOfLines
        label.lineBreakMode = lineBreakMode
        let baseSize = UIFontDescriptor.preferredFontDescriptor(
            withTextStyle: textStyle,
            compatibleWith: UITraitCollection(preferredContentSizeCategory: .large)
        ).pointSize
        label.font = UIFontMetrics(forTextStyle: textStyle).scaledFont(
            for: UIFont.systemFont(ofSize: baseSize, weight: weight),
            compatibleWith: label.traitCollection
        )
    }

    func sizeThatFits(_ proposal: ProposedViewSize, uiView: UILabel, context: Context) -> CGSize? {
        guard let width = proposal.width else { return nil }
        uiView.preferredMaxLayoutWidth = width
        let fittingSize = uiView.sizeThatFits(CGSize(width: width, height: .greatestFiniteMagnitude))
        return CGSize(width: min(fittingSize.width, width), height: fittingSize.height)
    }
}
