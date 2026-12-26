import type { Printer, PrinterSensor, PrinterTemperatureHistory } from '@/types/api';
import { PRINTER_TEMPERATURE_HISTORY_MS, type PrinterTemperatureHistorySample } from '../hooks/usePrinterTemperatureHistory';
import { getNozzleNames } from './nozzleNames';
import { PRINTER_TEMPERATURE_STALE_AFTER_MS } from './printerTemperatureTelemetry';

export type ChartKind = 'Nozzle' | 'Bed' | 'Chamber';

/** A heater to plot: the active nozzle, any nozzle being heated, the bed and the chamber. */
export interface ChartSensor {
  id: string;
  label: string;
  kind: ChartKind;
  /** Tool number for a multi-nozzle printer; null for Hotend, Bed and Chamber. */
  toolIndex: number | null;
  /** The nozzle the printer reports as the active tool. */
  active: boolean;
}

export interface ChartPoint {
  at: number;
  temperature: number | null;
  target: number | null;
  /** Do not join this point to the previous one. */
  startsSegment: boolean;
}

export interface TracePoint { at: number; value: number }

export interface ChartSeries extends ChartSensor {
  points: ChartPoint[];
  /** Continuous runs of measured values; lines never bridge between runs. */
  measured: TracePoint[][];
  /** Newest measured reading and the target reported with it. */
  latest: { at: number; temperature: number; target: number | null };
}

export interface ChartGap {
  start: number;
  end: number;
  /** The printer reported a disconnect during this gap, as opposed to the cause being unknown. */
  offline: boolean;
}

export interface FocusChartModel {
  /** `waiting`: nothing yet. `first`: one reading per sensor. `history`: at least two readings to draw. */
  mode: 'waiting' | 'first' | 'history';
  title: string;
  series: ChartSeries[];
  start: number;
  end: number;
  gaps: ChartGap[];
  source: 'Printer history' | 'This page';
}

export interface ReadingRow {
  key: string;
  sensorId: string;
  at: number;
  sensor: string;
  temperature: number;
  target: number | null;
}

function finite(value: number | null | undefined): number | null {
  return typeof value === 'number' && Number.isFinite(value) ? value : null;
}

function reading(sensor: PrinterSensor, quantity: 'Temperature' | 'TargetTemperature') {
  return finite(sensor.readings.find(item => item.quantity === quantity)?.value as number | undefined);
}

function toolIndexOf(label: string): number | null {
  const match = /^T(\d+)$/.exec(label);
  return match ? Number(match[1]) : null;
}

/** Active nozzle (or the only nozzle), every nozzle with a positive target, the bed and the chamber. */
export function selectChartSensors(
  printer: Pick<Printer, 'sensors' | 'activeExtruderId'>,
): { sensors: ChartSensor[]; idleTools: boolean } {
  const all = (printer.sensors ?? []).filter(sensor => ['Nozzle', 'Bed', 'Chamber'].includes(sensor.kind));
  const nozzles = all.filter(sensor => sensor.kind === 'Nozzle')
    .sort((a, b) => a.displayName.localeCompare(b.displayName, undefined, { numeric: true }));
  const names = getNozzleNames(nozzles);
  const wanted = nozzles.filter(sensor => nozzles.length === 1 || sensor.id === printer.activeExtruderId ||
    (sensor.available && (reading(sensor, 'TargetTemperature') ?? 0) > 0));
  const sensors: ChartSensor[] = wanted
    .map(sensor => {
      const label = names.get(sensor.id) ?? sensor.id;
      return {
        id: sensor.id, label, kind: 'Nozzle' as const, toolIndex: nozzles.length > 1 ? toolIndexOf(label) : null,
        active: nozzles.length > 1 && sensor.id === printer.activeExtruderId,
      };
    })
    .sort((a, b) => (a.toolIndex ?? 0) - (b.toolIndex ?? 0));
  for (const kind of ['Bed', 'Chamber'] as const) {
    const sensor = all.find(item => item.kind === kind);
    if (sensor) sensors.push({ id: sensor.id, label: kind, kind, toolIndex: null, active: false });
  }
  return { sensors, idleTools: wanted.length < nozzles.length };
}

