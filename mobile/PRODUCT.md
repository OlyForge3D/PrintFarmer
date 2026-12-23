# Product

<!-- impeccable:product-schema 1 -->

Scope: the native iOS client in `mobile/`. The backend and React app share
the API, but the phone and web serve different jobs.

## Platform

ios

## Users and Purpose

**The phone is for the farm floor. The web is the full console.**

Floor operators walk between printers, harvest plates, load filament and
clear failures with one hand and divided attention. Success means seeing the
farm, running its queue, handling filament or scanning a physical identifier
without hunting through an analytical dashboard.

Owners and managers use the web for reporting, maintenance planning,
reliability, predictive insights, dispatch analysis, locations and history.
The mobile app is not a second web console.

## Navigation

- **Farm**: one printer list and printer detail. Notification attention links
  open Farm with its Needs attention filter applied.
- **Queue**: print jobs and their actionable detail.
  Job History opens full-screen on iPad and remains a sheet on iPhone;
  its detail navigation stays inside that presentation.
  Job History's Done button sits in a fixed trailing row at the top of
  its content at every text size, not in the navigation bar.
  Job Detail keeps its wrapping job title in the scroll content at every
  text size, with native back navigation above it.
- **Filament**: spool inventory, add spool and assignment. Printed-parts
  inventory and harvest are web-only.
- **Scan**: a floating button above the tab bar on every tab. The shared
  scanner handles spools only: spool QR/NFC tags and labels for an existing
  spool open it, NFC tags carrying new-spool data start spool creation, and
  valid GTIN-8/12/13/14 product barcodes open barcode intake. An unknown
  product barcode is mapped to a filament (persisted as that filament's
  Spoolman GTIN) before a spool is imported. UPC-E is expanded to its UPC-A
  GTIN first. A non-GTIN code such as an Amazon FNSKU sticker (Code 128/39
  text or a non-link QR payload) opens barcode intake in **Remember Code**
  mode: the first scan asks the user to choose an existing filament by
  alphabetically ordered material, matching vendor, and matching filament name,
  or create a new filament. It saves the exact code against the chosen filament ID in PrintFarmer (a
  case-sensitive alias, kept separate from the Spoolman GTIN and NFC
  mappings), then adds a spool of it. A later scan of the same code shows the
  remembered filament and adds another spool once the user confirms. Lookup or
  save failures show Retry and never create anything. Codes made only of
  digits, spaces and dashes are never remembered: they are spool IDs or GTINs.
  A number that is neither a GTIN nor an existing spool ID, an app link that is
  not a spool, or a code longer than 128 characters is reported as
  unrecognized with an **Add Spool** action that opens manual spool creation.
  A spool link or ID for a spool that is not on the server shows **Spool Not
  Found** with the same **Add Spool** action (manual creation only). An NFC
  tag pointing to a missing spool opens **Link NFC Tag** to relink it to an
  existing spool or create one; it never enters Barcode Intake. An existing
  spool ID wins over a GTIN
  mapping with the same digits. A scan never dead-ends.
  Add Spool opens full-screen on iPad from every entry point and remains a
  sheet on iPhone. Other scan-result presentations retain their existing sheets.
- **Account avatar**: notifications, Settings, Servers and offline activity.

iPhone has exactly three tabs: Farm, Queue and Filament. Regular-width iPad
has the same three sidebar items. There are no shell preferences,
Floor/Oversight groups, duplicate Fleet destination, Attention or Tasks tabs,
or Two-modes promotion. Retired analytical deep links open Farm.

## Operating Context

- Shop floors have movement, noise, variable lighting and intermittent networks.
- Read caches and the offline action queue must expose honest staleness.
- SignalR supplies real-time printer and job events.
- Physical labels use QR, barcode or NFC.
- One device supports multiple registered servers; credentials are per-server
  in Keychain and registrations are on-device.
- Server capability flags still govern actions and data, not the three core tabs.

## Constraints

- iOS 17+, SwiftUI, Swift Concurrency, MVVM and repository services. Test CI and distribution use `xcode-27` with Xcode 27.2 (27B52). Device archives require iOS SDK 27+; simulator tests and captures use the iOS 27.2 (24B8117) runtime.
- Shared `/api/*` contract: camelCase JSON and string enums.
- No mobile-only DTOs without a genuine contract need.
- Native navigation and minimum 44-point targets on iPhone and iPad.
- Analytical work belongs on the web, not another phone navigation group.

## Brand and Accessibility

- PrintFarmer accent green `#10b981`, secondary blue `#1d4ed8`; light background
  `#ffffff`, dark background `#0b1020`.
- Light, dark and system themes are first-class.
- Status pairs color with text; no motion-status or homed-axes card badges.
- Dynamic Type, VoiceOver labels/hints and stable navigation identifiers.
- One-handed reach is the primary interaction constraint.
- Licensed AGPL-3.0-only from PrintFarmer v0.2.3.

## Product Principles

1. **Floor work first.** See printers, run the queue, handle filament, scan.
2. **One home per job.** No duplicated Farm/Fleet or competing navigation shells.
3. **Honest state.** Offline, stale and unavailable are not success.
4. **Native before novel.** Platform controls and gestures carry the workflow.
5. **Web for depth.** Analytics and administration stay in the full console.

## Evidence

The app consumes the real shared API, SignalR and capability flags.
[The distill plan](docs/distill/PLAN.md) and
[illustrative mockups](docs/distill/mockups.html) define the target surface.
Mock farm names and job data are illustrative; no customer or performance
claims should be invented.
