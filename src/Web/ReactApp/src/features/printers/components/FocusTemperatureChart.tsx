import { useEffect, useId, useState } from 'react';
import { InfoTooltip } from '@/common/components/ui/InfoTooltip';
import {
  formatGapDuration, layoutEndLabels,
  type ChartGap, type ChartSeries, type FocusChartModel, type TracePoint,
} from '@/features/printers/utils/focusTemperatureChart';
import { PRINTER_TEMPERATURE_STALE_AFTER_MS } from '@/features/printers/utils/printerTemperatureTelemetry';
import { FocusHistoryReadings } from './FocusHistoryReadings';

const clock = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit' });
const clockSeconds = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit', second: '2-digit' });
const toneByTool = ['text-pf-warning', 'text-pf-series-t1', 'text-pf-series-t2', 'text-pf-series-t3'];
const PANEL_FILL = 'var(--pf-bg-0)';

function tone(series: ChartSeries) {
  if (series.kind === 'Bed') return 'text-pf-info';
  if (series.kind === 'Chamber') return 'text-pf-series-chamber';
  return toneByTool[(series.toolIndex ?? 0) % toneByTool.length];
}

function degrees(value: number) {
  return `${Number(value.toFixed(1))}°`;
}

function degreesCelsius(value: number) {
  return `${Number(value.toFixed(1))} degrees Celsius`;
}

function stale(series: ChartSeries, reference: number) {
  return reference - series.latest.at > PRINTER_TEMPERATURE_STALE_AFTER_MS;
}

function describe(model: FocusChartModel, reference: number) {
  const gaps = model.gaps.map(gap => `${gap.offline ? 'Printer offline' : 'No data'} between ${clock.format(gap.start)} and ${clock.format(gap.end)}.`);
  const readings = model.series.map(series => {
    const { label, latest } = series;
    if (stale(series, reference)) {
      return `${label}: last reported ${latest.temperature.toFixed(1)} degrees Celsius at ${clock.format(latest.at)}, no longer current.`;
    }
    const target = latest.target === null ? 'no target reported'
      : latest.target > 0 ? `target ${degreesCelsius(latest.target)}` : `target 0 degrees Celsius, heater off`;
    return `${label}: ${latest.temperature.toFixed(1)} degrees Celsius, ${target}.`;
  });
  return [...gaps, ...readings, 'See recorded readings for all values.'].join(' ');
}

function help(model: FocusChartModel, idleTools: boolean, reference: number) {
  const active = model.series.filter(series => series.active).map(series => series.label);
  const heating = model.series.filter(series => series.kind === 'Nozzle' && series.toolIndex !== null && !series.active)
    .map(series => series.label);
  const lines = model.mode === 'first' || model.mode === 'waiting'
    ? ['Readings accumulate while this page is open.']
    : ['The chart spans the first to last reading. The printer’s available history can vary.'];
  if (active.length) lines.push(`${active.join(', ')} is active.`);
  if (heating.length) lines.push(`${heating.join(', ')} ${heating.length > 1 ? 'have' : 'has'} a positive target.`);
  if (idleTools) lines.push('Idle tools stay in the gauges.');
  for (const gap of model.gaps) {
    lines.push(gap.offline
      ? `Disconnected from ${clock.format(gap.start)} to ${clock.format(gap.end)}. Missing readings are never filled in.`
      : `No readings from ${clock.format(gap.start)} to ${clock.format(gap.end)}. Missing readings are never filled in.`);
  }
  lines.push('Solid lines and filled circles show measurements. Dashes and open diamonds show targets. When they coincide, the circle sits inside the diamond.');
  if (model.series.some(series => stale(series, reference))) lines.push('A dimmed label shows the last value from a sensor that has stopped reporting.');
  return lines.join(' ');
}

