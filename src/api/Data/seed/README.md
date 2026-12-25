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

A catalog update replaces a local seed file only if the file is absent, already matches the
published content, or still matches the hash the local baseline manifest recorded for it, either
at the same path or at its frozen `legacy/v1/<path>` copy. The baseline is the local
`catalog-manifest.v2.yaml`. A seed directory persisted from an older app version has only
`catalog-manifest.yaml`, so that legacy manifest is the baseline until a v2 update is applied
there. Locally edited files and files the baseline does not list are kept, and each update saves
the published `catalog-manifest.v2.yaml` as the new baseline. It records the published hash, not
a kept file's local bytes, so a kept edit stays protected on every later update (issues #4363,
#4373). To take the published version of a kept file, delete it or restore the published content;
the next update downloads any listed file that is missing locally, even if its published hash is
unchanged. Downloads are saved byte for byte, so they keep matching their published hashes. If an
update is interrupted before it saves the new manifest, every version of a file it wrote is recorded in
`.catalog-update-writes.json`. A later update still replaces a file holding any recorded version, even if
the newer manifest reverted that file's entry, while files edited afterwards are kept. Once the manifest
is saved, the record keeps only files the manifest no longer lists that still hold recorded bytes, so they
are still updated if a later manifest lists them again. An update holds an
exclusive lock on `.catalog-update.lock` in the seed directory for its whole run, so updaters in
separate processes sharing one seed volume never interleave their writes. A second updater waits
up to `CatalogUpdate:ApplyLockTimeoutSeconds` (default 30) and then fails without writing
anything. The lock file is left in place; do not delete it while an update may be running. With
no readable local manifest at all, only files that are absent or already match the published
content are downloaded.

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
