using System.Text.Json.Serialization;

namespace Farm.Infrastructure;

/// <summary>
/// Recent temperature history kept by the printer itself (for example Moonraker's temperature store).
/// Each series is right-aligned on <see cref="LatestSampleAtUtc"/> and sampled every
/// <see cref="SampleIntervalMilliseconds"/>, so sample <c>i</c> of <c>n</c> was taken at
/// <c>LatestSampleAtUtc - (n - 1 - i) * SampleIntervalMilliseconds</c>. Stores that publish no
/// per-sample timestamps are therefore approximated; nothing is interpolated or invented.
/// </summary>
/// <param name="LatestSampleAtUtc">Backend clock when the newest sample was retrieved, or null when there is no history.</param>
/// <param name="SampleIntervalMilliseconds">Spacing of consecutive samples; zero when there is no history.</param>
/// <param name="Series">One series per plotted heater or chamber sensor, using the same ids as live <c>sensors</c>.</param>
public sealed record PrinterTemperatureHistoryDto(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? LatestSampleAtUtc,
    int SampleIntervalMilliseconds,
    IReadOnlyList<PrinterTemperatureHistorySeriesDto> Series)
{
    /// <summary>A printer that keeps no history, or whose history could not be read.</summary>
    public static PrinterTemperatureHistoryDto Empty { get; } = new(null, 0, []);
}

/// <summary>Stored history of one nozzle, bed or chamber sensor.</summary>
/// <param name="SensorId">Backend key matching <see cref="PrinterSensorDto.Id"/>.</param>
/// <param name="DisplayName">Name matching <see cref="PrinterSensorDto.DisplayName"/>.</param>
/// <param name="Kind">Nozzle, Bed or Chamber.</param>
/// <param name="Temperatures">Measured °C, oldest first; null where the printer recorded no value.</param>
/// <param name="Targets">Target °C aligned with <paramref name="Temperatures"/>; empty when the sensor has no target.</param>
public sealed record PrinterTemperatureHistorySeriesDto(
    string SensorId,
    string DisplayName,
    PrinterSensorKind Kind,
    IReadOnlyList<double?> Temperatures,
    IReadOnlyList<double?> Targets)
{
    /// <summary>Actual observation times for an irregular series, aligned with temperatures; null for fixed-interval history.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DateTime>? SampleTimesUtc { get; init; }
}
