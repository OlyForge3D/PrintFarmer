import Foundation
import os

enum SpoolPickerPhase {
    case selectMaterial
    case selectSpool
}

@MainActor @Observable
final class SpoolPickerViewModel {
    var phase: SpoolPickerPhase = .selectMaterial
    var availableMaterials: [String] = []
    var spools: [SpoolmanSpool] = []
    var searchText = ""
    var selectedMaterial: String?
    var selectedStatus: SpoolStatus?
    var isLoading = false
    var errorMessage: String?
    var isViewActive = true {
        didSet {
            #if DEBUG
            UITestSheetLifecycleProbe.set("picker-active", value: isViewActive ? 2 : 1)
            if !isViewActive { UITestSheetLifecycleProbe.increment("picker-deactivations") }
            #endif
        }
    }

    // Scanning state
    var isQRScannerPresented = false
    var isScanning = false
    var scanError: String?
    var scannedSpoolData: ScannedSpoolData?
    var showScannedDataSheet = false
    var pendingNFCTagLink: ScannedNFCTag?
    var nfcTagLinkData: ScannedSpoolData?

    private let logger = Logger(subsystem: "com.printfarmer.ios", category: "SpoolPicker")
    private var spoolService: (any SpoolServiceProtocol)?
    private var nfcScanner: (any SpoolScannerProtocol)?

    /// Callback set by the view when a spool is auto-selected via scan
    var onAutoSelect: ((SpoolmanSpool) -> Void)?

    func configure(spoolService: any SpoolServiceProtocol) {
        self.spoolService = spoolService
    }

    func configureNFCScanner(_ scanner: any SpoolScannerProtocol) {
        self.nfcScanner = scanner
    }

    func selectMaterial(_ material: String) {
        selectedMaterial = material
        phase = .selectSpool
        Task {
            await loadSpools()
        }
    }

    func backToMaterialSelection() {
        phase = .selectMaterial
        spools = []
        selectedMaterial = nil
        selectedStatus = nil
        searchText = ""
    }

    var filteredSpools: [SpoolmanSpool] {
        var result = spools

        // Always exclude archived and empty spools from the picker
        result = result.filter { spool in
            if spool.archived ?? false { return false }
            if let remaining = spool.remainingWeightG, remaining <= 0 { return false }
            return true
        }

        // Apply material filter first
        if let material = selectedMaterial {
            result = result.filter { $0.material == material }
        }

        // Apply status filter
        if let status = selectedStatus {
            result = result.filter { spool in
                switch status {
                case .available:
                    return !spool.inUse && !(spool.archived ?? false)
                case .inUse:
                    return spool.inUse
                case .low:
                    guard let remaining = spool.remainingWeightG,
                          let initial = spool.initialWeightG,
                          initial > 0 else { return false }
                    return (remaining / initial) < 0.2
                case .empty:
                    if let remaining = spool.remainingWeightG {
                        return remaining == 0
                    } else if spool.initialWeightG != nil {
                        return true
                    }
                    return false
                }
            }
        }

        // Then apply search text filter
        guard !searchText.isEmpty else { return result }
        let query = searchText.lowercased()
        return result.filter { spool in
            spool.material.lowercased().contains(query)
            || (spool.filamentName?.lowercased().contains(query) ?? false)
            || (spool.vendor?.lowercased().contains(query) ?? false)
            || spool.name.lowercased().contains(query)
            || (spool.location?.lowercased().contains(query) ?? false)
            || (spool.comment?.lowercased().contains(query) ?? false)
            || spool.colorNameMatches(query)
        }
    }

    var hasActiveSearch: Bool {
        !searchText.isEmpty || selectedMaterial != nil || selectedStatus != nil
    }

    var activeFilterDescription: String {
        var parts: [String] = []
        if let material = selectedMaterial { parts.append("material: \(material)") }
        if let status = selectedStatus { parts.append("status: \(status.rawValue)") }
        if !searchText.isEmpty { parts.append("search: \"\(searchText)\"") }
        return "No spools match your current filters (\(parts.joined(separator: ", ")))."
    }

    func clearFilters() {
        selectedMaterial = nil
        selectedStatus = nil
        searchText = ""
    }

    func loadMaterials() async {
        guard let spoolService else {
            errorMessage = "Spool service not available"
            return
        }

        isLoading = true
        errorMessage = nil

        do {
            availableMaterials = try await spoolService.listAvailableMaterials()
        } catch {
            logger.warning("Failed to load materials: \(error.localizedDescription)")
            errorMessage = error.localizedDescription
        }

        isLoading = false
    }

    func loadSpools() async {
        guard let spoolService else {
            errorMessage = "Spool service not available"
            return
        }

        isLoading = true
        errorMessage = nil

        do {
            let result = try await spoolService.listSpools(
                limit: 200,
                offset: 0,
                search: nil,
                material: selectedMaterial,
                vendor: nil
            )
            spools = result.items.filter { !($0.archived ?? false) }
        } catch {
            logger.warning("Failed to load spools: \(error.localizedDescription)")
            errorMessage = error.localizedDescription
        }

        isLoading = false
    }

    // MARK: - QR Scanning