function useWidth() {
  const [box, setBox] = useState<HTMLDivElement | null>(null);
  const [width, setWidth] = useState(480);
  useEffect(() => {
    if (!box || typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(() => setWidth(Math.floor(box.getBoundingClientRect().width) || 480));
    observer.observe(box);
    return () => observer.disconnect();
  }, [box]);
  return [setBox, width] as const;
}

function Key() {
  return (
    <div className="flex items-center gap-4 text-xs text-pf-text-secondary">
      <span className="inline-flex items-center gap-1.5">
        <svg aria-hidden="true" viewBox="0 0 34 16" className="h-4 w-8">
          <path d="M1 8H32" stroke="currentColor" strokeWidth="2.5" fill="none" /><circle cx="17" cy="8" r="4" fill="currentColor" />
        </svg>Measured
      </span>
      <span className="inline-flex items-center gap-1.5">
        <svg aria-hidden="true" viewBox="0 0 34 16" className="h-4 w-8">
          <path d="M0 8h6m2 0h4m10 0h4m2 0h6M17 3l5 5-5 5-5-5Z" fill="none" stroke="currentColor" strokeWidth="1.8" />
        </svg>Target
      </span>
    </div>
  );
}

function Diamond({ x, y, r }: { x: number; y: number; r: number }) {
  return <path d={`M${x} ${y - r}l${r} ${r} -${r} ${r} -${r} -${r}Z`} stroke="currentColor" strokeWidth="1.8" fill={PANEL_FILL} />;
}

function Plot({ model, live, width, reference }: { model: FocusChartModel; live: boolean; width: number; reference: number }) {
  const hatch = useId();
  const narrow = width < 470;
  const small = width < 315;
  const first = model.mode === 'first';
  const multi = model.series.some(series => series.toolIndex !== null);
  const labelCount = model.series.reduce((count, series) =>
    count + 1 + (series.latest.target !== null && series.latest.target > 0 ? 1 : 0), 0);
  const height = Math.max(first ? 179 : multi ? 224 : 207, 21 * labelCount + 20);
  const x0 = 39;
  // The compact reserve only fits short end labels such as T0 or Bed; Chamber needs the wider one.
  const compactLabels = multi && model.series.every(series => series.label.length <= 3);
  const x1 = width - (narrow ? (compactLabels ? 115 : 127) : 156);
  const top = 17;
  const bottom = height - 32;
  const span = model.end - model.start;
  const peak = Math.max(0, ...model.series.flatMap(series => series.points.flatMap(point => [point.temperature ?? 0, point.target ?? 0])));
  const yMax = Math.max(100, Math.ceil(peak / 100) * 100);
  const x = (at: number) => first ? x1 : x0 + ((x1 - x0) * (at - model.start)) / span;
  const y = (value: number) => bottom - ((bottom - top) * value) / yMax;
  const gridStep = yMax > 400 ? 200 : 100;
  const gridValues = Array.from({ length: Math.floor(yMax / gridStep) + 1 }, (_, index) => index * gridStep);
  const ticks = span >= 20 * 60_000 ? 4 : 3;

  const ends = model.series.flatMap(series => {
    const measured = { series, target: false, stale: stale(series, reference), value: series.latest.temperature, cy: y(series.latest.temperature) };
    // A stalled sensor keeps its name and last value, dimmed; like the gauges, it no longer shows a target.
    if (measured.stale) return [measured];
    const target = series.latest.target;
    return target !== null && target > 0 ? [measured, { series, target: true, stale: false, value: target, cy: y(target) }] : [measured];
  });
  const labels = layoutEndLabels(ends, bottom);
  const labelStart = x1 + (narrow ? 23 : 36);

  const line = (points: readonly TracePoint[]) => points.map((point, index) => `${index ? 'L' : 'M'}${x(point.at).toFixed(2)} ${y(point.value).toFixed(2)}`).join('');
  const steps = (points: readonly TracePoint[]) => points.map((point, index) => index
    ? `H${x(point.at).toFixed(2)}V${y(point.value).toFixed(2)}` : `M${x(point.at).toFixed(2)} ${y(point.value).toFixed(2)}`).join('');

  function tick(index: number) {
    if (narrow && index > 0 && index < ticks && (small || ticks === 3 || index !== Math.floor(ticks / 2))) return null;
    const at = model.start + (span * index) / ticks;
    const anchor = index === 0 ? 'start' : index === ticks ? 'end' : 'middle';
    const text = index === ticks ? (live && reference - model.end <= PRINTER_TEMPERATURE_STALE_AFTER_MS ? 'Now' : clock.format(model.end))
      : span < 60_000 ? `−${Math.round((model.end - at) / 1_000)} s` : clock.format(at);
    return <text key={index} x={x(at)} y={bottom + 25} textAnchor={anchor} className="fill-pf-text-secondary font-mono text-xs">{text}</text>;
  }

  function band(gap: ChartGap, index: number) {
    const left = x(gap.start);
    const right = x(gap.end);
    const mid = (left + right) / 2;
    const name = gap.offline ? 'Offline' : 'No data';
    const primary = narrow && gap.offline ? formatGapDuration(gap.end - gap.start) : name;
    const secondary = !narrow || !gap.offline ? (gap.offline ? formatGapDuration(gap.end - gap.start) : null) : null;
    const boxWidth = narrow ? Math.max(42, primary.length * 7 + 8) : 62;
    return (
      <g key={index} data-testid="chart-gap">
        <rect x={left} y={top} width={right - left} height={bottom - top} fill={PANEL_FILL} />
        <rect x={left} y={top} width={right - left} height={bottom - top} fill={`url(#${hatch})`} />
        <line x1={left} x2={left} y1={top} y2={bottom} stroke="currentColor" strokeDasharray="3 4" className="text-pf-text-tertiary" />
        <line x1={right} x2={right} y1={top} y2={bottom} stroke="currentColor" strokeDasharray="3 4" className="text-pf-text-tertiary" />
        {/* The label may overhang a narrow band slightly, as in the design, but never swallow the readings beside a sliver. */}
        {right - left >= boxWidth - 16 && <>
          <rect x={mid - boxWidth / 2} y={74} width={boxWidth} height={secondary ? 42 : 24} rx="5" fill={PANEL_FILL} />
          <text x={mid} y={90} textAnchor="middle" className="fill-pf-text-primary text-[13px] font-semibold">{primary}</text>
          {secondary && <text x={mid} y={107} textAnchor="middle" className="fill-pf-text-secondary font-mono text-xs">{secondary}</text>}
        </>}
      </g>
    );
  }

  return (
    <svg role="img" aria-label={describe(model, reference)} viewBox={`0 0 ${width} ${height}`} className="block w-full overflow-visible">
      <defs>
        <pattern id={hatch} patternUnits="userSpaceOnUse" width="7" height="7">
          <path d="M-1 1L1 -1 M0 7L7 0 M6 8L8 6" stroke="currentColor" className="text-pf-border" />
        </pattern>
      </defs>
      {first ? <>
        <line x1={x1} x2={x1} y1={top} y2={bottom} stroke="currentColor" strokeDasharray="3 4" className="text-pf-text-tertiary" />
        <text x={x1 - 25} y={77} textAnchor="end" className="fill-pf-text-primary text-[13px] font-semibold tabular-nums">{clockSeconds.format(model.end)}</text>
        <text x={x1 - 25} y={96} textAnchor="end" className="fill-pf-text-secondary font-mono text-xs">First sample</text>
      </> : <>
        {gridValues.map(value => (
          <g key={value}>
            <line x1={x0} x2={x1} y1={y(value)} y2={y(value)} stroke="currentColor" className="text-pf-border" />
            <text x={x0 - 8} y={y(value) + 4} textAnchor="end" className="fill-pf-text-secondary font-mono text-xs">{value}°</text>
          </g>
        ))}
        {Array.from({ length: ticks + 1 }, (_, index) => tick(index))}
        {model.gaps.map(band)}
      </>}
      {model.series.map(series => (
        <g key={series.id} data-series={series.id} className={tone(series)}>
          {series.measured.map(run => run.length > 1
            ? <path key={run[0].at} d={line(run)} fill="none" stroke="currentColor" strokeWidth="2.8" strokeLinejoin="round" />
            : <circle key={run[0].at} cx={x(run[0].at)} cy={y(run[0].value)} r="2.4" fill="currentColor" />)}
          {series.targets.map(run => run.length > 1 &&
            <path key={run[0].at} d={steps(run)} fill="none" strokeWidth="1.6" strokeDasharray="7 6" strokeLinejoin="round"
              style={{ stroke: 'color-mix(in srgb, currentColor 42%, var(--pf-text-primary))' }} />)}
        </g>
      ))}
      {labels.map(label => {
        const { series, target, stale: dimmed, value, cy, ly } = label;
        // Live markers keep their own pairing; a stalled reading is never joined with them.
        const joint = !dimmed && labels.some(other => other !== label && !other.stale && Math.abs(other.cy - cy) < 4);
        const at = x(series.latest.at);
        const ink = dimmed ? 'fill-pf-text-secondary italic' : target ? 'fill-pf-text-secondary' : 'fill-pf-text-primary font-semibold';
        return (
          <g key={`${series.id}:${target ? 'target' : 'measured'}`} className={tone(series)} data-end-label={target ? 'target' : 'measured'}
            data-stale={dimmed || undefined}>
            {/* A stalled sensor's connector stays in the margin: nothing is drawn across the time it was silent. */}
            <line x1={(dimmed ? x1 : at) + 5} x2={labelStart - 6} y1={cy} y2={ly} stroke="currentColor" strokeWidth="1.4" strokeDasharray={target ? '4 3' : undefined} />
            {target ? <Diamond x={labelStart} y={ly} r={4.5} /> : <circle cx={labelStart} cy={ly} r="3.5" fill="currentColor" />}
            <text x={labelStart + 9} y={ly + 4} className={`text-[13px] ${ink}`}>{series.label}</text>
            <text x={width - 1} y={ly + 4} textAnchor="end" className={`text-[13px] tabular-nums ${ink}`}>
              {target ? degrees(value) : `${value.toFixed(1)}°`}
            </text>
            {(!joint || !target) && (target ? <Diamond x={at} y={cy} r={5.5} />
              : <circle cx={at} cy={cy} r={joint ? 2.9 : 3.6} fill="currentColor" />)}
            {joint && target && <path d={`M${at} ${cy - 7}l7 7-7 7-7-7Z`} fill="none" stroke="currentColor" strokeWidth="1.7" />}
          </g>
        );
      })}
    </svg>
  );
}

/** `now` is the page clock: with it, a live feed that stops reporting stops looking current instead of freezing at "Now". */
export function FocusTemperatureChart({ model, live, idleTools, now }: { model: FocusChartModel; live: boolean; idleTools: boolean; now?: number }) {
  const [measure, width] = useWidth();
  const reference = live && now !== undefined ? Math.max(model.end, now) : model.end;
  return (
    <figure aria-label="Temperature history in degrees Celsius" className="m-0">
      <figcaption className="flex flex-wrap items-center justify-between gap-x-3 gap-y-1">
        <div className="flex items-center gap-0.5">
          <h2 className="pf-focus-label" style={{ margin: 0 }}>{model.title}</h2>
          <InfoTooltip activation="press" touchTarget label="How to read this chart" className="w-72" content={help(model, idleTools, reference)} />
        </div>
        {model.mode !== 'waiting' && <Key />}
      </figcaption>
      {model.mode === 'waiting' ? (
        <div role="status" className="grid min-h-36 place-content-center gap-1.5 text-center text-sm text-pf-text-secondary">
          <b className="text-base text-pf-text-primary">Waiting for readings</b>
          <span>History starts here when the printer reports.</span>
        </div>
      ) : <>
        <div ref={measure} className={model.mode === 'first' ? 'mx-auto max-w-[340px]' : undefined}>
          <Plot model={model} live={live} width={width} reference={reference} />
        </div>
        <FocusHistoryReadings series={model.series} at={model.end} source={`${model.source} · ${clockSeconds.format(model.end)}`} />
      </>}
    </figure>
  );
}
