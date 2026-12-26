using System.Text.Json;
using System.Text.Json.Serialization;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

// Wire models for the Prusa Connect Local HTTP API (snake_case JSON). Every property is
// optional and unknown keys are ignored so newer server versions remain readable.

/// <summary>A page of devices.</summary>
internal sealed class PclDeviceList
{
    public List<PclDevice>? Items { get; set; }

    public int? Total { get; set; }

    public int? Limit { get; set; }

    public int? Offset { get; set; }
}

/// <summary>A device managed by the Prusa Connect Local server.</summary>
internal sealed class PclDevice
{
    public string? Kind { get; set; }

    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Vendor { get; set; }

    public string? Model { get; set; }

    public string? Firmware { get; set; }

    public string? Serial { get; set; }

    public bool? Connected { get; set; }

    public List<string>? Capabilities { get; set; }

    /// <summary>Verbs this caller may send; a capability missing here is refused for this credential. Null on servers that omit it.</summary>
    public List<string>? Verbs { get; set; }

    /// <summary>Changes whenever the printer reconnects to the server.</summary>
    public ulong? CapabilityEpoch { get; set; }

    /// <summary>Flat pointer-keyed state map (for example <c>/temperature/bed</c>).</summary>
    public Dictionary<string, JsonElement>? State { get; set; }
}

/// <summary>
/// The resolved capability descriptor the server validates every command against
/// (<c>GET /api/v1/devices/{id}/capabilities</c>).
/// </summary>
internal sealed class PclDeviceCapabilities
{
    public string? DeviceId { get; set; }

    /// <summary>The epoch the descriptor was read under; it describes only that session.</summary>
    public ulong? CapabilityEpoch { get; set; }

    public bool? ProfileMatched { get; set; }

    public List<PclDeviceCapability>? Capabilities { get; set; }
}

/// <summary>One verb or feature and the arguments it accepts.</summary>
internal sealed class PclDeviceCapability
{
    public string? Key { get; set; }

    public List<PclDeviceArgument>? Arguments { get; set; }
}

/// <summary>One verb argument as the server checks it.</summary>
internal sealed class PclDeviceArgument
{
    public string? Name { get; set; }

    /// <summary>The argument's capability key: the verb, a hash sign and the name.</summary>
    public string? Key { get; set; }

    public string? Type { get; set; }

    public double? Minimum { get; set; }

    public double? Maximum { get; set; }

    public string? Unit { get; set; }
}

/// <summary>Current and last job for a device.</summary>
internal sealed class PclDeviceJobs
{
    public PclJob? Current { get; set; }

    public PclJob? Last { get; set; }
}

/// <summary>A print job.</summary>
internal sealed class PclJob
{
    public string? Id { get; set; }

    public JsonElement? DeviceJobId { get; set; }

    public string? DeviceId { get; set; }

    public string? Path { get; set; }

    public string? DisplayName { get; set; }

    public string? State { get; set; }

    public double? Progress { get; set; }

    public long? TimeRemainingMs { get; set; }

    public DateTimeOffset? Started { get; set; }

    public DateTimeOffset? Ended { get; set; }

    public string? Outcome { get; set; }
}

/// <summary>A page of job history.</summary>
internal sealed class PclJobHistoryPage
{
    public List<PclJob>? Items { get; set; }

    public string? Cursor { get; set; }
}

/// <summary>Storage list for a device.</summary>
internal sealed class PclStorageList
{
    public List<PclStorage>? Items { get; set; }

    /// <summary>False when the items predate the server's current printer connection.</summary>
    public bool? Reported { get; set; }
}

/// <summary>A storage mount on a device.</summary>
internal sealed class PclStorage
{
    public string? Mountpoint { get; set; }

    public string? Name { get; set; }

    public string? Type { get; set; }

    public bool? ReadOnly { get; set; }

    /// <summary>Bytes left; null when the printer reported no figure.</summary>
    public long? FreeSpace { get; set; }
}

/// <summary>A directory listing.</summary>
internal sealed class PclFileList
{
    public List<PclFileEntry>? Items { get; set; }

    public bool? Stale { get; set; }
}

/// <summary>A file or folder entry.</summary>
internal sealed class PclFileEntry
{
    public string? Path { get; set; }

    public string? Name { get; set; }

    public string? DisplayName { get; set; }

    public bool? Folder { get; set; }

    public long? Size { get; set; }

    public DateTimeOffset? Modified { get; set; }
}

/// <summary>The cameras the server exposes to the caller.</summary>
internal sealed class PclCameraList
{
    public List<PclCamera>? Items { get; set; }
}

/// <summary>A camera associated with a device.</summary>
internal sealed class PclCamera
{
    public string? DeviceId { get; set; }

    public string? Name { get; set; }

    public string? Type { get; set; }

    public List<string>? Formats { get; set; }

    public bool? Snapshot { get; set; }

    public bool? Stream { get; set; }

    public bool? Watch { get; set; }

    public bool? Serving { get; set; }

    public long? MinIntervalMs { get; set; }
}