    func handleQRScan(qrText: String) {
        #if DEBUG
        UITestSheetLifecycleProbe.set("qr-callback", value: UInt64(qrText) ?? 0)
        UITestSheetLifecycleProbe.set("qr-callback-active", value: isViewActive ? 2 : 1)
        #endif
        isQRScannerPresented = false

        // Try to parse a spool ID from the QR text
        // Common formats: plain integer, URL with /spool/{id}, JSON with "id" field
        if let spoolId = parseSpoolId(from: qrText) {
            Task { await fetchAndSelectSpool(id: spoolId) }
        } else {
            scanError = "Could not find a spool ID in the scanned QR code."
        }
    }

    // MARK: - NFC Scanning

    func handleNFCScan() {
        guard let nfcScanner, nfcScanner.isAvailable else {
            scanError = "NFC scanning is not available on this device."
            return
        }

        isScanning = true
        scanError = nil

        Task {
            guard isViewActive else { return }
            let result = await nfcScanner.scan()
            guard isViewActive else { return }
            await handleScanResult(result)
            isScanning = false
        }
    }

    // MARK: - Shared Scan Result Handler

    func handleScanResult(_ result: SpoolScanResult) async {
        switch result {
        case .printerId:
            scanError = "This is a printer tag, not a filament spool."
        case .spoolId(let id):
            await fetchAndSelectSpool(id: id)

        case .newSpoolData(let data):
            scannedSpoolData = data
            showScannedDataSheet = true
        case .nfcTag(let tag):
            guard let spoolService else {
                scanError = "Spool service not available"
                return
            }
            do {
                let response = try await spoolService.scanTag(
                    uid: tag.uid,
                    format: tag.openPrintTagPayload == nil ? nil : "openprinttag",
                    payloadB64: tag.openPrintTagPayload?.base64EncodedString()
                )
                guard isViewActive else { return }
                if let spoolID = response.matchedSpoolId {
                    await fetchAndSelectSpool(id: spoolID)
                } else if let filament = response.filament {
                    scannedSpoolData = ScannedSpoolData(
                        material: filament.material,
                        colorHex: filament.colorHex,
                        vendor: filament.vendor,
                        weight: filament.weight,
                        diameter: filament.diameter,
                        temperature: filament.settingsExtruderTemp,
                        spoolmanId: nil,
                        filamentId: response.matchedFilamentId ?? filament.id
                    )
                    showScannedDataSheet = true
                } else if response.matchedFilamentId != nil {
                    scanError = "Spoolman matched this tag to a filament but returned no filament details."
                } else if let data = tag.openPrintTagPayload.flatMap(NFCTagParser.parseOpenPrintTag) {
                    pendingNFCTagLink = tag
                    nfcTagLinkData = data
                } else {
                    switch tag.legacyContent {
                    case .spoolId(let id):
                        await fetchAndSelectSpool(id: id)
                    case .newSpoolData(let data):
                        pendingNFCTagLink = tag
                        nfcTagLinkData = data
                    case .printerId:
                        scanError = "This is a printer tag, not a filament spool."
                    case nil:
                        pendingNFCTagLink = tag
                        nfcTagLinkData = nil
                    }
                }

            } catch {
                logger.warning("NFC tag lookup failed: \(error.localizedDescription)")
                scanError = error.localizedDescription
            }

        case .cancelled:
            break

        case .error(let error):
            scanError = error.localizedDescription
        }
    }

    func completeNFCTagLink(to spool: SpoolmanSpool) {
        pendingNFCTagLink = nil
        nfcTagLinkData = nil
        onAutoSelect?(spool)
    }

    // MARK: - Private Helpers

    private func fetchAndSelectSpool(id: Int) async {
        guard isViewActive else { return }
        guard let spoolService else {
            scanError = "Spool service not available"
            return
        }

        isScanning = true
        scanError = nil

        do {
            // Search loaded spools first
            if let existing = spools.first(where: { $0.id == id }) {
                onAutoSelect?(existing)
                isScanning = false
                return
            }

            // Reload all spools without material filter to find the scanned spool
            let result = try await spoolService.listSpools(
                limit: 200,
                offset: 0,
                search: nil,
                material: nil,
                vendor: nil
            )
            let allSpools = result.items.filter { !($0.archived ?? false) }

            if let spool = allSpools.first(where: { $0.id == id }) {
                // Bypass material selection when scanning
                selectedMaterial = spool.material
                phase = .selectSpool
                spools = allSpools.filter { $0.material == spool.material }
                onAutoSelect?(spool)
            } else {
                scanError = "Spool #\(id) not found in inventory."
            }
        } catch {
            logger.warning("Failed to fetch spool #\(id): \(error.localizedDescription)")
            scanError = error.localizedDescription
        }

        isScanning = false
    }

    private func parseSpoolId(from text: String) -> Int? {
        // Plain integer
        if let id = Int(text.trimmingCharacters(in: .whitespacesAndNewlines)) {
            return id
        }

        // URL path: .../spool/123 or .../spools/123
        if let url = URL(string: text) {
            let components = url.pathComponents
            for (index, component) in components.enumerated() {
                if component == "spool" || component == "spools",
                   index + 1 < components.count,
                   let id = Int(components[index + 1]) {
                    return id
                }
            }
        }

        // JSON: {"id": 123} or {"spoolId": 123}
        if let data = text.data(using: .utf8),
           let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
            if let id = json["id"] as? Int { return id }
            if let id = json["spoolId"] as? Int { return id }
            if let id = json["spool_id"] as? Int { return id }
        }

        return nil
    }
}
