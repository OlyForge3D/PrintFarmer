import SwiftUI
import UIKit
import XCTest
@testable import PrintFarmer

@MainActor
final class NFCTagLinkViewSnapshotTests: XCTestCase {
    func testUnknownTagLinkScreenCreatesReviewAttachmentsInLightAndDarkMode() async throws {
        let spool = try TestData.decodeSpoolmanSpool()
        let service = MockSpoolService()
        service.spoolsPageToReturn = SpoolmanPagedResult(items: [spool], totalCount: 1)

        for colorScheme in [ColorScheme.light, .dark] {
            let spoolsLoaded = expectation(description: "Spool list loaded for \(colorScheme)")
            service.onListSpools = { spoolsLoaded.fulfill() }

            let size = CGSize(width: 390, height: 844)
            let rootView = NFCTagLinkView(
                uid: "E0040108662F6FBC",
                scannedData: nil,
                spoolService: service,
                onLinked: { _ in }
            )
            .environment(\.colorScheme, colorScheme)
            let host = UIHostingController(rootView: rootView)
            host.view.frame = CGRect(origin: .zero, size: size)
            host.view.backgroundColor = .systemBackground

            let window = UIWindow(frame: host.view.frame)
            window.rootViewController = host
            window.overrideUserInterfaceStyle = colorScheme == .dark ? .dark : .light
            window.isHidden = false
            host.view.layoutIfNeeded()

            await fulfillment(of: [spoolsLoaded], timeout: 2)
            await Task.yield()
            host.view.layoutIfNeeded()

            let image = UIGraphicsImageRenderer(size: size).image { _ in
                host.view.drawHierarchy(in: host.view.bounds, afterScreenUpdates: true)
            }
            let attachment = XCTAttachment(image: image)
            attachment.name = "review-only-nfc-tag-link-390-\(colorScheme)"
            attachment.lifetime = .keepAlways
            add(attachment)

            await Task.yield()
            window.isHidden = true
        }
    }

    func testChoosingASpoolConfirmsTheLinkBeforeRequestingIt() async throws {
        let spool = try TestData.decodeSpoolmanSpool()
        let service = MockSpoolService()
        service.spoolsPageToReturn = SpoolmanPagedResult(items: [spool], totalCount: 1)
        var confirmedBeforeRequest: [Bool] = []
        let linked = expectation(description: "Tag linked")
        let host = UIHostingController(rootView: NFCTagLinkView(
            uid: "E0040108662F6FBC",
            scannedData: nil,
            spoolService: service,
            onLinked: { _ in linked.fulfill() },
            onLinkConfirmed: { confirmedBeforeRequest.append(service.linkedTag == nil) }
        ))
        let window = UIWindow(frame: CGRect(x: 0, y: 0, width: 390, height: 844))
        window.rootViewController = host
        window.isHidden = false
        defer { window.isHidden = true }

        var row: NSObject?
        for _ in 0..<200 where row == nil {
            host.view.layoutIfNeeded()
            row = VisibleText.elements(in: host.view).first {
                $0.accessibilityTraits.contains(.button) && $0.accessibilityLabel?.contains("Spool #\(spool.id)") == true
            }
            if row == nil { try await Task.sleep(for: .milliseconds(10)) }
        }
        let spoolRow = try XCTUnwrap(row, "Spool row is listed")
        XCTAssertTrue(spoolRow.accessibilityActivate())
        _ = spoolRow.accessibilityActivate()
        // Nothing has yielded yet, so only the tap itself can have confirmed.
        XCTAssertEqual(confirmedBeforeRequest, [true], "The tap confirms the choice once, before the link request")
        await fulfillment(of: [linked], timeout: 2)

        XCTAssertEqual(confirmedBeforeRequest, [true], "The choice is confirmed once, before the link request")
        XCTAssertEqual(service.linkedTag?.spoolID, spool.id)
    }

