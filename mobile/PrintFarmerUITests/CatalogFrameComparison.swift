import CoreGraphics
import Foundation
import ImageIO

/// Decides whether a catalog frame restored after the accessibility audit
/// still shows the rendering the audit covered.
///
/// The audit changes Dynamic Type temporarily. On hosted iOS 27 simulators the
/// restored frame can differ from the audited one by sub-perceptual compositor
/// noise, for example in Liquid Glass chrome: at most 2/255 per channel on a
/// few dozen pixels (#4166, run 50724636699). Byte-exact PNG equality rejects
/// that, so restoration never settles. Any visible rendering change (text,
/// layout, color, Dynamic Type) moves some channel by far more than
/// `maximumChannelDelta`, or shifts many pixels at once, and still fails.
///
/// Only 8-bit sRGB frames, which hosted simulators produce, are compared with
/// tolerance. Any other color space or depth would be clipped by the 8-bit sRGB
/// conversion and could hide a real change, so those frames must match exactly.
struct CatalogFrameComparison: Equatable {
    /// Largest per-channel difference treated as compositor noise.
    static let maximumChannelDelta = 3
    /// Largest fraction of pixels allowed to differ at all.
    static let maximumChangedPixelFraction = 0.0005

    let width: Int
    let height: Int
    let changedPixels: Int
    let maximumDelta: Int

    var matches: Bool {
        maximumDelta <= Self.maximumChannelDelta
            && changedPixels <= Int(Self.maximumChangedPixelFraction * Double(width * height))
    }

    /// A PNG frame with its pixels decoded once, so the audited frame is not
    /// decoded again on every comparison during restoration.
    struct Frame {
        let data: Data
        fileprivate let decoded: (width: Int, height: Int, pixels: [UInt8])?

        init(_ data: Data) {
            self.data = data
            decoded = CatalogFrameComparison.rgba(data)
        }
    }

    /// Compares two PNG frames pixel by pixel. Returns nil when either frame
    /// cannot be decoded, is not 8-bit sRGB, or their sizes differ, which
    /// callers treat as a mismatch unless the bytes are identical. The scan
    /// stops once the frames cannot match, so the counts of a mismatch are
    /// lower bounds.
    static func compare(_ lhs: Data, _ rhs: Data) -> CatalogFrameComparison? {
        compare(Frame(lhs), Frame(rhs))
    }

    static func compare(_ lhs: Frame, _ rhs: Frame) -> CatalogFrameComparison? {
        guard let left = lhs.decoded, let right = rhs.decoded,
              left.width == right.width, left.height == right.height else { return nil }
        let changedLimit = Int(maximumChangedPixelFraction * Double(left.width * left.height))
        var changed = 0
        var maximum = 0
        left.pixels.withUnsafeBufferPointer { a in
            right.pixels.withUnsafeBufferPointer { b in
                var index = 0
                let count = a.count
                while index < count {
                    if a[index] != b[index] || a[index + 1] != b[index + 1]
                        || a[index + 2] != b[index + 2] || a[index + 3] != b[index + 3] {
                        changed += 1
                        for channel in index..<(index + 4) {
                            let delta = a[channel] > b[channel] ? Int(a[channel] - b[channel]) : Int(b[channel] - a[channel])
                            if delta > maximum { maximum = delta }
                        }
                        if maximum > maximumChannelDelta || changed > changedLimit { return }
                    }
                    index += 4
                }
            }
        }
        return CatalogFrameComparison(width: left.width, height: left.height, changedPixels: changed, maximumDelta: maximum)
    }

    static func matches(_ lhs: Data, _ rhs: Data) -> Bool {
        lhs == rhs || compare(lhs, rhs)?.matches == true
    }

    static func matches(_ data: Data, _ reference: Frame) -> Bool {
        data == reference.data || compare(Frame(data), reference)?.matches == true
    }

    fileprivate static func rgba(_ data: Data) -> (width: Int, height: Int, pixels: [UInt8])? {
        guard let source = CGImageSourceCreateWithData(data as CFData, nil),
              let image = CGImageSourceCreateImageAtIndex(source, 0, nil),
              image.bitsPerComponent == 8, image.colorSpace?.name == CGColorSpace.sRGB,
              let space = CGColorSpace(name: CGColorSpace.sRGB) else { return nil }
        let width = image.width
        let height = image.height
        var pixels = [UInt8](repeating: 0, count: width * height * 4)
        let drawn = pixels.withUnsafeMutableBytes { buffer -> Bool in
            guard let context = CGContext(
                data: buffer.baseAddress, width: width, height: height, bitsPerComponent: 8,
                bytesPerRow: width * 4, space: space,
                bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
            ) else { return false }
            context.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
            return true
        }
        return drawn ? (width, height, pixels) : nil
    }
}
