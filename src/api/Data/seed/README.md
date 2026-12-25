# PrintFarmer Seed Data

This directory contains YAML configuration files for seeding the database with default manufacturers, printer models, filament types, and component definitions.

## Directory Structure

```
/data/seed/
├── manufacturers.yaml       # Manufacturer definitions
├── filament-types.yaml     # Filament type definitions with temperatures
├── printer-models.yaml     # Printer model definitions (to be created)
└── components/             # Component model definitions
    ├── hotends.yaml        # Hotend model definitions (to be created)
    ├── extruders.yaml      # Extruder model definitions (to be created)
    ├── toolheads.yaml      # Toolhead model definitions (to be created)
    └── nozzles.yaml        # Nozzle model definitions (to be created)
```

## YAML File Format

All YAML files use camelCase for property names and follow these conventions:

### manufacturers.yaml
```yaml
- name: Manufacturer Name
```

### filament-types.yaml
```yaml
- name: Filament Type Name
  defaultHotendTemp: 220
  defaultBedTemp: 60
  isAbrasive: false
  needsEnclosure: false
```

### printer-models.yaml (Future)
```yaml
- name: Printer Model Name
  manufacturer: Manufacturer Name
  buildVolume:
    x: 250
    y: 210
    z: 220
  defaultBackend: PrusaLink  # Moonraker, PrusaLink, OctoPrint, SDCP
  motionType: Cartesian      # Cartesian, CoreXY, Delta, etc.
  hasHeatedBed: true
  hasEnclosure: false
  supportsAutoLeveling: true
  multiMaterial: false
  maxHotendTemp: 300
  maxBedTemp: 120
  maxPrintSpeed: 200
  supportedMaterials:
    - PLA
    - PETG
    - ABS
  toolheads:                   # Number of extruders is derived from toolheads count
    - name: Primary
      toolhead: Stock Toolhead
      hotend: Stock Hotend
      extruder: Stock Extruder
      nozzle: Brass Nozzle
  aliases:
    - slicerType: OrcaSlicer
      slicerModelName: Prusa MK4S
    - slicerType: PrusaSlicer
      slicerModelName: MK4S
```

### components/hotends.yaml (Future)
```yaml
- name: Hotend Name
  manufacturer: Manufacturer Name
  maxTemp: 300
  isHighFlow: false
  description: Description of hotend
  url: https://example.com/product
```

### components/extruders.yaml (Future)
```yaml
- name: Extruder Name
  manufacturer: Manufacturer Name
  gearRatio: "3:1"
  isDirectDrive: true
  description: Description of extruder
  url: https://example.com/product
```

### components/toolheads.yaml (Future)
```yaml
- name: Toolhead Name
  manufacturer: Manufacturer Name
  description: Description of toolhead
  url: https://example.com/product
  defaultHotend: Compatible Hotend Name
  defaultExtruder: Compatible Extruder Name
  defaultNozzle: Compatible Nozzle Name
```

### components/nozzles.yaml
```yaml
- name: Nozzle Name
  manufacturer: Manufacturer Name
  diameter: 0.4
  maxTemp: 300
  nozzleType: Brass          # Brass, HardenedSteel, StainlessSteel, TungstenCarbide,
                             # Abrasive, Diamond, Ruby, PlatedCopper, ToolSteel, Unknown
  hardnessOverride: Auto     # Optional: Auto (derive from nozzleType), Hardened, NotHardened
  nozzleInterface: V6        # V6, Volcano, Revo, Proprietary
  description: Description of nozzle
  url: https://example.com/product
```

## Catalog Manifests

Remote catalog updates (`CatalogUpdateService`) compare the remote manifest with the local one
and download a seed file when its `sha256` changes. Each hash is the SHA-256 of the file after
normalizing CRLF to LF:

```bash
python -c "import hashlib,sys; print(hashlib.sha256(open(sys.argv[1],'rb').read().replace(b'\r\n',b'\n')).hexdigest())" components/nozzles.yaml
```

There are two manifests, because app versions that predate issue #4044 hard-code the manifest
name and ignore manifest fields they do not know:

| Manifest | Read by | Points at |
|---|---|---|
| `catalog-manifest.v2.yaml` | Current app versions | The live seed files |
| `catalog-manifest.yaml` | Older app versions only | Live files they can seed, or frozen copies under `legacy/v1/` |

