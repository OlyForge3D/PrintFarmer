# Running E2E Tests

## Existing Visual / Navigation Tests

These run against the dev server alone (no API data required):

```bash
cd src/Web/ReactApp
npm run test:e2e                     # all E2E tests
npm run test:e2e:chromium            # Chromium only
npm run test:e2e -- --project=firefox  # Firefox only
```

The profile-import motion regression holds a mocked import open and checks the
dialog's accessible feedback and computed animations with both motion preferences.
It requires no backend or printer:

```bash
npm run test:e2e -- e2e/profile-import-motion.spec.ts --project=chromium --project=mobile-chrome
```

## Settings Editor to Real Orca G-code

The opt-in `slicer-settings` suite inventories **all** process and filament
registry keys. It edits individual settings through the process Apply or
filament save/select UI, submits new jobs to a real worker, and compares each
requested value with the newly generated Orca 2.4.2 `CONFIG_BLOCK`. A saved
profile alone is not a pass. Unresolved keys fail the suite; explicit exclusions
remain in the report and are never counted as verified.

The filament editor adapts native vector settings to its controls and restores
their string-array wire format on save. Unedited fields and hidden extruder
entries are preserved; edited percentages retain their percent suffix.

Use .NET SDK 10, the normal frontend dependencies, Playwright Chromium and a
clean, committed worktree. Run:

```powershell
cd <repo-root>\src\Web\ReactApp
$env:ORCA_TEST_ROOT = '<private upstream OrcaSlicer 2.4.2 portable directory>'
npm run test:e2e -- --config playwright.slicer-settings.config.ts
```

`ORCA_TEST_ROOT` must contain the executable and `resources\profiles`; do not
point it at a shared worker's writable profile/cache directory. The dedicated
config starts its own loopback API (15245), worker (15246), UI (13000), and
Moonraker emulator (17125), refuses occupied ports, and creates fresh SQLite
databases, model/artifact storage and profile caches on every invocation.
Before starting any application host, a .NET file-based preflight builds the
existing API, worker and emulator projects and resolves the API's actual
configuration ordering and production storage/temp/DataProtection providers.
Missing or external effective destinations fail before host startup. Every
host runs with a private working/temp directory; the worker also receives
private per-user engine configuration/cache paths.
The private A1 mini machine-profile copy places the wipe tower at (15, 140),
inside its 180 mm bed, and supplies a small clumping-detection exclusion area.
For prime-tower coverage, both per-key jobs enable clumping detection through
the process editor; without that dependency Orca 2.4.2 disables single-filament
towers. The report records and verifies that dependency in both artifacts before
requiring the distinct prime-tower value. Stock portable profiles are unchanged;
this fixture setup is not machine-editor or physical clumping-detection coverage.
Stock filament profiles can contain the legacy `chamber_temperatures` alias.
The filament editor displays it as `chamber_temperature` and removes the alias
only when that setting is edited or reset, so Orca cannot overwrite the edit
with a stale legacy value. Unrelated edits preserve the original wire values.
The build CLI uses the established NuGet package cache only as a **read-only
local feed**. Restore/extraction, HTTP caches, lock state and CLI metadata have
explicit private destinations; the subsequent build uses `--no-restore`.
Missing packages may be downloaded from NuGet.org into that private cache;
there is no fallback to restoring into a shared destination. SDK certificate
generation, telemetry, global-tool PATH changes and workload advertising
downloads are explicitly disabled.
No Docker or physical printer is needed. Browser print/queue dispatch is
blocked; generated files are **never** sent to a printer.

