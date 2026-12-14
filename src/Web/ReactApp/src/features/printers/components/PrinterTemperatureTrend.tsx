import {
  PRINTER_TEMPERATURE_HISTORY_MS,
  type PrinterTemperatureHistorySample as Sample,
} from '@/features/printers/hooks/usePrinterTemperatureHistory';
import { PRINTER_TEMPERATURE_STALE_AFTER_MS } from '@/features/printers/utils/printerTemperatureTelemetry';

const colors = { Nozzle: 'text-pf-warning', Bed: 'text-pf-info', Chamber: 'text-purple-400' };
const plot = { left: 36, right: 428, top: 10, bottom: 116 };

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
  const yMin = Math.floor(low / 50) * 50;
  const yMax = Math.ceil(high / 50) * 50;
  const x = (at: number) => plot.left + ((at - cutoff) / PRINTER_TEMPERATURE_HISTORY_MS) * (plot.right - plot.left);
  const y = (v: number) => plot.bottom - ((v - yMin) / (yMax - yMin)) * (plot.bottom - plot.top);
  const lastTime = new Date(latest).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });

  return (
    <figure aria-label="Printer temperature history">
      <svg viewBox="0 0 440 136" className="w-full" role="img"
        aria-label={`Measured temperatures in degrees Celsius over the last 30 minutes. Last reading at ${lastTime}.`}>
        {[0, 1, 2, 3].map(tick => {
          const value = Math.round(yMin + (yMax - yMin) * tick / 3);
          return (
            <g key={tick}>
              <line x1={plot.left} x2={plot.right} y1={y(value)} y2={y(value)} stroke="currentColor" className="text-pf-border" />
              <text x={plot.left - 5} y={y(value) + 3} textAnchor="end" className="fill-pf-text-secondary text-[10px]">{value}°</text>
            </g>
          );
        })}
        <text x={plot.left} y="132" className="fill-pf-text-secondary text-[10px]">−30 min</text>
        <text x={plot.right} y="132" textAnchor="end" className="fill-pf-text-secondary text-[10px]">now</text>
        {Array.from(series, ([id, readings]) => (
          <g key={id} className={colors[readings[0].kind]}>
            <title>{readings[0].sensorName}</title>
            {(['target', 'temperature'] as const).map(field => (
              <g key={field} data-series={field} opacity={field === 'target' ? 0.6 : 1}>
                {segments(readings, field).map(points => points.length === 1 ? (
                  <circle key={points[0].at} cx={x(points[0].at)} cy={y(points[0].value)} r="2" fill="currentColor" />
                ) : (
                  <polyline key={points[0].at} fill="none" stroke="currentColor" strokeWidth="2"
                    strokeDasharray={field === 'target' ? '4 4' : undefined}
                    points={points.map(p => `${x(p.at).toFixed(1)},${y(p.value).toFixed(1)}`).join(' ')} />
                ))}
              </g>
            ))}
          </g>
        ))}
      </svg>
      <figcaption className="flex flex-wrap gap-x-3 gap-y-1 text-xs text-pf-text-secondary">
        {Array.from(series, ([id, readings]) => (
          <span key={id} className="inline-flex items-center gap-1">
            <span aria-hidden="true" className={`h-0.5 w-3 bg-current ${colors[readings[0].kind]}`} />
            {readings[0].sensorName}
            <span className="sr-only">: last reading {readings[readings.length - 1].temperature.toFixed(1)} degrees Celsius</span>
          </span>
        ))}
        <span>Dashed = reported target</span>
        <span className="w-full">Collected on this fleet page · last reading {lastTime}</span>
      </figcaption>
    </figure>
  );
}