When you change a seed file, update its hash and bump `version` in `catalog-manifest.v2.yaml`.
Then decide whether older app versions can seed the new content correctly:

- **Yes:** update the same entry and `version` in `catalog-manifest.yaml`.
- **No** (for example a new enum value their code does not parse): copy the last compatible
  content to `legacy/v1/<path>` if it is not already there, and point the legacy entry at that
  copy with its hash. Older versions save the frozen copy at a path they never seed from, so
  they keep their shipped content even without a readable local manifest.

`CatalogManifestIntegrityTests` fails if any hash in either manifest drifts from its file, if
the manifests list different entries, if the v2 manifest points into `legacy/`, or if the
legacy nozzles or printer-models files use enum values (`nozzleType`, `motionType`,
`defaultBackend`) that older versions do not understand. Remote checks
read the manifests from `main`, so `catalog-manifest.v2.yaml` is only available once this
change is released there; until then, update checks on newer builds report that the remote
manifest could not be fetched. A custom `CatalogUpdate:GitHubBaseUrl` mirror must publish
`catalog-manifest.v2.yaml` too.

A catalog update keeps these rules:

- **One snapshot.** Each update fetches the remote `catalog-manifest.v2.yaml` once. It plans,
  verifies downloads and saves the manifest against that snapshot only. A download whose hash
  doesn't match the snapshot (the catalog moved during the update) fails the update before
  anything is committed; try again later.
- **What may be overwritten.** A listed seed file is replaced only if it is absent, or holds bytes
  that match the snapshot, a hash the local baseline manifest records for that path (under any key,
  at the same path or at its frozen `legacy/v1/<path>` copy), or bytes the update journal records the updater wrote. The file
  is re-read after the download, immediately before the atomic replace, so an edit saved during
  the update is kept. Everything else is a local edit and is kept on every later update (issues
  #4363, #4373). Downloads are saved byte for byte. To take the published version of a kept file,
  delete it or restore the published content; a missing listed file is always downloaded.
- **Update journal.** Before writing, the updater records the file's hash in
  `.catalog-update-writes.json` and marks a commit as pending. Before the manifest is saved, each
  entry is reduced to the hash now on disk, or dropped if the file was edited, so older hashes
  never vouch for an operator's bytes. A file the snapshot no longer lists keeps its current hash
  there if it still holds baseline or updater bytes, so a later manifest that lists it again still
  updates it. A corrupt journal grants no trust and makes the next update reseed and commit. A
  journal that can't be opened (for example, held by a backup tool) fails the update before
  anything is written, so it is kept for a retry.
- **When the manifest is saved.** The baseline is replaced with exactly the snapshot's bytes only
  after every listed file matches it or is a kept edit, and after the database reseed succeeds
  whenever files were written or a commit was pending. The catalog version is then recorded, and
  only then is the pending marker cleared. An interrupted or failed update therefore never reports
  success; the next update reseeds and commits even if no file needs writing. Check reports an
  update whenever Apply would act, including a pending commit or a version-only change.
- **One updater at a time.** An update holds an exclusive lock on `.catalog-update.lock` for its
  whole run, so updaters in separate processes sharing one seed volume never interleave. A second
  updater waits up to `CatalogUpdate:ApplyLockTimeoutSeconds` (default 30), then fails without
  writing. Leave the lock file in place. The lock does not coordinate startup seeding or older app
  versions.

A seed directory persisted from an older app version has only `catalog-manifest.yaml`, so that
legacy manifest is the baseline until a v2 update is applied there. A local manifest that can't be
parsed is ignored in favor of the next one, but one that can't be opened or read (for example,
held by a backup tool) fails the update before anything is written. With no readable local
manifest at all, only absent files, files already matching the snapshot, and bytes the update
journal records are treated as safe.

## Customization

To customize seed data for your deployment:

1. Edit the YAML files in this directory
2. Restart the application or use the admin API to reload seed data
3. Changes only affect new/empty databases or explicit reloads

## Validation

All YAML files are validated on load:
- Required fields must be present
- References between files (e.g., manufacturer names) are resolved automatically
- Malformed YAML produces clear error messages in application logs

## Future Features

- Admin API endpoints for importing/exporting seed data as JSON
- Web UI for managing seed data
- Community-shared printer/component profiles
