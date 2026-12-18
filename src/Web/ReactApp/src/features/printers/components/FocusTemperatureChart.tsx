import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type PointerEvent } from 'react';
import { InfoTooltip } from '@/common/components/ui/InfoTooltip';
import {
  formatGapDuration,
  type ChartGap, type ChartSeries, type FocusChartModel, type TracePoint,
} from '@/features/printers/utils/focusTemperatureChart';
import { PRINTER_TEMPERATURE_STALE_AFTER_MS } from '@/features/printers/utils/printerTemperatureTelemetry';
import { FocusHistoryReadings } from './FocusHistoryReadings';

const clock = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit' });
const clockSeconds = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit', second: '2-digit' });
const toneByTool = ['text-pf-warning', 'text-pf-series-t1', 'text-pf-series-t2', 'text-pf-series-t3'];
const PANEL_FILL = 'var(--pf-bg-0)';
const PLOT_LEFT = 39;

interface Reading { at: number; temperature: number; target: number | null }

function tone(series: ChartSeries) {
  if (series.kind === 'Bed') return 'text-pf-series-bed';
  if (series.kind === 'Chamber') return 'text-pf-series-chamber';
  return toneByTool[(series.toolIndex ?? 0) % toneByTool.length];
}

// Each series also has its own line pattern, so it never depends on colour alone (WCAG 1.4.1): several theme
// palettes put Bed and Chamber, or tools, within a hue a colour-blind reader cannot tell apart. Like the colours,
// patterns repeat after four tools. Only Chamber's dots use round caps; on dashes they would close the gaps.
const dashByTool = [undefined, '12 4 2 4', '4 4', '12 4 2 4 2 4'];

function seriesDash(series: ChartSeries) {
  if (series.kind === 'Bed') return '9 5';
  if (series.kind === 'Chamber') return '0.1 5.5';
  return dashByTool[(series.toolIndex ?? 0) % dashByTool.length];
}

function seriesCap(series: ChartSeries) {
  return series.kind === 'Chamber' ? 'round' : 'butt';
}

/** 30 units long, so the legend and tooltip both show where T1's and T3's patterns differ. */
function Swatch({ series }: { series: ChartSeries }) {
  return (
    <svg aria-hidden="true" data-swatch={series.id} viewBox="0 0 32 10" width="32" height="10" className={`${tone(series)} shrink-0`}>
      <path d="M1 5H31" stroke="currentColor" strokeWidth="2.4" strokeLinecap={seriesCap(series)} strokeDasharray={seriesDash(series)} fill="none" />
    </svg>
  );
}

function degreesCelsius(value: number) {
  return `${Number(value.toFixed(1))} degrees Celsius`;
}

function spokenTarget(target: number | null) {
  return target === null ? 'no target reported'
    : target > 0 ? `target ${degreesCelsius(target)}` : 'target 0 degrees Celsius, heater off';
}

function stale(series: ChartSeries, reference: number) {
  return reference - series.latest.at > PRINTER_TEMPERATURE_STALE_AFTER_MS;
}

/**
 * What a sensor reported at `at`: its newest reading at or before then, with the target recorded alongside it,
 * while that reading is still current. Nothing is carried across a gap or past a stall.
 */
function readingAt(series: ChartSeries, at: number): Reading | null {
  const { points } = series;
  let low = 0;
  let high = points.length - 1;
  let found = -1;
  while (low <= high) {
    const mid = (low + high) >> 1;
    if (points[mid].at <= at) {
      found = mid;
      low = mid + 1;
    } else {
      high = mid - 1;
    }
  }
  const point = points[found];
  return point && point.temperature !== null && at - point.at <= PRINTER_TEMPERATURE_STALE_AFTER_MS
    ? { at: point.at, temperature: point.temperature, target: point.target } : null;
}

/** Index of the time closest to `at`; the earlier one wins a tie. */
function nearest(times: readonly number[], at: number) {
  let low = 0;
  let high = times.length - 1;
  while (low < high) {
    const mid = (low + high) >> 1;
    if (times[mid] < at) low = mid + 1;
    else high = mid;
  }
  return low > 0 && at - times[low - 1] <= times[low] - at ? low - 1 : low;
}

function shortReading(reading: Reading | null) {
  if (!reading) return '—';
  const measured = reading.temperature.toFixed(1);
  return reading.target === null ? `${measured}°C` : `${measured} / ${Number(reading.target.toFixed(1))}°C`;
}

