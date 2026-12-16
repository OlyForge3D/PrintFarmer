# Deployment Guide

PrintFarmer supports multiple deployment architectures designed for different use cases. Choose the approach that fits your needs.

## Quick Decision Matrix

| Use Case | Recommended Approach | Why |
|----------|---------------------|-----|
| **Active Development** | Local Development | Fast builds, direct network access, easier debugging |
| **macOS + WiFi Printers** | Local Development | Docker on macOS can't reach WiFi devices |
| **Production Deployment** | Docker (Automated) | Consistent, scalable, easy maintenance |
| **Team/Staging** | Docker (Microservices) | Separate services, better monitoring |
| **Quick Testing** | Docker (Monolithic) | Single container, minimal setup |

## Local Development

**Best for:** Active development, debugging, macOS users with WiFi printers

### Quick Start
```bash
git clone https://github.com/OlyForge3D/PrintFarmer.git
cd PrintFarmer/src

# Terminal 1 - API Server
dotnet run --project api/Farm.Web.Api.csproj

# Terminal 2 - React Client
cd Web/ReactApp && npm run dev
```

### Access Points
- **React App**: http://localhost:3000
- **API Server**: http://localhost:5245
- **API Health**: http://localhost:5245/healthz

### Requirements
- Exact .NET SDK from [`global.json`](../global.json) for local builds (not needed on a Docker-only host)
- Node.js 24.15+ within 24.x, or 26+ (including the jsdom test environment)
- 2GB+ RAM

### Advantages
✅ Full WiFi access for printer discovery
✅ Fast development with hot reload
✅ Native debugging tools
✅ No Docker overhead

## Docker Deployment