function storedPoints(history: PrinterTemperatureHistory | undefined, sensorId: string): ChartPoint[] {
  const series = history?.series.find(item => item.sensorId === sensorId);
  if (!series) return [];
  const latestAt = Date.parse(history?.latestSampleAtUtc ?? '');
  const interval = history?.sampleIntervalMilliseconds ?? 0;
  const count = series.temperatures.length;
  const aligned = series.targets.length === count;
  const times = series.sampleTimesUtc?.map(time => Date.parse(time));
  if (times) {
    if (times.length !== count || times.some((time, i) => !Number.isFinite(time) || (i > 0 && time <= times[i - 1]))) return [];
  } else if (!Number.isFinite(latestAt) || !(interval > 0)) {
    return [];
  }
  return series.temperatures.map((temperature, index) => ({
    at: times?.[index] ?? latestAt - (count - 1 - index) * interval,
    temperature: finite(temperature),
    target: aligned ? finite(series.targets[index]) : null,
    startsSegment: index === 0,
  }));
}

/** Samples the page collected after the printer's own history ended; the printer's denser record wins. */
function appendLive(points: ChartPoint[], samples: readonly PrinterTemperatureHistorySample[]) {
  const storedEnd = points.length ? points[points.length - 1].at : null;
  let seam = storedEnd !== null;
  for (const sample of [...samples].sort((a, b) => a.observedAt - b.observedAt)) {
    if (storedEnd !== null && sample.observedAt <= storedEnd) continue;
    // The first collected sample opens a new segment only because collection began; a short seam is continuous.
    const joins = seam && storedEnd !== null && sample.observedAt - storedEnd <= PRINTER_TEMPERATURE_STALE_AFTER_MS;
    points.push({
      at: sample.observedAt, temperature: sample.temperature, target: sample.target,
      startsSegment: joins ? false : sample.startsSegment,
    });
    seam = false;
  }
}

function toSegments(points: readonly ChartPoint[], pick: (point: ChartPoint) => number | null): TracePoint[][] {
  const runs: TracePoint[][] = [];
  let open = false;
  let lastAt = 0;
  for (const point of points) {
    const value = pick(point);
    if (value === null) {
      open = false;
      continue;
    }
    if (!open || point.startsSegment || point.at - lastAt > PRINTER_TEMPERATURE_STALE_AFTER_MS) runs.push([]);
    runs[runs.length - 1].push({ at: point.at, value });
    lastAt = point.at;
    open = true;
  }
  return runs;
}

function gapsOf(runs: readonly TracePoint[][]): { start: number; end: number }[] {
  const gaps: { start: number; end: number }[] = [];
  for (let index = 1; index < runs.length; index++) {
    const start = runs[index - 1][runs[index - 1].length - 1].at;
    const end = runs[index][0].at;
    if (end - start > PRINTER_TEMPERATURE_STALE_AFTER_MS) gaps.push({ start, end });
  }
  return gaps;
}

/** Time with no data for any plotted sensor. One sensor going quiet is not a gap in the printer's record. */
function sharedGaps(series: readonly ChartSeries[]): { start: number; end: number }[] {
  let shared = gapsOf(series[0]?.measured ?? []);
  for (const next of series.slice(1)) {
    const gaps = gapsOf(next.measured);
    shared = shared.flatMap(a => gaps
      .map(b => ({ start: Math.max(a.start, b.start), end: Math.min(a.end, b.end) }))
      .filter(overlap => overlap.end - overlap.start > PRINTER_TEMPERATURE_STALE_AFTER_MS));
  }
  return shared;
}

export function formatSpanTitle(spanMs: number): string {
  const seconds = Math.max(1, Math.round(spanMs / 1_000));
  if (seconds < 60) return seconds === 1 ? 'Last second' : `Last ${seconds} seconds`;
  const minutes = Math.round(seconds / 60);
  return minutes === 1 ? 'Last minute' : `Last ${minutes} minutes`;
}

export function formatGapDuration(ms: number): string {
  const seconds = Math.round(ms / 1_000);
  return seconds < 60 ? `${seconds} s` : `${Math.round(seconds / 60)} min`;
}

export interface BuildChartInput {
  sensors: readonly ChartSensor[];
  /** What the printer kept before this page opened. */
  stored?: PrinterTemperatureHistory;
  /** What this page collected while open. */
  live: readonly PrinterTemperatureHistorySample[];
  /** Times the printer reported a disconnect; a gap that contains one is labelled offline. */
  disconnectedAt?: readonly number[];
}