Each run prints its scratch directory and writes `coverage.json`, baseline and
per-setting G-code plus submitted profile snapshots there. Set
`PF_SETTINGS_TEST_ROOT` to choose the parent evidence directory. Keep it short
on Windows (the default temp directory works): MSBuild reference resolution can
reject extracted dependency paths over 260 characters even when normal file
reads support them. Retain evidence for diagnosis and remove only that run's
directory when finished. Do not set
the internal `PF_SETTINGS_RUN_ROOT`: Playwright passes it to its own test worker.
The portable Windows binary rejects `--version`, so the harness disables that
startup probe only for its private worker and instead requires the actual
G-code header to identify 2.4.2.
The report distinguishes UI attempts, accepted submissions, and `executed`
settings with newly generated, downloaded G-code; only matching distinct values
count as `configVerified`.
An option absent from the shared baseline gets an explicit UI-saved per-key
baseline before the second distinct edit. Both artifacts and the baseline job
ID remain in the report; a key still absent remains unresolved.
The two filament compatibility-condition scalars use Orca 2.4.2's audited CLI
mapping: `compatible_prints_condition` becomes slot 0 of
`compatible_process_expression_group` (one entry), and
`compatible_printers_condition` becomes slot 1 of
`compatible_machine_expression_group` (three entries). Both require exact
single-filament cardinality and the correct slot; a same-named scalar from
another profile is not evidence. The report retains the emitted vector.
`run.json` and every coverage report identify the full source commit and tree, normalized
SHA-256 identities of harness/registry inputs, a unique run ID and the engine
binary hash. Uncommitted inputs, source changes during execution and stale
worker handoffs fail. Every boundary checks the entire tracked worktree, not only
the selected harness hashes. A separate source monitor watches tracked parent
directories before the blocking build and latches tracked-file changes,
atomic replacements and directory renames, including changes restored before
the next boundary. Windows uses PowerShell's native `FileSystemWatcher` with
nonrecursive notifications and a 64 KiB buffer to tolerate nested build-output
traffic. A missing, failed, overflowing or terminated monitor invalidates the
run; untracked build outputs are not source changes.
`PF_SETTINGS_RUN_ROOT` and `PF_SETTINGS_RUN_ID` are private
launcher-to-worker handoffs, not user-selectable reuse options.
For focused diagnosis only, `PF_SETTINGS_KEYS` accepts comma-separated qualified
keys such as `process.brim_width,filament.nozzle_temperature`. Every unselected
registry row remains unresolved and the command **fails**; this mode cannot
produce exhaustive acceptance. Clear that variable for the full run.

Configuration retention is not physical behavior proof. Limited independent
heater-command and extrusion-plane checks are recorded separately. A negative
control must reject replacement of a changed emitted value with its baseline.
Every registry key remains visible in the report, including non-emitted keys,
unsupported controls, intentional submission-policy exclusions and failures;
an incomplete run is not exhaustive coverage.

For post-processing, the suite uses only its checked-in proof script: it refuses
files outside the private run and appends a comment to complete Orca G-code.
It never invokes a user-configured post-processing program. Orca 2.4.2's CLI
disables `run_post_process_scripts`; configuration retention is not evidence that
the program ran. Heater evidence requires a target absent from every baseline
heater command so an unchanged unrelated phase cannot produce a false pass.

## Monolith Smoke Journeys (Wire-Contract Corpus)

