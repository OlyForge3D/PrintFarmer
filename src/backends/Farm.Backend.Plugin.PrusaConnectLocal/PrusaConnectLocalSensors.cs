using System.Globalization;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Services.Printers;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>
/// Maps the device state to backend-neutral temperature sensors. The chamber target is writable when the device and caller accept
/// <c>core.command.set_chamber_target_temp</c> with its <c>chamber.target_temp</c> argument and the
/// live capability descriptor supplies that argument's range.
/// </summary>
internal static class PrusaConnectLocalSensors
{
    internal const string ChamberSensorId = "chamber";
    internal const string ChamberPath = "/temperature/chamber";
    internal const string ChamberTargetPath = "/temperature/chamber_target";
    internal const string ChamberTargetArgument = "chamber.target_temp";
    internal const string BedPath = "/temperature/bed";
    internal const string BedTargetPath = "/temperature/bed_target";
    private const int MaxTools = 16;

    internal static int ToolCount(IReadOnlyDictionary<string, JsonElement> state) =>
        Math.Clamp(PrusaConnectLocalStateMapper.GetInt(state, "/tool_count") ?? 1, 1, MaxTools);

    internal static string NozzlePath(int tool) => $"/tools/{tool}/nozzle_temp";

    internal static string NozzleTargetPath(int tool) => $"/tools/{tool}/nozzle_target_temp";

