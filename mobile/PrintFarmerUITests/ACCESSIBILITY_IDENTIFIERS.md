---
post_title: PrintFarmer UI Test Accessibility Identifier Map
author1: Kane
post_slug: print-farmer-ui-test-accessibility-identifiers
microsoft_alias: jpapiez
featured_image: ""
categories:
  - engineering
tags:
  - ios
  - accessibility
  - ui-testing
ai_note: AI-assisted and reviewed against the shipped Swift implementation.
summary: Canonical accessibility identifiers used by PrintFarmer shell UI tests.
post_date: 2026-09-04
---

## Selector Rules

- Select navigation by accessibility identifier, not visible title.
- Compact-width destinations use `tab.<case>`.
- Regular-width iPad destinations use `sidebar.<case>`.
- `shellDestinationButton(tabIdentifier:)` maps a compact tab identifier to
  its iPad sidebar counterpart.
- The helper queries the canonical `tab.*` identifier first. On SwiftUI
  runtimes that expose tab-bar buttons by label only, it falls back to the
  title mapped by this document while keeping identifier-based call sites and
  records an XCTest warning activity so identifier regressions are not silent.
- SwiftUI can publish a compact tab by title before it attaches `tab.*`.
  Tests whose identity contract needs the stable identifier use
  `identifiedShellDestination(tabIdentifier:)`, which never accepts the title
  fallback and keeps observing within its bounded budget until the identifier
  is exposed (#3033).
- Screen-specific identifiers remain the same in Simple and Two Modes.
- Scanner identifiers describe the scanner flow, not its former navigation
  location.

## Simple Shell

The Simple shell is currently compact-width only.

The Simple shell opens Dashboard, Maintenance, and other management screens
from the Oversight hub using `oversight.destination.<case>`.

| Destination | iPhone |
| --- | --- |
| Attention | `tab.attention` |
| Farm | `tab.farm` |
| Inventory | `tab.inventory` |
| Oversight | `tab.oversight` |

## iPad Sidebar

Regular width presents both Floor and Oversight sections in one sidebar. The
section headers use `sidebar.section.floor` and
`sidebar.section.oversight`.

| Section | Destination | iPad |
| --- | --- | --- |
| Floor | Attention | `sidebar.attention` |
| Floor | Farm | `sidebar.farm` |
| Floor | Tasks | `sidebar.tasks` |
| Floor | Inventory | `sidebar.inventory` |
| Oversight | Overview | `sidebar.overview` |
| Oversight | Fleet | `sidebar.fleet` |
| Oversight | Jobs | `sidebar.jobs` |
| Oversight | Upkeep | `sidebar.upkeep` |
| Oversight | Reports | `sidebar.reports` |

## Two Modes Shell

The segmented mode picker is `navigation.modeControl`.
UI tests may launch directly in Oversight mode with
`--uitesting-two-modes --uitesting-oversight-mode`; this avoids depending on
gesture delivery to SwiftUI's duplicated mode-control accessibility nodes.

### Floor Mode

| Destination | iPhone |
| --- | --- |
| Attention | `tab.attention` |
| Farm | `tab.farm` |
| Tasks | `tab.tasks` |
| Inventory | `tab.inventory` |

### Oversight Mode

| Destination | iPhone |
| --- | --- |
| Overview | `tab.overview` |
| Fleet | `tab.fleet` |
| Jobs | `tab.jobs` |
| Upkeep | `tab.upkeep` |
| Reports | `tab.reports` |

Two Modes roots expose `oversight.root.<case>`. Their child rows use the same
`oversight.destination.<case>` identifiers as the Simple Oversight hub.

## Oversight Destinations

The shipped cases are:

- `oversight.destination.dashboard`
- `oversight.destination.dispatch`
- `oversight.destination.filamentCoverage`
- `oversight.destination.maintenance`
- `oversight.destination.maintenanceAnalytics`
- `oversight.destination.predictiveInsights`
- `oversight.destination.jobHistory`
- `oversight.destination.jobTimeline`
- `oversight.destination.locations`
- `oversight.destination.uptimeReliability`
- `oversight.destination.navigationSettings`

## Account And Navigation Settings

| Surface | Identifier |
| --- | --- |
| Account toolbar button | `navigation.account` |
| Account screen root | `account.root` |
| Notifications | `account.destination.notifications` |
| Settings | `account.destination.settings` |
| Manage Servers | `account.destination.manageServers` |
| Offline Queue | `account.destination.offlineQueue` |
| Navigation settings row | `settings.navigation` |
| Navigation settings root | `navigation.settings` |
| Automatic layout | `navigation.layout.automatic` |
| Simple layout | `navigation.layout.simple` |
| Two Modes layout | `navigation.layout.twoModes` |

## Relocated Scan And Lookup Flows

| Flow | Identifier |
| --- | --- |
| Inventory scan menu | `inventory.scan` |
| Inventory NFC action | `inventory.scan.nfc` |
| Continuous barcode intake | `inventory.scan.barcodeIntake` |
| Farm printer lookup | `farm.printerLookup` |
| Farm printer lookup row | `farm.printerLookup.row.<printer-uuid>` |
| Primary scanner action | `scan.primary` |
| Scanner NFC hint | `scan.nfc.hint` |
| Unrecognized scan Add Spool action | `scan.unrecognized.addSpool` |
| Unrecognized scan Done, pinned in the footer at accessibility text sizes | `scan.unrecognized.done` |
| Remembered-code Add Spool confirmation | `barcodeIntake.aliasAddSpool` |
| Remembered-code Not Now | `barcodeIntake.aliasCancel` |
| Map/Remember Code scanned value | `mapBarcode.code` |
| Map/Remember Code scrollable list | `mapBarcode.list` |
| Map/Remember Code material selection or input | `mapBarcode.material` |
| Map/Remember Code existing material picker | `mapBarcode.selectMaterial` |
| Map/Remember Code existing vendor picker | `mapBarcode.selectVendor` |
| Map/Remember Code existing filament picker | `mapBarcode.selectFilament` |
| Map/Remember Code add selected spool | `mapBarcode.addSpool` |
| Map/Remember Code retry loading catalog | `mapBarcode.retryLoad` |
| Map/Remember Code catalog loading error | `mapBarcode.loadError` |
| Map/Remember Code show create form | `mapBarcode.showCreate` |
| Map/Remember Code create submit | `mapBarcode.create` |
| Map/Remember Code new-filament total weight | `mapBarcode.totalWeight` |
| Map/Remember Code new-filament spool weight | `mapBarcode.spoolWeight` |
| Map/Remember Code new-filament diameter | `mapBarcode.diameter` |
| Map/Remember Code new-filament density | `mapBarcode.density` |
| Map/Remember Code notice that created-filament entries are locked for Retry | `mapBarcode.lockedNotice` |
| Add Spool notice that entries are locked (spool created or possibly created) | `addSpool.lockedNotice` |
| Measurement entry row container, including its inline correction (Add Spool and Map/Remember Code) | `<field identifier>.row`, e.g. `mapBarcode.density.row`, `addSpool.totalWeight.row` |
| Map/Remember Code save error message | `mapBarcode.error` |
| Map/Remember Code retry after a definite failure | `mapBarcode.retry` |
| Map/Remember Code done after an uncertain spool outcome | `mapBarcode.uncertainDone` |
| Map/Remember Code Skip at accessibility text sizes | `mapBarcode.skip` |

## Filament Inventory Filters

At accessibility text sizes, More opens a list in place of its menu (#4257).
The list's rows keep the menu choices' identifiers.

| Control | Identifier |
| --- | --- |
| Filter row | `inventory.filters` |
| All | `inventory.filter.all` |
| Loaded | `inventory.filter.loaded` |
| Low | `inventory.filter.low` |
| Material chip, or a material choice in More | `inventory.filter.material.<material>` |
| No NFC choice in More | `inventory.filter.no-nfc` |
| More | `inventory.filter.more` |
| More list at accessibility text sizes | `inventory.filter.more.list` |
| More list Done, pinned in the footer | `inventory.filter.more.done` |
| More list footer | `inventory.filter.more.footer` |
