using System.Globalization;
using System.Text.Json;
using Farm.Infrastructure.Services.Printers;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>
/// Maps the Prusa Connect Local device state map and job into PrintFarmer status records.
/// </summary>
/// <remarks>
/// Device state values mirror Prusa firmware states. Only the known set is passed through;
/// anything else becomes a <c>null</c> state so it is never mistaken for idle/ready. A device the
/// server reports as disconnected is offline regardless of its last cached state map.
/// Network keys (<c>/network/*</c>) are deliberately never read.
/// </remarks>
internal static class PrusaConnectLocalStateMapper
{
    /// <summary>State-map key holding the printer state.</summary>
    public const string StatePath = "/state";

    private static readonly string[] PrintFileExtensions = [".gcode", ".bgcode", ".gco", ".g"];

    private static readonly HashSet<string> KnownStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "IDLE",
        "READY",
        "BUSY",
        "PRINTING",
        "PAUSED",
        "FINISHED",
        "STOPPED",
        "ERROR",
        "ATTENTION",
    };

    private static readonly HashSet<string> ActiveJobStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINTING",
        "PAUSED",
    };

    /// <summary>
    /// Returns the lowercase canonical form of a known device state, or <c>null</c> when the
    /// value is missing or unrecognised.
    /// </summary>
    /// <param name="raw">Raw state value.</param>
    /// <returns>The mapped state or <c>null</c>.</returns>
    public static string? MapState(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();
        return KnownStates.Contains(trimmed) ? trimmed.ToLowerInvariant() : null;
    }

    /// <summary>Whether the raw job state represents a running or paused job.</summary>
    /// <param name="state">Raw job or device state.</param>
    /// <returns><c>true</c> for printing/paused.</returns>
    public static bool IsActiveJobState(string? state) =>
        !string.IsNullOrWhiteSpace(state) && ActiveJobStates.Contains(state.Trim());

    /// <summary>
    /// Builds a composite status from a device snapshot and its current job.
    /// </summary>
    /// <param name="connected">The server's connected flag for the device.</param>
    /// <param name="state">The flat device state map.</param>
    /// <param name="currentJob">The current job, when one is active.</param>
    /// <param name="thumbnailUrl">Absolute thumbnail URL for the current job, when known.</param>
    /// <returns>The composite status.</returns>
    public static PrinterCompositeStatus MapComposite(
        bool? connected,
        IReadOnlyDictionary<string, JsonElement>? state,
        PclJob? currentJob,
        string? thumbnailUrl)
    {
        if (connected != true || state is null)
        {
            return Offline();
        }

        string? rawState = GetString(state, StatePath);
        string? mapped = MapState(rawState);

        Dictionary<int, ExtruderTemperature> extruders = [];
        int toolCount = PrusaConnectLocalSensors.ToolCount(state);
        for (int i = 0; i < toolCount; i++)
        {
            double? current = GetDouble(state, PrusaConnectLocalSensors.NozzlePath(i));
            if (current is null)
            {
                continue;
            }

            double target = GetDouble(state, $"/tools/{i}/nozzle_target_temp") ?? 0;
            extruders[i] = new ExtruderTemperature(current.Value, target);
        }

        bool jobActive = currentJob is not null && IsActiveJobState(currentJob.State ?? rawState);
        double? progress = jobActive ? ClampProgress(currentJob!.Progress) : null;
        double? timeLeft = jobActive && currentJob!.TimeRemainingMs is long ms && ms >= 0 ? ms / 1000.0 : null;
        string? jobName = jobActive ? JobName(currentJob!) : null;
        double? elapsed = jobActive && currentJob!.Started is DateTimeOffset started
            ? Math.Max(0, (DateTimeOffset.UtcNow - started).TotalSeconds)
            : null;

        return new PrinterCompositeStatus(
            IsOnline: true,
            State: mapped,
            Progress: progress,
            JobName: jobName,
            ThumbnailUrl: jobActive ? thumbnailUrl : null,
            CameraStreamUrl: null,
            CameraSnapshotUrl: null,
            X: GetDouble(state, "/axis/x"),
            Y: GetDouble(state, "/axis/y"),
            Z: GetDouble(state, "/axis/z"),
            HotendTemp: GetDouble(state, PrusaConnectLocalSensors.NozzlePath(0)),
            BedTemp: GetDouble(state, PrusaConnectLocalSensors.BedPath),
            HotendTarget: GetDouble(state, "/tools/0/nozzle_target_temp"),
            BedTarget: GetDouble(state, PrusaConnectLocalSensors.BedTargetPath),
            ExtruderTemperatures: extruders.Count > 0 ? extruders : null,
            DetectedExtruderCount: GetInt(state, "/tool_count"),
            PrintTimeLeftSeconds: timeLeft,
            SpeedFactorPercent: GetDouble(state, "/speed"),
            FlowFactorPercent: GetDouble(state, "/flow"))
        {
            RawActivityState = mapped is null ? null : rawState!.Trim().ToUpperInvariant(),
            ActiveJobElapsedSeconds = elapsed,
            JobFileName = jobActive ? JobFileName(currentJob!) : null,
        };
    }

    /// <summary>An offline status with no cached values.</summary>
    /// <returns>The offline composite status.</returns>
    public static PrinterCompositeStatus Offline() =>
        new(IsOnline: false, State: null, Progress: null, JobName: null, ThumbnailUrl: null, CameraStreamUrl: null, CameraSnapshotUrl: null);

    /// <summary>A display name for a job: the display name, else the last path segment.</summary>
    /// <param name="job">The job.</param>
    /// <returns>The job name, or <c>null</c>.</returns>
    public static string? JobName(PclJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.DisplayName))
        {
            return job.DisplayName;
        }

        return JobFileName(job);
    }

    /// <summary>
    /// The job's file name, the identity a dispatch uploaded and reconciliation matches against.
    /// Buddy firmware reports a long file name as an 8.3 alias in the path (<c>SYNTH~1.GCO</c>)
    /// and the long name as the display name, so a display name that is itself a print file name
    /// wins; otherwise (for example a title such as <c>Benchy</c>) the last path segment is used.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <returns>The file name, or <c>null</c>.</returns>
    public static string? JobFileName(PclJob job)
    {
        string? display = job.DisplayName?.Trim();
        if (!string.IsNullOrEmpty(display) &&
            display.IndexOf('/') < 0 &&
            PrintFileExtensions.Any(ext => display.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
        {
            return display;
        }

        if (string.IsNullOrWhiteSpace(job.Path))
        {
            return null;
        }

        string trimmed = job.Path.TrimEnd('/');
        int slash = trimmed.LastIndexOf('/');
        string name = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        return name.Length == 0 ? null : name;
    }

    /// <summary>Reads a string value from the state map.</summary>
    /// <param name="state">The state map.</param>
    /// <param name="path">The pointer key.</param>
    /// <returns>The value, or <c>null</c>.</returns>
    public static string? GetString(IReadOnlyDictionary<string, JsonElement> state, string path) =>
        state.TryGetValue(path, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Reads a finite number from the state map.</summary>
    /// <param name="state">The state map.</param>
    /// <param name="path">The pointer key.</param>
    /// <returns>The value, or <c>null</c>.</returns>
    public static double? GetDouble(IReadOnlyDictionary<string, JsonElement> state, string path)
    {
        if (!state.TryGetValue(path, out JsonElement value))
        {
            return null;
        }

        double parsed;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when value.TryGetDouble(out parsed):
                break;
            case JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed):
                break;
            default:
                return null;
        }

        return double.IsFinite(parsed) ? parsed : null;
    }

    /// <summary>Reads an integer from the state map.</summary>
    /// <param name="state">The state map.</param>
    /// <param name="path">The pointer key.</param>
    /// <returns>The value, or <c>null</c>.</returns>
    public static int? GetInt(IReadOnlyDictionary<string, JsonElement> state, string path)
    {
        double? value = GetDouble(state, path);
        return value is double d && d >= int.MinValue && d <= int.MaxValue ? (int)d : null;
    }

    private static double? ClampProgress(double? progress) =>
        progress is double p && double.IsFinite(p) ? Math.Clamp(p, 0, 100) : null;
}
