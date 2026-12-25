# Slicer Configuration for PrintFarmer

This guide explains how to configure popular slicers (PrusaSlicer, OrcaSlicer) to upload G-code files directly to PrintFarmer using the OctoPrint-compatible API.

## Overview

PrintFarmer implements OctoPrint-compatible API endpoints that allow slicers to
upload files directly to the G-code library. Selecting "Start print after upload"
also submits the file to the print queue, where the farm's normal scheduling and
approval settings apply.

### Internal artifact promotion credential

Split deployments use a separate `SlicerPromotion:SharedKey` on the API and
slicer-host for private staged-artifact content transfer. Compose supplies the
same value to both services through `PROMOTION_SHARED_API_KEY`; the deployment
script generates and preserves it without logging the value. Do not reuse
`WorkerAuth:SharedKey`, because worker processes do not require promotion
access. Rotate the key by updating both services together; mismatches fail
closed and remain retryable.

## Printing results from the web slicer

The completed slice's **Print** action defaults to **Add to Queue**, targeting
the physical printer selected when that slice was submitted. Changing the
sidebar selection later does not retarget an existing result; slice history
also retains the original printer.

You can change the target before submitting or explicitly select **Any compatible
printer (auto-assign)**. Older slices without a saved printer use auto-assignment.
If the saved printer is offline or unavailable, choose another target or
auto-assignment explicitly; PrintFarmer does not silently substitute a printer.
Queue submission uses the normal scheduling, approval, and filament checks.

The secondary **Upload file only** option copies the file to the selected printer
without creating a PrintFarmer job. **Start printing immediately** is unchecked by
default. Opening the dialog or switching modes never submits or starts a print.

## Supported Slicers

- **PrusaSlicer** (2.0+)
- **OrcaSlicer**
- **SuperSlicer**
- Any slicer that supports OctoPrint integration

## API Endpoints

PrintFarmer provides the following OctoPrint-compatible endpoints required for slicer integration:

| Endpoint | Method | Description |
|----------|--------|-------------|
| `/api/version` | GET | Returns server version information (required by slicers for compatibility check) |
| `/api/server` | GET | Returns server status |
| `/api/files/local` | POST | Uploads a new G-code file with optional queue submission |

These are the minimal endpoints required for PrusaSlicer, OrcaSlicer, and SuperSlicer to upload files to PrintFarmer.

## Configuration Steps

### 1. Choose the Authentication Mode

The **OctoPrint/Slicer API → Require API key** setting controls slicer access.
It is **on by default**. Changes made in PrintFarmer's settings take effect on
subsequent requests without restarting PrintFarmer.

| Setting | Slicer configuration | Access |
|---------|----------------------|--------|
| Off | Leave the API key blank | Anonymous compatibility checks, uploads, and queue submission are allowed. |
| On (default) | Supply a valid, active, user-owned OctoPrint-purpose API key | Uploads use the owning user's queue permissions and printer-group access. |

Before upgrading, check **Require API key** and enable it unless you
intentionally allow anonymous access. A saved OctoPrint section can retain the
old `false` value even if you only changed another option. The upgrade does not
rewrite saved settings or deployment overrides. If you relied on the old
default, configure a user-owned OctoPrint-purpose key in each slicer before
enabling the requirement or upgrading.

To keep anonymous compatibility deliberately, turn the setting off on a trusted
network, or set `OctoPrint:RequireApiKey=false` (environment variable:
`PFARM__OctoPrint__RequireApiKey=false`) when no saved OctoPrint section takes
precedence.

Anonymous mode is intended for trusted networks: anyone who can reach these
endpoints can upload and submit jobs without per-user permission or group checks.
Keep the API-key requirement enabled when exposing PrintFarmer to untrusted
clients. Authenticated callers retain their normal permission checks.
If the slicer still has an invalid or expired key saved, clear it to use anonymous
mode. Failed credentials are rejected rather than silently treated as anonymous.

If the setting is off, skip key creation. If it is on:

