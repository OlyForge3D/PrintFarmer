# Camera Streams

## Stream and snapshot URLs

| Field | Accepted schemes |
|---|---|
| Stream URL | `http`, `https`, `rtsp` |
| Snapshot URL | `http`, `https` |

Browsers cannot play RTSP. An RTSP stream is therefore carried by the optional
[go2rtc](https://github.com/AlexxIT/go2rtc) relay, and the camera preview shows the
frames the relay serves (a refreshed JPEG, not continuous video).

## Prusa Buddy camera

Setting a printer's **Buddy camera IP** creates (or updates) a camera whose stream URL is
`rtsp://<host>:554/live`. The path is exactly `/live`: the firmware does not answer `/live/`.
IPv6 hosts are bracketed. Saving the printer again rewrites a stale `/live/` URL.
Repairing the path or retrying the same host keeps a disabled camera
out of previews and snapshot capture. Assigning a different host
re-enables the camera, even if the camera editor already moved its
stream to that host.

Each printer save that includes the Buddy host registers the stream again,
even if the host hasn't changed. A disabled or unreachable relay doesn't
block the save. When the stream changes, a failed registration clears the
old relay snapshot so the preview cannot show the previous host. An
independent snapshot URL is preserved. Once go2rtc is available, the API
can retry by resubmitting the same `buddyCameraIp`. In the web editor,
**Save Changes** requires an edit. Saving another printer change with the
Buddy host unchanged also retries registration. If the printer revision
or camera link changed during the edit, reload the printer before retrying.
Clearing the Buddy host deletes its camera. After deletion commits, the
server gives go2rtc up to ten seconds to remove the stream, even if the
client disconnects.

## RTSP relay (go2rtc)

Enable the sidecar with `--include-go2rtc` (or `DEPLOY_GO2RTC=yes`), which also sets
`PFARM__Go2Rtc__Enabled=true` and `PFARM__Go2Rtc__BaseUrl=http://go2rtc:1984`.

When a camera is saved with an RTSP stream URL, PrintFarmer registers it with go2rtc under the
camera id and, if no snapshot URL was given, uses the relay's snapshot URL for the preview.

- With the relay disabled, a **new or changed** RTSP stream URL on the camera editor or camera API is
  rejected with an error on the Stream URL field. An existing RTSP camera stays editable.
- If the relay cannot register a new or changed stream (unreachable, or the address is not allowed
  for probing: loopback, link-local and `0.0.0.0/8`), the save is rejected the same way. The probe check
  is best effort: it does not resolve DNS names.
- A generated frame URL depends on its RTSP stream. To clear the stream,
  keep or supply an independent snapshot URL, or replace the stream.
  Otherwise the edit is rejected before the relay changes, with error code
  `camera_source_required` on both the Stream URL and Snapshot URL fields.
- The camera editor sends only changed fields. In `PUT /api/cameras/{id}`,
  omit unchanged scalar fields or send `null`. An explicit value such as
  `isEnabled: true` applies even if someone disabled the camera while your
  edit was waiting.
- When editing links, send the ordered visible `originalPrinterIds` from
  when the form opened (`[]` for a standalone camera) alongside the desired
  `printerIds`. For example, if you saw `[A,B]`, someone else removed B and
  added C, and you submit `[A,B,D]`, the result is `[A,C,D]`. The opening
  list does not grant access. Clients that omit it still use the server's
  first read during the PUT and cannot protect edits made before that read.
- The API serializes edits to the same camera within one server process.
  Each edit rechecks camera and destination access before writing. If you
  lose access to the camera or a requested printer while waiting, the edit
  returns 404. Omitting a now-hidden printer won't unlink it. Adding a
  printer or making the camera primary preserves concurrent insertions
  and the representative printer unless you explicitly change the order.
  A concurrent insertion you don't list stays after the link it followed,
  even a hidden one, when you reorder other links or add printers after that
  link. Other printers can still come between them: a printer you can't see
  keeps its place, with the printers linked after it, and the printer that
  leads the ones you can see, whether you chose or added it, goes right
  after a printer you can't see that leads.
  Hidden printers keep their place among surviving links and their sort
  rank, including negative or nonconsecutive ranks. Prepending a new printer
  doesn't consume an existing printer's position. Adding or removing a
  printer preserves the other links' ranks whenever the order allows it,
  so an unrelated edit doesn't switch a printer's fallback camera.
  Reselecting the same representative without changing the final order
  keeps all ranks. If a move or a tight gap requires a change, the API
  changes as few visible ranks as possible. If the requested order cannot
  fit around hidden links, the API rejects it before saving with HTTP 400 and code
  `camera_printer_order_conflict` rather than silently reordering the links.
  Change the linked printers or ask a farm admin for help.
  Echoing the old `printerId` won't restore a removed link.
  An edit that would leave the camera linked only to printers you can't
  view is rejected before anything is saved, with error code
  `camera_printer_access_required` and its validation error keyed
  `PrinterIds`. The camera editor then asks you to keep a printer you can
  access linked. Unlinking every printer is still allowed when no hidden
  printer remains. Whether you can view the result is decided when the edit
  is applied. A printer hidden from you when the server first checked the
  edit is still kept, with its place, rank and flags, but if you can view it
  by the time the edit is applied, the camera may stay linked only to it.
  An update may include `representativePrinterId` alongside `printerIds` to
  explicitly select the representative printer; it must be in that submitted
  link set, or the edit is rejected with a validation error keyed
  `RepresentativePrinterId`. Unchecking and rechecking a non-primary
  printer alone keeps the original order and leaves **Save Camera**
  disabled. Switching **Primary Printer** and then choosing
  the original printer again counts as an explicit selection and enables
  **Save Camera**. Unchecking the printer chosen as **Primary Printer**,
  including the original printer chosen again, clears that choice and any
  earlier one: the printers you kept return to their opening order, followed
  by printers you checked while editing in the order you checked them.
  If nothing changed concurrently, unchecking the original **Primary
  Printer** and checking it again while another printer stays checked makes
  the next printer primary, as the field then shows, and keeps the others in
  opening order: a camera that opened linked to A, B and C, with A as
  **Primary Printer**, saves B, A, C.
  Selecting a printer removed while you edited has no effect.
  Omit `representativePrinterId` to preserve the representative implied by
  the submitted order and concurrent changes. Choosing a representative, or
  moving one printer first, moves only that printer: the other links,
  including printers you can't see, keep their current order unless you also
  change their order relative to each other. A printer you can't see that
  leads stays first. For example, if you saw `[A,B,C]`, someone else
  reordered it to `[C,A,B]`, and you choose B, the result is `[B,C,A]`. The
  camera editor sends the other links in their opening order and adds new
  printers in the order you checked them. A printer you add doesn't take the lead from a
  printer someone else linked while you edited, even if you also submit that
  printer. A printer you add can lead only if you choose it as the
  representative, or if you list it before every printer you kept and every
  concurrently linked printer you also submit, and you either keep a printer
  you saw or remove the printer that leads when you save. A printer you add
  stays after every printer you listed before it, including printers someone
  else linked or reordered while you edited, so printers you add keep the
  order you checked them in. This is separate from
  `isPrimary`, which controls whether the camera becomes primary on linked
  printers.
  If saving fails after a registration attempt, even when the relay's
  response was lost, PrintFarmer tries to restore the previous source
  before the next edit and logs unconfirmed rollbacks.
- Replacing an RTSP stream with an HTTP(S) one removes it from the relay and clears the snapshot URL
  the relay had supplied. If go2rtc cannot confirm a removal (including when the camera is deleted),
  PrintFarmer logs a warning and carries on; the source may then stay registered until go2rtc restarts.
  Cleanup is attempted even when the relay is disabled, if its address is still configured.
- Registrations live in go2rtc's memory only. After go2rtc restarts,
  the next camera save registers its stream again. For a Buddy camera,
  see the [same-host retry options](#prusa-buddy-camera).
- The relay's preview refresh is a snapshot refresh; it is not a continuous video stream.

## Security and deployment assumptions

PrintFarmer is meant to run on a trusted internal network. Do not read that as "the relay is private":

- The camera's RTSP URL, including any `user:password@`, is sent to go2rtc and is held in its
  memory. go2rtc's API has no authentication in the shipped compose file and lists every
  registered source, so anyone who can reach it can read those credentials.
- The shipped compose file therefore publishes go2rtc's ports on `127.0.0.1` only.
  PrintFarmer reaches it over the compose network. Set `GO2RTC_BIND_ADDRESS=0.0.0.0` only on a
  network where every reachable client may see the credentials.
- PrintFarmer never logs or returns these credentials: the stream URL is redacted from its logs, the
  `go2rtc` HTTP client's request logging is removed, and the `src` query of the registration request is
  stripped from traces. go2rtc itself may log the source URL when a camera connection fails.
- go2rtc connects to the camera directly. PrintFarmer's egress guard applies to the snapshot it
  proxies to browsers, not to the relay-to-camera connection; any user allowed to manage cameras can
  point the relay at any address that passes the probe check above, including private LAN hosts.
- go2rtc treats an RTSP source whose path equals an existing stream name as an alias of that stream.
  A user allowed to manage cameras who knows another camera's id could register a source such as
  `rtsp://host/<camera id>` and read or replace that camera's relay stream. Camera ids are random GUIDs,
  but the camera API returns them to anyone who can list cameras.
