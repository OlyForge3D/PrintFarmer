using System.Text.Json;

namespace Farm.Backend.Plugin.Moonraker;

internal static class MoonrakerJobTelemetry
{
    /// <summary>
    /// Reads Klipper <c>print_stats.total_duration</c>: <c>eventtime - print_start_time</c> on the
    /// monotonic reactor clock, so it includes pauses and pre-extrusion heating (unlike
    /// <c>print_duration</c>, which excludes pauses and must not be used to date a job's start).
    /// Source: https://github.com/Klipper3d/klipper/blob/master/klippy/extras/print_stats.py
    /// </summary>
    internal static double? ReadTotalDurationSeconds(JsonElement printStats)
    {
        return printStats.ValueKind == JsonValueKind.Object &&
            printStats.TryGetProperty("total_duration", out JsonElement node) &&
            node.ValueKind == JsonValueKind.Number &&
            node.TryGetDouble(out double seconds) &&
            double.IsFinite(seconds) &&
            seconds >= 0
                ? seconds
                : null;
    }
}
