import SwiftUI

// MARK: - Inventory Row

struct SpoolInventoryRowView: View {
    let spool: SpoolmanSpool
    var assignedPrinterName: String?
    var assignmentsLoaded = false
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @Environment(\.horizontalSizeClass) private var sizeClass

    private var weightPercent: Double? {
        guard let remaining = spool.remainingWeightG,
              let initial = spool.initialWeightG,
              remaining.isFinite, remaining >= 0,
              initial.isFinite, initial > 0 else { return nil }
        return min(max(remaining / initial, 0), 1)
    }

    private var weightColor: Color {
        guard let percent = weightPercent else { return .gray }
        if percent < 0.2 { return .pfError }
        if percent < 0.5 { return .pfWarning }
        return .pfSuccess
    }

    var body: some View {
        Group {
            if dynamicTypeSize.isAccessibilitySize {
                VStack(alignment: .leading, spacing: 10) {
                    HStack(alignment: .top, spacing: 12) {
                        spoolReel
                        spoolDetails
                    }
                    HStack(alignment: .top) {
                        Text("Remaining")
                            .font(.body)
                            .foregroundStyle(Color.pfTextSecondary)
                        Spacer(minLength: 8)
                        weightSummary
                    }
                }
            } else {
                HStack(spacing: 12) {
                    spoolReel
                    spoolDetails
                    Spacer(minLength: 4)
                    weightSummary
                }
            }
        }
        .padding(.vertical, sizeClass == .compact && dynamicTypeSize <= .large ? 3 : 7)
        .accessibilityElement(children: .combine)
        .accessibilityIdentifier("inventory.spool.\(spool.id)")
        .accessibilityLabel(spoolAccessibilityLabel)
    }

    private var spoolDetails: some View {
        VStack(alignment: .leading, spacing: 5) {
            Text(spool.filamentName ?? spool.name)
                .font(.subheadline.weight(.medium))
                .foregroundStyle(Color.pfTextPrimary)
                .lineLimit(dynamicTypeSize.isAccessibilitySize ? nil : 2)
                .fixedSize(horizontal: false, vertical: true)

            if let assignedPrinterName {
                Label("On \(assignedPrinterName)", systemImage: "printer.fill")
                    .font(.body)
                    .foregroundStyle(Color.pfTextPrimary)
                    .lineLimit(dynamicTypeSize.isAccessibilitySize ? nil : 1)
                    .fixedSize(horizontal: false, vertical: true)
            } else if spool.inUse || !assignmentsLoaded {
                Text("Printer assignment unavailable")
                    .font(.body)
                    .foregroundStyle(Color.pfTextSecondary)
                    .fixedSize(horizontal: false, vertical: true)
            } else {
                Text(spool.location.map { "\($0) · unassigned" } ?? "Unassigned")
                    .font(.body)
                    .foregroundStyle(Color.pfTextSecondary)
                    .lineLimit(dynamicTypeSize.isAccessibilitySize ? nil : 1)
                    .fixedSize(horizontal: false, vertical: true)
            }

            Group {
                if dynamicTypeSize.isAccessibilitySize {
                    VStack(alignment: .leading, spacing: 2) {
                        materialLabel
                        nfcStatus
                    }
                } else {
                    HStack(spacing: 6) {
                        materialLabel
                        nfcStatus
                    }
                }
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private var materialLabel: some View {
        Group {
            if dynamicTypeSize.isAccessibilitySize {
                VStack(alignment: .leading, spacing: 2) {
                    materialName
                    vendorName
                }
            } else {
                HStack(spacing: 4) {
                    materialName
                    vendorName
                }
            }
        }
    }

    private var materialName: some View {
        Text(spool.material)
            .font(.footnote.weight(.medium))
            .foregroundStyle(Color.pfTextPrimary)
    }

    @ViewBuilder
    private var vendorName: some View {
        if let vendor = spool.vendor, !vendor.isEmpty {
            Text("· \(vendor)")
                .font(.footnote)
                .foregroundStyle(Color.pfTextPrimary)
                .lineLimit(dynamicTypeSize.isAccessibilitySize ? nil : 1)
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private var nfcStatus: some View {
        Image(systemName: "wave.3.right")
            .font(dynamicTypeSize.isAccessibilitySize ? .system(size: 16) : .caption2)
            .foregroundStyle(spool.hasNfcTag == true ? Color.pfSuccess : Color.pfTextTertiary)
            .accessibilityLabel(spool.hasNfcTag == true ? "NFC tag present" : "NFC tag not written")
    }

    private var weightSummary: some View {
        VStack(alignment: dynamicTypeSize.isAccessibilitySize ? .leading : .trailing, spacing: 4) {
            Text(spool.remainingWeightG.flatMap {
                $0.isFinite && $0 >= 0 ? "\(Int($0.rounded())) g" : nil
            } ?? "— g")
                .font(.subheadline.weight(.semibold).monospacedDigit())
                .foregroundStyle(Color.pfTextPrimary)
            if let initial = spool.initialWeightG, initial.isFinite, initial > 0,
               let remaining = spool.remainingWeightG, remaining.isFinite, remaining >= 0 {
                Text("of \(Int(initial.rounded())) g")
                    .font(.footnote)
                    .foregroundStyle(Color.pfTextPrimary)
                if let weightPercent {
                    GeometryReader { geo in
                        ZStack(alignment: .leading) {
                            Capsule().fill(Color.pfBackgroundTertiary)
                            Capsule()
                                .fill(weightColor)
                                .frame(width: geo.size.width * weightPercent)
                        }
                    }
                    .frame(width: dynamicTypeSize.isAccessibilitySize ? 96 : 54, height: 4)
                }
                if let weightPercent, weightPercent < 0.2 {
                    Text("Low")
                        .font(.body.weight(.semibold))
                        .foregroundStyle(Color.pfError)
                }
            } else {
                Text("Weight unavailable")
                    .font(.footnote)
                    .foregroundStyle(Color.pfTextPrimary)
            }
        }
    }

    private var spoolAccessibilityLabel: String {
        var parts = [spool.filamentName ?? spool.name, spool.material]
        if let assignedPrinterName {
            parts.append("On \(assignedPrinterName)")
        } else if spool.inUse || !assignmentsLoaded {
            parts.append("Printer assignment unavailable")
        } else {
            parts.append(spool.location.map { "\($0), unassigned" } ?? "Unassigned")
        }
        if let remaining = spool.remainingWeightG, remaining.isFinite, remaining >= 0 {
            parts.append("\(Int(remaining.rounded())) grams remaining")
        } else {
            parts.append("Weight unavailable")
        }
        return parts.joined(separator: ", ")
    }

    private var spoolReel: some View {
        ZStack {
            Circle()
                .fill(Color(hex: spool.colorHex ?? "#808080"))
            Circle()
                .strokeBorder(Color.pfBorder.opacity(0.8), lineWidth: 1)
            Circle()
                .fill(Color.pfBackground)
                .frame(width: 13, height: 13)
            Circle()
                .strokeBorder(Color.pfBorder, lineWidth: 1)
                .frame(width: 13, height: 13)
        }
        .frame(width: 44, height: 44)
        .accessibilityHidden(true)
    }
}