/// <summary>An RFC 9457 problem document.</summary>
internal sealed class PclProblem
{
    public string? Title { get; set; }

    public string? Detail { get; set; }

    public int? Status { get; set; }

    /// <summary>The registered error code (for example <c>core.printer/NOT_CONNECTED</c>).</summary>
    public string? Code { get; set; }
}

/// <summary>A lifecycle command request (<c>POST /api/v1/devices/{id}/commands</c>).</summary>
internal sealed class PclPrinterCommand
{
    public string? Verb { get; set; }

    /// <summary>Idempotency key; deduplicates only while a command under it is still running.</summary>
    public string? Key { get; set; }

    /// <summary>Argument values as text; omitted for verbs that take none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Args { get; set; }
}

/// <summary>The answer to a file upload (<c>PUT /api/v1/devices/{id}/files/content</c>).</summary>
internal sealed class PclSendFileResult
{
    /// <summary>Where the file landed on the printer, storage-prefixed.</summary>
    public string? Path { get; set; }

    public PclTransfer? Transfer { get; set; }
}

/// <summary>The server's own storages (<c>GET /api/v1/storages</c>).</summary>
internal sealed class PclServerStorageList
{
    public List<PclServerStorage>? Items { get; set; }
}

/// <summary>A storage resource declared on the Prusa Connect Local server.</summary>
internal sealed class PclServerStorage
{
    public string? Name { get; set; }

    /// <summary>Whether the storage accepts uploads.</summary>
    public bool? Write { get; set; }

    /// <summary>Extensions the storage type accepts; empty when it states no restriction.</summary>
    public List<string>? AllowedExtensions { get; set; }
}

/// <summary>The answer to a server storage upload (<c>PUT /api/v1/storages/{storage}/content</c>).</summary>
internal sealed class PclSavedObject
{
    public long? Bytes { get; set; }

    /// <summary>Where the file was written, relative to the storage root.</summary>
    public string? Path { get; set; }

    public string? Sha256 { get; set; }
}

/// <summary>The status and parsed body of a server storage upload.</summary>
/// <param name="StatusCode">The HTTP status returned by the server.</param>
/// <param name="Result">The saved object for HTTP 200; null when absent or malformed.</param>
/// <param name="Problem">The problem document for an error status, when supplied.</param>
internal sealed record PclStorageUploadResponse(System.Net.HttpStatusCode StatusCode, PclSavedObject? Result, PclProblem? Problem);

/// <summary>A request to send a server-held file to a printer (<c>POST /api/v1/devices/{id}/files</c>).</summary>
internal sealed class PclDeviceUpload
{
    /// <summary>Where the file lands on the printer, storage-prefixed.</summary>
    public string? Path { get; set; }

    /// <summary>The file's path inside <see cref="Storage"/>.</summary>
    public string? Source { get; set; }

    /// <summary>The server storage holding the file.</summary>
    public string? Storage { get; set; }

    /// <summary>Replace a file the printer already holds at <see cref="Path"/>.</summary>
    public bool Replace { get; set; }
}

/// <summary>A file transfer to a printer, as it ended.</summary>
internal sealed class PclTransfer
{
    public string? TransferId { get; set; }

    /// <summary>One of queued, sending, done, failed, cancelled or interrupted.</summary>
    public string? State { get; set; }

    public long? BytesTotal { get; set; }

    public long? BytesSent { get; set; }

    public string? Reason { get; set; }

    /// <summary>What the server could not establish about a finished transfer; never a failure.</summary>
    public string? Warning { get; set; }
}

/// <summary>The printer's answer to a command.</summary>
internal sealed class PclPrinterResult
{
    public bool? Ok { get; set; }

    public string? CommandId { get; set; }

    public bool? Duplicate { get; set; }

    public bool? Pending { get; set; }

    public string? FaultCode { get; set; }

    public string? MachineReason { get; set; }
}

/// <summary>A durable command record (<c>GET /api/v1/commands/{command_id}</c>).</summary>
internal sealed class PclHistoryCommand
{
    public string? CommandId { get; set; }

    public string? Verb { get; set; }

    public bool? Ok { get; set; }

    /// <summary>Settled status; an open set, absent while the command is still running.</summary>
    public string? Status { get; set; }

    public bool? OutcomeUnknown { get; set; }

    public DateTimeOffset? SettledAt { get; set; }

    public string? FaultCode { get; set; }

    public string? MachineReason { get; set; }
}

/// <summary>A CloudEvent envelope delivered over the event stream.</summary>
internal sealed class PclCloudEvent
{
    public string? Type { get; set; }

    public string? Subject { get; set; }

    public JsonElement? Time { get; set; }

    public JsonElement? Data { get; set; }
}

/// <summary>A telemetry sample payload: a single state-map path and its new value.</summary>
internal sealed class PclTelemetrySample
{
    public string? Path { get; set; }

    public JsonElement? Value { get; set; }
}

/// <summary>Shared JSON options for the Prusa Connect Local wire format.</summary>
internal static class PclJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };
}
