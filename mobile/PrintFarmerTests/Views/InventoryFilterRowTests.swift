import SwiftUI
import XCTest
@testable import PrintFarmer

/// The Filament filter row keeps one material chip in a compact-width,
/// regular-height window (an upright iPhone or a narrow iPad window) so More
/// fits at the default text size, without changing iPhone landscape or
/// full-width iPad (#4418).
final class InventoryFilterRowTests: XCTestCase {
    func testUprightIPhoneKeepsOneMaterialChipAtEverySize() {
        for size in [DynamicTypeSize.large, .xLarge, .xxLarge, .xxxLarge, .accessibility5] {
            XCTAssertEqual(count(.compact, .regular, size), 1, "\(size)")
        }
    }

    func testIPhoneLandscapeKeepsTwoMaterialChipsUntilXXXL() {
        XCTAssertEqual(count(.compact, .compact, .large), 2)
        XCTAssertEqual(count(.compact, .compact, .xxLarge), 2)
        XCTAssertEqual(count(.compact, .compact, .xxxLarge), 1)
        XCTAssertEqual(count(.compact, .compact, .accessibility5), 1)
    }

    func testRegularWidthKeepsTwoMaterialChipsAtEverySize() {
        for size in [DynamicTypeSize.large, .xxxLarge, .accessibility5] {
            XCTAssertEqual(count(.regular, .regular, size), 2, "\(size)")
            XCTAssertEqual(count(.regular, .compact, size), 2, "\(size)")
        }
    }

    /// An unknown size class keeps the behaviour from before #4418: an unknown
    /// width keeps two chips, and compact width with an unknown height keeps
    /// two until XXXL.
    func testUnknownSizeClassesKeepThePreviousRule() {
        for size in [DynamicTypeSize.large, .xxxLarge, .accessibility5] {
            XCTAssertEqual(count(nil, .regular, size), 2, "\(size)")
            XCTAssertEqual(count(nil, .compact, size), 2, "\(size)")
            XCTAssertEqual(count(nil, nil, size), 2, "\(size)")
        }
        XCTAssertEqual(count(.compact, nil, .large), 2)
        XCTAssertEqual(count(.compact, nil, .xxLarge), 2)
        XCTAssertEqual(count(.compact, nil, .xxxLarge), 1)
        XCTAssertEqual(count(.compact, nil, .accessibility5), 1)
    }

    private func count(
        _ horizontal: UserInterfaceSizeClass?,
        _ vertical: UserInterfaceSizeClass?,
        _ size: DynamicTypeSize
    ) -> Int {
        InventoryFilterRow.materialChipCount(
            horizontalSizeClass: horizontal,
            verticalSizeClass: vertical,
            dynamicTypeSize: size
        )
    }
}