/** `reference` is passed only for the newest time, where a reading the page clock has outlived is named as such. */
function spokenReadings(series: readonly ChartSeries[], at: number, reference?: number) {
  const readings = series.map(item => {
    const reading = readingAt(item, at);
    if (!reading) return `${item.label}: no reading.`;
    const outlived = reference !== undefined && reference - reading.at > PRINTER_TEMPERATURE_STALE_AFTER_MS ? ', no longer current' : '';
    return `${item.label}: ${reading.temperature.toFixed(1)} degrees Celsius, ${spokenTarget(reading.target)}${outlived}.`;
  });
  return [`${clockSeconds.format(at)}.`, ...readings].join(' ');
}

function describe(model: FocusChartModel, reference: number) {
  const gaps = model.gaps.map(gap => `${gap.offline ? 'Printer offline' : 'No data'} between ${clock.format(gap.start)} and ${clock.format(gap.end)}.`);
  const readings = model.series.map(series => {
    const { label, latest } = series;
    if (stale(series, reference)) {
      return `${label}: last reported ${latest.temperature.toFixed(1)} degrees Celsius at ${clock.format(latest.at)}, no longer current.`;
    }
    return `${label}: ${latest.temperature.toFixed(1)} degrees Celsius, ${spokenTarget(latest.target)}.`;
  });
  return [...gaps, ...readings, 'See recorded readings for all values.'].join(' ');
}

