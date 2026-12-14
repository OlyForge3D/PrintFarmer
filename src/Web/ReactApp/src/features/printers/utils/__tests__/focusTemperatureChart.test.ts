import { describe, expect, it } from 'vitest';
import type { PrinterSensor, PrinterTemperatureHistory } from '@/types/api';
import type { PrinterTemperatureHistorySample } from '../../hooks/usePrinterTemperatureHistory';
import {
  buildFocusChart, formatGapDuration, formatSpanTitle, layoutEndLabels, listReadings, selectChartSensors,
  type ChartSensor,
} from '../focusTemperatureChart';
import { getNozzleNames } from '../nozzleNames';

const t0 = Date.UTC(2026, 0, 5, 11, 30);
const nozzle: ChartSensor = { id: 'extruder', label: 'Hotend', kind: 'Nozzle', toolIndex: null, active: false };
const bed: ChartSensor = { id: 'heater_bed', label: 'Bed', kind: 'Bed', toolIndex: null, active: false };

function sample(sensorId: string, at: number, temperature: number, target: number | null = null, startsSegment = false): PrinterTemperatureHistorySample {
  return { sensorId, sensorName: sensorId, kind: sensorId === 'heater_bed' ? 'Bed' : 'Nozzle', observedAt: at, temperature, target, startsSegment };
}

function heater(id: string, kind: PrinterSensor['kind'], displayName: string, target?: number, available = true): PrinterSensor {
  return {
    id, kind, displayName, available, lastUpdated: new Date(t0).toISOString(),
    readings: [{ quantity: 'Temperature', value: 100, unit: 'Celsius' },
      ...(target === undefined ? [] : [{ quantity: 'TargetTemperature' as const, value: target, unit: 'Celsius' as const }])],
  };
}

function stored(count: number, sensorId = 'extruder', targets: (number | null)[] | 'none' = 'none'): PrinterTemperatureHistory {
  return {
    latestSampleAtUtc: new Date(t0).toISOString(), sampleIntervalMilliseconds: 1_000,
    series: [{
      sensorId, displayName: sensorId, kind: sensorId === 'heater_bed' ? 'Bed' : 'Nozzle',
      temperatures: Array.from({ length: count }, (_, i) => 200 + i / 10), targets: targets === 'none' ? [] : targets,
    }],
  };
}

describe('getNozzleNames', () => {
  it('calls a lone nozzle Hotend and numbers several by the tool in their ids', () => {
    expect([...getNozzleNames([{ id: 'extruder', displayName: 'Extruder' }])]).toEqual([['extruder', 'Hotend']]);
    expect([...getNozzleNames(['extruder', 'extruder1', 'extruder3'].map(id => ({ id, displayName: id })))].map(([, name]) => name))
      .toEqual(['T0', 'T1', 'T3']);
    expect([...getNozzleNames([{ id: 'tool-2', displayName: 'Tool 2' }, { id: 'T0', displayName: 'T0' }])].map(([, name]) => name))
      .toEqual(['T2', 'T0']);
  });

  it('keeps the reported names when ids carry no tool number, and falls back to ids when names collide', () => {
    expect([...getNozzleNames([{ id: 'left', displayName: 'Left' }, { id: 'right', displayName: 'Right' }])].map(([, name]) => name))
      .toEqual(['Left', 'Right']);
    expect([...getNozzleNames([{ id: 'a', displayName: 'Nozzle' }, { id: 'b', displayName: 'Nozzle' }])].map(([, name]) => name))
      .toEqual(['a', 'b']);
  });
});