    internal static bool IsTemperaturePath(string path, out bool measured)
    {
        measured = path is BedPath or ChamberPath;
        if (measured || path is BedTargetPath or ChamberTargetPath)
        {
            return true;
        }

        const string toolPrefix = "/tools/";
        if (!path.StartsWith(toolPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> toolPath = path.AsSpan(toolPrefix.Length);
        int separator = toolPath.IndexOf('/');
        if (separator <= 0 ||
            !int.TryParse(toolPath[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out int tool) ||
            tool >= MaxTools)
        {
            return false;
        }

        ReadOnlySpan<char> field = toolPath[(separator + 1)..];
        measured = field is "nozzle_temp";
        return measured || field is "nozzle_target_temp";
    }

    /// <summary>
    /// Reads the chamber target range from the server's resolved descriptor. The server refuses a
    /// value outside it before the driver is reached, and profiles cap it per model (CORE One 55 °C,
    /// CORE One L 60 °C in prusa3d/prusa-connect 8e1f3838 bounds.json), so no range is assumed: a
    /// descriptor from another session or an unmatched profile (the generic driver baseline), or one
    /// without a whole-degree maximum, yields null.
    /// </summary>
    /// <param name="descriptor">The device's capability descriptor.</param>
    /// <param name="expectedEpoch">The device record's capability epoch; null accepts the descriptor's own.</param>
    /// <returns>The accepted whole-degree range, or null when it cannot be established.</returns>
    internal static PrusaConnectLocalChamberTargetRange? ReadChamberTargetRange(PclDeviceCapabilities? descriptor, ulong? expectedEpoch)
    {
        if (descriptor?.CapabilityEpoch is not { } epoch ||
            (expectedEpoch is not null && expectedEpoch != epoch) ||
            descriptor.ProfileMatched != true)
        {
            // Without a matched profile the driver baseline applies, which is not a per-model limit.
            return null;
        }

        string verb = PrusaConnectLocalApi.ControlVerbName(PrusaConnectLocalControlVerb.SetChamberTargetTemperature);
        string key = verb + "#" + ChamberTargetArgument;
        PclDeviceArgument? argument = descriptor.Capabilities?
            .Where(c => string.Equals(c.Key, verb, StringComparison.Ordinal))
            .SelectMany(c => c.Arguments ?? [])
            .FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.Ordinal));
        if (argument?.Maximum is not { } maximum || !double.IsFinite(maximum) ||
            (argument.Unit is not null && !string.Equals(argument.Unit, "celsius", StringComparison.Ordinal)))
        {
            return null;
        }

        // Zero turns chamber heating off; a magnitude-only bound would otherwise admit negatives.
        double minimum = argument.Minimum is { } m && double.IsFinite(m) ? Math.Max(0, m) : 0;
        int min = (int)Math.Ceiling(minimum);
        int max = (int)Math.Floor(maximum);
        return max < min ? null : new PrusaConnectLocalChamberTargetRange(min, max, epoch);
    }

    /// <summary>
    /// Builds the device's temperature sensor snapshot.
    /// </summary>
    /// <param name="state">The flat state map; null when offline.</param>
    /// <param name="capabilities">The device's resolved capability set.</param>
    /// <param name="callerVerbs">Verbs the caller may send; null when the server omits them.</param>
    /// <param name="targetRange">The chamber target range from the live descriptor; null withholds the writable target.</param>
    /// <param name="observedAtUtc">When the state read was issued, dating the measured temperature.</param>
    /// <param name="patchObservations">Newer observation times for individual measured state paths.</param>
    /// <param name="onlyMeasuredPath">When set, maps only the sensor observed by that patch.</param>
    /// <returns>The normalized sensor list.</returns>
    internal static IReadOnlyList<PrinterSensorDto> Build(
        IReadOnlyDictionary<string, JsonElement>? state,
        IEnumerable<string?>? capabilities,
        IEnumerable<string?>? callerVerbs,
        PrusaConnectLocalChamberTargetRange? targetRange,
        DateTime? observedAtUtc,
        IReadOnlyDictionary<string, DateTime>? patchObservations = null,
        string? onlyMeasuredPath = null)
    {
        if (state is null)
        {
            return PrinterSensorNormalizer.Normalize([]);
        }

        List<PrinterSensorDto> sensors = [];
        int toolCount = ToolCount(state);
        for (int tool = 0; tool < toolCount; tool++)
        {
            AddSensor(
                $"extruder{(tool == 0 ? string.Empty : tool.ToString(System.Globalization.CultureInfo.InvariantCulture))}",
                toolCount == 1 ? "Nozzle" : $"Nozzle {tool + 1}",
                PrinterSensorKind.Nozzle,
                NozzlePath(tool),
                NozzleTargetPath(tool));
        }

        AddSensor("bed", "Bed", PrinterSensorKind.Bed, BedPath, BedTargetPath);
        AddSensor(ChamberSensorId, "Chamber", PrinterSensorKind.Chamber, ChamberPath, ChamberTargetPath);
        return PrinterSensorNormalizer.Normalize(sensors);

        void AddSensor(string id, string name, PrinterSensorKind kind, string measuredPath, string targetPath)
        {
            if (onlyMeasuredPath is not null && onlyMeasuredPath != measuredPath)
            {
                return;
            }

            double? temperature = PrusaConnectLocalStateMapper.GetDouble(state, measuredPath);
            double? target = PrusaConnectLocalStateMapper.GetDouble(state, targetPath);
            if (temperature is null && target is null)
            {
                return;
            }

            List<PrinterSensorReadingDto> readings = [];
            if (temperature is { } t)
            {
                readings.Add(new(PrinterSensorQuantity.Temperature, PrinterSensorValue.FromNumber(t), PrinterSensorUnit.Celsius));
            }

            if (target is { } tt)
            {
                readings.Add(new(PrinterSensorQuantity.TargetTemperature, PrinterSensorValue.FromNumber(tt), PrinterSensorUnit.Celsius));
            }

            sensors.Add(new PrinterSensorDto(id, name, kind)
            {
                Readings = readings,
                LastUpdated = temperature is null ? null :
                    patchObservations is not null && patchObservations.TryGetValue(measuredPath, out DateTime observed) ? observed : observedAtUtc,
                Writable = kind == PrinterSensorKind.Chamber && targetRange is { } range && CanSetChamberTarget(capabilities, callerVerbs)
                    ? [new PrinterSensorWritableDto(PrinterSensorQuantity.TargetTemperature, range.Minimum, range.Maximum, 1, PrinterSensorUnit.Celsius)]
                    : [],
            });
        }
    }

    /// <summary>Whether the chamber target may be set for this device and caller.</summary>
    internal static bool CanSetChamberTarget(IEnumerable<string?>? capabilities, IEnumerable<string?>? callerVerbs) =>
        capabilities is not null &&
        PrusaConnectLocalClient.IsControlOffered(
            PrusaConnectLocalClient.ToCapabilitySet(capabilities),
            callerVerbs is null ? null : PrusaConnectLocalClient.ToCapabilitySet(callerVerbs),
            PrusaConnectLocalControlVerb.SetChamberTargetTemperature,
            ChamberTargetArgument);
}

/// <summary>A whole-degree chamber target range read from the descriptor of one capability epoch.</summary>
internal sealed record PrusaConnectLocalChamberTargetRange(int Minimum, int Maximum, ulong CapabilityEpoch);
