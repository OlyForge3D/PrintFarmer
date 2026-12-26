import SwiftUI
import XCTest
@testable import PrintFarmer

/// The Filament filter row keeps one material chip on an upright iPhone so More
/// fits at the default text size, without changing iPhone landscape or iPad (#4418).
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

    private func count(
        _ horizontal: UserInterfaceSizeClass,
        _ vertical: UserInterfaceSizeClass,
        _ size: DynamicTypeSize
    ) -> Int {
        InventoryFilterRow.materialChipCount(
            horizontalSizeClass: horizontal,
            verticalSizeClass: vertical,
            dynamicTypeSize: size
        )
    }
}
