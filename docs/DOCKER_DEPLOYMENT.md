# PrintFarmer - Docker Deployment Guide

This guide covers deploying PrintFarmer using Docker containers for production or
testing environments. For local development, see
[Running Locally](DEVELOPMENT.md#running-locally).

Production and hosted deployments must keep the unauthenticated
`GET /api/system/source` endpoint reachable and publish the exact corresponding
source and SBOM identified by the running image. See
[Licensing, Corresponding Source, and Provenance](LICENSING_AND_SOURCE.md) for
build arguments, verification, retention, correction, and rollback procedures.

## Architecture Overview

PrintFarmer supports two Docker deployment architectures:

### 1. Monolithic Deployment (Recommended for most users)
- **Single container** with API + React frontend served by Nginx
- **Simpler configuration** and networking
- **Better for small-scale deployments**

### 2. Microservices Deployment (Advanced)
- **Separate containers** for API, Frontend, Redis, Database
- **Enhanced networking capabilities** for device discovery
- **Better for large-scale or development team deployments**
- **Supports distributed slicing workers** (OrcaSlicer / PrusaSlicer) with horizontal scaling

## Deployment System Components

PrintFarmer's Docker deployment system consists of three coordinated layers that work together to enable flexible, repeatable deployments:

## Passkey HTTPS Configuration

Passkeys are bound to the browser origin. For a LAN or public installation,
choose the canonical DNS hostname with `PRINTFARMER_HOST` (or
`install.sh --host`) and terminate TLS for that hostname. The installer writes
one `https://<hostname>` WebAuthn origin and prints that HTTPS address in its
summary; it intentionally does not treat a LAN HTTP address as a passkey
origin. The deployment script likewise requires `HTTPS_PORT` for a
non-`localhost` `SERVER_HOST`; `localhost` remains supported for local
development.

### 1. Orchestration Layer: `scripts/deploy-docker.sh`

The main user-facing deployment script that handles interactive setup, validation, and container orchestration.

**Key Responsibilities:**
- Environment detection (OS, Docker versions)
- Interactive configuration prompts with sensible defaults
- Configuration validation and constraint enforcement
- Calling the compose generator with appropriate options
- Health checks and diagnostics after deployment
- Safe deployment teardown

**Key Features:**
- Multiple execution modes (interactive, non-interactive, dry-run)
- Configuration persistence (`.deploy-config` file)
- Automatic password generation and validation
- Database credential management
- Port conflict detection and remapping
- Pre/post-deployment health verification
- Bounded redeploy cleanup that keeps up to 20 GB of recent BuildKit cache,
  uses the legacy size-limit option on older supported Docker versions, removes
  dangling images, and reapplies the cache bound without pruning volumes or tagged
  offline assets

#### .NET runtime preflight

Before starting or replacing services, the deployment scripts run
`dotnet --list-runtimes` in each selected PrintFarmer .NET image. Both
`Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` must offer a stable
10.0 patch of **10.0.16 or later**. A tag, SDK version, preview, or .NET 11
installation is not proof. A missing framework or failed probe stops startup.

The standalone installer and its generated `printfarmer.sh` helper use `awk`
for the .NET runtime preflight. Helpers generated before that preflight was
introduced do not check the runtimes. For those installations, run the current
`install.sh --upgrade`. It checks the .NET application images for that
upgrade only and does not regenerate `printfarmer.sh`.

Use Docker Compose v2 and Python 3.8+ for checkout-based deployments.
Registry deployments (`--use-registry`) and the manual
`docker-compose.registry.yml` override need Docker Compose 2.19.0 or newer.
Earlier releases do not apply the `build: !reset null` that removes the
registry services' build definitions (2.18 applies it to only some services).
A kept definition can build a service locally, or fail with an unclear build
error, instead of using the registry image. `--use-registry` checks the merged
configuration and stops before pulling registry services when Compose kept a
build definition. An optional `--prepull` of common bases runs earlier.

The standalone checks skip only known non-.NET services: nginx, the frontend,
the database, Prometheus, Grafana and the `go2rtc` camera relay from
`docker-compose.go2rtc.yml` while its image repository is `go2rtc`, including a
mirrored `GO2RTC_IMAGE`. Every other service, including any service an
override or `COMPOSE_FILE` adds, must pass the .NET check.

The installer and `printfarmer.sh` check, start, update and restart the Compose
files that Compose itself selects, as `status`, `pull` and the other helper
commands use them. `COMPOSE_FILE` is read from the environment or the
installation's `.env` and split by `COMPOSE_PATH_SEPARATOR` (default `:`).
Both `KEY=value` and `KEY: value` are accepted for literal selectors. To use
default discovery, **unset** `COMPOSE_FILE` rather than setting it to an empty
value. Put a UTF-8 BOM only at the beginning of `.env` if your Compose
version supports it. A directory at `.env` or `docker-compose.yml` stops the
installer before it replaces files. Install and reinstall also check
`printfarmer.sh` and, on ARM, `appsettings.Platform.json`. Upgrade does not
rewrite those two files.
Use the installation's `.env` for these commands. Unset `COMPOSE_ENV_FILES`
and do not enable `COMPOSE_DISABLE_ENV_FILE`: the installer and checked helper
commands refuse alternate environment sources rather than validate a different
selection from the one Compose will use.
Without `COMPOSE_FILE`, they use the first of `compose.yaml`, `compose.yml`,
`docker-compose.yml` and `docker-compose.yaml` with the first of
`compose.override.yml`, `compose.override.yaml`, `docker-compose.override.yml`
and `docker-compose.override.yaml`. Checked starts must name these files, so they
stop before changing anything unless Compose resolves the same configuration
from them. Give `COMPOSE_FILE` as a literal list of files, not with
`${VARIABLE}` references. The installer, `--upgrade` and `printfarmer.sh update`
resolve the selection before pulling and pass those files explicitly to `pull`.
They check the pulled images before starting containers.

`install.sh` generates and `--upgrade` migrates the installation's
`docker-compose.yml`, so that file must come first in the selection; overrides
may follow it. The upgrade and a fresh install stop before changing any file,
pulling or starting containers when Compose would use another base file: a
`COMPOSE_FILE` that starts with another file, including another name or a hard
link for `docker-compose.yml`, or a `compose.yaml` or `compose.yml` in the
installation directory, which Compose prefers. Without an explicit selection,
installation also stops if creating `docker-compose.yml` would hide an existing
`docker-compose.yaml`. If both already exist, `docker-compose.yml` wins.
`install.sh` records the
`COMPOSE_FILE` and `COMPOSE_PATH_SEPARATOR` it checked, from the environment or
an existing `.env`, in the `.env` it generates, so later `printfarmer.sh`
commands use the same files without these variables in their environment. A
value with a single quote, backslash, `$` or line break cannot be recorded
literally and is refused before any change. `--upgrade` leaves these `.env`
entries as they are and also refuses when the selection stored there has
another base file.

On install or reinstall, including `--dry-run`, the installer runs Compose
`config` with the proposed `.env`, generated base and selected overrides
before replacing files. A private, non-hidden staging directory lets Snap
Docker read the project under the home directory. It exposes the proposed files
under their final names, so both interpolation and service `env_file: .env`
use the new environment. Other entries in the installation directory are
linked into staging. Use relative paths within the project for these inputs:
absolute paths still read the installed files, and `../` paths can resolve
differently if the parent is not writable and staging must be inside the
installation directory. If an override is missing
or the combined configuration is invalid, correct the selection or override
and rerun the installer. A successful dry run still writes the generated files.
Repeated entries for the managed base use the proposed file at each position.
Use direct overrides: references inside another file (such as `extends.file`)
still read files on disk. Do not edit or replace paths during installation:
the installer rechecks destinations after validation, but does not lock them
and replaces files individually, not as one transaction.
Reinstall replaces a symlink at `docker-compose.yml`
with a regular file; both generated files are owner-only.

`./printfarmer.sh restart` keeps the existing containers, so it checks the image
each application container runs rather than its current tag. Like Compose's
restart, it checks running and stopped service containers. Compose 2.7.0 and
later do not restart one-off `docker compose run` containers, so the check
skips them; with earlier or unrecognized Compose versions it checks them too.
The relay is skipped only when both its configured image and the image its
container was created from are go2rtc images.
Restart lists the installation's containers once and assigns each to its
service by Compose label, so on every Compose v2 release a configured service
without a container, such as a relay added after the last start, is absent
rather than an error. Restart refuses before restarting anything when the
containers cannot be listed or inspected, an application container is missing,
a container has unexpected Compose labels or an application container is below
the floor. Recreate containers from checked images with `./printfarmer.sh start` or
`update`. Restart names only the configured services that have a container, so
it does not start a container left by a service removed from the configuration,
an override or an inactive profile. Compose still selects the containers itself
when it restarts them. Running other Compose or Docker commands for the
installation during a restart is not supported: a container replaced in between
can be restarted without the check. Restart therefore lists the service
containers again afterwards and fails if they differ from the checked ones.

If your helper predates the restart preflight, its `restart` command does
not check the runtimes in existing containers. Use the current
`install.sh --upgrade` instead. It pulls and checks images before running
`docker compose up`; it does not add restart checks to the installed helper.

If the standalone installer rejects a first start, it leaves nginx and
Prometheus defaults staged outside the live bind files. After selecting
serviced images, retry `install.sh --upgrade` or `./printfarmer.sh update`.
The retry checks the images before installing missing defaults. Reinstalling
preserves existing nginx and Prometheus files, including symlinks to regular
files. Restore a regular file if a required path is a directory or a broken
link. To compare newer defaults without overwriting edits, run `install.sh`
with the same profile and `--dry-run --dir <new-empty-directory>`, then
review and merge the configuration changes manually.

The probe uses local images without pulling or mounting application data.
Startup uses the checked .NET image IDs through a temporary Compose override
on stdin, so a later tag change cannot substitute an unchecked image. The
generated Compose files retain their normal tags. Checkout deployments defer
copying bind-mounted configuration (including nginx and TLS files) until
preflight passes.

For an outdated plain ASP.NET base, run `./scripts/deploy-docker.sh --pull-images`
on a connected host and rebuild affected services, including locally built
workers in registry deployments. Use `--platform` for a different target.
`--prepull` requests the standard ASP.NET tag, proxy and database for the
deployment target and Node for the builder. These pulls are optional.
If the cached standard ASP.NET image is for another platform,
an online build lets BuildKit resolve the target and still checks the built
applications before startup. `--load-images` and `--deploy-offline` require
the selected ASP.NET image to pass the local probe before building.
If a cached `aspnet:10.0-noble-upgraded` fails, run
`./scripts/deploy-docker.sh --prepare-offline --images-dir ./docker-images`
on a connected host. Transfer the refreshed bundle, then run
`./scripts/deploy-docker.sh --load-images --images-dir ./docker-images` to
load it and continue deployment. `--prepare-offline` builds the upgraded Ubuntu,
Node and nginx bases from the configured `UBUNTU_TAG`, `NODE_TAG` and
`NGINX_TAG` and records each base in the image's `printfarmer-base-image` label.
The inventory uses the effective tags after `--env` overrides. Conflicting
`SDK_TAG` or `DOTNET_SDK_VERSION` values are refused because `global.json`
pins the compiler. Runtime tags remain configurable. For example,
`--env ASPNET_TAG=10.0-bookworm-slim` builds and exports the Bookworm tag,
not the default Noble tag. Set the same variables when running the publisher.
A tag that already ends in `-upgraded`, as a generated `.env` records it, names
the same base. This includes the SDK version selected by `global.json`:
the Bash builders use the unsuffixed SDK source and the publisher looks for
exactly one `-upgraded` suffix. `scripts/docker/build-base-images.sh` and `build-base-images.ps1`
build only the default tags. They save each under the image name deployment and
the publisher use, such as `node:24-alpine-upgraded` in
`node-24-alpine-upgraded.tar`. `scripts/push-upgraded-to-registry.sh` publishes
the upgraded bases for the configured `ASPNET_TAG` (default `10.0-noble`),
`UBUNTU_TAG`, `NODE_TAG` and `NGINX_TAG`. Builds without the label always used
`ubuntu:24.04`, `node:24-alpine` and `nginx:alpine`, so before pushing anything
the publisher refuses an upgraded Ubuntu, Node or nginx base whose label names
another base, or an unlabelled one under any other tag. Remove such an image
with `docker image rm`, then rebuild it with `--prepare-offline` on a connected
host. Until then deployment and the `--prepare-offline` export use the standard
base instead, including after a failed rebuild.

Consumers use the checked image, not a tag that could move afterwards:

- Deployment builds tag each verified upgraded base with its checked image ID
  (`<repo>:upgraded-pinned-<id>`, which fits any valid source tag) and pass that
  tag to Compose, overriding tags
  already written into the generated Compose file. If the checkout needs to
  build the OrcaSlicer binary layer first, that build also uses the checked
  Ubuntu pin or the configured standard `UBUNTU_TAG`, not a hardcoded default.
  A verified binary cache skips that build. Each build releases its own pins.
  Each pin must match its Dockerfile stage: Ubuntu always
  needs `linux/amd64` for OrcaSlicer, Node and the .NET SDK use the builder's native platform,
  and nginx uses the frontend target. Without an explicit target, nginx
  follows the Compose project's `DOCKER_DEFAULT_PLATFORM` or the native
  platform. When neither the build request nor the service sets a platform
  and the shell has no `DOCKER_DEFAULT_PLATFORM`, checking the project
  default for an nginx pin requires `docker compose config --environment`
  (Compose 2.28.0 or later). Older versions use the standard nginx tag
  in that case. An arm64 Mac targeting amd64 needs arm64 .NET SDK and Node
  bases and an amd64 nginx base locally for offline builds. On arm64 Linux, cache
  amd64 Ubuntu if the build needs the `orcaslicer-binaries` stage.
  Pins require the integrated Docker builder. For other builders, mismatched
  or unknown platforms, or a multi-platform nginx build, the build uses the
  standard tag instead. This includes an incompatible upgraded SDK left on
  the receiving host. The build passes `SDK_TAG` explicitly, even if an
  older Compose file names that upgrade. Make sure the standard fallback
  is cached before going offline.
- Offline image commands accept `linux/amd64` and `linux/arm64`. Equivalent
  spellings such as `linux/aarch64` and `linux/arm64/v8` select the same
  `-linux-arm64.tar` files. If the script cannot detect the host platform,
  pass `--platform linux/amd64` or `--platform linux/arm64` for the intended
  deployment target. A different variant such as `linux/arm64/v9`
  is not equivalent: offline commands reject it before changing the bundle.
- The registry `--build-missing` preflight, used by
  `deploy-docker.sh --use-registry`, `pfdev deploy` and `pfdev redeploy`, and
  `runtime_preflight.ps1`, pins upgraded tags in Compose build arguments the
  same way. It checks all missing frontend images for Alpine nginx before
  building or pulling any service. A cached frontend needs no rebuild.
  It builds rejected bases from the standard tag. The builds that
  `pfdev build` and `pfdev redeploy` run before it use Compose's own tags and
  are not checked.
- The export saves each verified base together with its pinned tag. It keeps
  the archive only if Docker saved both names as one image and, where the
  archive has an OCI `index.json`, as the same top-level image. Export and
  loading check each upgraded base across all indexed platforms, not just
  the host. Official Docker Hub names such as `docker.io/node`, `library/node`
  and `index.docker.io/library/node` receive the same checks and temporary
  tag cleanup as `node`. BuildKit's marked `unknown/unknown` attestation manifests are
  metadata, not image platforms, and need not be bundled. Each index must
  contain an image. Missing image descriptors, unreadable configurations or
  a conflicting source label on any platform reject the bundle. Loading
  removes the pinned tag again.
- Prepare the bundle on a Docker daemon with the **same native architecture
  as the receiving builder**. `--platform` selects the deployment target,
  not the builder. The .NET SDK, Node and the BuildKit Dockerfile frontend
  (`docker/dockerfile:1`) use the native builder platform, even when
  `DOCKER_DEFAULT_PLATFORM` differs. Ubuntu uses amd64, while ASP.NET,
  PostgreSQL and nginx use
  the deployment target. An ARM64 bundle supports the core services, not
  local slicing: slicer-host and the worker require amd64 ASP.NET in
  addition to the API's ARM64 base. For those services use
  `--platform linux/amd64` on both hosts. Preparation rejects an ARM64
  target when the invocation enables local workers. It does not read a
  saved deployment configuration. The receiving deployment checks again
  after applying saved or interactive worker settings. **Disable local
  workers on an offline ARM64 receiver**, even if the Compose generator
  normally omits them on that host. The receiver's check is authoritative.
  Use a separate preparation daemon for cross-target pulls: a classic
  image store can replace the preparing host's native runtime tags.
  If only the standard ASP.NET image was exported, the local build probes
  and uses it even when `ASPNET_TAG` includes the `-upgraded` suffix.
  The TAR filename suffix identifies the deployment target, not necessarily
  the image inside. Export checks each of these archives against the platform
  of the stage that uses it. An incompatible upgraded archive
  falls back to the standard tag; an incompatible or missing fallback
  leaves the bundle incomplete. If Docker reports the wrong platform in
  `manifest.json` even after a platform-specific pull, the containerd image
  store may also hold a native copy of the same tag. On a disposable
  preparation host, remove the affected standard tag, pull it again with
  `--platform` set to the stage's platform and retry preparation. Alternatively,
  use a clean image store so other projects keep their cached images.
- `--prepare-offline` requires a fresh archive for every configured base
  (upgraded or standard), the BuildKit frontend and the attested OrcaSlicer
  binaries. It also pulls and exports `postgres:16-alpine` and `nginx:alpine`
  for Compose. Neither upgraded images nor a custom frontend `NGINX_TAG`
  replace these runtime names. If a pull fails after a successful build,
  both runtime images and the native Dockerfile frontend must be available
  in the cache. Export warnings identify validation failures such as an
  OCI platform or blob digest mismatch. An index missing the requested
  platform is distinguished from one with no runnable images. Parser,
  decompression and filesystem errors report only the error type.
  The separate AppImage download is optional. If preparation fails,
  partial TARs and a manifest can remain; neither proves completion. Refresh
  missing images and retry before transferring anything. For a rejected
  upgraded base, remove and rebuild it or pull its standard fallback first.
- `--save-images` can save a **partial cache**, not a complete deployment.
  Check `manifest.txt` for the images actually saved. An empty export fails.
  An export removes skipped or failed archives for the current tags and
  platform, including unused standard fallbacks. If removal fails, so does
  the export. Use a fresh directory when changing tags or platforms: the
  loader scans TARs, not the manifest, and older archives can still be loaded.
- `--load-images` and automatic loading skip any archive that fails inspection,
  regardless of filename. This includes bundles containing a rejected base and
  compression formats the host Python cannot read. For a rejected base,
  rebuild the bundle with `--prepare-offline` on a connected host. For an
  unreadable archive, check Python 3.8+ and the file. Use uncompressed `docker save`
  archives for portability. Other verified archives still load. If none load,
  `--load-images` fails; automatic loading can continue without the cache.

If a script is interrupted, a leftover `upgraded-pinned-` tag names the checked
image and is safe to remove. Windows importers that use `docker load`
directly also leave these tags in place. Bash loading also removes the
`<tag>-upgraded-pinned-<id>` tags that earlier exports saved.

`NODE_TAG` may name an Alpine or Debian Node image. `NGINX_TAG` must name an
Alpine nginx image, because the frontend runtime installs packages with apk.
Deployment builds, `--prepare-offline`, `--save-images`, the publisher and
the registry `--build-missing` preflight (when it builds the frontend) refuse
other nginx tags before building, exporting or pushing.

The publisher publishes the ASP.NET base only after the same check, exits
non-zero and lists every image it did not publish. For a failed registry
image, select a serviced release. Use the deployment scripts rather than a
direct `docker compose up`, which bypasses the check.

### 2. Generation Layer: `scripts/docker/compose-generator.sh`

Dynamically generates `docker-compose.yml` from reusable YAML templates based on deployment options.

**Key Responsibilities:**
- Reads common YAML anchors from `common.yml`
- Assembles base compose file from microservices template
- Injects optional service configurations (monitoring, telemetry, discovery)
- Validates final YAML structure
- Copies required Dockerfiles to output directory

**Input Options:**
- `--db-provider` - postgres | sqlserver
- `--enable-orca-worker` - yes | no (enable distributed slicing)
- `--include-monitoring`, `--include-telemetry`, `--include-discovery` - optional services
- `--output-dir` - where to write generated files; HTTP-only installer-lab output
  must use a directory outside the repository root so canonical nginx sources are
  never modified in place

MySQL and SQLite are rejected because the current Docker release supports
migration-safe Compose deployments only for PostgreSQL and SQL Server.

**Output Files:**
- `docker-compose.yml` - Generated Compose configuration
- `docker-entrypoint-config.sh` - Database initialization script
- `Dockerfile.multistage` - Copied from dockerfiles/ directory

### 3. Build Layer: `dockerfiles/Dockerfile.multistage`

Single multi-stage Dockerfile containing all build targets for all deployment modes.

**Build Targets:**
- `api-runtime` - Compiled .NET API server (used in both architectures)
- `frontend-runtime` - React TypeScript web UI (used in microservices only)
- `orcaslicer-worker` - Distributed slicing worker (optional microservice)
- `slicer-base` - Common base for slicing workers
- `printer-discovery-runtime` - Network discovery service
- `orcaslicer-binaries` - Pre-built OrcaSlicer binaries

**Advantages of Multi-Stage Design:**
- Single source of truth for all build logic
- Efficient layer caching across builds (faster rebuilds)
- Unused targets don't affect deployment performance
- Clear separation of concerns (each target is independent)

### Template Structure

```
scripts/docker/compose-templates/
├── common.yml                    # Shared YAML anchors & x- definitions
├── monolithic.yml               # Monolithic architecture base
├── microservices.yml            # Microservices architecture base
├── services/
│   ├── monitoring.yml           # Prometheus, Grafana
│   ├── telemetry.yml            # OpenTelemetry collector
│   ├── security.yml             # Security configurations
│   ├── registry.yml             # Docker registry service
│   └── discovery.yml            # Network printer discovery
└── dockerfiles/
    └── Dockerfile.multistage    # Single multi-stage build file
```

**common.yml** defines reusable YAML anchors for:
- Health checks (API, database)
- Resource limits (CPU, memory)
- Security contexts
- Networks
- Restart policies

Example:
```yaml
x-health-check-api: &health-check-api
  test: ["CMD", "curl", "-f", "http://localhost:5245/healthz"]
  interval: 10s
  timeout: 5s
  retries: 5
  start_period: 30s
```

### Data Flow

```
┌─────────────────────────────────────┐
│ User: ./scripts/deploy-docker.sh    │
└──────────────┬──────────────────────┘
               │
               ▼
┌─────────────────────────────────────┐
│ 1. Detect environment               │
│ 2. Load/prompt configuration        │
│ 3. Validate settings                │
└──────────────┬──────────────────────┘
               │
               ▼
┌─────────────────────────────────────┐
│ Call compose-generator.sh with:     │
│ • --db-provider <provider>          │
│ • --enable-orca-worker <yes/no>     │
└──────────────┬──────────────────────┘
               │
               ▼
┌─────────────────────────────────────┐
│ compose-generator.sh:               │
│ 1. Load common.yml anchors          │
│ 2. Select architecture template     │
│ 3. Inject optional services         │
│ 4. Validate YAML                    │
│ 5. Output: docker-compose.yml       │
└──────────────┬──────────────────────┘
               │
               ▼
┌─────────────────────────────────────┐
│ Docker Compose:                     │
│ • Builds images using Dockerfile    │
│ • Starts containers                 │
│ • Initializes database              │
└──────────────┬──────────────────────┘
               │
               ▼
┌─────────────────────────────────────┐
│ Health checks & validation          │
│ • API responsive                    │
│ • Database connections work         │
│ • Services healthy                  │
└─────────────────────────────────────┘
```

## Prerequisites

### Required Software
- **Docker** 20.10+ and Docker Compose v2
- **Git** for source control
- **Linux, Windows, or macOS** (Note: macOS has WiFi networking limitations in Docker)

### Verify Installation
```bash
# Check Docker version
docker --version
docker compose version

# Verify Docker is running
docker ps
```

## Quick Start - Automated Setup

Use our automated setup script for easy deployment:

```bash
# Clone repository
git clone https://github.com/OlyForge3D/PrintFarmer.git
cd PrintFarmer

# Run automated setup script
chmod +x scripts/deploy-docker.sh
./scripts/deploy-docker.sh

# Dry-run (plan only, no containers started)
./scripts/deploy-docker.sh --dry-run

# Non-interactive example (export env + run)
DB_PROVIDER=postgres ENABLE_DISTRIBUTED_SLICING=true ENABLE_ORCA_WORKER=yes ORCA_WORKER_COUNT=2 \
ENABLE_PRUSA_WORKER=no PRUSA_WORKER_COUNT=0 HTTP_PORT=8080 API_PORT=5245 \
 ./scripts/deploy-docker.sh --non-interactive
```

The script will:
1. Detect your environment and suggest optimal configuration
2. Prompt for network settings with sensible defaults
3. Set up database and Redis if using microservices
4. Build and start all containers
5. Verify deployment health
6. (Optional) Enable and scale distributed slicer workers (Orca / Prusa)
7. (Optional) Perform a dry-run planning pass without launching containers

## Deployment Script Modes

The `scripts/deploy-docker.sh` launcher supports multiple execution modes to fit interactive use, CI pipelines, and planning workflows.

| Mode | Invocation | Prompts | Builds Images | Starts Containers | Scaling / Profiles | Port Remap Suggestions | Env Generation | Typical Use Cases |
|------|------------|---------|---------------|-------------------|--------------------|------------------------|----------------|------------------|
| Interactive (default) | `./scripts/deploy-docker.sh` | Yes (guided) | Yes | Yes | Yes (if enabled) | Ask & confirm | Yes | First-time setup, exploratory deployment |
| Dry-run | `./scripts/deploy-docker.sh --dry-run` | Yes | No | No | Simulated only | Suggestions printed (no confirm) | Yes | Preview changes, review planned config before running in prod |
| Non-interactive | `NON_INTERACTIVE=1 ./scripts/deploy-docker.sh --non-interactive` | No (uses env/defaults) | Yes | Yes | Yes (based on env) | Auto-accept remaps | Yes | CI/CD automation, scripted infra updates |
| Non-interactive Dry-run | `NON_INTERACTIVE=1 ./scripts/deploy-docker.sh --non-interactive --dry-run` | No | No | No | Simulated | Auto-remap silently | Yes | Pipeline validation / config drift detection |

### Selecting a Mode

- Use **Interactive** when you want guided prompts and safe defaults.
- Use **Dry-run** to see exactly what would happen without modifying Docker state.
- Use **Non-interactive** for reproducible automation (export or inject env vars beforehand).
- Combine **Non-interactive + Dry-run** in CI to validate configuration, then run a second real step if unchanged.

### Key Environment Variables for Non-Interactive Mode

You can predefine any of the variables normally collected via prompts. Common examples:

```bash
export DB_PROVIDER=postgres
export ENABLE_DISTRIBUTED_SLICING=true
export ENABLE_ORCA_WORKER=yes
export ORCA_WORKER_COUNT=2
export ENABLE_PRUSA_WORKER=no
export HTTP_PORT=8080
export API_PORT=5245
export ALLOW_LOCAL_NETWORK=true
export ALLOWED_NETWORK_RANGES=192.168.0.0/16,10.0.0.0/8
export WebAuthn__RelyingPartyId=pfarm.example.com
export WebAuthn__RelyingPartyName=PrintFarmer
export WebAuthn__Origin=https://pfarm.example.com
NON_INTERACTIVE=1 ./scripts/deploy-docker.sh --non-interactive
```

### Passkey / WebAuthn Configuration

Passkey registration requires the relying party ID and browser origin to match the
public URL exactly. The deployment script writes these settings to `.deploy-config`
and `.env`, and the Compose templates pass them to the API:

| Variable | Value |
|----------|-------|
| `WebAuthn__RelyingPartyId` | Public hostname only, without a scheme or port |
| `WebAuthn__RelyingPartyName` | Display name shown by the authenticator |
| `WebAuthn__Origin` | Exact browser origin, including `https://` and any non-default port |

When these values are omitted, Docker deployment derives the relying party ID from
`SERVER_HOST`, uses `PrintFarmer` as the name, and derives the origin from the
configured HTTPS or HTTP port. Local application development keeps its existing
`localhost` and `http://localhost:3000` defaults.

For TLS terminated by an external reverse proxy or tunnel, set
`WebAuthn__Origin` explicitly because the container-facing port does not identify
the browser's public origin. After changing any WebAuthn value, recreate the API
container so the Fido2 configuration is reloaded.

### Port Remapping Behavior

- In **interactive** mode, if a requested host port is busy you are prompted to accept a suggested alternative.
- In **non-interactive** mode, the script automatically accepts the first free suggested port within +200 of the original.
- Supported deployments use bridge networking; published worker ports can be configured independently of internal service ports.

### Generated Artifacts

All modes (including dry-run) still produce or overwrite the environment file (`.env.monolithic` or `.env.microservices`) so you can inspect the resolved configuration. Dry-run simply skips Docker build / up operations.

### Exit Characteristics

| Mode | Exit Code on Success | Skips Build | Skips Up | Writes .env | Displays Health Checks |
|------|----------------------|-------------|---------|-------------|------------------------|
| Interactive | 0 | No | No | Yes | Yes |
| Dry-run | 0 | Yes | Yes | Yes | No |
| Non-interactive | 0 | No | No | Yes | Yes |
| Non-interactive Dry-run | 0 | Yes | Yes | Yes | No |

Non-zero exit codes indicate validation, build, or Docker orchestration errors (unless dry-run, where only validation issues can fail).

---

## Manual Setup

### Monolithic Deployment

**Step 1: Configuration**
```bash
# Copy template environment file
cp .env.template .env.monolithic

# Edit configuration (optional)
nano .env.monolithic
```

**Key settings in .env.monolithic:**
```bash
# Database provider (postgres or sqlserver)
DB_PROVIDER=postgres
ConnectionStrings__Default=Host=database;Database=printfarmer;Username=postgres;Password=change-me

# Network discovery settings
ALLOW_LOCAL_NETWORK=true
ALLOWED_NETWORK_RANGES=192.168.0.0/16,10.0.0.0/8,172.16.0.0/12

# Application URLs
ASPNETCORE_URLS=http://0.0.0.0:8080
ASPNETCORE_ENVIRONMENT=Production
```

**Step 2: Deploy**
```bash
# Build and start
docker compose --env-file .env.monolithic up -d --build

# Verify deployment (basic health)
curl http://localhost:8080/healthz   # or curl http://localhost:8080/api/healthz
# Should return: {"status":"ok"}

# Access application
open http://localhost:8080
```

### Microservices Deployment

**Step 1: Configuration**
```bash
# Copy template environment file  
cp .env.template .env.microservices

# Edit configuration
nano .env.microservices
```

**Key settings in .env.microservices:**
```bash
# Database settings
DB_PROVIDER=postgres
ConnectionStrings__Default=Host=postgres;Database=printfarmer;Username=postgres;Password=postgres

# Redis settings
REDIS_CONNECTION=redis:6379

# Distributed slicing (workers & profiles)
ENABLE_DISTRIBUTED_SLICING=true
ENABLE_ORCA_WORKER=yes
ORCA_WORKER_COUNT=1
ENABLE_PRUSA_WORKER=no
PRUSA_WORKER_COUNT=0

# Worker endpoint overrides (normally not required)
# ORCA_WORKER_ENDPOINT=http://orcaslicer-worker:8080
# PRUSA_WORKER_ENDPOINT=http://prusaslicer-worker:8080
```

**Step 2: Deploy**
```bash
# Start infrastructure services first
docker compose --env-file .env.microservices up -d postgres redis

# Wait for services to be ready
sleep 10

# Start application services
docker compose --env-file .env.microservices up -d --build

# Verify deployment (comprehensive health)
curl http://localhost:8080/api/health   # or curl http://localhost:8080/health
# Should return detailed health status (JSON)

# Access application
open http://localhost:8080
```

## Database Providers

Docker deployments support two migration-safe database backends. SQLite
remains available for native local development, not Docker Compose.

### PostgreSQL (Recommended for Production)
```bash
DB_PROVIDER=postgres
ConnectionStrings__Default=Host=postgres;Database=printfarmer;Username=postgres;Password=your_password
```
- **Pros:** Robust, supports high concurrency, excellent performance
- **Cons:** Requires separate container

### SQL Server
```bash
DB_PROVIDER=sqlserver
ConnectionStrings__Default=Server=sqlserver;Database=printfarmer;User Id=sa;Password=YourStrong!Password;TrustServerCertificate=True;
```
- **Pros:** Enterprise features, excellent tooling
- **Cons:** Larger resource requirements, licensing considerations

### Unsupported providers

MySQL is not supported in this release because provider-correct migration
assemblies are unavailable for both application database contexts. The
following configuration is rejected before a Compose file is written:

```bash
DB_PROVIDER=mysql
ConnectionStrings__Default=Server=mysql;Database=printfarmer;User=root;Password=your_password;
```
**Important:** Both supported database providers use the unified
`ConnectionStrings__Default` environment variable. Compose validation rejects
unset or empty values for both the API and slicer host. Run
`scripts/deploy-docker.sh` to generate the value, or supply it through your
environment or deployment `.env` file. The connection string
format varies based on the selected provider.

## Network Configuration

### WiFi Device Discovery (Important for macOS users)

**Docker Limitations on macOS:**
- Docker Desktop on macOS cannot access WiFi-connected devices directly
- This affects network discovery of printers on your WiFi network
- **Recommended:** Use local development on macOS, Docker on Linux for production

**Linux/Windows Docker:**
- Full network access capabilities
- Can discover devices on local network with proper configuration
- Use `host` networking mode for best compatibility

### Network Discovery Settings

Configure network ranges to scan for printers:

**Environment Variables:**
```bash
ALLOW_LOCAL_NETWORK=true
ALLOWED_NETWORK_RANGES=192.168.0.0/16,10.0.0.0/8,172.16.0.0/12
```

**Supported networking:**

All application services use the generated `printfarmer-network` bridge.
Discovery connects to `http://api:5245` using Docker DNS and scans explicit
`DISCOVERY_SUBNETS` with routed TCP/HTTP probes. Keep all capabilities dropped
and the canonical isolation controls; additional container privileges are not
a discovery repair.

For older installations, regenerate via `deploy-docker.sh` with the saved
configuration and recreate containers, rather than editing YAML by hand.
Run `./scripts/docker/verify-discovery-service.sh` to verify actual bridge
connectivity, then verify an authenticated heartbeat and known-printer scan.

VLANs require routes and firewall permission for printer connections; automatic
broadcast/multicast traversal is not promised. Docker Desktop, VPNs, cloud
networks and Wi-Fi isolation can further restrict reachability. Use explicit
reachable subnets or manual printer entry, not privilege escalation. Manual
entries also require a working network route.
See [discovery troubleshooting](DISCOVERY_SERVICE_TROUBLESHOOTING.md).

## Container Services

### API Container
- **Base Image:** mcr.microsoft.com/dotnet/aspnet:9.0
- **Port:** 5245 (internal), mapped to host
- **Health Check:** `/healthz` endpoint
- **Volumes:** `/data` for database persistence

### Frontend Container (Microservices only)
- **Base Image:** nginx:alpine
- **Port:** 80 (internal), mapped to host
- **Configuration:** Serves React app, proxies API calls
- **Health Check:** HTTP GET to root

### Redis Container (Microservices only)
### Distributed Slicer Workers (Optional)

Two worker types can perform slicing jobs offloaded from the API orchestrator:

| Worker | Profile | Default Port (Micro) | Purpose |
|--------|---------|----------------------|---------|
| OrcaSlicer | `orca` | 8081 (host mapped) | General-purpose slicing with OrcaSlicer |
| PrusaSlicer | `prusa` | 8082 (host mapped) | Slicing with PrusaSlicer engine |

Enable workers via environment flags or interactive script prompts:
```bash
ENABLE_DISTRIBUTED_SLICING=true
ENABLE_ORCA_WORKER=yes
ORCA_WORKER_COUNT=2   # scale horizontally
ENABLE_PRUSA_WORKER=no
PRUSA_WORKER_COUNT=0
```

Compose profiles ensure unused worker images aren't started unless explicitly requested. Scaling uses `docker compose up -d --scale orcaslicer-worker=NUM` under the hood.

Override endpoints only if custom networking or external worker cluster:
```bash
ORCA_WORKER_ENDPOINT=http://orca-fleet.local:8080
PRUSA_WORKER_ENDPOINT=http://prusa-fleet.local:8080
MONO_API_ENDPOINT=http://localhost:5001   # Monolithic API endpoint (used by worker containers)
```

If distributed slicing is disabled (`ENABLE_DISTRIBUTED_SLICING=false`) workers are ignored even if counts are set.

### Pause slicer builds (new)

If you want to pause automatic Orca/Prusa worker builds (for example when keeping slicing on hold), set the following in `.env.microservices` or export before running the deploy script:

```bash
DISABLE_SLICER_BUILDS=true
```

This causes the deploy script to force-disable worker flags and set worker counts to zero. To re-enable, set `DISABLE_SLICER_BUILDS=false` and configure the `ENABLE_*` flags and counts as required.

- **Base Image:** redis:7-alpine
- **Port:** 6379
- **Purpose:** SignalR backplane for real-time updates
- **Persistence:** Optional volume for data persistence

### Database Containers (Optional)
- **PostgreSQL:** postgres:15-alpine
- **SQL Server:** mcr.microsoft.com/mssql/server:2022-latest

## Data Persistence & Storage

### Overview

PrintFarmer stores all persistent data on the host filesystem using **Docker bind mounts**. This ensures:
- ✅ Data survives container restarts and rebuilds
- ✅ Easy backups of application data
- ✅ Clear separation between application and data
- ✅ Easy access to files from host system

### External Storage Paths

All storage is configurable via environment variables with sensible defaults under `~/.printfarmer/`:

| Data Type | Environment Variable | Default Path | Purpose | Monolithic | Microservices |
|-----------|---------------------|---------------|---------|-----------|--------------|
| **G-code Files** | `EXTERNAL_GCODE_PATH` | `~/.printfarmer/gcode/` | Uploaded & sliced G-code files | ✅ | ✅ |
| **3D Models** | `EXTERNAL_MODELS_PATH` | `~/.printfarmer/models/` | Uploaded 3D model files | ✅ | ✅ |
| **Slicer Profiles** | `EXTERNAL_PROFILES_PATH` | `~/.printfarmer/slicer-profiles/` | OrcaSlicer/PrusaSlicer profiles | ✅ | ✅ |
| **Application Data** | `EXTERNAL_APP_DATA_PATH` | `~/.printfarmer/data/` | Application state | ✅ | ❌ |
| **Database** | `EXTERNAL_DATABASE_PATH` | `~/.printfarmer/database/` | PostgreSQL/SQL Server data | ✅ | ✅ |

### Volume Mounts in Docker Compose

**Monolithic Architecture**:
```yaml
services:
  printfarmer-api:
    volumes:
      - ${EXTERNAL_GCODE_PATH:-.volumes/printfarmer-gcode}:/app/gcode:Z
      - ${EXTERNAL_MODELS_PATH:-.volumes/printfarmer-models}:/app/uploads:Z
      - ${EXTERNAL_PROFILES_PATH:-.volumes/printfarmer-profiles}:/app/slicer-profiles:Z
      - ${EXTERNAL_APP_DATA_PATH:-.volumes/printfarmer-app-data}:/data:Z
    environment:
      - GCODE_STORAGE_PATH=/app/gcode
      - MODEL_UPLOAD_PATH=/app/uploads
      - PRINTER_FILE_THUMBNAIL_PATH=/data/printer-file-thumbnails
      - ASPNETCORE_Kestrel__Certificates__Default__Path=/data/certificates/server.pfx
```

**Microservices Architecture**:
```yaml
services:
  postgres:
    volumes:
      - ${EXTERNAL_DATABASE_PATH:-.volumes/printfarmer-database}:/var/lib/postgresql/data:Z
  
  api-worker:
    volumes:
      - ${EXTERNAL_GCODE_PATH:-.volumes/printfarmer-gcode}:/app/gcode:Z
      - ${EXTERNAL_MODELS_PATH:-.volumes/printfarmer-models}:/app/uploads:Z
      - ${EXTERNAL_PROFILES_PATH:-.volumes/printfarmer-profiles}:/app/slicer-profiles:Z
```

**Note**: The `:Z` flag enables SELinux shared bind mount for multi-container access. It's safe to use even on non-SELinux systems.

### Deployment Script Setup

The `deploy-docker.sh` script handles storage configuration automatically:

**Interactive Mode** (prompts for each path):
```bash
./scripts/deploy-docker.sh
# Prompts:
# 1. Models directory path (default: ~/.printfarmer/models)
# 2. G-code directory path (default: ~/.printfarmer/gcode)
# 3. Profiles directory path (default: ~/.printfarmer/slicer-profiles)
# 4. App data directory path (default: ~/.printfarmer/data)
# 5. Database directory path (default: ~/.printfarmer/database)
```

**Non-Interactive Mode** (uses environment variables or `.deploy-config`):
```bash
EXTERNAL_GCODE_PATH=/mnt/storage/gcode \
EXTERNAL_MODELS_PATH=/mnt/storage/models \
./scripts/deploy-docker.sh --non-interactive
```

**Configuration Persistence**:
- Settings saved to `~/.deploy-config` for future deployments
- Use the same paths on subsequent runs without re-entering
- Edit `~/.deploy-config` to change storage locations

### Data Persistence Examples

**Verify storage setup**:
```bash
# Check that directories were created
ls -lah ~/.printfarmer/

# Expected output:
# data/                 - Application data
# gcode/                - G-code files from uploads/slicing
# models/               - 3D model uploads
# slicer-profiles/      - OrcaSlicer/PrusaSlicer profile data
# database/             - External database data (microservices only)
```

**Files survive container restart**:
```bash
# Upload a file via PrintFarmer UI
# File appears in storage directory
ls ~/.printfarmer/gcode/

# Stop and restart containers
docker compose down && docker compose up -d

# File still accessible
ls ~/.printfarmer/gcode/  # File is still there!
```

**Backup application data**:
```bash
# Backup entire PrintFarmer data
tar -czf ~/printfarmer-backup-$(date +%Y%m%d).tar.gz ~/.printfarmer/

# Backup only database
cp ~/.printfarmer/data/farm.db ~/farm.db.backup
```

### Changing Storage Locations

To use a different storage location (e.g., external NAS, separate SSD):

**1. Update `.deploy-config`**:
```bash
nano ~/.deploy-config

# Change paths, e.g.:
EXTERNAL_GCODE_PATH=/mnt/nas/printfarmer-gcode
EXTERNAL_MODELS_PATH=/mnt/nas/printfarmer-models
EXTERNAL_APP_DATA_PATH=/mnt/nas/printfarmer-data
```

**2. Teardown and redeploy**:
```bash
./scripts/deploy-docker.sh --tear-down
# Creates directories and generates new docker-compose.yml
```

**3. Optional: Migrate existing data**:
```bash
# Copy data from old location
cp -r ~/.printfarmer/gcode/* /mnt/nas/printfarmer-gcode/
cp -r ~/.printfarmer/models/* /mnt/nas/printfarmer-models/
```

### Troubleshooting Storage Issues

**Problem: "Permission denied" when uploading files**

```bash
# Fix permissions on storage directories
chmod -R 755 ~/.printfarmer/gcode
chmod -R 755 ~/.printfarmer/models
chmod -R 755 ~/.printfarmer/data

# Or fix ownership if running as different user
chown -R $(id -u):$(id -g) ~/.printfarmer/
```

**Problem: Disk space errors during uploads**

```bash
# Check available space
df -h ~/.printfarmer/

# If low, move storage to larger partition
mkdir -p /mnt/larger-storage/printfarmer
./scripts/deploy-docker.sh --tear-down
# Edit ~/.deploy-config with new paths
./scripts/deploy-docker.sh --non-interactive
```

**Problem: Files missing after container restart**

```bash
# Verify bind mounts are active
docker inspect -f '{{json .Mounts}}' $(docker ps -q -f label=com.docker.compose.service=printfarmer-api) | jq

# Check docker-compose.yml was generated with volume mounts
grep -A 5 "volumes:" docker-compose.yml

# Redeploy if necessary
./scripts/deploy-docker.sh --non-interactive
```

## Monitoring and Health Checks

### Health Endpoints
```bash
# Basic health check (either original or /api alias)
curl http://localhost:8080/healthz
# or
curl http://localhost:8080/api/healthz

# Comprehensive health check (either original or /api alias)
curl http://localhost:8080/health | jq '.'
# or
curl http://localhost:8080/api/health | jq '.'
```

### Container Health
```bash
# Check container status
docker compose ps

# View container logs
docker compose logs api
docker compose logs web
docker compose logs redis

# Follow logs in real-time
docker compose logs -f api
```

### Performance Monitoring
```bash
# Container resource usage
docker stats

# Specific service stats
docker stats printfarmer-api-1 printfarmer-web-1
```

## Common Operations

### Starting/Stopping Services
```bash
# Start all services
docker compose up -d

# Stop all services
docker compose down

# Restart specific service
docker compose restart api

# Update and restart
docker compose up -d --build

# Run deployment script in dry-run (preview) mode
./scripts/deploy-docker.sh --dry-run

# Run non-interactive (environment-driven) deployment
NON_INTERACTIVE=1 ENABLE_DISTRIBUTED_SLICING=true ENABLE_ORCA_WORKER=yes ORCA_WORKER_COUNT=1 \
 ./scripts/deploy-docker.sh --non-interactive
```

### Database Management
```bash
# Access database container (PostgreSQL)
docker compose exec database psql -U postgres -d printfarmer

# Reset database (WARNING: destroys data)
docker compose down -v
docker compose up -d
```

### Viewing Logs
```bash
# All services
docker compose logs

# Specific service with follow
docker compose logs -f api

# Last 50 lines
docker compose logs --tail 50 api

# Logs with timestamps
docker compose logs -t api
```

## Troubleshooting

### Common Issues

**"Service unavailable" errors:**
```bash
# Check if all containers are running
docker compose ps

# Check container health
docker compose exec api curl localhost:5245/healthz  # or localhost:5245/api/healthz

# Restart unhealthy services
docker compose restart api
```

**Network discovery not working:**
```bash
# Check networking mode
docker compose config | grep network

# Verify capabilities (Linux)
docker compose exec api ip addr show

# Test direct connectivity
docker compose exec api ping 192.168.1.1
```

**Database connection issues:**
```bash
# Check database container
docker compose logs database

# Verify connection string
docker compose exec api env | grep Connection

# Test database connectivity
docker compose exec api dotnet ef database update
```

**Performance issues:**
```bash
# Check resource usage
docker stats

# Scale services (microservices)
docker compose up -d --scale api=2

# Optimize Docker resources
docker system prune -a
```

### Log Analysis
```bash
# Find errors in logs
docker compose logs api 2>&1 | grep -i error

# Monitor real-time errors
docker compose logs -f api 2>&1 | grep -i "error\|exception\|failed"

# Export logs for analysis
docker compose logs api > api-logs.txt
```

### Recovery Procedures

**Complete Reset:**
```bash
# Stop all services and remove volumes
docker compose down -v

# Remove all images
docker compose rm
docker rmi $(docker images printfarmer* -q)

# Rebuild from scratch
docker compose up -d --build
```

**Partial Reset (keep data):**
```bash
# Stop services
docker compose down

# Rebuild without removing volumes
docker compose up -d --build
```

**BuildKit Snapshot Corruption Recovery (issue #1527):**

Symptom — the build aborts mid-way through the shared `.NET` build stage with an error like:

```text
failed to commit j9iyc3dyh2304nlj1lsnherqr to n7d4mud8wdonask9boa3gdn4q during finalize:
failed to stat active key during commit:
snapshot j9iyc3dyh2304nlj1lsnherqr does not exist: not found
```

**Root cause:** this is an upstream Docker Desktop / BuildKit / containerd defect, not a
repository build-stage ordering or `COPY` problem. BuildKit's cache metadata retains a reference
to a containerd snapshot key that was left in an "active" (uncommitted) state by a prior
interrupted or failed build sharing the same local builder cache. The snapshotter later
garbage-collects the underlying snapshot, but the stale cache record survives, so replaying that
cached layer on a later build fails at finalize time. It can surface at any `COPY`/`RUN` step
that happens to reuse the poisoned cache entry — the file being copied (e.g. `VERSION`) is not
the cause. The same containerd snapshotter architecture means this can in principle occur on
native Linux Docker Engine as well, not only Docker Desktop on Windows/macOS.

**Automatic recovery:** `scripts/deploy-docker.sh` detects this exact error signature in the
build output and automatically retries the failed build **once** with `--no-cache`. This is a
narrow, non-destructive repair — it rebuilds only the layers needed for that specific build
invocation and does **not** run `docker builder prune` or remove any unrelated images or volumes.
No action is required from you; the installer prints a warning and proceeds automatically.

**If the automatic retry also fails**, escalate manually, from least to most destructive:

```bash
# 1. Restart the Docker Desktop BuildKit/containerd backend (Windows/macOS):
#    Docker Desktop UI -> Troubleshoot -> Restart, or:
wsl --shutdown          # Windows only: restarts the WSL2 VM backing Docker Desktop

# 2. Prune only the active builder's cache (does not touch unrelated images/volumes):
docker buildx prune --builder "$(docker buildx inspect --bootstrap | head -n1 | awk '{print $2}')" -f

# 3. Full clean rebuild for this repo only (still does not touch unrelated images/volumes):
./scripts/deploy-docker.sh --no-cache --non-interactive

# 4. Last resort — global builder cache reset (removes ALL local BuildKit cache,
#    including unrelated projects' cached layers):
docker builder prune -af
```

If step 4 is required repeatedly, this is a signal of a persistent Docker Desktop/BuildKit
defect rather than a repository issue — check for Docker Desktop updates, and consider filing
the issue with Docker if it recurs after updating.

## Production Considerations

### Security
- Change default passwords in environment files
- Use Docker secrets for sensitive data
- Configure proper firewall rules
- Use HTTPS certificates for production
- Regularly update base images

### Performance
- Allocate adequate resources (CPU, memory, storage)
- Use SSD storage for database volumes
- Monitor container resource usage
- Configure log rotation
- Use health checks for automatic recovery

### Backup Strategy
- Regular database backups
- Volume snapshots
- Configuration file backups
- Test restore procedures

### Updates
```bash
# Update to latest version
git pull origin main
docker compose down
docker compose up -d --build
```

## Environment Differences

### Development vs Production

**Development:**
```bash
ASPNETCORE_ENVIRONMENT=Development
ENABLE_DETAILED_LOGGING=true
ENABLE_SWAGGER=true
```

**Production:**
```bash
ASPNETCORE_ENVIRONMENT=Production
ENABLE_DETAILED_LOGGING=false
ENABLE_SWAGGER=false
USE_HTTPS_REDIRECT=true
```

### Platform-Specific Notes

**Linux (Recommended for production):**
- Routed TCP/HTTP printer access through the application bridge
- Configure reachable printer subnets and network ACLs
- Best performance and compatibility

**macOS (Development only):**
- Limited network access to WiFi devices
- Use for testing containerized builds
- Prefer local development for active work

**Windows:**
- Windows containers available
- Linux containers recommended
- Docker Desktop configuration important

## Email (Mailjet) Configuration

PrintFarmer can send transactional emails (password reset, email confirmation). In Docker production deployments you typically enable the `mailjet` provider. For development or staging without real delivery you can leave the provider as `console` which logs the payload only.

### 1. Provider Selection

```
Email__Provider=mailjet   # mailjet | console
Email__Enabled=true       # ensure email features are active
```

Use `console` for local / test environments to avoid consuming Mailjet quota.

### 2. Required Environment Variables

Place these in your `.env.monolithic` or `.env.microservices` file (or export prior to non-interactive deploy). Double underscores (`__`) map hierarchical configuration into .NET options binding.

```
# Core sender identity
Email__Enabled=true
Email__Provider=mailjet
Email__FromAddress=noreply@yourdomain.com
Email__FromName=PrintFarmer
Email__BaseUrl=https://yourdomain.com    # Public HTTPS origin used in email links

# Mailjet credentials (do NOT commit real values)
Email__Mailjet__ApiKey=${MAILJET_API_KEY}
Email__Mailjet__ApiSecret=${MAILJET_API_SECRET}
Email__Mailjet__Sandbox=false            # true = accept but do not send
```

You may export secrets separately (recommended):

```
export MAILJET_API_KEY="pk_live_xxxxxxxxx"
export MAILJET_API_SECRET="sk_live_yyyyyyyy"
```

### 3. Docker Compose Inline Example (Microservices `api` service)

```yaml
services:
   api:
      environment:
         Email__Enabled: "true"
         Email__Provider: "mailjet"
         Email__FromAddress: "noreply@yourdomain.com"
         Email__FromName: "PrintFarmer"
         Email__BaseUrl: "https://yourdomain.com"
         Email__Mailjet__ApiKey: "${MAILJET_API_KEY}"
         Email__Mailjet__ApiSecret: "${MAILJET_API_SECRET}"
         Email__Mailjet__Sandbox: "false"
```

### 4. Optional Rate Limiting Overrides

Defaults are sane; override only if needed:

```
RateLimiting__PasswordReset__MaxPerHour=5
RateLimiting__PasswordReset__MaxPerDay=20
RateLimiting__EmailConfirmation__MaxPerHour=5
RateLimiting__EmailConfirmation__MaxPerDay=20
```

### 5. Sandbox vs Live

| Mode    | `Email__Mailjet__Sandbox` | Behavior                            |
|---------|---------------------------|-------------------------------------|
| Sandbox | true                      | Payload accepted, not delivered     |
| Live    | false                     | Emails sent to recipients           |

Always set to `false` before real user onboarding.

### 6. Verifying Deployment

After bringing containers up:

```
curl -X POST "http://localhost:8080/api/auth/forgot-password" \
   -H 'Content-Type: application/json' \
   -d '{"email":"testuser@yourdomain.com"}'

docker compose logs -f api | grep -i mailjet
```

Successful Mailjet send example:
```
Mailjet email sent to testuser@yourdomain.com. Status=200
```

Missing key fallback:
```
Mailjet API keys missing. Email logged only.
```

### 7. Common Pitfalls

| Issue | Symptom | Fix |
|-------|---------|-----|
| Missing API keys | Fallback logging only | Set `Email__Mailjet__ApiKey` / `Email__Mailjet__ApiSecret` |
| Wrong `Email__BaseUrl` | Broken links | Point to public HTTPS origin |
| Sandbox left enabled | No real emails | Set `Email__Mailjet__Sandbox=false` |
| Provider still console | No delivery | Set `Email__Provider=mailjet` |

### 8. Security Recommendations

* Use Docker secrets or orchestrator secret injection for API keys (avoid plain text in version control)
* Rotate Mailjet keys periodically (e.g. every 90 days)
* Configure SPF/DKIM for the `FromAddress` domain to reduce spam filtering
* Restrict access to logs containing email payloads in production

### 9. Local / Test Mode

Leave provider as console:
```
Email__Provider=console
```
Trigger flows (password reset / email confirmation) and observe structured log output without external calls.

### 10. Example `.env.mailjet.example`

See the generated `env.mailjet.example` file at repo root for a ready-to-copy reference.

## Web Push (VAPID) Configuration

Browser push notifications are delivered using the Web Push protocol, authenticated with a
VAPID key pair. Keys are read from configuration via the `WebPush` section (bound to
`VapidOptions`):

```
WebPush__VapidPublicKey=<base64url-encoded public key>
WebPush__VapidPrivateKey=<base64url-encoded private key>
WebPush__VapidSubject=mailto:admin@yourdomain.com
```

Generate a key pair with any standard web-push VAPID key generator (for example
`npx web-push generate-vapid-keys`), then set the two keys above per environment. Never commit
real key values — use Docker secrets or orchestrator secret injection, the same as the
Mailjet credentials above.

* `VapidSubject` must be a `mailto:` address or an `https://` URL identifying the sender, per
  the VAPID spec.
* If either `VapidPublicKey` or `VapidPrivateKey` is unset, push delivery is skipped (logged,
  not an error) and `GET /api/notifications/push-subscription/vapid-key` returns an empty
  public key, which the frontend treats as "push notifications are not configured".

**Legacy compatibility:** deployments that already set the flat environment variables
`VAPID_PUBLIC_KEY`, `VAPID_PRIVATE_KEY`, and `VAPID_SUBJECT` (without the `WebPush__` prefix)
continue to work — these are used as a fallback for any `WebPush__*` value left blank.
Prefer the `WebPush__*` form for new deployments.

## Raspberry Pi / ARM64 Deployment

PrintFarmer supports deployment on ARM64 platforms including Raspberry Pi 4 and Pi 5.

### Supported Hardware

| Device | RAM | Status |
|--------|-----|--------|
| Raspberry Pi 5 | 4GB+ | ✅ Recommended |
| Raspberry Pi 4 | 4GB+ | ✅ Supported |
| Raspberry Pi 4 | 2GB | ⚠️ May work with reduced performance |
| Other ARM64 SBCs | 4GB+ | ✅ Should work (untested) |

### What Works on ARM64

- ✅ **API server** — Full functionality including all printer backends (Moonraker, PrusaLink, OctoPrint, SDCP, FlashForge)
- ✅ **React frontend** — Full UI served via Nginx
- ✅ **Printer discovery** — Network scanning and auto-detection
- ✅ **Database** — PostgreSQL
- ✅ **SignalR** — Real-time printer status updates
- ✅ **Spoolman integration** — Filament tracking
- ✅ **G-code file management** — Upload, storage, and printing

### What's Disabled on ARM64

- ❌ **OrcaSlicer worker** — No ARM64 binary available from upstream
- ❌ **Slicer Host** — Depends on OrcaSlicer
- ❌ **3D model file processing** — Requires x86-only native libraries (lib3mf, AssimpNetter)
- ❌ **STL/3MF thumbnail generation** — Requires native rendering libraries

The compose generator automatically detects ARM architecture and excludes slicing services. No manual configuration needed.

### Deploying on Raspberry Pi

```bash
# Standard deployment — ARM is auto-detected
./scripts/deploy-docker.sh --non-interactive

# Or with explicit native architecture flag
./scripts/deploy-docker.sh --non-interactive --native-arch
```

The deploy script detects `aarch64` and automatically:
- Sets `DOCKER_BUILD_PLATFORM=linux/arm64`
- Skips OrcaSlicer AppImage download
- Excludes slicer services from docker-compose

### Pulling Pre-Built ARM64 Images

If using pre-built images from GHCR (instead of building locally):

```bash
# Multi-arch manifests resolve automatically — same tags for both architectures
docker pull ghcr.io/olyforge3d/printfarmer-api:latest
docker pull ghcr.io/olyforge3d/printfarmer-frontend:latest
docker pull ghcr.io/olyforge3d/printfarmer-printer-discovery:latest
```

Docker automatically pulls the ARM64 variant when running on an ARM64 host.

### Performance Notes

- **First startup** may take 30-60 seconds for database initialization
- **Memory usage**: API typically uses 200-400MB; plan for 1GB+ total with database and frontend
- **Swap**: Enable at least 1GB swap on 4GB Pi devices for headroom
- Consider using an **SSD** instead of SD card for database storage and improved I/O performance

## Next Steps

- **Local Development:** See [Running Locally](DEVELOPMENT.md#running-locally)
  for development setup
- **Contributing:** See [Development Guide](DEVELOPMENT.md) for contribution
  guidelines
- **Advanced Configuration:** See
  [Network Configuration](#network-configuration) for network details
