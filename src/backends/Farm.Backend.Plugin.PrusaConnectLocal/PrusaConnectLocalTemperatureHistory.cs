using Farm.Infrastructure;
using Farm.Infrastructure.Services.Printers;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>Recent observations for devices currently assigned to the telemetry worker.</summary>
public sealed class PrusaConnectLocalTemperatureHistory
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(30);
    private const int MaxSamplesPerSeries = 1_800;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, PrinterTrace> _printers = [];

    internal void Assign(Guid printerId, Uri origin, Guid device, string? bearer, object assignment)
    {
        lock (_gate)
        {
            _printers[printerId] = new(origin, device, bearer, assignment);
        }
    }

    internal void Record(Guid printerId, object assignment, IReadOnlyList<PrinterSensorDto> sensors, DateTime now)
    {
        lock (_gate)
        {
            if (!_printers.TryGetValue(printerId, out PrinterTrace? printer) || !ReferenceEquals(printer.Assignment, assignment))
            {
                return;
            }

            foreach (PrinterSensorDto sensor in sensors)
            {
                if (!sensor.Available || sensor.LastUpdated is not { } at || at < now - Retention ||
                    sensor.Readings.FirstOrDefault(r => r.Quantity == PrinterSensorQuantity.Temperature)?.Value.Number is not { } measured)
                {
                    continue;
                }

                // The chart compares timestamps at JavaScript's millisecond resolution.
                at = new DateTime(at.Ticks - (at.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
                if (!printer.Series.TryGetValue(sensor.Id, out Series? trace))
                {
                    trace = new(sensor.DisplayName, sensor.Kind);
                    printer.Series.Add(sensor.Id, trace);
                }

                if (at <= trace.Latest)
                {
                    continue;
                }

                double? target = sensor.Readings.FirstOrDefault(r => r.Quantity == PrinterSensorQuantity.TargetTemperature)?.Value.Number;
                trace.Samples.Enqueue(new(at, measured, target));
                trace.Latest = at;
                while (trace.Samples.Count > MaxSamplesPerSeries ||
                       (trace.Samples.TryPeek(out Sample first) && first.At < now - Retention))
                {
                    trace.Samples.Dequeue();
                }
            }
        }
    }

    internal PrinterTemperatureHistoryDto Read(Guid printerId, Uri origin, Guid device, string? bearer, DateTime now)
    {
        lock (_gate)
        {
            if (!_printers.TryGetValue(printerId, out PrinterTrace? printer) ||
                printer.Origin != origin || printer.Device != device || printer.Bearer != bearer)
            {
                return PrinterTemperatureHistoryDto.Empty;
            }

            List<PrinterTemperatureHistorySeriesDto> snapshots = [];
            DateTime latest = DateTime.MinValue;
            foreach ((string id, Series trace) in printer.Series)
            {
                Sample[] samples = trace.Samples.Where(sample => sample.At >= now - Retention).ToArray();
                if (samples.Length == 0)
                {
                    continue;
                }

                snapshots.Add(new(id, trace.Name, trace.Kind,
                    samples.Select(s => (double?)s.Measured).ToArray(),
                    samples.Select(s => s.Target).ToArray())
                {
                    SampleTimesUtc = samples.Select(s => s.At).ToArray(),
                });
                if (samples[^1].At > latest)
                {
                    latest = samples[^1].At;
                }
            }

            return snapshots.Count == 0 ? PrinterTemperatureHistoryDto.Empty : new(latest, 0, snapshots);
        }
    }

    internal void Remove(Guid printerId)
    {
        lock (_gate)
        {
            _printers.Remove(printerId);
        }
    }

    private sealed record PrinterTrace(Uri Origin, Guid Device, string? Bearer, object Assignment)
    {
        internal Dictionary<string, Series> Series { get; } = new(StringComparer.Ordinal);
    }

    private sealed record Series(string Name, PrinterSensorKind Kind)
    {
        internal Queue<Sample> Samples { get; } = new();

        internal DateTime Latest { get; set; }
    }

    private readonly record struct Sample(DateTime At, double Measured, double? Target);
}