describe('selectChartSensors', () => {
  it('plots the active tool, any tool with a positive target, the bed and the chamber; idle tools stay in the gauges', () => {
    const { sensors, idleTools } = selectChartSensors({
      activeExtruderId: 'extruder',
      sensors: [
        heater('extruder3', 'Nozzle', 'Extruder 3', 0), heater('extruder2', 'Nozzle', 'Extruder 2', 235),
        heater('extruder1', 'Nozzle', 'Extruder 1', 0), heater('extruder', 'Nozzle', 'Extruder', 260),
        heater('chamber', 'Chamber', 'Chamber'), heater('heater_bed', 'Bed', 'Heater Bed', 110),
      ],
    });
    expect(sensors.map(({ label, active }) => [label, active])).toEqual([
      ['T0', true], ['T2', false], ['Bed', false], ['Chamber', false],
    ]);
    expect(idleTools).toBe(true);
  });

  it('always plots a single nozzle as Hotend, and ignores a heating target on an unavailable sensor', () => {
    const single = selectChartSensors({ sensors: [heater('extruder', 'Nozzle', 'Extruder', 0)] });
    expect(single.sensors.map(({ label }) => label)).toEqual(['Hotend']);
    expect(single.idleTools).toBe(false);
    const stale = selectChartSensors({ sensors: [heater('extruder', 'Nozzle', 'Extruder', 200, false), heater('extruder1', 'Nozzle', 'Extruder 1', 0)] });
    expect(stale.sensors).toEqual([]);
  });
});

describe('buildFocusChart', () => {
  it('waits when nothing was reported and shows one reading per sensor as the first reading', () => {
    expect(buildFocusChart({ sensors: [nozzle], live: [] })).toMatchObject({ mode: 'waiting', title: 'Temperature history', series: [] });
    const first = buildFocusChart({ sensors: [nozzle, bed], live: [sample('extruder', t0, 22.1), sample('heater_bed', t0 + 400, 21.4)] });
    expect(first).toMatchObject({ mode: 'first', title: 'First reading', source: 'This page', end: t0 + 400 });
    expect(first.series.map(series => series.latest.temperature)).toEqual([22.1, 21.4]);
  });

  it('starts from the printer’s own history, spans its real length, and continues with this page’s readings', () => {
    const chart = buildFocusChart({
      sensors: [nozzle], stored: stored(1200, 'extruder', Array(1200).fill(260)),
      live: [
        sample('extruder', t0 - 5_000, 999),
        sample('extruder', t0 + 1_000, 320, 260, true),
        sample('extruder', t0 + 2_000, 321, 260),
      ],
    });
    expect(chart).toMatchObject({ mode: 'history', title: 'Last 20 minutes', source: 'Printer history' });
    const [series] = chart.series;
    // The first collected sample opens a segment only because collection began; a short seam stays continuous.
    expect(series.measured).toHaveLength(1);
    expect(series.measured[0]).toHaveLength(1202);
    expect(series.measured[0].some(point => point.value === 999)).toBe(false);
    expect(series.latest).toEqual({ at: t0 + 2_000, temperature: 321, target: 260 });
    expect(series.targets).toHaveLength(1);
  });

  it('keeps only the last 30 minutes', () => {
    const live = Array.from({ length: 241 }, (_, i) => sample('extruder', t0 - 40 * 60_000 + i * 10_000, 50 + i));
    const chart = buildFocusChart({ sensors: [nozzle], live });
    expect(chart.title).toBe('Last 30 minutes');
    expect(chart.start).toBe(chart.end - 30 * 60_000);
  });

  it('never bridges a gap, and labels it offline only when a disconnect was reported inside it', () => {
    const before = Array.from({ length: 11 }, (_, i) => i * 1_000);
    const after = Array.from({ length: 11 }, (_, i) => 190_000 + i * 1_000);
    const live = [...before, ...after].flatMap((offset, i) => [
      sample('extruder', t0 + offset, 250, 250, i === 11),
      sample('heater_bed', t0 + offset, 80, 80, i === 11),
    ]);
    const unknown = buildFocusChart({ sensors: [nozzle, bed], live });
    expect(unknown.series.every(series => series.measured.length === 2 && series.targets.length === 2)).toBe(true);
    expect(unknown.gaps).toEqual([{ start: t0 + 10_000, end: t0 + 190_000, offline: false }]);
    expect(buildFocusChart({ sensors: [nozzle, bed], live, disconnectedAt: [t0 + 12_000] }).gaps[0].offline).toBe(true);
    expect(buildFocusChart({ sensors: [nozzle, bed], live, disconnectedAt: [t0 + 400_000] }).gaps[0].offline).toBe(false);
    expect(formatGapDuration(180_000)).toBe('3 min');
  });

  it('breaks target lines wherever the printer recorded no temperature', () => {
    const history: PrinterTemperatureHistory = {
      latestSampleAtUtc: new Date(t0).toISOString(), sampleIntervalMilliseconds: 1_000,
      series: [{
        sensorId: 'extruder', displayName: 'extruder', kind: 'Nozzle',
        temperatures: [...Array<number | null>(40).fill(250), ...Array<number | null>(60).fill(null), ...Array<number | null>(40).fill(250)],
        targets: Array<number | null>(140).fill(250),
      }],
    };
    const [series] = buildFocusChart({ sensors: [nozzle], stored: history, live: [] }).series;
    expect(series.measured).toHaveLength(2);
    expect(series.targets).toHaveLength(2);
  });

  it('does not mark a gap in the printer’s record when only one sensor went quiet', () => {
    const live = Array.from({ length: 31 }, (_, i) => i * 10_000).flatMap(offset => [
      ...(offset > 60_000 && offset < 200_000 ? [] : [sample('extruder', t0 + offset, 250)]),
      sample('heater_bed', t0 + offset, 80),
    ]);
    const chart = buildFocusChart({ sensors: [nozzle, bed], live });
    expect(chart.series[0].measured).toHaveLength(2);
    expect(chart.gaps).toEqual([]);
  });

  it('draws a target only while positive but still lists a target of zero as recorded', () => {
    const chart = buildFocusChart({
      sensors: [nozzle], live: [sample('extruder', t0, 61, 0), sample('extruder', t0 + 1_000, 60, 0), sample('extruder', t0 + 2_000, 59, null)],
    });
    expect(chart.series[0].targets).toEqual([]);
    expect(listReadings(chart.series).map(row => row.target)).toEqual([null, 0, 0]);
  });

  it('lists readings newest first with plotted sensors in chart order', () => {
    const chart = buildFocusChart({
      sensors: [nozzle, bed], live: [sample('heater_bed', t0, 20), sample('extruder', t0, 30), sample('extruder', t0 - 1_000, 29)],
    });
    expect(listReadings(chart.series).map(row => [row.sensor, row.at - t0])).toEqual([['Hotend', 0], ['Bed', 0], ['Hotend', -1_000]]);
  });
});