1. Log into PrintFarmer web interface
2. Navigate to **Settings** → **Profile** → **API Keys** (`/profile/api-keys`)
3. Click **Create New API Key** and select **OctoPrint (compatible slicer uploads)**
4. Give the key a descriptive name (e.g., "PrusaSlicer on Workstation")
5. Copy the generated API key (you won't be able to see it again)

> **Note:** API keys created here default to the **OctoPrint** purpose, which is what slicers need
> for OctoPrint-compatible uploads. A separate **Desktop** purpose exists for the PrintFarmer
> Desktop app; Desktop-purpose keys require explicit scopes and receive a 90-day expiry by
> default, and are never valid for slicer uploads. See
> [Desktop API-Key Exchange](#desktop-api-key-exchange) below for how Desktop-purpose keys are
> exchanged for a short-lived token. Provider migrations and the reserved authentication,
> audit, expiry, scope, and redaction test tranche remain in #839.

The global `OctoPrint:GlobalApiKey` can satisfy compatibility probes, but never
authenticates uploads: it has no owning user whose permissions can be checked.
When the requirement is off, leave the slicer's key blank for anonymous uploads;
when it is on, use a user-owned OctoPrint-purpose key.

### 2. Configure PrusaSlicer

1. Open PrusaSlicer
2. Go to **Configuration** → **Preferences** → **OctoPrint/PrusaLink**
3. Click **Add** to create a new printer connection
4. Fill in the following fields:
   - **Name**: `PrintFarmer` (or any descriptive name)
   - **Hostname/IP**: `your-printfarmer-server.local` or IP address
   - **Port**: `5245` (default PrintFarmer API port)
   - **API Key**: Leave blank when the requirement is off; otherwise paste your OctoPrint-purpose key
   - **HTTPS**: Uncheck (unless you've configured HTTPS)
5. Click **Test** to verify the connection
6. Click **OK** to save

### 3. Configure OrcaSlicer

1. Open OrcaSlicer
2. Open the printer's print-host/network connection settings
3. Select **OctoPrint** as the host type for the PrintFarmer connection
4. Fill in the following fields:
   - **Printer Name**: `PrintFarmer`
   - **Host**: Your PrintFarmer base URL, such as `https://your-printfarmer-server.example` for an HTTPS deployment or `http://your-printfarmer-server.local:5245` for native development
   - **API Key**: Leave blank when the requirement is off; otherwise paste your OctoPrint-purpose key
5. Click **Test** to verify the connection
6. Click **OK** to save

Use the hostname covered by the server's TLS certificate, rather than its IP
address, for HTTPS. Do not append `/api` or `/api/octoprint` to the host URL.
The slicer's OctoPrint host type is independent of the printer backend selected
inside PrintFarmer; a Klipper printer still uses this same upload interface.

### 4. Configure SuperSlicer

Configuration is identical to PrusaSlicer:

1. Go to **Configuration** → **Preferences** → **Physical Printers**
2. Add a new OctoPrint printer with PrintFarmer details
3. Test and save the connection

## Usage

### Uploading Files

After configuring your slicer:

1. Slice your 3D model as usual
2. Instead of **Export G-code**, click **Send to OctoPrint** (or similar option depending on slicer)
3. Select your PrintFarmer connection
4. Optionally check **Start print after upload** to submit the file to the queue
5. Click **Send**

The file will be uploaded to PrintFarmer and appear in the G-code library.

### Queueing and Approval

When you upload a file with "Start print after upload" enabled:

1. File is uploaded to PrintFarmer
2. PrintFarmer attempts to queue it for a compatible printer
3. Review the job in the **Print Queue** and follow your farm's approval workflow

OrcaSlicer sends the `print` intent in multipart form data and does not send a
PrintFarmer printer ID. PrintFarmer matches the G-code's extracted printer model
to in-service printers of that model; it does not infer a target from Orca's
upload `path`. A matching printer that is busy, not currently available, or
already has queued jobs still receives the job; readiness and queue depth only
decide which matching printer is preferred, and the job waits in that printer's
queue until dispatch finds the printer ready. Only printer access and the
sliced-for nozzle diameter can exclude a matching printer; supported materials
and estimated filament are advisory. Printers marked Out of Service are not
eligible. An optional `printerId` query parameter can explicitly target a
printer for clients that know its PrintFarmer ID. G-code that names no printer
model keeps the generic rules: it only queues on an available printer that has
fewer than five queued jobs.

If queue admission is rejected, the file remains in the library and no print job
was created. A failure from automatic printer matching always returns the same
HTTP 409 response (`status: "UploadedOnly"`,
`reasonCode: "queue_admission_failed"`), whether no in-service printer of the
sliced model and nozzle exists or the caller cannot submit to the matched
printer. The response includes only the
uploaded file's `id` and `fileName`; it does not identify a printer or disclose
the internal rejection reason. When a client explicitly supplies `printerId`, an
authorization denial remains HTTP 403, with the same generic response body.
OrcaSlicer reports non-2xx responses as upload failures; use PrintFarmer's
authorized system logs to diagnose the rejection before retrying. See the API
reference for version-specific OrcaSlicer retry behavior and retry safety.
Upload-only requests still return success and do not create queue jobs. The file
library deduplicates identical source bytes, but each accepted upload-and-print
request can create a separate print job. If an HTTP 202 response is lost, check
the queue before retrying because the original request may already have created
a job.

Without "Start print after upload", files are simply added to the library and can be queued manually later.

## Troubleshooting

### Connection Test Fails

**Error**: "Could not connect to OctoPrint"

**Solutions**:
- Verify the compatibility endpoint is reachable: `curl http://your-server:5245/api/version` (add a valid API key when required)
- Check firewall rules allow connections to port 5245
- Match the deployment's HTTP/HTTPS scheme and use a hostname covered by the TLS certificate
- When an API key is required, verify it is correct and hasn't been revoked

### Upload Fails

**Error**: "Unauthorized" or "Invalid API key"

**Solutions**:
- If **Require API key** is off, anonymous uploads are supported; a missing key
  should not cause HTTP 401. Clear any old, invalid key from the slicer to send an
  anonymous request.
- If it is on, use an active, non-expired, user-owned **OctoPrint** key in the
  slicer's API-key field. Desktop keys and the printer's own credentials do not
  authenticate PrintFarmer uploads.
- A successful connection test does not prove upload authorization. A global key
  can pass the probe but is rejected for uploads in either mode; leave the key
  blank when using anonymous mode.
- HTTP 403 for an authenticated upload means the key owner's queue permissions
  or printer-group access need attention.

### Files Not Appearing

**Solutions**:
- Check the **G-code Library** in PrintFarmer web interface
- Verify you have sufficient storage quota
- Check server logs for upload errors: `docker logs printfarmer-api`

### Rate Limiting

If you're uploading many files quickly, you may hit rate limits.

**Error**: "Rate limit exceeded" (HTTP 429)

**Solutions**:
- Wait 1 minute before retrying
- Adjust rate limits in PrintFarmer settings (admin only)
- Reduce concurrent uploads

## API Reference

### Upload Endpoint

```http
POST /api/files/local?printerId=<guid>
Headers:
  X-Api-Key: <OctoPrint-purpose API key, only needed when required>
  Content-Type: multipart/form-data
Body:
  file: <binary G-code file>
  print: true
```

**Parameters**:
- `print` (optional form field, default: false) - If true, submits the uploaded file to the queue
- `printerId` (optional query parameter) - Specific printer GUID to assign the job to

**Response:** Upload-only requests return HTTP 200 with the saved `file`.
Successful queue submission returns HTTP 202 with `file`, `jobId`,
`status: "Queued"`, and `assignedPrinter`. If queue admission fails, the
uploaded file is retained and no job is created. Automatic matching failures
return HTTP 409 with `status: "UploadedOnly"`,
`reasonCode: "queue_admission_failed"`, and a generic message. An authorization
denial for an explicitly supplied `printerId` remains HTTP 403 with that same
generic body. The rejection response's `file` object is limited to `id` and
`fileName`; internal queue, compatibility, and authorization reasons are not
returned to the client.

Some OrcaSlicer versions may automatically retry an upload error, including a
409, on Windows when a `.local` name resolves to exactly one IPv4 and one IPv6
address. This behavior appears in the
[upstream HTTP error handling](https://github.com/OrcaSlicer/OrcaSlicer/blob/41351efc349bde4d0ed210f5c37d9af3c84b8501/src/slic3r/Utils/Http.cpp)
and [OctoPrint upload implementation](https://github.com/OrcaSlicer/OrcaSlicer/blob/41351efc349bde4d0ed210f5c37d9af3c84b8501/src/slic3r/Utils/OctoPrint.cpp)
at that revision and has not been verified for every deployed version. The
upstream implementation moves the upload body into both attempts, so whether
the second attempt resends the file is unverified; this does not prove a
duplicate upload or exactly-once behavior. PrintFarmer deduplicates stored files
by source bytes, but accepted repeated upload-and-print requests can each create
a separate job. A 409 means no job was created by that request; after fixing the
cause, a repeated request reuses the stored file. If an HTTP 202 response is
lost, check the queue before retrying because the original request may have
created a job.

### Upload-and-print telemetry

The API records `octoprint.upload_print.queue_admissions` with bounded
`outcome` only (`queued`, `rejected`, or `indeterminate`); it contains no
reason, filename, file ID, printer ID, or G-code. An `indeterminate` outcome
means an exception or cancellation happened after the queue-admission call
began, so the client must not assume no job exists and should check the queue
before retrying. HTTP traces include the request route and response status.
Warning-level admission logs retain the internal reason code without file,
printer, or G-code details. Correlation IDs use `X-Correlation-Id`, then
`X-Request-Id`, then the server trace identifier.

System-log writes are asynchronous and best-effort; entries may be dropped if
the bounded write queue is full or the database write fails. Logging is
controlled by the `SystemLog` settings section: database logging is enabled by
default, the default minimum level is `Warning` (allowed values are `Warning`,
`Error`, and `Critical`), and the default retention is 30 days (configurable
from 1 to 365 days). Every 6 hours, retention cleanup deletes expired entries
in independently committed batches of at most 1,000 rows until none remain, so
a large backlog is reduced incrementally; a failed or cancelled run keeps the
batches it already deleted. Administrators with `system_settings:admin` permission can
query `GET /api/system-logs` using `correlationId`, `level`, `from`, `to`, and
`metadata` filters; the query returns at most 500 entries. Prometheus scraping
is available when API telemetry is enabled; OTLP export depends on deployment
configuration. Historical 2xx traces cannot prove that a queue job was created.

**Note**: File management (listing, deleting) should be done through the PrintFarmer web interface, not through the OctoPrint API.

## Security Notes

- **API keys are sensitive**: Treat them like passwords. Don't share or commit them to version control.
- **Use HTTPS in production**: Configure HTTPS for PrintFarmer in production environments to encrypt API keys in transit.
- **Anonymous mode is a trust decision**: Disabling the API-key requirement opens
  upload and queue submission to anyone with network access to these endpoints;
  it does not disable authentication on unrelated PrintFarmer APIs.
- **Rate limiting**: PrintFarmer enforces rate limits to prevent abuse. Default is 60 uploads per minute per API key.
- **Attribution**: Anonymous submissions have no owning user. Enable the key
  requirement when per-user permissions and attribution are needed.

## Advanced Configuration

### Custom Ports

If PrintFarmer is running on a non-standard port, update the hostname/IP in your slicer configuration:
- Instead of `your-server.local`, use `your-server.local:8080`
- Ensure the port number matches your PrintFarmer deployment

### Reverse Proxy Setup

When using a reverse proxy (Nginx, Traefik):
- Forward `/api/version`, `/api/server`, and `/api/files/local` to the main
  PrintFarmer API server, not the slicer-host service
- Ensure WebSocket support is enabled for SignalR
- Set appropriate timeouts for large file uploads
- Update slicer configuration to use the proxy hostname/port

### Multiple Printer Farms

To manage multiple PrintFarmer instances:
1. Generate a separate OctoPrint-purpose key for each farm that requires one
2. Create separate printer connections in your slicer for each farm
3. Give each connection a descriptive name (e.g., "PrintFarmer - Office", "PrintFarmer - Workshop")
4. Select the appropriate connection when uploading

## See Also

- [API Documentation](API.md) - Complete PrintFarmer API reference
- [Queueing and Approval](#queueing-and-approval) - Upload and queue behavior
- [OctoPrint API Specification](https://docs.octoprint.org/en/master/api/) - Original OctoPrint API

## Desktop API-Key Exchange

The PrintFarmer Desktop app authenticates with a **Desktop**-purpose API key (see the note under
[Choose the Authentication Mode](#1-choose-the-authentication-mode)), but never sends that key on every request. Instead it
exchanges the key once for a short-lived JWT, which is what the main API and the standalone
slicer host both accept for model/library requests.

### Exchange Endpoint

```http
POST /api/auth/api-key/exchange
Content-Type: application/json

{
  "apiKey": "your-desktop-api-key-here"
}
```

**Response** (200 OK):

```json
{
  "token": "eyJhbGciOi...",
  "expiresAt": "2026-01-20T12:15:00Z",
  "scopes": ["ModelRead", "CalibrationRead"]
}
```

`scopes` lists the **effective** scopes granted to this token, which may be a subset of the key's
stored scopes if the owner has since lost a permission — see
[Anti-self-escalation](#anti-self-escalation).

**Response** (401 Unauthorized) - returned uniformly for a missing, malformed, unknown, revoked,
expired, wrong-purpose (non-Desktop), under-scoped (no scopes granted), or fully-revoked (no scope
survives the owner-authorization intersection) key, and never reveals which of these applies:

```json
{
  "error": "Invalid API key"
}
```

The endpoint is rate-limited per client IP address (`RateLimiting:Authentication:MaxApiKeyExchangeAttemptsPerMinute`,
default 5/minute) to resist brute-force and enumeration attempts, and every exchange attempt
(success or failure) is recorded in the authentication audit log. The raw API key, its hash, and
the issued JWT are never written to logs or audit records.

### 401 vs 403, and recovering from either

The distinction is load-bearing for a desktop client:

| Condition | Status | What the client should do |
|---|---|---|
| Exchange token expired (≤15 min lifetime) | `401` | Exchange the API key again. |
| All the owner's tokens force-revoked (`ALL_TOKENS_` marker) | `401` | Exchange again; the key itself is unaffected. |
| Token valid but the key lacks the required scope/permission | `403` | Stop retrying — the key was never granted that authority. |

The standalone slicer host also checks the `ALL_TOKENS_` revocation marker
([#1469](https://github.com/OlyForge3D/PrintFarmer/issues/1469)), so in a split deployment a
force-revoked token is rejected on slicer-host routes as well, subject to a short-lived
(5-second TTL) in-memory cache of the revocation check to avoid a database round trip on every
streamed request.

Re-exchange succeeds only while both the key and its owner remain valid: a deactivated key, an
expired key, a deactivated owner, or an owner who has lost every mapped permission all return the
uniform `401 Invalid API key` from the exchange endpoint itself.

"Client IP" is `HttpContext.Connection.RemoteIpAddress`. When PrintFarmer runs behind a reverse
proxy (nginx, Traefik, IIS, etc.) you must enable and configure `ForwardedHeaders` so the framework
rewrites the connection address from `X-Forwarded-For` — otherwise the rate-limit key will be the
proxy address (or `unknown`) and every request will collide in the same bucket. `X-Forwarded-For`
sent directly by an untrusted caller is ignored (see [`docs/DEPLOYMENT.md`](DEPLOYMENT.md) for the
`ForwardedHeaders` configuration surface).

### Token Claims and Lifetime

The issued token is a normal JWT signed with the same `Jwt:Key`/`Jwt:Issuer`/`Jwt:Audience`
configuration as login tokens, so it validates identically wherever those settings match, but it
carries a deliberately minimal claim set: the owning user's identity, a `token_use=desktop_exchange`
marker, the API key's ID, one `scope` claim per **effective** scope, and one `permission` claim per
permission-backed effective scope (see [Scopes and permissions](#scopes-and-permissions)).

**A Desktop-exchange token never carries a role claim** — not even when its owner is a
`farm_admin`. There is therefore no admin bypass on an exchanged token: an admin-owned key is
limited to exactly the scopes it was created with.

Its lifetime is configurable via `Jwt:DesktopExchangeLifetimeMinutes` (default 15 minutes) and is
**clamped to a hard ceiling of 15 minutes** — a larger configured value is reduced and the clamp is
logged. The lifetime is independent of, and much shorter than, the API key's own 90-day expiry.

### Scopes and permissions

A Desktop key carries explicitly selected scopes. They fall into four groups:

| Group | Scopes | How they authorize |
|---|---|---|
| Model/library | `ModelRead`, `ModelWrite`, `LibrarySync` | Scope policies only. **Never** become permission claims. |
| Calibration | `CalibrationRead`, `CalibrationCreate`, `CalibrationUpdate`, `CalibrationDelete`, `CalibrationGenerate`, `CalibrationPublish` | Each maps to exactly one `calibration:*` permission claim. |
| Slicing | `SlicingSubmit`, `SlicingReadArtifact` | `slicing:submit`, `slicing:read-artifact`. |
| Print queue | `QueueRead`, `QueueWrite`, `QueueStart`, `QueueCancel`, `QueueAcknowledgeBedClear` | The matching `queue:*` permission claim. |

`queue:reconcile`, `slicing:promote`, `dispatch-settings:manage`, and `obico:manage` are
deliberately **not** reachable from any Desktop scope.

> **What `SlicingSubmit` actually reaches.** `slicing:submit` is a broad, pre-existing permission:
> the slicer host's `ProfilesController` is gated by it at the class level, so a key holding this
> scope can **read and enumerate the slicer profile catalog** (list, hierarchy, schemas, per-machine
> process/filament queries), and it also authorizes **uploading the G-code artifact for a slice job
> the caller owns** (`POST /api/artifacts/{jobId}`, additionally constrained by per-job ownership).
> That reach is required for submission and is not narrowed here.
> Profile-state **mutation** (`POST /api/slicer/profiles/upload`, `POST .../clone`,
> `PUT .../custom/{id}`) additionally requires an interactive session, so a Desktop key can never
> modify profile state — see
> [Credential management requires an interactive session](#credential-management-requires-an-interactive-session).
> Every other mutating route on that controller was already `farm_admin`-only.

The mapping lives in one place — `DesktopScopePermissionMap` — which both key creation and token
exchange consume, so the two can never drift.

**Selecting scopes.** Prefer the canonical `scopeNames` array on
`POST /api/users/{userId}/apikeys`:

```json
{
  "name": "Desktop calibration client",
  "purpose": "Desktop",
  "scopeNames": ["ModelRead", "CalibrationRead", "SlicingSubmit"]
}
```

The legacy `scopes` flags field still works for existing clients, but supplying both is rejected.
Composite aliases (`"All"`) are not accepted in `scopeNames`. Responses include both `scopes`
(legacy) and `scopeNames` (canonical); **prefer `scopeNames`** — the flags field renders the exact
value `7` as the single name `"All"`, which reads like "every privilege" but actually means only
the three model/library scopes.

**Dependencies.** Some scopes are useless alone and are rejected at creation with a `400`:
`CalibrationGenerate` also requires `CalibrationRead` and `SlicingSubmit`; the other calibration
scopes require `CalibrationRead`; the queue mutation scopes require `QueueRead`; and
`QueueAcknowledgeBedClear` additionally requires `QueueStart`, because the bed-clear routes check
both. `SlicingReadArtifact` is deliberately **not** a generation prerequisite — generation submits a
slice job and polls calibration orchestration, and promotion is server-side, so a generating client
never downloads artifact bytes. Select that scope only for a client that genuinely does.

### Anti-self-escalation

A key can never grant more authority than its owner has.

- **At creation**, every permission-backed scope is checked against the **target owner's** live
  database roles and grants — never against the caller's JWT claims. A `farm_admin` caller cannot
  mint a calibration key for an unprivileged user. Unauthorized scopes are rejected with a `400`
  naming the missing permissions.
- **At exchange**, the owner's authorization is re-resolved and intersected with the key's stored
  flags to produce a single **effective mask**. The `scope` claims, the `permission` claims, and
  the `scopes` array in the response all derive from that one mask, so a scope can never appear
  without its permission.
- **Revocation downgrades rather than breaks.** If the owner has lost a permission, only the
  affected scopes are dropped; unrelated model/library scopes are retained, so a revoked
  calibration role does not break desktop model sync. The exchange fails only when nothing
  survives. The requested, effective, and dropped scope names and the granted permissions are
  recorded in the audit log (never the key, its hash, or the token). Revocation therefore takes
  effect on the next exchange, bounded by the ≤15-minute token lifetime.

> **Who can own a calibration-scoped key.** The owner-authority intersection above is mandatory and
> unconditional. Which users satisfy it depends on how roles are provisioned:
>
> - **`farm_admin` members** always do.
> - **A custom role** carrying the exact mapped permission (e.g. `calibration:read`) also
>   satisfies it, as does a same-resource **`{resource}:admin`** grant — `calibration:admin`
>   implies every `calibration:*` action, exactly as it does at the enforcement points. The
>   implication never crosses resources: `calibration:admin` grants no queue or slicing scope.
>   Roles and their permission grants are managed through the role and role-permission APIs.
> - **An explicit deny wins.** If any of the owner's active roles denies a `resource:action` pair,
>   the corresponding scope is refused at creation and dropped at exchange, even when another role
>   grants it and even when the owner holds `{resource}:admin`. See
>   [`docs/ROLE_PERMISSION_PRECEDENCE.md`](ROLE_PERMISSION_PRECEDENCE.md). The `farm_admin` role
>   bypass is deliberately not subject to this.
> - **A stock `farm_user`** holds the calibration, slicing, and queue permissions these
>   scopes map to, seeded by `DatabaseInitializer` as of
>   [#1473](https://github.com/OlyForge3D/PrintFarmer/pull/1473), so an ordinary user can
>   own a working Desktop calibration key. A user whose role lacks a permission — or who is
>   explicitly denied it — still gets `400` at creation and has that scope dropped at
>   exchange. `queue:reconcile` and `dispatch-settings:manage` are not seeded to `farm_user`
>   and no scope maps to them, so a Desktop key can never reach those routes; an
>   administrator may still grant them to a custom role for use through a normal session.
>
> An admin-owned exchanged token still carries no role claim and only the scopes explicitly
> selected on that key.
>
> **Revocation latency differs by token type.** An exchanged Desktop token is capped at 15 minutes,
> so a permission change takes effect on the next exchange. An ordinary login JWT carries its
> permission claims for up to 7 days, but it is not left stale: changing a role's permission grants
> ([#1471](https://github.com/OlyForge3D/PrintFarmer/pull/1471)) or a user's role assignments
> ([#1475](https://github.com/OlyForge3D/PrintFarmer/pull/1475)) revokes the affected users' live
> tokens through the shared `ALL_TOKENS_` path. **That revocation is enforced by both the main API
> and the standalone slicer host** ([#1469](https://github.com/OlyForge3D/PrintFarmer/issues/1469)),
> so in a split deployment a revoked token is rejected on slicer-host routes as well, subject to a
> short-lived (5-second TTL) in-memory cache of the revocation check on the slicer host. Capping the
> exchange token at 15 minutes still bounds worst-case staleness for Desktop clients; a login JWT
> reaching those routes is bounded only by its own expiry. Nothing in this feature extends the
> exchange token's lifetime.

### Credential management requires an interactive session

Credential-management endpoints reject Desktop-exchange tokens with a `403`. An exchange token is
a short-lived bearer credential held on an end-user machine and carries the owner's identity, so
plain `[Authorize]` would let a stolen token bootstrap a **durable** credential — the same
laundering pattern in two places:

| Endpoint | Why it is covered |
|---|---|
| `/api/users/{userId}/apikeys` (all verbs) and `/api/apikeys/settings` | Minting a replacement API key valid for up to a year, with scopes of the attacker's choosing. |
| `POST /api/auth/passkey/register/begin` and `.../complete` | Registering an attacker-controlled passkey, then using it to obtain a full interactive login. |
| `GET`/`PATCH`/`DELETE /api/auth/passkey/credentials[/{id}]` | Enumerating, renaming, or deleting the owner's existing passkeys. |
| `POST /api/slicer/profiles/upload`, `POST /api/slicer/profiles/clone`, `PUT /api/slicer/profiles/custom/{id}` | `ProfilesController` is class-gated by the broad `slicing:submit` permission, which a calibration-generation key legitimately holds. Mutating profile state is not part of that intent. |

These are the complete set of non-`farm_admin` mutating routes on `ProfilesController`; every other
mutating route there was already `farm_admin`-only. The policy is registered in **both** hosts (the
main API in `AuthenticationStartup`, and the standalone slicer host in `Farm.Slicer.Host/Program.cs`)
so the deny holds in monolithic and microservices deployments alike.

Normal login sessions — including the admin UI — are unaffected: the rule denies only principals
carrying `token_use=desktop_exchange`, and every other principal passes through untouched. The
handler calls `Fail()` rather than merely declining to succeed, so the Development-only
`Security:DevModeBypassAuth` GET bypass cannot re-open these endpoints. The passkey **login**
ceremony (`passkey/login/begin` and `.../complete`) stays anonymous, since the signed assertion is
itself the credential being verified. Password change is not affected because it already requires
the current password.

### Authorization Policies

`ModelRead`, `ModelWrite`, and `LibrarySync` authorization policies gate the corresponding
model/library endpoints on both the main API (`GcodeLibraryController`) and the slicer host
(`Model3DFilesController`). A normal login/session token is unaffected by these policies (they
only constrain principals carrying the `token_use=desktop_exchange` claim), and legacy/unscoped
**OctoPrint**-purpose keys can never obtain a Desktop-exchange token, since the exchange endpoint
rejects any key whose `Purpose` is not `Desktop`.

Calibration, slicing, and queue endpoints are gated by ordinary `permission` claims on both hosts
(`RequirePermissionAttribute` on the main API, `ClaimsPermissionValidator` on the slicer host), so
an exchanged token reaches them through exactly the same check as a login session.

### Database Migrations

The `ApiKeys` table's `Purpose` and `Scopes` columns are provisioned by the initial EF Core
migration for both the PostgreSQL and SQL Server providers (`src/migrations/Farm.Migrations.PostgreSQL`
and `src/migrations/Farm.Migrations.SqlServer`). Both columns default to `0`
(`ApiKeyPurpose.OctoPrint` / `ApiKeyScope.None`), so every pre-existing key upgrades in place as an
unscoped, OctoPrint-purpose key — it keeps working for slicer uploads exactly as before and is
never implicitly granted Desktop access.

**Adding calibration/slicing/queue scopes requires no migration.** `Scopes` is already an `int`
column and the new values are additional bits within it. Every key stored as `1`, `2`, `4`, or the
frozen aggregate `7` continues to mean exactly what it meant when issued and yields **zero**
calibration, slicing, or queue permissions.

**Scopes are immutable.** There is no endpoint to change an existing key's scopes, and rotation
preserves them exactly. To use the new scopes you must **issue a new key**. The exchange request
body is unchanged (`{ "apiKey": "..." }`), so no desktop client change is required to exchange one.

### Slicer Host Configuration

To accept Desktop-exchanged tokens, the standalone slicer host needs the same JWT signing
configuration as the main API - see `Jwt__Key`, `Jwt__Issuer`, and `Jwt__Audience` in
`scripts/docker/compose-templates/docker-compose.slicer-host.yml`. **`Jwt__Key` is required.**
`Farm.Slicer.Host/Program.cs` reads `Jwt:Key` and throws at startup when it is absent, then
registers JWT bearer authentication unconditionally. There is no length-based fallback and no
auto-admin standalone principal - earlier revisions of this guide described one, but no such code
path exists. The compose template enforces this with Docker Compose's required-variable
interpolation (`${Jwt__Key:?...}`), so rendering the compose file with `Jwt__Key` unset fails fast
with a clear error instead of silently starting the container without a signing key; set it
explicitly to the same value as the `api` service.

**Security note:** never set `Jwt__Key` in either service to the well-known placeholder value that
appears anywhere in this repository's committed example configuration - a shared or known signing
key lets anyone mint their own valid tokens. Always generate a real random secret (e.g.
`openssl rand -base64 48`) and set the identical value for both the `api` and `slicer-host`
services via environment variables or a secrets manager, never by committing it to source
control.

### Calibration Profile Resolution (split deployments)

The slicer host owns the calibration profile store, so in split/microservices deployments the main
API resolves the explicitly selected machine/process/filament profiles over an authenticated
internal hop:

- **Endpoint:** `POST /api/slicer/calibration/resolved-profiles` on the slicer host. The body is
  exactly `machineProfileId`, `processProfileId` and `filamentProfileId`; any additional member
  (including `userId` or `bypassOwnership`) is rejected with `400 invalid_profile_resolution_request`.
- **Authorization:** `[Authorize]` plus `calibration:read`. The ownership scope — and the audited
  farm-admin bypass — is derived from the slicer host's own validated JWT, never from the request.
- **Availability probe:** `GET /healthz/calibration-resolver`, anonymous and data-free. It reports
  `Healthy` only when a resolver is registered and its store answers.
- **API side:** set `SlicerHost__BaseUrl` (compose default `http://slicer-host:5246`) on the `api`
  service and use the *same* `Jwt__Key`/`Jwt__Issuer`/`Jwt__Audience` as the slicer host. The API
  forwards the caller's own bearer token; it mints no service credential and logs neither the token
  nor the internal address.

A Desktop API-key exchange token satisfies `calibration:read` here **only** when its key was
explicitly provisioned with the `CalibrationRead` scope *and* the key's owner still holds
`calibration:read` at exchange time — the exchange then emits the mapped `permission` claim
alongside the `scope` claim. A key without that scope, and every legacy or model/library-only key
(including any stored as the frozen aggregate `All`/`7`), carries **no** permission claims and
cannot reach this endpoint; such clients must use a normal login/session token. As of
[#1473](https://github.com/OlyForge3D/PrintFarmer/pull/1473) a stock `farm_user` is seeded
with `calibration:read`, so the owner need not be a `farm_admin` member — see
[Scopes and permissions](#scopes-and-permissions). The slicer host enforces that permission
identically for normal login/session tokens and Desktop exchange tokens. See
`docs/MICROSERVICES_DEPLOYMENT_GUIDE.md` for the full rollout and verification steps.

## Support

For issues or questions:
- Check PrintFarmer logs: `docker logs printfarmer-api`
- Open an issue on GitHub
- Check existing documentation in the `docs/` folder
