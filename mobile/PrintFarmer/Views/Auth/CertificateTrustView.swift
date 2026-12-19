import SwiftUI

#if canImport(UIKit)
  import UIKit
#endif

struct CertificateTrustView: View {
  let request: CertificateTrustRequest
  let onDecision: (Bool) -> Void
  @Environment(\.dynamicTypeSize) private var dynamicTypeSize

  var body: some View {
    NavigationStack {
      Form {
        Section {
          Label {
            Text("Untrusted Certificate")
              .foregroundStyle(warningTitleColor)
          } icon: {
            Image(systemName: "exclamationmark.triangle.fill")
              .foregroundStyle(Color.pfWarning)
          }
          .font(.title2.bold())

          Text(
            "This certificate is not issued by a trusted authority. Only continue if this fingerprint matches the one shown by your PrintFarmer server. If you did not expect this, tap Cancel."
          )
            .font(.body)
            .foregroundStyle(Color.pfTextPrimary)
            .fixedSize(horizontal: false, vertical: true)

          detail("Endpoint", value: request.endpoint)
            .accessibilityIdentifier("certificateTrustEndpointText")

          VStack(alignment: .leading, spacing: 8) {
            Text("SHA-256 public-key fingerprint")
              .font(.headline)
            Text(CertificateFingerprint.display(request.fingerprint))
              .font(.system(.body, design: .monospaced))
              .textSelection(.enabled)
              .fixedSize(horizontal: false, vertical: true)
              .speechSpellsOutCharacters()
              .accessibilityLabel(
                "SHA-256 public-key fingerprint \(CertificateFingerprint.display(request.fingerprint))"
              )
              .accessibilityIdentifier("certificateFingerprintText")
            Button("Copy Fingerprint") {
              #if canImport(UIKit)
                UIPasteboard.general.string = request.fingerprint
              #endif
            }
          }
        }

        Section {
          detail(
            "Subject common name — Reported by the server — not verified",
            value: request.subjectCommonName ?? "Not provided")
          detail(
            "Issuer common name — Reported by the server — not verified",
            value: request.issuerCommonName ?? "Not provided")
          detail(
            "Valid from — Reported by the server — not verified",
            value: formatted(request.notBefore))
          detail(
            "Valid until — Reported by the server — not verified",
            value: formatted(request.notAfter))
          detail(
            "Subject alternative names — Reported by the server — not verified",
            value: request.subjectAlternativeNames.isEmpty
              ? "Not provided"
              : request.subjectAlternativeNames.joined(separator: ", ")
          )
        }

        if let warning = request.warning {
          Section {
            HStack(alignment: .top) {
              Image(systemName: "exclamationmark.shield.fill")
                .foregroundStyle(Color.pfWarning)
                .accessibilityHidden(true)
              DynamicTypeText(text: warning, textColor: UIColor(Color.pfWarning))
            }
            .accessibilityIdentifier("certificateTrustWarningText")
          }
        }

        Section {
          trustActions
        }
      }
      .scrollContentBackground(.hidden)
      .background(Color.pfBackground)
      .navigationTitle("Verify Server")
      .navigationBarTitleDisplayMode(dynamicTypeSize.isAccessibilitySize ? .large : .inline)
      .toolbar {
        ToolbarItem(placement: .cancellationAction) {
          Button { onDecision(false) } label: {
            Image(systemName: "xmark")
          }
          .accessibilityLabel("Cancel, do not trust this certificate")
          .accessibilityIdentifier("certificateTrustCancelToolbarButton")
        }
      }
    }
    .interactiveDismissDisabled(false)
    .accessibilityAddTraits(.isModal)
    .accessibilityIdentifier("certificateTrustSheet")
  }

  private var warningTitleColor: Color {
    // Limit the change to the iOS 27 series, where the shortfall was measured.
    if #available(iOS 27.0, *) {
      return .pfTextPrimary
    }
    return .pfWarning
  }

  private var trustActions: some View {
    VStack(spacing: 12) {
      Button("Trust This Certificate", role: .destructive) {
        onDecision(true)
      }
      .buttonStyle(.borderedProminent)
      .tint(Color.pfErrorFill)
      .accessibilityLabel("Trust this certificate for \(request.endpoint)")
      .accessibilityIdentifier("certificateTrustAcceptButton")

      Button("Cancel", role: .cancel) {
        onDecision(false)
      }
      .buttonStyle(.bordered)
      .accessibilityLabel("Cancel, do not trust this certificate")
      .accessibilityIdentifier("certificateTrustCancelButton")
    }
    .frame(maxWidth: .infinity)
  }

  private func detail(_ label: String, value: String) -> some View {
    VStack(alignment: .leading, spacing: 4) {
      DynamicTypeText(text: label, weight: .semibold, textColor: UIColor(Color.pfTextPrimary))
      Text(value)
        .font(.system(.body, design: .monospaced))
        .foregroundStyle(Color.pfTextPrimary)
        .textSelection(.enabled)
        .fixedSize(horizontal: false, vertical: true)
        .accessibilityLabel("\(label), \(value)")
    }
  }

  private func formatted(_ date: Date?) -> String {
    date?.formatted(date: .abbreviated, time: .standard) ?? "Not provided"
  }
}