describe('formatSpanTitle', () => {
  it.each([
    [45_000, 'Last 45 seconds'], [1_000, 'Last second'], [59_600, 'Last minute'], [120_000, 'Last 2 minutes'], [1_199_000, 'Last 20 minutes'],
  ])('%d ms is %s', (span, title) => expect(formatSpanTitle(span)).toBe(title));
});

describe('layoutEndLabels', () => {
  it('separates labels that would overlap about their shared centre without moving the readings', () => {
    const labels = layoutEndLabels([
      { cy: 105, target: false }, { cy: 100, target: false }, { cy: 100, target: true }, { cy: 190, target: false },
    ], 200);
    expect(labels.map(label => label.cy)).toEqual([100, 100, 105, 190]);
    expect(labels.map(label => label.target)).toEqual([true, false, false, false]);
    expect(labels.map(label => label.ly)).toEqual([81.5, 102.5, 123.5, 190]);
  });

  it('keeps labels inside the plot', () => {
    const labels = layoutEndLabels([{ cy: 4, target: false }, { cy: 6, target: false }, { cy: 199, target: false }, { cy: 200, target: true }], 200);
    expect(labels[0].ly).toBeGreaterThanOrEqual(11);
    expect(labels[3].ly).toBeLessThanOrEqual(202);
    expect(labels[3].ly - labels[2].ly).toBeGreaterThanOrEqual(21);
  });
});