export function buildFocusChart({ sensors, stored, live, disconnectedAt = [] }: BuildChartInput): FocusChartModel {
  const merged = sensors.map(sensor => {
    const points = storedPoints(stored, sensor.id);
    const fromStored = points.some(point => point.temperature !== null);
    appendLive(points, live.filter(sample => sample.sensorId === sensor.id));
    return { sensor, points, fromStored };
  });
  let end = -Infinity;
  for (const { points } of merged) {
    for (const point of points) if (point.temperature !== null && point.at > end) end = point.at;
  }
  const cutoff = end - PRINTER_TEMPERATURE_HISTORY_MS;
  const series: ChartSeries[] = [];
  let usedStored = false;
  for (const { sensor, points: all, fromStored } of merged) {
    const points = all.filter(point => point.at >= cutoff);
    const measured = toSegments(points, point => point.temperature);
    if (!measured.length) continue;
    const newest = measured[measured.length - 1][measured[measured.length - 1].length - 1];
    const newestPoint = points.find(point => point.at === newest.at)!;
    usedStored ||= fromStored;
    series.push({
      ...sensor, points, measured,
      latest: { at: newest.at, temperature: newest.value, target: newestPoint.target },
    });
  }
  if (!series.length) {
    return { mode: 'waiting', title: 'Temperature history', series, start: 0, end: 0, gaps: [], source: 'This page' };
  }
  const start = Math.min(...series.map(item => item.measured[0][0].at));
  const source = usedStored ? 'Printer history' : 'This page';
  // Nothing to draw until some sensor has two connected readings; a lone reading between gaps is never plotted.
  if (series.every(item => item.measured.every(run => run.length < 2)) || start === end) {
    return { mode: 'first', title: 'Temperature history', series, start: end, end, gaps: [], source };
  }
  const gaps = sharedGaps(series).map(gap => ({
    ...gap,
    // The last sample before a disconnect can predate its detection by up to a stale interval.
    offline: disconnectedAt.some(at => at >= gap.start - PRINTER_TEMPERATURE_STALE_AFTER_MS && at <= gap.end),
  }));
  return { mode: 'history', title: formatSpanTitle(end - start), series, start, end, gaps, source };
}

/** All recorded readings of the plotted sensors, newest first. */
export function listReadings(series: readonly ChartSeries[]): ReadingRow[] {
  const order = new Map(series.map((item, index) => [item.id, index]));
  const rows = series.flatMap(item => item.points.flatMap(point => point.temperature === null ? [] : [{
    key: `${item.id}:${point.at}`, sensorId: item.id, at: point.at, sensor: item.label, temperature: point.temperature,
    target: point.target,
  }]));
  return rows.sort((a, b) => b.at - a.at || order.get(a.sensorId)! - order.get(b.sensorId)!);
}

/**
 * A smooth path through every reading in one run (Steffen's monotone cubic, as d3's curveMonotoneX). It passes
 * exactly through each reading and never rises above or dips below the two readings on either side of a span,
 * so it cannot invent a peak or a dip.
 */
export function smoothPath(points: readonly (readonly [number, number])[]) {
  const f = (n: number) => n.toFixed(2);
  if (points.length < 3) return points.map(([px, py], i) => `${i ? 'L' : 'M'}${f(px)} ${f(py)}`).join('');
  const slope = (i: number) => (points[i + 1][1] - points[i][1]) / (points[i + 1][0] - points[i][0] || 1);
  const tangents = points.map((_, i) => {
    if (i === 0 || i === points.length - 1) return 0;
    const h0 = points[i][0] - points[i - 1][0];
    const h1 = points[i + 1][0] - points[i][0];
    const s0 = slope(i - 1);
    const s1 = slope(i);
    const p = (s0 * h1 + s1 * h0) / (h0 + h1 || 1);
    return (Math.sign(s0) + Math.sign(s1)) * Math.min(Math.abs(s0), Math.abs(s1), 0.5 * Math.abs(p)) || 0;
  });
  const last = points.length - 1;
  tangents[0] = (3 * slope(0) - tangents[1]) / 2;
  tangents[last] = (3 * slope(last - 1) - tangents[last - 1]) / 2;
  let d = `M${f(points[0][0])} ${f(points[0][1])}`;
  for (let i = 0; i < last; i++) {
    const [x0, y0] = points[i];
    const [x1, y1] = points[i + 1];
    const dx = (x1 - x0) / 3;
    d += `C${f(x0 + dx)} ${f(y0 + dx * tangents[i])} ${f(x1 - dx)} ${f(y1 - dx * tangents[i + 1])} ${f(x1)} ${f(y1)}`;
  }
  return d;
}