PrintFarmer's .NET services and backend plugins use the shared ASP.NET Core
framework. Use ASP.NET Core runtime 10.0.16 or a later 10.0 patch to address
[CVE-2026-114146](https://github.com/advisories/GHSA-67wp-ghc2-fw2g) and
[CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg);
verify the runtime in the deployed image rather than relying on its tag, for
example with `docker exec <container> dotnet --list-runtimes`. Updating
a framework-dependent container normally means rebuilding or pulling an updated
image and replacing the container. `deploy-docker.sh` prefers a locally cached
`aspnet:<tag>-upgraded` base image but stops deployment if the base fails the
runtime check. [Rebuild the cached base](DOCKER_DEPLOYMENT.md#net-runtime-preflight)
before retrying. Self-contained applications must be rebuilt and redeployed.

### Docker (Automated)

**Best for:** Most users, production deployment, quick setup

```bash
git clone https://github.com/OlyForge3D/PrintFarmer.git
cd PrintFarmer

# Automated setup with prompts
chmod +x scripts/deploy-docker.sh
./scripts/deploy-docker.sh

# Preview only (no containers started)
./scripts/deploy-docker.sh --dry-run

# Non-interactive (supply config via environment)
ENABLE_DISTRIBUTED_SLICING=true ENABLE_ORCA_WORKER=yes ORCA_WORKER_COUNT=1 \
DB_PROVIDER=postgres ./scripts/deploy-docker.sh --non-interactive
```

The script will:
1. Detect your environment (macOS/Linux/Windows)
2. Guide you through architecture selection
3. Configure database and networking
4. Deploy and verify everything works

### WSL local auto-update lab

The canonical end-user installer supports an isolated, certificate-free WSL lab
with PostgreSQL, socket-free printer discovery, slicer-host, and one
authenticated OrcaSlicer worker:

```bash
./install.sh --non-interactive --profile full --db postgres --with-orca-worker \
  --image-set ./v0.2.3-insider.2-images.env \
  --name printfarmer-autoupdate-lab --bind-address 127.0.0.1 \
  --port 28081 --api-port 15245 --slicer-host-port 15246 \
  --postgres-port 15432 --dir "$HOME/printfarmer-autoupdate-lab"
```

`--with-orca-worker` requires the full PostgreSQL profile. It invokes the
canonical Compose generator, which adds `slicer-host`, its authenticated
`orcaslicer-worker`, the hardened socket-free `printer-discovery` service, and
the split proxy routes for slicer APIs. Set `DISCOVERY_SUBNETS` before invoking
the installer to a printer subnet reachable from Docker's bridge network.
No Docker socket, elevated container capabilities, or proxy sidecar is
needed — discovery traffic reaches the configured subnet through the
socket-free bridge on Docker's default (bridge-mode) network.

The generated proxy is HTTP-only when installed this way, so users do not need
TLS certificates for a `localhost` or loopback-only lab. `--bind-address
127.0.0.1` binds all published service ports to WSL loopback; `--name` isolates
Compose containers, networks, and named volumes; `--dir` isolates generated
configuration and bind-mounted data. `--port`, `--api-port`,
`--slicer-host-port`, and `--postgres-port` make every published port explicit,
so the lab can coexist with another deployment.

Direct, non-proxied service ports (API, PostgreSQL, slicer-host) always bind to
`--service-bind-address` (env `PRINTFARMER_SERVICE_BIND_ADDRESS`), independent
of `--bind-address`, and default to `127.0.0.1`. Only pass
`--service-bind-address 0.0.0.0` (or another non-loopback address) if you
intentionally need to reach these services directly from other machines on
your LAN — doing so exposes the database and the unproxied API without TLS or
the reverse proxy's routing, so treat it as an explicit, informed opt-in, not
a default.

Use `--version` for a published common image tag. If a release publishes only
immutable per-service images, pass `--image-set`. The file must provide
`API_IMAGE`, `FRONTEND_IMAGE`, `SLICER_HOST_IMAGE`, `ORCASLICER_WORKER_IMAGE`,
and `PRINTER_DISCOVERY_IMAGE`; every value must be the corresponding
`ghcr.io/olyforge3d/printfarmer-*` `@sha256:` reference. The installer validates
and persists these references in its owner-readable `.env`.

### iPhone / iPad HTTPS trust

If you are using local HTTPS for the iOS app, generate or regenerate the certificates with:

```bash
./scripts/generate-certs.sh
```

This now creates a private CA (`ca.cer`) plus the nginx server certificate (`tls.crt` / `tls.key`).

The Docker deployment script publishes HTTP on the LAN by default;
`BIND_ADDRESS=127.0.0.1` restricts it to the host. The separate `install.sh`
installer and explicit HTTP-only labs remain local-only. HTTP does not
authenticate the server, so do not rely on it to bootstrap certificate trust.
Transfer **only the public** `deploy/nginx/certs/ca.cer`
to the device through a trusted channel (for example, an authenticated file
transfer from the deployment host). Verify its SHA-256 fingerprint against
`openssl x509 -in deploy/nginx/certs/ca.crt -noout -fingerprint -sha256`
on that host. Never transfer `ca.key` or `tls.key`, and do not widen the HTTP
binding or bypass certificate warnings to download the CA.

After installing and trusting the verified CA, users can open:

```text
https://<your-server>:8443/install-ca
```

Use your configured HTTPS port and a certificate matching the server hostname.
The page provides `ca.cer` and these required iPhone steps:

1. Install the downloaded profile.
2. Open `Settings > General > About > Certificate Trust Settings`.
3. Enable trust for `PrintFarmer Local CA`.

With a loopback HTTP binding, the page at `http://localhost:8080/install-ca`
is not remotely reachable. If HTTPS uses an already trusted certificate, clients can
download the CA over that HTTPS connection instead. Installing a CA grants
trust to certificates it signs; install only the CA verified with the farm operator.

### Docker (Monolithic)

**Best for:** Simple deployments, testing, single-server setups

```bash
# Quick monolithic deployment
docker compose --env-file .env.monolithic up -d --build
```

**Architecture**: Single container with API + React + Nginx
- API and frontend in one container
- Simplified management
- Single port (8080)
- Good for testing or small deployments

### Docker (Microservices)

**Best for:** Team deployments, staging environments, better monitoring

```bash
# Microservices deployment
docker compose --env-file .env.microservices up -d --build
```

**Architecture**:
- **Frontend**: Nginx + React SPA (Port 3000)
- **Backend**: ASP.NET API + SignalR (Port 5000)
- **Load Balancer**: Nginx proxy (Port 8080)
- Separate container scaling
- Independent health monitoring
- Better resource isolation

The deployment script generates and preserves `DISCOVERY_SHARED_API_KEY` for
the printer-discovery service boundary. Compose injects it as
`DiscoveryAuth__SharedKey` into the API and `Discovery__SharedKey` into the
discovery service. Treat it as a secret, keep it distinct from worker and user
credentials, and rotate both services together. It is accepted only as
`X-Discovery-Service-Key` on internal discovery-event ingestion routes and is
never a user-facing API credential.

### Socket-free printer discovery

Discovery uses routed TCP/HTTP printer probes on the application bridge network.
It does not need Docker inventory, a Docker socket, a socket proxy, shared host
namespaces, or additional capabilities. The canonical discovery template has no host mounts,
drops all capabilities, blocks privilege escalation, retains its non-root image
user and read-only root, and bounds scratch space, CPU, memory and open files.
Its service port is unpublished; other containers on the deployment network can
still reach it, so existing service authentication remains required.
Firewall rules must permit the configured printer subnets and API connection;
bridge discovery does not promise broadcast/multicast across VLANs or Docker
Desktop networking. Configure reachable subnets or add unreachable printers
manually rather than granting Docker control.

For installations generated before #2665, regenerate Compose from
`scripts/docker/compose-templates/` using the existing deployment options.
Review local overrides too: remove Docker/Podman sockets, engine named pipes,
parent runtime-directory mounts, `DOCKER_HOST`, generic proxies and extra
discovery capabilities. Recreate `printer-discovery` with the reviewed
configuration; a restart alone does not change mounts. On the host, inspect
only that container's `Mounts`, `HostConfig.CapAdd`, `HostConfig.CapDrop`,
`HostConfig.SecurityOpt` and `Config.User` (not its secret-bearing environment),
then verify service health and a manual discovery scan against a known printer.
Do not restore the socket when troubleshooting.

Native/custom installations retain ordinary network discovery but have no
container inventory or managed replacement guarantee. There is no supported
host enrollment, pull reconciler or UI execution helper in this change. See
the [host enrollment security contract](HOST_ENROLLMENT_SECURITY.md) for
proposed opt-in boundaries and the outstanding maintainer/security gates.

## Deployment Architectures

### Architecture Comparison

#### Monolithic
```
┌─────────────────────────────────────┐
│           Single Container          │
│  ┌─────────────────────────────┐   │
│  │        React SPA            │   │
│  └─────────────────────────────┘   │
│  ┌─────────────────────────────┐   │
│  │       ASP.NET API           │   │
│  │       SignalR Hubs          │   │
│  └─────────────────────────────┘   │
└─────────────────────────────────────┘
```

#### Microservices
```
┌─────────────────┐    ┌─────────────────┐    ┌─────────────────┐
│  Load Balancer  │    │    Frontend     │    │    Backend      │
│     (Nginx)     │    │   Container     │    │   Container     │
│────────────────────────────────────────────────────────────────│
```

## Sliced G-code lifecycle

Slice completion creates a staged artifact; it does not add a file to the
File Library. The completion view exposes four distinct actions:

- **Preview** and **Download G-code** read the staged file through the
  authenticated artifact API.
- **Save to Library** explicitly copies the staged artifact into durable
  File Library storage.
- **Print** performs the same durable, idempotent library save first, then
  queues or sends that `GcodeFile`.

If neither Save nor Print is selected, the artifact remains staging data and
does not appear in the File Library. There is no completion-time importer,
background candidate scan, or historical backfill. Existing completed jobs
remain actionable through their Save and Print controls.

This behavior is identical in monolith and microservices deployments. Monolith
staging is stored under `/app/data/artifacts` on the persistent application-data
volume. In split deployments, slicer-host staging is stored under
`/data/artifacts` on its persistent data mount. Once explicitly saved, a
G-code file follows the existing farm-wide File Library visibility model; the
library is not partitioned per user.

In microservices mode the API obtains the pinned staged bytes over the private
Compose network from slicer-host. The internal content endpoint is protected by
a dedicated promotion key plus the current operation key and is not routed by
nginx. See
[Microservices Deployment Guide](MICROSERVICES_DEPLOYMENT_GUIDE.md#g-code-artifact-staging-and-promotion)
for configuration and rotation details.

## Database Configuration

The current release supports this migration-safe database provider matrix:

| Provider | Native/local deployment | Docker Compose deployment | Migration-safe upgrades |
|---|---|---|---|
| SQLite | Supported for local, non-Docker use | Not supported | Supported |
| PostgreSQL | Supported | Supported | Supported |
| SQL Server | Supported | Supported | Supported |
| MySQL | Not supported for this release | Not supported | Not supported |

Docker Compose generation requires PostgreSQL or SQL Server:

```bash
export DB_PROVIDER=postgres  # or sqlserver
```

The canonical Compose templates exist only for these two server providers.
Requests for `mysql` or `sqlite` are rejected before a Compose file is written.

### Migration-safe upgrades

Automatic provider-aware startup migrations are supported for SQLite,
PostgreSQL, and SQL Server. Core `AppDbContext` and slicer `SlicerDbContext`
use independent provider-specific migration assemblies. Startup and readiness
fail if either context cannot apply or validate its migration set; the service
does not fall back to `EnsureCreated` or continue with a partial schema.

Before upgrading, stop writers and take a provider-native backup:

Queue-dispatch schema upgrades require a full quiescence window. Stop every API
replica, scheduler, outbox publisher, slicer bridge, and background worker that
can create or mutate queue jobs before applying migrations. Do not run old and
new application versions against the database at the same time: the canonical
calibration fields, queue-generation fences, command phases, and provider-native
outbox ordering are one deployment contract.

Apply the migrations once, deploy all services from the same release artifact,
verify both context migration sets and readiness, and only then resume queue
writers. The migration path is forward-only. If startup fails after schema
upgrade, keep writers stopped and fix forward. A binary rollback requires
restoring the matching provider-native database backup and blob snapshot before
starting the old release; never run old binaries on the upgraded schema and
never use an EF down-migration as an operational rollback.

Before the quiescence window, drain pending queue work and inspect
`QueueDispatchOutbox` for `Pending` or `Processing` backend start/control
commands. Do not clear leases or replay uncertain commands during deployment.
After all replicas are upgraded, verify the start consumer, control consumer,
reconciler, and SignalR publisher are running before allowing new queue writes.
An unresolved control command stays fenced and becomes a
`manual_control_reconciliation_required` dead letter after 24 hours.

The owner-scoped artifact promotion key and calibration-scoped slicer
idempotency migrations intentionally have no down path. Valid head data can
contain repeated legacy promotion identifiers and repeated standard-job
checksums, so recreating the old global unique indexes is unsafe. Roll back only
by restoring the matching database and blob backups taken while all writers
were stopped.

```bash
# SQLite: stop PrintFarmer before copying the database and sidecar files.
cp farm.db "farm.db.$(date +%Y%m%d%H%M%S).bak"

# PostgreSQL
pg_dump --format=custom --file=printfarmer.backup printfarmer

# SQL Server
sqlcmd -S "$SQLSERVER_HOST" -Q \
  "BACKUP DATABASE [printfarmer] TO DISK = N'/var/opt/mssql/backup/printfarmer.bak' WITH COPY_ONLY"
```

Previously supported SQLite databases created with `EnsureCreated` and without
migration history are adopted only when the complete relational fingerprint
matches the current model. Validation covers table and column names, store
types, declared nullability (including non-integer primary keys), defaults,
primary keys and `AUTOINCREMENT` semantics, explicit and constraint index
identity, uniqueness, filters, and per-key sort order and collation (including
SQLite primary-key autoindexes), foreign keys, foreign-key update and delete
actions, and check constraints. The migration-history baseline is then recorded
transactionally without rewriting application data.

No-history PostgreSQL and SQL Server databases are not adopted because a local
fingerprint cannot safely establish their migration provenance. Restore a
migration-managed backup instead. A mismatched SQLite fingerprint, unsupported
server adoption, missing migration assembly, unsupported provider, or
post-migration validation failure stops startup with one of these stable
diagnostic codes:

- `legacy_schema_incomplete`
- `legacy_schema_adoption_unsupported`
- `schema_validation_failed`
- `migration_assembly_missing`
- `provider_unsupported`
- `migration_failed`

Do not manually insert migration-history rows or use `EnsureCreated` to recover.
Preserve the failed database for diagnosis. Correct permissions or deployment
configuration and restart only when the schema is known to match the release;
otherwise restore the provider-native backup and the previous application
version. Rollback is backup restoration, not an automatic down-migration.

Calibration photo bytes are stored outside the database under the private
`Calibration:BlobStorage:RootPath` configuration value. In environment
variables, use `PFARM__Calibration__BlobStorage__RootPath`. Mount this directory
as persistent storage, do not expose it through a static-file server, and back
it up at the same consistency point as the database. Restore the database and
blob root together; the hosted reconciliation service retries pending
two-phase deletes and removes orphaned blobs recorded during failed metadata
writes.

The migration-safe contract in this release does not include MySQL because
provider-correct migration assemblies are unavailable for both `AppDbContext`
and `SlicerDbContext`. Do not create or upgrade a MySQL deployment with this
release.

## Upgrading to a new release

### Release update alerts

Release images periodically check GitHub for a newer PrintFarmer release on the
same channel as the installed version. A stable install (`vX.Y.Z`) only sees
newer stable releases; an insider install (`vX.Y.Z-insider.N`) only sees newer
insider releases. Drafts and unrelated tags (for example `ios/...` or
`v1.0-beta.N`) are ignored. Farm administrators then see a banner across the
authenticated UI with the installed version, the available version, a link to
the release notes, and the upgrade command. Other users never see it.

- The server performs the check in the background and caches the result. Browser
  polling reads `GET /api/admin/release-updates` (requires the `system_settings`
  admin permission) and never contacts GitHub directly.
- The installed version comes from `PFARM__SourceInfo__Version`, which release
  images set automatically. Source builds report `development`, so they skip the
  check and never show the banner.
- A failed or rate-limited check keeps the last known result and the banner states
  that the check failed. Results older than two check intervals are marked as
  possibly out of date.
- The alert is informational only. It does not download, verify or apply an
  update, and is separate from the signed host-update discovery pipeline.

| Setting | Environment variable | Default |
|---|---|---|
| `ApplicationReleaseUpdates:Enabled` | `PFARM__ApplicationReleaseUpdates__Enabled` | `true` |
| `ApplicationReleaseUpdates:IntervalSeconds` (300–86400) | `PFARM__ApplicationReleaseUpdates__IntervalSeconds` | `21600` |
| `ApplicationReleaseUpdates:HttpTimeoutSeconds` (5–120) | `PFARM__ApplicationReleaseUpdates__HttpTimeoutSeconds` | `15` |

Set `PFARM__ApplicationReleaseUpdates__Enabled=false` on air-gapped hosts or
whenever outbound GitHub access is not allowed.

### Applying an upgrade

1. Read the release notes linked from the banner.
2. Follow [Migration-safe upgrades](#migration-safe-upgrades): stop writers and
   take a provider-native database backup plus a blob snapshot.
3. For an installer-based deployment, run from the repository root, using the
   version shown in the banner (no leading `v`):

   ```bash
   ./install.sh --upgrade --version 0.2.3-insider.6
   ```

   This pins `IMAGE_TAG` in `.env`, pulls the matching images and restarts the
   stack.
4. For a source-built deployment, check out the release tag and rerun the deploy
   script:

   ```bash
   git fetch --tags
   git checkout v0.2.3-insider.6
   ./scripts/deploy-docker.sh
   ```

   To stop building on the host, convert the source-built deployment in place to
   release images with the
   [build-free registry migration](DEPLOYMENT_REGISTRY_MIGRATION.md), then use
   `.printfarmer/bin/printfarmer-registry update` for later releases.

5. Confirm `/healthz` and `/health` succeed. The banner clears once the installed
   version matches the latest release.

There is no separate `update.sh` or automated rollback script. Roll back by
restoring the backups taken in step 2 and redeploying the previous version.

## Network Configuration

> **CORS note:** `ALLOW_LOCAL_NETWORK` defaults to `false`. When enabled, CORS accepts
> origins that resolve to a private/loopback network address (RFC1918, localhost) in
> addition to the explicit `ALLOWED_ORIGINS`/`CORS__AllowedOrigins` list — it never
> reflects an arbitrary origin, so `AllowCredentials()` stays safe to combine with it.
> Prefer setting `ALLOWED_ORIGINS` to the exact origin(s) you access the UI from over
> enabling this flag.

### Bridge Network (Supported)

Generate the deployment with `./scripts/deploy-docker.sh --include-discovery`.
API, discovery and reverse proxy share `printfarmer-network`; discovery and the
proxy reach the API at `http://api:5245`. Host port remapping does not change this
internal URL. Do not repair connectivity by editing templates or generated YAML.
Regenerate with saved settings and recreate affected containers instead.

The bridge preserves container isolation and supports routed TCP/HTTP discovery.
Configure reachable `DISCOVERY_SUBNETS` and firewall rules; broadcast/multicast
across VLANs or Docker Desktop is not guaranteed. See
[discovery troubleshooting](DISCOVERY_SERVICE_TROUBLESHOOTING.md) for actual
bridge health checks and platform limitations.

### Reverse Proxy / Forwarded Headers

PrintFarmer treats `HttpContext.Connection.RemoteIpAddress` as the source of truth for
per-client policies (auth rate limits, audit logs). By default the API **ignores** the
`X-Forwarded-For` / `X-Forwarded-Proto` / `X-Forwarded-Host` headers, because trusting them
unconditionally would let any caller spoof the client IP and bypass per-IP rate limits
(see security issue #862).

When you deploy behind a reverse proxy (nginx, Traefik, IIS, Cloudflare Tunnel, an Azure
Application Gateway, etc.) enable the framework's forwarded-headers middleware and
**explicitly declare the proxy** as trusted so the connection address is rewritten from the
header before rate limiting and authentication run.

`appsettings.json` / environment variable surface:

```json
{
  "ForwardedHeaders": {
    "Enabled": true,
    "KnownProxies": ["10.0.0.5"],
    "KnownNetworks": ["10.0.0.0/24"],
    "ForwardLimit": 1
  }
}
```

Environment variables (Docker / systemd) use double-underscore separators and `__N` for
list indices:

```bash
ForwardedHeaders__Enabled=true
ForwardedHeaders__KnownProxies__0=10.0.0.5
ForwardedHeaders__KnownNetworks__0=10.0.0.0/24
ForwardedHeaders__ForwardLimit=1
```

Rules:

- Leaving `Enabled=false` (the default) is safe when nothing sits between clients and the
  API — the TCP peer address is used directly.
- Setting `Enabled=true` **clears** the framework's implicit loopback trust — you must
  declare every trusted proxy or CIDR explicitly. Enabled without any trusted proxy will
  log a warning at startup and continue to ignore `X-Forwarded-For` for all connections.
- `KnownProxies` accepts individual IPv4 or IPv6 addresses; `KnownNetworks` accepts CIDR
  ranges parsed via `System.Net.IPNetwork`.
- `ForwardLimit` (default `1`) caps how many chained proxies are honored. Increase only
  when a documented multi-hop proxy chain is in place.

Verifying trust wiring:

```bash
# From an untrusted host - X-Forwarded-For must NOT change the rate-limit key
curl -H "X-Forwarded-For: 1.2.3.4" -X POST https://your-host/api/auth/login

# The API's authentication audit log should record the caller's real TCP address,
# not 1.2.3.4. Rate limit counters increment on the real address.
```

## Offline Deployment

The installer's `--prepare-offline` mode prepares legacy deployment materials
and cached images. **It is not a complete signed managed-update or recovery
bundle.** Image availability does not establish trusted release identity,
replay continuity, complete infrastructure coverage or a recoverable
database/blob/key consistency point. Do not treat a subsequent installer run
as a network-denied safe update or rollback.

The existing offline cache is for deployment convenience only. It is not a
managed update, rollback, or automated recovery channel.
Managed offline update support must remain blocked until those gates pass.
There is no download/build fallback or skip-verification recovery path.

### Legacy fresh-install materials

For a **new installation only**, the existing Bash installer can prepare and
load its legacy cache. Run from the repository root on each machine:

```bash
# Connected preparation machine:
./scripts/deploy-docker.sh --prepare-offline

# Transfer the output directory reported by preparation, and the matching
# repository checkout, to the new installation host. Then load that cache:
./scripts/deploy-docker.sh --deploy-offline --images-dir /absolute/path/to/docker-images
```

The second command continues into deployment configuration; it is not a
verification-only import. Inspect `./scripts/deploy-docker.sh --help` for
installation options and prerequisites before running it. Cache loading can
omit optional OrcaSlicer materials and does not prove the subsequent
installation can finish without network access or builds. These commands are
not an upgrade/restore procedure for an existing farm and do not satisfy the
complete offline update requirements above.

## ARM / Raspberry Pi Deployment

PrintFarmer supports ARM64 platforms (Raspberry Pi 4/5, Orange Pi, etc.) with automatic platform detection and graceful feature degradation.

### How It Works

The installer and deploy scripts detect the CPU architecture at startup. On ARM64:
- **Slicer services** (OrcaSlicer, PrusaSlicer workers) are excluded from Docker Compose
- **3D model file handling** (upload, thumbnails, STL/OBJ/STEP/3MF) is disabled
- **G-code upload, printer management, and all other features** work normally
- The API exposes `GET /api/system/capabilities` so the frontend hides unavailable UI

### Docker Deployment on ARM

```bash
# Auto-detects ARM and configures accordingly
./scripts/deploy-docker.sh --non-interactive
```

The compose generator automatically:
- Excludes `orcaslicer-worker` and `slicer-host` services
- Sets `PFARM__Slicer__Enabled=false` in the API container environment
- Sets `PFARM__Platform__ModelFilesEnabled=false`
- Skips OrcaSlicer AppImage download (no ARM64 build available)

### Bare Metal Deployment on ARM

```bash
# Installer detects ARM and creates appsettings.Platform.json
./install.sh
```

The installer creates an `appsettings.Platform.json` override:
```json
{
  "Slicer": { "Enabled": false },
  "Platform": {
    "ModelFilesEnabled": false,
    "ThumbnailGenerationEnabled": false,
    "Architecture": "arm64"
  }
}
```

### Minimum Hardware Requirements

| Component | Minimum | Recommended |
|-----------|---------|-------------|
| Board | Raspberry Pi 4 | Raspberry Pi 5 |
| RAM | 4 GB | 8 GB |
| Storage | 32 GB microSD | 64 GB+ SSD (USB boot) |
| OS | Raspberry Pi OS 64-bit | Ubuntu Server 24.04 ARM64 |

### Feature Comparison: x86 vs ARM

| Feature | x86/x64 | ARM64 (Pi) |
|---------|---------|------------|
| Printer fleet management | ✅ | ✅ |
| G-code upload & print jobs | ✅ | ✅ |
| Real-time status (SignalR) | ✅ | ✅ |
| Auto-dispatch & bed-clear | ✅ | ✅ |
| Network discovery | ✅ | ✅ |
| Spoolman integration | ✅ | ✅ |
| Analytics & reporting | ✅ | ✅ |
| Multi-database support | ✅ | ✅ |
| 3D model upload (STL/OBJ/3MF) | ✅ | ❌ |
| Slicing (OrcaSlicer/PrusaSlicer) | ✅ | ❌ |
| Model thumbnail generation | ✅ | ❌ |

### Force-Enable (Advanced)

If you've compiled the native libraries (`lib3mf.so`, Assimp) for ARM64 yourself:

```bash
# Docker
PFARM__Platform__ModelFilesEnabled=true \
PFARM__Slicer__Enabled=true \
./scripts/deploy-docker.sh --non-interactive

# Bare metal
PFARM__Platform__ModelFilesEnabled=true \
PFARM__Slicer__Enabled=true \
./install.sh
```

### Checking Platform Capabilities

Query the system capabilities endpoint to verify what's enabled:
```bash
curl -s http://localhost:5245/api/system/capabilities | jq
```

Response on ARM64:
```json
{
  "architecture": "Arm64",
  "slicingEnabled": false,
  "modelFilesEnabled": false,
  "thumbnailGenerationEnabled": false,
  "gcodeUploadEnabled": true,
  "platformNote": "Running on ARM64 — 3D model and slicing features are disabled"
}
```

## Advanced Features

### Distributed Slicing (OrcaSlicer Worker)
Enable distributed gcode generation across multiple worker containers:

```bash
ENABLE_DISTRIBUTED_SLICING=true \
ORCA_WORKER_COUNT=3 \
./scripts/deploy-docker.sh --non-interactive
```

### Monitoring & Telemetry
Enable observability features:

```bash
ENABLE_MONITORING=true \
ENABLE_TELEMETRY=true \
./scripts/deploy-docker.sh --non-interactive
```

## Verification & Health Checks

### Verify API Health
```bash
# Basic health check
curl http://localhost:5245/healthz

# Comprehensive health status
curl http://localhost:5245/health

# API endpoints
curl http://localhost:5245/api/printers
```

### Verify Docker Deployment
```bash
# List running containers
docker compose ps

# View API logs
docker compose logs api

# View frontend logs
docker compose logs frontend

# Check container health
docker compose exec api curl http://localhost:5245/healthz
```


### Docker Build Failures
1. **Verify Docker version**: `docker --version` (requires recent version)
2. **Clear Docker cache**: `docker system prune -a`
3. **Rebuild images**: `docker compose build --no-cache`

### Connection Issues
1. **Check network mode**: Verify DOCKER_NETWORK_MODE setting
2. **Verify ports**: `lsof -i :8080` (check for conflicts)
3. **Check firewall**: Ensure ports are accessible

### Database Issues
1. **Connection string**: Verify DB_PROVIDER and connection settings
2. **Database files**: Check SQLite file permissions for file-based databases
3. **Migrations**: Application auto-runs EF Core migrations on startup

## Troubleshooting
### Printer Discovery Not Working
1. **Service connectivity**: Run `./scripts/docker/verify-discovery-service.sh` to check the real bridge HTTP paths.
2. **Network range**: Ensure `DISCOVERY_SUBNETS` covers reachable printer addresses.
3. **Routing/firewall**: Permit the required TCP/HTTP printer connections and return traffic; VLAN broadcasts are not assumed.
4. **Authentication**: Check recent heartbeats as an authenticated administrator, then scan a known printer. Follow [discovery troubleshooting](DISCOVERY_SERVICE_TROUBLESHOOTING.md); do not add privileges or Docker control access.

## Production Readiness Checklist

- [ ] Database provider configured and tested
- [ ] Network configuration suitable for your environment
- [ ] Firewall rules allow required ports
- [ ] SSL/TLS certificates configured (if needed)
- [ ] Health checks passing
- [ ] Backup strategy in place (for database)
- [ ] Logging and monitoring configured
- [ ] Performance tested under expected load
- [ ] Disaster recovery plan documented
