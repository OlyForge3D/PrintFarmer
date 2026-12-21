import CoreGraphics
import ImageIO
import UniformTypeIdentifiers
import XCTest

final class CatalogFrameComparisonTests: XCTestCase {
    private let width = 200
    private let height = 100

    /// An opaque gradient frame, encoded as PNG, after applying `edit` to its RGBA bytes.
    private func frame(
        width: Int? = nil,
        colorSpace: CFString = CGColorSpace.sRGB,
        _ edit: (inout [UInt8], Int) -> Void = { _, _ in }
    ) throws -> Data {
        let width = width ?? self.width
        var pixels = [UInt8](repeating: 255, count: width * height * 4)
        for y in 0..<height {
            for x in 0..<width {
                let i = (y * width + x) * 4
                pixels[i] = UInt8(x % 256)
                pixels[i + 1] = UInt8(y % 256)
                pixels[i + 2] = 128
            }
        }
        edit(&pixels, width)
        let provider = try XCTUnwrap(CGDataProvider(data: Data(pixels) as CFData))
        let image = try XCTUnwrap(CGImage(
            width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: width * 4,
            space: try XCTUnwrap(CGColorSpace(name: colorSpace)),
            bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue),
            provider: provider, decode: nil, shouldInterpolate: false, intent: .defaultIntent
        ))
        let output = NSMutableData()
        let destination = try XCTUnwrap(CGImageDestinationCreateWithData(output, UTType.png.identifier as CFString, 1, nil))
        CGImageDestinationAddImage(destination, image, nil)
        XCTAssertTrue(CGImageDestinationFinalize(destination))
        return output as Data
    }

    /// Changes the red channel of the first `count` pixels by `delta`.
    private func shiftRed(_ count: Int, by delta: Int) -> (inout [UInt8], Int) -> Void {
        { pixels, _ in
            for pixel in 0..<count {
                let i = pixel * 4
                pixels[i] = UInt8(Int(pixels[i]) + delta > 255 ? Int(pixels[i]) - delta : Int(pixels[i]) + delta)
            }
        }
    }

    private var changedPixelLimit: Int {
        Int(CatalogFrameComparison.maximumChangedPixelFraction * Double(width * height))
    }

    func test_restoredFrameWithCompositorNoiseMatchesTheAuditedFrame() throws {
        // #4166 run 50724636699: restoration never settled because a few dozen
        // glass pixels differed by at most 2/255 from the audited frame.
        let audited = try frame()
        let restored = try frame(shiftRed(changedPixelLimit, by: 2))
        XCTAssertNotEqual(audited, restored)
        XCTAssertTrue(CatalogFrameComparison.matches(audited, restored))
        XCTAssertTrue(CatalogFrameComparison.matches(restored, CatalogFrameComparison.Frame(audited)))
        XCTAssertEqual(
            CatalogFrameComparison.compare(audited, restored),
            CatalogFrameComparison(width: width, height: height, changedPixels: changedPixelLimit, maximumDelta: 2)
        )
    }

    func test_identicalFramesMatch() throws {
        XCTAssertTrue(CatalogFrameComparison.matches(try frame(), try frame()))
    }

    func test_aSinglePixelChangedBeyondNoiseFailsRestoration() throws {
        let delta = CatalogFrameComparison.maximumChannelDelta + 1
        XCTAssertFalse(CatalogFrameComparison.matches(try frame(), try frame(shiftRed(1, by: delta))))
        XCTAssertTrue(CatalogFrameComparison.matches(
            try frame(), try frame(shiftRed(1, by: CatalogFrameComparison.maximumChannelDelta))
        ))
    }

    func test_aRenderingChangeFailsRestoration() throws {
        // A glyph-sized block redrawn in another color, as a changed label or
        // Dynamic Type size would produce.
        let changed = try frame { pixels, width in
            for y in 40..<52 {
                for x in 60..<90 {
                    let i = (y * width + x) * 4
                    pixels[i] = 0
                    pixels[i + 1] = 0
                    pixels[i + 2] = 0
                }
            }
        }
        XCTAssertFalse(CatalogFrameComparison.matches(try frame(), changed))
        XCTAssertFalse(CatalogFrameComparison.matches(changed, CatalogFrameComparison.Frame(try frame())))
    }

    func test_widespreadFaintChangeFailsRestoration() throws {
        // A 1/255 tint on more pixels than the cap is a real change, not noise.
        XCTAssertFalse(CatalogFrameComparison.matches(try frame(), try frame(shiftRed(changedPixelLimit + 1, by: 1))))
    }

    func test_wideGamutFramesMustMatchExactly() throws {
        // Converting Display P3 to 8-bit sRGB could clip a real difference, so
        // only identical bytes match.
        let audited = try frame(colorSpace: CGColorSpace.displayP3)
        let restored = try frame(colorSpace: CGColorSpace.displayP3, shiftRed(1, by: 1))
        XCTAssertNil(CatalogFrameComparison.compare(audited, restored))
        XCTAssertFalse(CatalogFrameComparison.matches(audited, restored))
        XCTAssertTrue(CatalogFrameComparison.matches(audited, audited))
    }

    func test_framesOfDifferentSizesOrUndecodableDataDoNotMatch() throws {
        XCTAssertFalse(CatalogFrameComparison.matches(try frame(), try frame(width: width + 1)))
        XCTAssertFalse(CatalogFrameComparison.matches(try frame(), Data("not a png".utf8)))
        XCTAssertNil(CatalogFrameComparison.compare(Data("not a png".utf8), Data("not a png".utf8)))
    }
}
