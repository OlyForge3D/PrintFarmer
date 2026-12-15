using System.Text.Json;
using Farm.Infrastructure;

namespace Farm.Backend.Plugin.Moonraker;

/// <summary>
/// Reads Moonraker's <c>server/temperature_store</c>: for each Klipper object, parallel
/// <c>temperatures</c> and <c>targets</c> arrays sampled once per second (<c>temperature_store_size</c>,
/// default 1200). The store carries no timestamps, so series are right-aligned on the retrieval time.
/// </summary>
internal static class MoonrakerTemperatureStoreParser
{
    /// <summary>Moonraker's fixed temperature-store sampling period (<c>TEMP_UPDATE_TIME</c>).</summary>
    internal const int SampleIntervalMilliseconds = 1_000;

    // Moonraker defaults to 1200 samples; this bounds memory if an operator configures a far larger store.
    private const int MaxSamplesPerSeries = 3_600;

    internal static PrinterTemperatureHistoryDto Parse(JsonElement root, DateTime retrievedAtUtc)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("result", out JsonElement store) ||
            store.ValueKind != JsonValueKind.Object)
        {
            return PrinterTemperatureHistoryDto.Empty;
        }

        List<PrinterTemperatureHistorySeriesDto> series = [];
        foreach (JsonProperty sensor in store.EnumerateObject())
        {
            (PrinterSensorKind kind, _) = MoonrakerSensorMapper.Classify(sensor.Name, null);
            if (kind is not (PrinterSensorKind.Nozzle or PrinterSensorKind.Bed or PrinterSensorKind.Chamber) ||
                !MoonrakerSensorMapper.IsSafeObjectName(sensor.Name) ||
                sensor.Value.ValueKind != JsonValueKind.Object ||
                !TryReadSeries(sensor.Value, "temperatures", out List<double?> temperatures))
            {
                continue;
            }

            List<double?> targets = TryReadSeries(sensor.Value, "targets", out List<double?> reported) &&
                reported.Count == temperatures.Count && reported.Exists(target => target.HasValue)
                    ? reported
                    : [];
            series.Add(new PrinterTemperatureHistorySeriesDto(
                sensor.Name, MoonrakerSensorMapper.DisplayName(sensor.Name), kind, temperatures, targets));
        }

        return series.Count == 0
            ? PrinterTemperatureHistoryDto.Empty
            : new PrinterTemperatureHistoryDto(retrievedAtUtc, SampleIntervalMilliseconds, series);
    }

    private static bool TryReadSeries(JsonElement sensor, string field, out List<double?> values)
    {
        values = [];
        if (!sensor.TryGetProperty(field, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        int skip = Math.Max(0, array.GetArrayLength() - MaxSamplesPerSeries);
        foreach (JsonElement item in array.EnumerateArray().Skip(skip))
        {
            values.Add(item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double number) && double.IsFinite(number)
                ? number
                : null);
        }

        return field != "temperatures" || values.Exists(value => value.HasValue);
    }
}
