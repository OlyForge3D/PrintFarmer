import SwiftUI
import OSLog
import ImageIO

struct PrinterCardRequestID: Equatable {
    let printerID: UUID
    let path: String?
    let jobName: String?
    let state: String?
    let isFailureSuspected: Bool
    let serviceID: ObjectIdentifier?
}

/// Cards load job media within one viewport of the visible scroll area, a prefetch margin
/// comparable to lazy realization. Cards outside a scroll view load immediately.
enum PrinterCardMediaViewport {
    static func isNear(cardBounds: CGRect, viewport: CGRect?) -> Bool {
        guard let viewport, !viewport.isEmpty else { return true }
        return viewport.insetBy(dx: 0, dy: -viewport.height).intersects(cardBounds)
    }
}

/// What a card knows about its current job's time left (#4435).
enum PrinterCardETA: Equatable {
    /// No status response yet, or the card stopped polling outside the prefetch margin.
    case loading
    /// The status had no usable ETA, no longer matched the card's job, or failed.
    case unavailable
    case remaining(Double)
}

@MainActor @Observable
final class PrinterCardMediaModel {
    private static let logger = Logger(subsystem: "com.printfarmer.ios", category: "PrinterCard")
    private(set) var request: PrinterCardRequestID?
    private(set) var image: UIImage?
    private(set) var eta: PrinterCardETA = .loading
    @ObservationIgnored private var revision = UUID()

    var printTimeLeftSeconds: Double? {
        if case .remaining(let seconds) = eta { seconds } else { nil }
    }

    func cancel() {
        // Lazy-row disappearance must not invalidate the layout it is removing.
        revision = UUID()
    }

    /// Stops polling and forgets the ETA, which would go stale while the card is far off screen.
    func suspendETA() {
        cancel()
        if eta != .loading { eta = .loading }
    }

    func eta(for request: PrinterCardRequestID) -> PrinterCardETA {
        self.request == request ? eta : .loading
    }

    func printTimeLeftSeconds(for request: PrinterCardRequestID) -> Double? {
        self.request == request ? printTimeLeftSeconds : nil
    }

    func load(request: PrinterCardRequestID, service: (any PrinterServiceProtocol)?) async {
        cancel()
        let revision = self.revision
        self.request = request
        image = nil
        eta = .loading
        guard let service else {
            eta = .unavailable
            return
        }
        async let thumbnail: Void = loadThumbnail(request: request, service: service, revision: revision)
        async let status: Void = loadETA(request: request, service: service, revision: revision)
        _ = await (thumbnail, status)
    }

    private func loadThumbnail(
        request: PrinterCardRequestID, service: any PrinterServiceProtocol, revision: UUID
    ) async {
        guard let path = request.path,
              shouldLoadJobData(request) else { return }
        do {
            let data = try await service.getCurrentJobThumbnail(id: request.printerID, path: path)
            guard self.revision == revision, !Task.isCancelled else { return }
            guard let source = CGImageSourceCreateWithData(data as CFData, nil),
                  let thumbnail = CGImageSourceCreateThumbnailAtIndex(source, 0, [
                    kCGImageSourceCreateThumbnailFromImageAlways: true,
                    kCGImageSourceCreateThumbnailWithTransform: true,
                    kCGImageSourceThumbnailMaxPixelSize: 180
                  ] as CFDictionary) else {
                Self.logger.notice("Current-job thumbnail is not a decodable image")
                return
            }
            self.image = UIImage(cgImage: thumbnail)
        } catch {
            guard self.revision == revision, !AttentionFeedViewModel.isCancellation(error) else { return }
            // Never log the URL, response body or token for optional job media.
            Self.logger.notice("Current-job thumbnail unavailable")
        }
    }

    private func loadETA(
        request: PrinterCardRequestID, service: any PrinterServiceProtocol, revision: UUID
    ) async {
        guard shouldLoadJobData(request) else {
            if self.revision == revision { eta = .unavailable }
            return
        }
        repeat {
            do {
                let status = try await service.getStatus(id: request.printerID)
                guard self.revision == revision, !Task.isCancelled else { return }
                guard status.isOnline,
                      status.state?.lowercased() == request.state?.lowercased(),
                      status.jobName == request.jobName else {
                    eta = .unavailable
                    return
                }
                eta = status.printTimeLeftSeconds.map(PrinterCardETA.remaining) ?? .unavailable
                try await Task.sleep(for: .seconds(30))
            } catch {
                guard self.revision == revision, !AttentionFeedViewModel.isCancellation(error) else { return }
                eta = .unavailable
                Self.logger.notice("Current-job ETA unavailable")
                return
            }
        } while self.revision == revision && !Task.isCancelled
    }

    private func shouldLoadJobData(_ request: PrinterCardRequestID) -> Bool {
        let state = request.state?.lowercased() ?? ""
        if ["printing", "paused"].contains(state) { return true }
        return request.isFailureSuspected && state == "error" && request.jobName != nil
    }
}