    func testSpoolLoadFailureCreatesReviewAttachment() async throws {
        let service = MockSpoolService()
        service.errorToThrow = NetworkError.serverError(503)
        let spoolsLoaded = expectation(description: "Failed spool lookup completed")
        service.onListSpools = { spoolsLoaded.fulfill() }

        let size = CGSize(width: 390, height: 844)
        let rootView = NFCTagLinkView(
            uid: "E0040108662F6FBC",
            scannedData: nil,
            spoolService: service,
            onLinked: { _ in }
        )
        .environment(\.colorScheme, .light)
        let host = UIHostingController(rootView: rootView)
        host.view.frame = CGRect(origin: .zero, size: size)
        host.view.backgroundColor = .systemBackground

        let window = UIWindow(frame: host.view.frame)
        window.rootViewController = host
        window.overrideUserInterfaceStyle = .light
        window.isHidden = false
        host.view.layoutIfNeeded()

        await fulfillment(of: [spoolsLoaded], timeout: 2)
        await Task.yield()
        host.view.layoutIfNeeded()

        let image = UIGraphicsImageRenderer(size: size).image { _ in
            host.view.drawHierarchy(in: host.view.bounds, afterScreenUpdates: true)
        }
        let attachment = XCTAttachment(image: image)
        attachment.name = "review-only-nfc-tag-link-spool-load-error-390-light"
        attachment.lifetime = .keepAlways
        add(attachment)

        await Task.yield()
        window.isHidden = true
    }

    func testStaleSpoolRelinkScreenCreatesReviewAttachmentsInLightAndDarkMode() async throws {
        let spool = try TestData.decodeSpoolmanSpool()
        let service = MockSpoolService()
        service.spoolsPageToReturn = SpoolmanPagedResult(items: [spool], totalCount: 1)

        for colorScheme in [ColorScheme.light, .dark] {
            let spoolsLoaded = expectation(description: "Spool list loaded for stale \(colorScheme)")
            service.onListSpools = { spoolsLoaded.fulfill() }
            let rootView = NFCTagLinkView(
                uid: "E0040108662F6FBC",
                scannedData: nil,
                spoolService: service,
                staleSpoolID: 77,
                onLinked: { _ in }
            )
            try await attachRender(
                rootView, colorScheme: colorScheme,
                name: "review-only-nfc-tag-relink-stale-390-\(colorScheme)",
                waitingFor: spoolsLoaded
            )
        }
    }

    /// Renders the Create Spool sheet that Link NFC Tag presents; the created
    /// spool is linked to the tag by NFCTagLinkView's onSpoolCreated handler.
    func testCreateSpoolSheetCreatesReviewAttachmentsInLightAndDarkMode() async throws {
        for colorScheme in [ColorScheme.light, .dark] {
            let rootView = AddSpoolView(scannedData: nil) { _ in }
                .environment(ServiceContainer())
            try await attachRender(
                rootView, colorScheme: colorScheme,
                name: "review-only-nfc-tag-create-spool-390-\(colorScheme)",
                waitingFor: nil
            )
        }
    }

    private func attachRender<V: View>(
        _ view: V, colorScheme: ColorScheme, name: String, waitingFor loaded: XCTestExpectation?
    ) async throws {
        let size = CGSize(width: 390, height: 844)
        let host = UIHostingController(rootView: view.environment(\.colorScheme, colorScheme))
        host.view.frame = CGRect(origin: .zero, size: size)
        host.view.backgroundColor = .systemBackground
        let window = UIWindow(frame: host.view.frame)
        window.rootViewController = host
        window.overrideUserInterfaceStyle = colorScheme == .dark ? .dark : .light
        window.isHidden = false
        host.view.layoutIfNeeded()
        if let loaded {
            await fulfillment(of: [loaded], timeout: 2)
        } else {
            try await Task.sleep(for: .milliseconds(300))
        }
        await Task.yield()
        host.view.layoutIfNeeded()
        let image = UIGraphicsImageRenderer(size: size).image { _ in
            host.view.drawHierarchy(in: host.view.bounds, afterScreenUpdates: true)
        }
        let attachment = XCTAttachment(image: image)
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
        await Task.yield()
        window.isHidden = true
    }
}