function help(model: FocusChartModel, idleTools: boolean) {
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
  if (model.mode !== 'waiting') {
    lines.push('Point at or tap the chart, or focus it and use the arrow keys, to read every sensor and its target at one time.');
  }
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

function Legend({ series, first }: { series: readonly ChartSeries[]; first: boolean }) {
  return (
    <ul aria-label="Chart legend" style={first ? undefined : { paddingLeft: PLOT_LEFT }}
      className={`m-0 mt-1 flex list-none flex-wrap gap-x-4 gap-y-1 p-0 text-xs text-pf-text-secondary ${first ? 'justify-center' : ''}`}>
      {series.map(item => (
        <li key={item.id} className="inline-flex items-center gap-1.5">
          <Swatch series={item} />
          {item.label}
        </li>
      ))}
    </ul>
  );
}

function Plot({ model, live, width, reference }: { model: FocusChartModel; live: boolean; width: number; reference: number }) {
  const hatch = useId();
  const tip = useRef<HTMLDivElement>(null);
  const [selectedAt, setSelectedAt] = useState<number | null>(null);
  const [dragging, setDragging] = useState(false);
  const [focused, setFocused] = useState(false);
  // After Escape, hovering stays quiet until the mouse leaves, comes back in or clicks. A ref, because a mouse's
  // enter and first move arrive together, before React re-renders.
  const muted = useRef(false);
  const times = useMemo(
    () => [...new Set(model.series.flatMap(series => series.measured.flat().map(point => point.at)))].sort((a, b) => a - b),
    [model.series],
  );
  const narrow = width < 470;
  const small = width < 315;
  const first = model.mode === 'first';
  const multi = model.series.some(series => series.toolIndex !== null);
  const height = first ? 179 : multi ? 224 : 207;
  const x0 = PLOT_LEFT;
  const x1 = first ? width - 127 : width - 12;
  const top = 17;
  const bottom = height - 32;
  const span = model.end - model.start;
  // Targets still set the scale, so a heater warming up does not rescale the chart when it reaches its target.
  const peak = Math.max(0, ...model.series.flatMap(series => series.points.flatMap(point => [point.temperature ?? 0, point.target ?? 0])));
  const yMax = Math.max(100, Math.ceil(peak / 100) * 100);
  const x = (at: number) => first ? x1 : x0 + ((x1 - x0) * (at - model.start)) / span;
  const y = (value: number) => bottom - ((bottom - top) * value) / yMax;
  const gridValues = Array.from({ length: Math.floor(yMax / (yMax > 400 ? 200 : 100)) + 1 }, (_, index) => index * (yMax > 400 ? 200 : 100));
  const ticks = span >= 20 * 60_000 ? 4 : 3;

  const last = times.length - 1;
  const index = selectedAt === null ? null : nearest(times, selectedAt);
  const at = index === null ? null : times[index];
  const guide = at === null ? null : x(at);

  // A hover tooltip has no focus to receive Escape, so it listens on the document while shown.
  useEffect(() => {
    if (selectedAt === null || focused) return;
    const dismiss = (event: globalThis.KeyboardEvent) => {
      if (event.key !== 'Escape') return;
      setSelectedAt(null);
      muted.current = true;
    };
    document.addEventListener('keydown', dismiss);
    return () => document.removeEventListener('keydown', dismiss);
  }, [selectedAt, focused]);

  // Beside the guide, on the side with room; never past the chart's edges on a narrow phone.
  useLayoutEffect(() => {
    const node = tip.current;
    if (!node || guide === null) return;
    const available = node.parentElement?.clientWidth || width;
    const position = (guide * available) / width;
    const tipWidth = node.offsetWidth;
    const right = position + 12;
    const left = position - 12 - tipWidth;
    const fitsRight = right + tipWidth <= available;
    const fitsLeft = left >= 0;
    const preferRight = guide < width / 2 ? fitsRight || !fitsLeft : !fitsLeft && fitsRight;
    node.style.left = `${Math.max(0, Math.min(preferRight ? right : left, available - tipWidth))}px`;
  });

  const line = (points: readonly TracePoint[]) => points.map((point, i) => `${i ? 'L' : 'M'}${x(point.at).toFixed(2)} ${y(point.value).toFixed(2)}`).join('');

  function pick(event: PointerEvent<HTMLDivElement>) {
    const rect = event.currentTarget.getBoundingClientRect();
    const position = (event.clientX - rect.left) * (width / (rect.width || width));
    setSelectedAt(times[nearest(times, first ? model.end : model.start + ((position - x0) / (x1 - x0)) * span)]);
  }

  function step(event: KeyboardEvent<HTMLDivElement>) {
    if (event.key === 'Escape') {
      if (selectedAt !== null) {
        event.preventDefault();
        setSelectedAt(null);
        muted.current = true;
      }
      return;
    }
    const current = index ?? last;
    const page = Math.max(1, Math.round(times.length / 10));
    const moves: Record<string, number> = {
      ArrowLeft: current - 1, ArrowDown: current - 1, ArrowRight: current + 1, ArrowUp: current + 1,
      PageDown: current - page, PageUp: current + page, Home: 0, End: last,
    };
    if (!(event.key in moves)) return;
    event.preventDefault();
    setSelectedAt(times[Math.min(last, Math.max(0, moves[event.key]))]);
  }

  function tick(i: number) {
    if (narrow && i > 0 && i < ticks && (small || ticks === 3 || i !== Math.floor(ticks / 2))) return null;
    const time = model.start + (span * i) / ticks;
    const anchor = i === 0 ? 'start' : i === ticks ? 'end' : 'middle';
    const text = i === ticks ? (live && reference - model.end <= PRINTER_TEMPERATURE_STALE_AFTER_MS ? 'Now' : clock.format(model.end))
      : span < 60_000 ? `−${Math.round((model.end - time) / 1_000)} s` : clock.format(time);
    return <text key={i} x={x(time)} y={bottom + 25} textAnchor={anchor} className="fill-pf-text-secondary font-mono text-xs">{text}</text>;
  }

  function band(gap: ChartGap, i: number) {
    const left = x(gap.start);
    const right = x(gap.end);
    const mid = (left + right) / 2;
    const name = gap.offline ? 'Offline' : 'No data';
    const primary = narrow && gap.offline ? formatGapDuration(gap.end - gap.start) : name;
    const secondary = !narrow || !gap.offline ? (gap.offline ? formatGapDuration(gap.end - gap.start) : null) : null;
    const boxWidth = narrow ? Math.max(42, primary.length * 7 + 8) : 62;
    return (
      <g key={i} data-testid="chart-gap">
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
    <div className="relative">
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
          {Array.from({ length: ticks + 1 }, (_, i) => tick(i))}
          {model.gaps.map(band)}
        </>}
        {model.series.map(series => (
          <g key={series.id} data-series={series.id} className={tone(series)}>
            {series.measured.map(run => run.length > 1
              ? <path key={run[0].at} d={line(run)} fill="none" stroke="currentColor" strokeWidth="2.8" strokeLinejoin="round"
                strokeLinecap={seriesCap(series)} strokeDasharray={seriesDash(series)} />
              : <circle key={run[0].at} cx={x(run[0].at)} cy={y(run[0].value)} r="2.4" fill="currentColor" />)}
          </g>
        ))}
        {model.series.map(series => (
          <circle key={series.id} data-series-end={series.id} className={tone(series)}
            cx={x(series.latest.at)} cy={y(series.latest.temperature)} r="3.6" fill="currentColor" />
        ))}
        {guide !== null && <line data-testid="chart-guide" x1={guide} x2={guide} y1={top} y2={bottom} stroke="currentColor" className="text-pf-text-secondary" />}
      </svg>
      <div
        role="slider" tabIndex={0} aria-label="Readings at a time" aria-orientation="horizontal"
        aria-valuemin={0} aria-valuemax={last} aria-valuenow={index ?? last} aria-valuetext={spokenReadings(model.series, at ?? times[last], (index ?? last) === last ? reference : undefined)}
        className="absolute inset-0 touch-pan-y rounded-sm focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-pf-accent"
        onFocus={() => {
          setFocused(true);
          setSelectedAt(current => current ?? times[last]);
        }}
        onBlur={() => {
          setFocused(false);
          setSelectedAt(null);
        }}
        onKeyDown={step}
        onPointerEnter={event => {
          // Escape quiets only the hover it put away; a mouse coming back in is a new hover.
          if (event.pointerType === 'mouse') muted.current = false;
        }}
        onPointerDown={event => {
          if (event.pointerType === 'mouse') {
            // A click chooses the time under the pointer, even after Escape quieted the hover.
            muted.current = false;
            pick(event);
            return;
          }
          event.currentTarget.setPointerCapture?.(event.pointerId);
          setDragging(true);
          pick(event);
        }}
        onPointerMove={event => {
          if (event.pointerType === 'mouse' ? !muted.current : dragging) pick(event);
        }}
        onPointerUp={event => {
          if (event.pointerType === 'mouse' || !dragging) return;
          setDragging(false);
          // A tap keeps its reading; focusing the chart lets a tap anywhere else put it away. The ring is for keyboard users.
          event.currentTarget.focus({ preventScroll: true, focusVisible: false } as FocusOptions);
        }}
        onPointerCancel={event => {
          if (event.pointerType === 'mouse') return;
          // The finger became a page scroll, so it never chose a reading.
          setDragging(false);
          setSelectedAt(null);
        }}
        onPointerLeave={event => {
          if (event.pointerType !== 'mouse') return;
          muted.current = false;
          // A reading the keyboard or a click put up stays until Escape or focus moves.
          if (!focused) setSelectedAt(null);
        }}
      />
      {at !== null && guide !== null && (
        <div ref={tip} aria-hidden="true" data-testid="chart-tooltip" style={{ top }}
          className="pointer-events-none absolute z-10 max-w-full rounded-md border border-pf-border bg-pf-bg-1 px-2.5 py-2 text-xs shadow-md">
          <div className="mb-1 font-mono text-pf-text-secondary">{clockSeconds.format(at)}</div>
          {model.series.map(series => (
            <div key={series.id} className="flex items-center gap-2 whitespace-nowrap">
              <Swatch series={series} />
              <span className="min-w-0 truncate text-pf-text-secondary">{series.label}</span>
              <span className="ml-auto pl-3 font-semibold tabular-nums text-pf-text-primary">{shortReading(readingAt(series, at))}</span>
            </div>
          ))}
        </div>
      )}
    </div>
  );
}

/** `now` is the page clock: with it, a live feed that stops reporting stops looking current instead of freezing at "Now". */
export function FocusTemperatureChart({ model, live, idleTools, now }: { model: FocusChartModel; live: boolean; idleTools: boolean; now?: number }) {
  const [measure, width] = useWidth();
  const reference = live && now !== undefined ? Math.max(model.end, now) : model.end;
  return (
    <figure aria-label="Temperature history in degrees Celsius" className="m-0">
      <figcaption className="flex items-center gap-0.5">
        <h2 className="pf-focus-label" style={{ margin: 0 }}>{model.title}</h2>
        <InfoTooltip activation="press" touchTarget label="How to read this chart" className="w-72" content={help(model, idleTools)} />
      </figcaption>
      {model.mode === 'waiting' ? (
        <div role="status" className="grid min-h-36 place-content-center gap-1.5 text-center text-sm text-pf-text-secondary">
          <b className="text-base text-pf-text-primary">Waiting for readings</b>
          <span>History starts here when the printer reports.</span>
        </div>
      ) : <>
        <div ref={measure} className={model.mode === 'first' ? 'mx-auto max-w-[340px]' : undefined}>
          <Plot model={model} live={live} width={width} reference={reference} />
          <Legend series={model.series} first={model.mode === 'first'} />
        </div>
        <FocusHistoryReadings series={model.series} at={model.end} source={`${model.source} · ${clockSeconds.format(model.end)}`} />
      </>}
    </figure>
  );
}