`e2e/monolith-smoke/` (issue #2286) is a small, bounded set of authenticated
browser/API journeys against the real monolith API + React app that assert
**intercepted response payloads** — not just rendered text — structurally
against the canonical, read-only wire-contract corpus at
`fixtures/wire-contracts/api/**` (issue #2238), via the shape comparator at
`src/test/wireContractShape.ts` built on the existing `src/test/
wireContracts.ts` loader.

This is deliberately narrow: it is **not** a conversion of the other 40+
existing e2e specs under `e2e/`, and it does not merge with
`tests/ui-validation/`. It covers exactly:

| Spec | Surface | Endpoint | Corpus fixture |
|------|---------|----------|-----------------|
| `admin-overview-smoke.spec.ts` | Admin/settings | `GET /api/admin/overview` | `api/admin-overview/overview.live-shape.json` |
| `print-queue-smoke.spec.ts` | Printer/queue | `GET /api/job-queue` (Print Queue → Timeline tab) | `api/print-queue/queue.empty-collection.json` |
| `tasks-widget-smoke.spec.ts` | Task | `POST` / `GET /api/tasks` | `api/tasks/tasks.populated.json`, `api/tasks/tasks.empty-collection.json` |
| `corpus-mutation-control-smoke.spec.ts` | (meta) | reuses `GET /api/admin/overview` | proves the shape assertion is non-vacuous |

`print-queue-smoke.spec.ts` (rather than the dashboard's printer-gated
`TasksWidget` "Create Task" UI flow) is the printer/queue journey because
`PrinterDashboard.tsx` only renders any dashboard widget once at least one
printer exists, and a fresh SQLite dev DB cannot currently have one seeded:
`DatabaseInitializer.SeedAllAsync`'s YAML catalog seed pipeline throws
partway through on a pre-existing, out-of-scope FK-constraint failure in
`SeedNozzlesAsync`, so `SeedPrinterModelsAsync` never runs and there is no
"Unknown" `PrinterModel` for `PrintersService` to fall back to. The Print
Queue page's Timeline tab has no such printer-gated empty state and always
issues a real `GET /api/job-queue` call, so it exercises a genuine,
network-intercepted browser journey without needing a printer to exist.
Because the corpus's own `queue.empty-collection.json` fixture is `[]`
(there is no populated-element template on a printer-less DB), this
particular assertion only proves array kind/emptiness, not per-element
structure — the populated-object shape check is instead covered by
`tasks-widget-smoke.spec.ts` against `tasks.populated.json`.

### Running locally

1. Start the API against an isolated, seeded SQLite DB:

   ```bash
   cd src
   $env:ASPNETCORE_ENVIRONMENT = "Development"
   $env:ASPNETCORE_URLS = "http://localhost:5245"
   $env:DB_PROVIDER = "sqlite"
   $env:ConnectionStrings__Default = "Data Source=$env:TEMP\monolith-smoke.db"
   $env:NetworkDiscovery__EnableDiscovery = "false"
   # Required or the API host throws an unhandled startup exception
   # (SlicerApiKeyStartupValidationService).
   $env:WorkerAuth__SharedKey = "local-dev-worker-key"
   dotnet run --project ./api/Farm.Web.Api.csproj --no-launch-profile
   ```

2. Run the suite — Playwright's own `webServer` config starts the React dev
   server automatically:

   ```bash
   cd src/Web/ReactApp
   npm run test:e2e:monolith-smoke
   ```

CI runs the same suite in `.github/workflows/monolith-smoke.yml` (a new,
standalone workflow — not a change to `ci.yml` or `deployment-tests.yml`,
per the epic's file-ownership matrix).

## Deployed slicer coverage (emulator phase B)

These `e2e/emulator/` specs run against the deployed stack and its real
OrcaSlicer worker during daily phase B.

| Route / page | Feature area | Spec coverage |
|---|---|---|
| `/slicer` — `NewSliceJobPage` and job selectors | Printer selection | `slicer-workflows.spec.ts` identifies the printer selected by the UI as its default, switches to a different seeded printer, and verifies the sidebar and machine-profile control respond within 15 seconds. |
| `/files` → `/slicer` — model upload and `SlicerWorkspace` | Model upload, loading, and machine/filament/process selection | `slicer-workflows.spec.ts` uploads a unique generated STL, loads it into the slicer, and selects compatible profiles exposed by the deployed worker; it removes the model afterward. |
| `/slicer` — `SliceProgressOverlay`, `GcodePreviewModal` | Real slicing and results | `slicer-workflows.spec.ts` submits a slice, waits for worker completion, opens G-code Preview, and confirms the completed job in Jobs. It never sends a print to a printer. |
| `/profiles/import?modelId=…` → `/admin/settings?scope=system&tab=slicing&sub=profiles` — `SlicerProfilesPage` | Profile import and library tabs | `slicer-profiles.spec.ts` selects a compatible machine and filament, asserts the per-profile import `outcomes` (created, linked, already imported, or owned by another model, and never `PersistenceFailed`), then visits all four library tabs. |
| `/admin/settings?scope=system&tab=slicing&sub=profiles` — `SlicerProfilesPage` My Profiles | Custom profile library mutations | `slicer-profile-library.spec.ts` uploads three custom process profiles through the UI, renames one, deletes one from its row, and bulk-deletes the rest, verifying each request payload and the persisted rows. It removes anything it created. |
| `/slicer` — `SlicerWorkspace` plates | Multi-plate editing | `slicer-workspace-tools.spec.ts` builds two plates from three synthetic models and asserts the slice request carries only plate 2's models and transforms before the job completes. |
| `/files` — `QuickSliceModal` | Quick Slice | `slicer-quick-slice.spec.ts` quick-slices a library model and asserts the submitted model, engine, and system profile selections before the job completes. |
| `/admin/workers` → `/admin/workers?workerTab=jobs` — `WorkerManagementPage` | Worker and job management | `slicer-workers.spec.ts` checks the worker list, status filter, and new-job affordance, then the workflow spec confirms its completed job in the Jobs view. |
| `/admin/workers?workerTab=jobs` — `SliceJobsPanel` | Job retry and cancel | `slicer-job-cancel-retry.spec.ts` slices a deliberately invalid model (zero STL normals) so the job fails, admin-disables the enabled workers to hold the retried job in Queued, cancels it, retries it again, re-enables the workers, and asserts the requeued attempt is reprocessed. A separate `afterEach` re-enables every worker it disabled. Because worker state is shared by the whole stack, it runs in the `chromium` project only, so parallel projects never overlap the disable window. In a local parallel run, other slicing specs' jobs wait in Queued during that window; use `--workers=1` if they time out. |

### Explicit exclusions

- Per-setting edits, custom-profile saves, and proof that each value changes
  generated G-code are not part of phase B, per the user decision. The separate
  isolated `e2e/slicer-settings/` suite covers that contract.
- Painting (color, support, seam, fuzzy skin), sequential printing/print order,
  and clearance zones are not part of the slice request contract, so a deployed
  slice cannot prove them. The text tool produces blob-URL models that the slice
  payload drops. Cut planes and paint/text placement need 3D-canvas selection,
  which is not deterministic under headless software WebGL. Evidence is on #3839.
- Profile compare and the standalone profile detail view are not routed in the
  app. The profile-family wizard and Orca bundle export are not exercised.
- `SendToPrinterModal` is excluded because it can dispatch a job to physical
  hardware. Worker registration/configuration and stuck-job recovery are excluded.
- Alternate slicer engines are excluded because phase B deploys one OrcaSlicer
  worker. Sending a print to a physical printer is always excluded.
- The WebGL fallback remains covered by the separate #3828 work and is not
  duplicated here.
- The deferred advanced workflow coverage is tracked in #3839.
- The deployed stack preloads every worker profile, so the profile-import spec
  proves creation only when a compatible machine profile is missing; otherwise
  it verifies linking or an expected duplicate through the import `outcomes`.
  Universal library filaments have no `compatible_printers` and are reported as
  `IncompatibleWithModel`. An isolated creation fixture is tracked in #3839.

Run the same selection used by daily phase B from
`src/Web/ReactApp/`:

```bash
npm run test:e2e:emulator -- --project=chromium --workers=1 --grep-invert Moonraker
```

The printer switch assertion is intentionally not skipped or marked
expected-failure: it is the regression check for issue #3833. The seeded
Moonraker printer records are used only as slicer targets; these tests do not
dispatch prints or operate physical printer hardware.

The profile-import test removes newly created profile rows, but importing can
also link an existing machine profile to the selected printer model. The
cancel/retry test briefly disables every enabled slicer worker. Real slices
leave completed and failed jobs and artifacts. These effects persist until daily
phase B tears down its disposable validation stack; do not run this selection
against a shared or production database.

`harvest-outcomes.spec.ts` bundles the real harvest dialog and styles in memory
for Playwright. The five synthetic outcomes work with a static SPA origin
without serving source files or starting Vite. All harvest responses and the
parts lookup are intercepted; unexpected writes cannot reach the deployment.
Use `--grep 'Synthetic harvest outcomes'` to select just these cases with the
deployed-stack configuration (`BASE_URL` points to the static SPA and Playwright's
`webServer` is disabled).

## Running E2E Tests with the Moonraker Emulator

Printer-facing emulator specs live in `e2e/emulator/` (the `printer-*.spec.ts`,
`job-lifecycle.spec.ts`, and `discovery.spec.ts` files) and assert against a
**deterministic Moonraker emulator seed contract** rather than accepting
empty/optional UI states. They require:

1. The PrintFarmer API running and seeded with the five printers below,
   each backed by the real `Farm.Backend.Plugin.Moonraker` backend
   (`printer.backend === "Moonraker"`), pointed at the standalone Moonraker
   emulator containers (`src/moonraker-emulator/Farm.Moonraker.Emulator`).
2. The React dev server (`npm run dev`).
3. Direct network access to each scenario's emulator container control API
   (see below) for the job-lifecycle, files, history, and MMU specs — e.g. the
   `docker-compose.daily-validation.yml` overlay, which publishes the four
   ports loopback-only and enables `Emulator:EnableControlApi`.

### Deterministic seed contract

Confirmed directly against `src/moonraker-emulator/Farm.Moonraker.Emulator`
and `src/api/Services/Startup/MoonrakerEmulatorSeed*.cs`, which landed in
this worktree while these specs were being written:

| Printer name         | State                 | Notes                                                          |
|-----------------------|-----------------------|-------------------------------------------------------------------|
| `Moonraker Ready`      | Idle / Ready          | Online, no active job                                            |
| `Moonraker Printing`   | Printing              | Online, deterministic progress (0% until advanced — see below)   |
| `Moonraker Paused`     | Paused                | Online, resumable job at a seeded 20% (120s / 600s)               |
| `Moonraker Shutdown`   | Shutdown/error        | Connection to Moonraker up; Klipper firmware down                |
| `Moonraker Offline`    | Offline               | No backing container at all — a real connection failure          |

- `Moonraker Ready`/`Printing`/`Paused`/`Shutdown` are each served by their
  **own container instance** of the same emulator image (see
  `docker-compose.moonraker-emulator.yml`), not one shared instance.
  `Moonraker Offline` is seeded in the PrintFarmer DB pointing at
  `http://moonraker-offline:7125`, a hostname nothing listens on.
- Exactly one live virtual file is seeded per printer: `benchy.gcode`.
  `calibration_cube.gcode` is **not** a live file — it is confirmed to be
  only the filename of the one pre-seeded history entry.
- History starts with exactly one `completed` job
  (`calibration_cube.gcode`). There is no pre-seeded `cancelled` entry —
  `printer-history.spec.ts` drives a real start→cancel sequence itself to
  produce one, so the test doesn't depend on other files having run first.
- The `Printing` scenario's progress starts at exactly **0%** after a reset
  (the virtual clock's `TimeScale` defaults to 0, so nothing auto-ticks) —
  "stable" in this contract means "does not drift on its own", not
  "non-zero". Use the control API to advance it deterministically.
- A "Nozzle Cam" webcam fixture is seeded on every controllable printer
  (not `Offline`), giving at least one working **local** camera snapshot
  (no external network dependency).
- Discovery returns at least one deterministic candidate that is **not**
  one of the five printers above (i.e. it hasn't been added yet).
- Spoolman is treated as an independent integration boundary — the
  card/sidebar "Spool" section only renders when `/api/spoolman/config` +
  `/api/spoolman/health` report ready, or the printer already carries spool
  assignment data.

### Emulator control API

Confirmed from `Farm.Moonraker.Emulator.Endpoints.ControlApiEndpoints`. Only
mapped when `Emulator:EnableControlApi=true` (off by default; the
daily-validation compose overlay turns it on). **Each controllable scenario
is its own root emulator instance** — control calls are never
path-prefixed with a printer id (no `/printers/{id}/...`); instead each
scenario has its own independently configurable base URL:

| Scenario   | Default URL               | Override env var                |
|------------|----------------------------|-----------------------------------|
| `ready`    | `http://127.0.0.1:17125`   | `MOONRAKER_EMULATOR_URL_READY`     |
| `printing` | `http://127.0.0.1:17126`   | `MOONRAKER_EMULATOR_URL_PRINTING`  |
| `paused`   | `http://127.0.0.1:17127`   | `MOONRAKER_EMULATOR_URL_PAUSED`    |
| `shutdown` | `http://127.0.0.1:17128`   | `MOONRAKER_EMULATOR_URL_SHUTDOWN`  |

(`MOONRAKER_EMULATOR_HOST` overrides the default host, `127.0.0.1`, used
when composing a default port-based URL.) `Moonraker Offline` has no URL
and no control surface — it has no backing instance by design.

`e2e/fixtures/moonraker.ts`'s `createMoonrakerControl()` uses, against the
correct scenario's own root URL:

| Method | Path                        | Purpose                                                                 |
|--------|------------------------------|--------------------------------------------------------------------------|
| `POST` | `/__emulator/reset`          | Restore the instance's complete deterministic baseline, including printer state, virtual time, files, history/totals, Spoolman, MMU, and faults. |
| `POST` | `/__emulator/time/advance`   | Body `{ seconds }` — advances this instance's deterministic virtual clock; there is no direct "set progress" call, so `advancePrintProgress(scenario, percent)` converts percent → the equivalent `seconds` (progress = elapsedSeconds / 600). |
| `GET`  | `/__emulator/printers`       | Authoritative current state (Klippy state, print state, filename, progress, virtual time) for this instance's printer(s). |
| `POST` | `/__emulator/printer/sensor` | Body `{ objectName, fields }` — changes a configured Klipper sensor and emits a real Moonraker status update. |
| `POST` | `/__emulator/printer/mmu`     | Select `None`, `HappyHare`, `Afc`, `Qidibox`, or `SnapmakerU1` for deterministic protocol/UI coverage. |

These calls fail the test explicitly (naming the exact missing route and
status code) if the control API is unreachable — they never no-op or
silently skip.

Two more helpers call the *real* Moonraker file endpoints directly (not the
control API) for test setup/cleanup that doesn't disturb the guaranteed
`benchy.gcode` seed file, since file state isn't touched by `/reset`:
`uploadScratchGcodeFile` (`POST /server/files/upload`) and
`deleteScratchGcodeFile` (`DELETE /server/files/gcodes/{path}`).

### 1. Start the API + emulator

Refer to `docs/MOONRAKER_EMULATOR_VALIDATION.md` / the backend lane's setup
docs (and `docker-compose.moonraker-emulator.yml` /
`docker-compose.daily-validation.yml`) for standing up the four emulator
instances and seeding the API. The React E2E suite itself only needs:

- `API_BASE_URL` (default `http://127.0.0.1:5245`) reachable and healthy.
- The four scenario URLs in the table above reachable, with
  `Emulator:EnableControlApi=true`, for job-lifecycle/reset/upload control
  calls.
- Optionally, `E2E_ADMIN_USERNAME` + `E2E_ADMIN_PASSWORD` (and optional
  `E2E_ADMIN_EMAIL`) if an admin account was already provisioned externally
  (e.g. the daily immutable-image smoke setup) and `/api/setup/status`
  already reports `needsSetup: false` — see "Fixtures" below and issue
  #1586. Leave unset for a normal pristine-database local run; the fixture
  self-provisions its hardcoded `e2e-admin` default in that case.

### 2. Start the React dev server

```bash
cd src/Web/ReactApp
npm run dev
```

### 3. Run the Moonraker emulator E2E tests

Because these specs share a live, stateful backend (the same five named
printers are read and mutated across files), run them **serially** —
`test:e2e:moonraker` always passes `--workers=1`:

```bash
cd src/Web/ReactApp
npm run test:e2e:moonraker                              # Moonraker-tagged specs only, single worker
npx playwright test e2e/emulator/ --workers=1            # all emulator specs, single worker
npx playwright test e2e/emulator/ --workers=1 --headed   # watch in browser
```

### 4. Run a single spec

```bash
npx playwright test e2e/emulator/printer-status.spec.ts --workers=1
npx playwright test e2e/emulator/printer-sensors-live.spec.ts --workers=1 --project=chromium
npx playwright test e2e/emulator/job-lifecycle.spec.ts --workers=1
npx playwright test e2e/emulator/discovery.spec.ts --workers=1
npx playwright test e2e/emulator/printer-files.spec.ts --workers=1
npx playwright test e2e/emulator/printer-history.spec.ts --workers=1
npx playwright test e2e/emulator/printer-camera.spec.ts --workers=1
npx playwright test e2e/emulator/printer-spoolman.spec.ts --workers=1
npx playwright test e2e/emulator/printer-mmu.spec.ts --workers=1
npx playwright test e2e/emulator/printer-responsive.spec.ts --workers=1
npx playwright test e2e/emulator/printer-accessibility.spec.ts --workers=1
```

### 5. Type-check and lint the E2E suite

```bash
npm run typecheck:e2e     # tsc --noEmit against e2e/**, strict mode
npm run lint               # eslint . (covers e2e/**/*.ts too)
npm run test:e2e:list      # Playwright test discovery dry-run (no server required)
npm run test:run -- e2e/fixtures/emulator-setup.unit.test.ts  # Vitest unit coverage for fixture logic (no server required)
```

The daily suites run against a production frontend, not Vite. Observe live
SignalR frames, authenticated REST requests and rendered UI; do not import
`/src` modules or depend on unpublished window service instances.

Printer metadata (Statistics and Version) lives in the details sidebar.
Detailed cards keep live telemetry inline, including temperature tables.
Remote deletion must use the authoritative **Files > On printers** catalog
with exact-source review and explicit irreversible-delete consent; the legacy
printer-files dialog intentionally disables deletion.

`printer-files.spec.ts` records failure-only diagnostics for two open
investigations. A forced catalog refresh refused with
`waiting_for_confirmed_idle` (#4345) writes
`issue-4345-confirmed-idle-refusal.json`. It records the refusal, the time since
the emulator reset, the API printer row and status, the emulator's Klippy state
and one follow-up forced refresh 3 s later. The status-cache fields the scan
policy reads are server-internal and are listed as not observable. A failed
delete confirm (#3911) writes `issue-3911-delete-confirm-failure.json` before
fixture cleanup. It records whether the confirm request was sent, its HTTP
status and reason code or transport error, any toast text, the durable
operation (including `deleteSentAtUtc`) and the Ready emulator's DELETE count.
The count comes from a 1 ms latency rule with a 1,000-use budget, which the
emulator reset clears. Both captures are attached to the test result and logged with a
`[issue-…]` prefix. They omit bearer tokens and the delete confirmation
binding, and the test still fails.

MMU fixtures must configure both the emulator's live protocol and the saved
printer's `multiMaterial` topology through the real concurrency-checked API.
Changing only the emulator leaves the single physical T0 seed unchanged and
correctly blocks spool assignment with a hardware-layout warning. Restore the
saved single-feed configuration and reset the emulator after each test.

Camera decoding coverage explicitly selects Stream mode and supplies a supported
JPEG response to the authenticated stream route, then checks the rendered blob
image's decoded dimensions. A loaded snapshot is not proof of a working stream.

## Fixtures

Shared test fixtures live in `e2e/fixtures/`:

- **`emulator-setup.ts`** — Base fixture that verifies the API is healthy,
  logs in a cached admin token, and injects it into `localStorage`. On a
  pristine database (`needsSetup: true`) it self-provisions its hardcoded
  `e2e-admin` default; if `E2E_ADMIN_USERNAME` + `E2E_ADMIN_PASSWORD` are
  set, it authenticates as that externally provisioned account instead
  (`resolveAdminCredentials`; see issue #1586 and
  `docs/MOONRAKER_EMULATOR_VALIDATION.md`). Also exports helpers:
  - `resolveAdminCredentials(env?)` — pure function resolving which admin
    account to use; covered directly by
    `e2e/fixtures/emulator-setup.unit.test.ts` (run via `npm run test:run`,
    not Playwright).
  - `waitForPrinterUpdate(page, printerName)` — hard-waits for a printer
    card's content to actually change (a real SignalR update), scoped by
    the printer's exact seeded name.
  - `getPrinterCards(page)` — returns all printer card locators.
  - `navigateToPrinter(page, printerName)` opens the compact header's Focus link
    and returns its main landmark. `openTablePrinterDetailsSidebar` exercises
    the separate details sidebar from the table.
  - `getStoredAuthToken(page)` — reads back the JWT `emulatorReady` placed
    in `localStorage`, for making authenticated `page.request` calls.
- **`moonraker.ts`** — Moonraker seed-contract constants
  (`MOONRAKER_PRINTERS`, `MOONRAKER_FILES`), an auto-run `moonrakerSeedReady`
  fixture that verifies all five seeded printers exist with
  `backend === "Moonraker"` via the real API (failing loudly, naming the
  exact missing printer, if not), `createMoonrakerControl()` for the
  per-scenario control-API contract above (`reset`, `resetAll`,
  `advancePrintProgress`, `getPrinters`, `setMmuMode`),
  `uploadScratchGcodeFile` /
  `deleteScratchGcodeFile` for file-flow test setup/cleanup, and strict
  locator helpers (`getPrinterCardByName`, `expectPrinterStatus`,
  `openPrinterFiles`, `openPrinterHistory`, `getPrinterFileRow`,
  `getProgressBar`).

## Inventory: permissive fallbacks replaced by this pass

The previous `e2e/emulator/{printer-status,job-lifecycle,discovery,
printer-details,full-page-coverage}.spec.ts` relied heavily on
`isVisible().catch(() => false)` soft checks, `expect(x || y).toBeTruthy()`
either/or branches, and "at least N buttons exist" placeholders whenever a
specific control wasn't confirmed present. All five files were rewritten
against the Moonraker seed contract above: missing Pause/Resume/Cancel/
Emergency Stop/Firmware Restart controls, missing files/history/camera
content, and missing discovery results now fail the test outright. New
specs (`printer-files`, `printer-history`, `printer-camera`,
`printer-spoolman`, `printer-mmu`, `printer-responsive`,
`printer-accessibility`) cover
surfaces the old suite only smoke-tested via generic "no JS errors" checks.

### Production code changes made to support strict, accessible selectors

- `PrinterActionBar.tsx` / `PrinterDetailsSidebar.tsx`: the Pause/Resume,
  Cancel, and Emergency Stop/Firmware Restart control-pad buttons now carry
  an explicit `aria-label` matching their tooltip text. Previously their
  accessible name was computed from the wrapped icon's own default label
  (e.g. "Pause"/"Play"), which didn't match the intended action text and
  differed from the equivalent, already-correct pattern used elsewhere on
  the same card (icon-only buttons using `iconCenter` + explicit
  `aria-label`).
- `PrinterDetailsSidebar.tsx`: the sidebar's root container now has
  `role="complementary"` and an `aria-label` naming the printer, giving it
  a real landmark instead of an unlabeled `<div>`.
- `PrinterFilesModal.tsx`: the modal's main panel now has
  `role="dialog"`, `aria-modal="true"`, and `aria-labelledby` wired to its
  heading — it previously rendered with no dialog semantics at all (only
  the print/delete confirmation sub-dialogs, which use the shared `Modal`
  component, had them). Per-file hover-reveal action buttons
  (Queue/Copy/Download/Harvest/Delete) now also reveal on
  `group-focus-within`, not just `group-hover`, so keyboard users tabbing
  to them aren't left focusing an invisible control.
- `EditPrinterModal.tsx`: the Name/Manufacturer/Model fields now have
  matching `id`/`htmlFor` pairs so their `<label>` elements are
  programmatically associated with their controls (`getByLabel` now
  resolves them).

None of these changes alter visual layout or production behavior — they
only add/correct ARIA metadata and `id`/`htmlFor` wiring.

## Out of scope for this pass

- `cameras.spec.ts` (Admin Settings → Hardware → Cameras) and
  `filament-spools.spec.ts` (`/spools` catalog page) are **not**
  printer-page-bound — they test admin/catalog CRUD surfaces independent
  of any specific seeded printer — so their existing soft-fallback checks
  were left untouched, per this pass's "don't broaden into unrelated
  admin/auth cleanup" boundary. Printer-facing camera and Spoolman
  presentation are covered instead by `printer-camera.spec.ts` and
  `printer-spoolman.spec.ts`, which assert against the printer
  card/sidebar directly.
- `queue-realtime-auth.spec.ts` has pre-existing TypeScript errors (a
  `boolean | undefined` cast) unrelated to this change; it's excluded from
  `tsconfig.e2e.json` rather than silently "fixed" as part of this
  printer-facing pass.
- Exact discovery candidate names/count and exact history statistics
  totals are asserted structurally (non-zero, non-duplicate) rather than
  against fabricated fixed values, since the finalized emulator scenario
  catalog was not available in this worktree. Tighten these once the
  backend/emulator lane finalizes its fixture data — see the comments in
  `discovery.spec.ts` and `printer-history.spec.ts`.

## Tips

- The emulator broadcasts printer status updates on its own cadence via
  SignalR — use `waitForPrinterUpdate` / `expect(...).toPass({ timeout })`
  polling assertions, never a fixed sleep standing in for a real check.
- Deterministic progress values (job-lifecycle) come from the control API,
  not wall-clock waits — see `createMoonrakerControl().advancePrintProgress`.
- If tests fail with "API health check failed", ensure the API is running
  and reachable at `API_BASE_URL`.
- If tests fail with "Expected seeded Moonraker printer ... was not
  returned by GET /api/printers", the backend/emulator seeding step for
  this contract has not run (or hasn't finished) yet — this is a hard
  failure, not something the suite works around.
- Use `--headed` flag to watch tests execute in the browser for debugging.
- Screenshots on failure are saved to `test-results/`.