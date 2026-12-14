import {
  PRINTER_TEMPERATURE_HISTORY_MS,
  type PrinterTemperatureHistorySample as Sample,
} from '@/features/printers/hooks/usePrinterTemperatureHistory';
import { PRINTER_TEMPERATURE_STALE_AFTER_MS } from '@/features/printers/utils/printerTemperatureTelemetry';
import { FocusHistoryReadings, type TemperatureHistorySeries } from './FocusHistoryReadings';

const colors = { Nozzle: 'text-pf-warning', Bed: 'text-pf-info', Chamber: 'text-purple-400' };
const plot = { left: 36, right: 429, top: 6, bottom: 54 };

function segments(samples: readonly Sample[], field: 'temperature' | 'target') {
  const result: { at: number; value: number }[][] = [];
  let newSegment = true;
  let lastAt = 0;
  for (const sample of samples) {
    const value = sample[field];
    if (value === null) {
      newSegment = true;
      continue;
    }
    if (newSegment || sample.startsSegment || sample.observedAt - lastAt > PRINTER_TEMPERATURE_STALE_AFTER_MS) {
      result.push([]);
    }
    result[result.length - 1].push({ at: sample.observedAt, value });
    lastAt = sample.observedAt;
    newSegment = false;
  }
  return result;
}

export function PrinterTemperatureTrend({ samples, now }: {
  samples: readonly Sample[];
  now: number;
}) {
  const cutoff = now - PRINTER_TEMPERATURE_HISTORY_MS;
  const series = new Map<string, Sample[]>();
  let low = 0;
  let high = 100;
  let latest = 0;
  for (const sample of samples) {
    if (sample.observedAt < cutoff || sample.observedAt > now) continue;
    const existing = series.get(sample.sensorId);
    if (existing) existing.push(sample);
    else series.set(sample.sensorId, [sample]);
    low = Math.min(low, sample.temperature, sample.target ?? 0);
    high = Math.max(high, sample.temperature, sample.target ?? 0);
    latest = Math.max(latest, sample.observedAt);
  }
  if (!series.size) {
    return (
      <p className="grid min-h-28 place-content-center rounded-lg border border-pf-border bg-pf-bg-1 p-4 text-center text-sm text-pf-text-secondary">
        No temperature readings collected in the last 30 minutes.
      </p>
    );
  }
  // Direct labels work even for identical (overlapping) readings from two nozzles.
  const nameCounts = new Map<string, number>();
  for (const [id, readings] of series) {
    const name = readings[0].sensorName || id;
    nameCounts.set(name, (nameCounts.get(name) ?? 0) + 1);
  }
  const groups: TemperatureHistorySeries[] = Array.from(series, ([id, readings]) => {
    const name = readings[0].sensorName || id;
    return { id, label: nameCounts.get(name)! > 1 ? `${name} (${id})` : name, readings };
  });
  const yMin = Math.floor(low / 50) * 50;
  const yMax = Math.ceil(high / 50) * 50;
  const x = (at: number) => plot.left + ((at - cutoff) / PRINTER_TEMPERATURE_HISTORY_MS) * (plot.right - plot.left);
  const y = (v: number) => plot.bottom - ((v - yMin) / (yMax - yMin)) * (plot.bottom - plot.top);
  const lastTime = new Date(latest).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });

  return (
    <figure aria-label="Printer temperature history">
      <figcaption className="mb-2 flex flex-wrap gap-x-3 gap-y-1 text-xs text-pf-text-secondary">
        <span><span aria-hidden="true">● </span>Measured: solid line, filled circle</span>
        <span><span aria-hidden="true">◇ </span>Target: dashed line, open diamond</span>
      </figcaption>
      {groups.map(({ id, label, readings }) => (
        <div key={id} className="mt-1">
          <p className="break-words text-xs font-medium">{label}</p>
          <svg viewBox="0 0 440 62" className={`w-full ${colors[readings[0].kind]}`} role="img"
            aria-label={`${label} temperature history, ${readings.length} recorded readings. Latest measured ${readings[readings.length - 1].temperature.toFixed(1)} degrees Celsius.`}>
            {[yMin, (yMin + yMax) / 2, yMax].map(value => (
              <g key={value}>
                <line x1={plot.left} x2={plot.right} y1={y(value)} y2={y(value)} stroke="currentColor" className="text-pf-border" />
                <text x={plot.left - 5} y={y(value) + 3} textAnchor="end" className="fill-pf-text-secondary text-[10px]">{value}°</text>
              </g>
            ))}
            {(['temperature', 'target'] as const).map(field => (
              <g key={field} data-series={field}>
                {segments(readings, field).map(points => {
                  const end = points[points.length - 1];
                  const cx = x(end.at), cy = y(end.value);
                  return (
                    <g key={points[0].at}>
                      {points.length > 1 && <polyline fill="none" stroke="currentColor" strokeWidth="1.75"
                        strokeDasharray={field === 'target' ? '4 4' : undefined}
                        points={points.map(p => `${x(p.at).toFixed(1)},${y(p.value).toFixed(1)}`).join(' ')} />}
                      {field === 'target'
                        ? <path d={`M${cx},${cy - 4} l4,4 -4,4 -4,-4 Z`} stroke="currentColor" fill="none" strokeWidth="1.5" />
                        : <circle cx={cx} cy={cy} r="2" fill="currentColor" />}
                    </g>
                  );
                })}
              </g>
            ))}
          </svg>
        </div>
      ))}
      <div className="flex justify-between pl-[8%] text-xs text-pf-text-secondary"><span>−30 min</span><span>now</span></div>
      <p className="mt-1 text-xs text-pf-text-secondary">Collected on this fleet page · last reading {lastTime}</p>
      <FocusHistoryReadings series={groups} now={now} />
    </figure>
  );
}
