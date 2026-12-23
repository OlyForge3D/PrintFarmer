import SwiftUI

/// A numeric field whose correction sits inside the field's own row, so showing or
/// clearing it never inserts a Form row that could take keyboard focus from the field
/// (#4126). At accessibility sizes the title stacks above a full-width field. Shared by
/// Add Spool and Barcode Intake (#4289).
struct MeasurementEntryRow: View {
    let title: String
    let accessibilityLabel: String
    @Binding var value: Double
    var unit = "g"
    var placeholder = "grams"
    let message: String?
    let identifier: String
    /// The value is fixed for a retry. It keeps primary text, which a dimmed value would
    /// not, so it can't be mistaken for placeholder text, and shows a lock instead.
    var isLocked = false

    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @Environment(\.measurementCorrectionScroller) private var scroller
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @FocusState private var isFocused: Bool

    var body: some View {
        let layout = dynamicTypeSize.isAccessibilitySize
            ? AnyLayout(VStackLayout(alignment: .leading, spacing: 4))
            : AnyLayout(HStackLayout())
        return VStack(alignment: .leading, spacing: 4) {
            layout {
                DynamicTypeText(text: title)
                if !dynamicTypeSize.isAccessibilitySize { Spacer() }
                HStack {
                    TextField(placeholder, value: $value.measurementEntry, format: MeasurementEntryFormat())
                        #if os(iOS)
                        .keyboardType(.decimalPad)
                        #endif
                        .multilineTextAlignment(.trailing)
                        .focused($isFocused)
                        .frame(maxWidth: dynamicTypeSize.isAccessibilitySize ? .infinity : 100, minHeight: 44)
                        // VoiceOver reads the correction whenever the field is revisited.
                        .accessibilityLabel(message.map { "\(accessibilityLabel), \($0)" } ?? accessibilityLabel)
                        .accessibilityIdentifier(identifier)
                    DynamicTypeText(text: unit, textColor: .secondaryLabel)
                        .fixedSize(horizontal: true, vertical: false)
                        .accessibilityHidden(true)
                    if isLocked { LockedEntryGlyph() }
                }
            }
            if let message {
                // A word joiner keeps a unit such as "g/cm³" from breaking after its slash.
                Text(message.replacingOccurrences(of: "/", with: "/\u{2060}"))
                    .font(.footnote)
                    .foregroundStyle(Color.pfError)
                    .fixedSize(horizontal: false, vertical: true)
                    // The field's label already carries the correction; avoid a second reading.
                    .accessibilityHidden(true)
            }
        }
        // A container (VoiceOver still reads the field alone) whose frame includes the
        // correction, so UI tests can prove the correction is on screen.
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("\(identifier).row")
        .id(identifier)
        // Restarts (cancelling any pending reveal) whenever focus or the correction changes,
        // and ends with the row, so a cleared correction or a closed form never scrolls.
        .task(id: CorrectionReveal(isFocused: isFocused, hasCorrection: message != nil)) {
            await revealCorrection()
        }
    }

    /// The form scrolls a focused field above the keyboard but not the correction below
    /// it, which the keyboard can cover at large sizes (#4289), so bring the whole row in.
    private func revealCorrection() async {
        guard let scroller, isFocused, message != nil else { return }
        // Wait for the keyboard and the system's own scroll to the field to settle.
        try? await Task.sleep(for: .milliseconds(450))
        guard !Task.isCancelled else { return }
        // No anchor: scroll only as far as needed to show the whole row.
        if reduceMotion {
            scroller.scrollTo(identifier)
        } else {
            withAnimation { scroller.scrollTo(identifier) }
        }
    }
}

private struct CorrectionReveal: Equatable {
    let isFocused: Bool
    let hasCorrection: Bool
}

/// Marks an entry that is fixed for a retry; the reason is explained once in its form.
struct LockedEntryGlyph: View {
    var body: some View {
        // Smaller than the value so, at the largest sizes, it takes little width from it.
        Image(systemName: "lock.fill")
            .font(.footnote)
            .imageScale(.small)
            .foregroundStyle(Color.pfTextSecondary)
            .accessibilityHidden(true)
    }
}

private struct MeasurementCorrectionScrollerKey: EnvironmentKey {
    // Always nil and never mutated; ScrollViewProxy itself is not Sendable.
    nonisolated(unsafe) static let defaultValue: ScrollViewProxy? = nil
}

extension EnvironmentValues {
    /// The enclosing form's scroller, which a `MeasurementEntryRow` uses to keep its
    /// correction visible while the field is focused.
    var measurementCorrectionScroller: ScrollViewProxy? {
        get { self[MeasurementCorrectionScrollerKey.self] }
        set { self[MeasurementCorrectionScrollerKey.self] = newValue }
    }
}

extension View {
    /// Lets the `MeasurementEntryRow`s in this scrolling form keep their correction visible.
    func revealsMeasurementCorrections() -> some View {
        ScrollViewReader { proxy in
            environment(\.measurementCorrectionScroller, proxy)
        }
    }
}

/// Measurement entry (weights, density, diameter) that never leaves a stale value behind
/// its text (#4126, #4289). A numeric field keeps its last parsed value when emptied or
/// given unparseable text; this style parses both to nil, which `measurementEntry`
/// stores as an invalid NaN value.
struct MeasurementEntryFormat: ParseableFormatStyle {
    var parseStrategy: Strategy { Strategy() }

    func format(_ value: Double?) -> String {
        value.map { $0.formatted(.number) } ?? ""
    }

    struct Strategy: ParseStrategy {
        func parse(_ value: String) throws -> Double? {
            let text = value.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !text.isEmpty else { return nil }
            // Unlike the number format style, NumberFormatter rejects trailing text
            // such as "1.2.3" or "12g" instead of keeping a parsed prefix.
            let formatter = NumberFormatter()
            formatter.numberStyle = .decimal
            formatter.locale = .autoupdatingCurrent
            return formatter.number(from: text)?.doubleValue
        }
    }
}

extension Binding where Value == Double {
    /// Presents NaN as an empty entry and stores a missing entry as NaN.
    var measurementEntry: Binding<Double?> {
        Binding<Double?>(
            get: { wrappedValue.isNaN ? nil : wrappedValue },
            set: { wrappedValue = $0 ?? .nan }
        )
    }
}
