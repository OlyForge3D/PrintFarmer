import { describe, expect, it } from 'vitest';
import type { PrinterSensor } from '@/types/api';
import {
  getOtherNozzleTemperatures,
  getPrinterTemperatureTelemetry,
  getTemperaturePlaceholders,
} from '../printerTemperatureTelemetry';

function sensor(overrides: Partial<PrinterSensor> = {}): PrinterSensor {
  return {
    id: 'nozzle',
    displayName: 'Nozzle',
    kind: 'Nozzle',
    readings: [
      { quantity: 'Temperature', value: 247.8, unit: 'Celsius' },
      { quantity: 'TargetTemperature', value: 250, unit: 'Celsius' },
    ],
    available: true,
    lastUpdated: new Date(1_000_000).toISOString(),
    ...overrides,
  };
}

describe('printer temperature telemetry', () => {
  it('uses the measured PCL nozzle and bed observations to show live targets', () => {
    const measured = getPrinterTemperatureTelemetry({
      hotendTemp: 91, hotendTarget: 215, bedTemp: 86.6, bedTarget: 90,
      sensors: [
        sensor({ id: 'extruder', readings: [
          { quantity: 'Temperature', value: 91, unit: 'Celsius' },
          { quantity: 'TargetTemperature', value: 215, unit: 'Celsius' },
        ] }),
        sensor({ id: 'bed', kind: 'Bed', displayName: 'Bed', readings: [
          { quantity: 'Temperature', value: 86.6, unit: 'Celsius' },
          { quantity: 'TargetTemperature', value: 90, unit: 'Celsius' },
        ] }),
      ],
    }, 1_001_000);

    expect(measured.slice(0, 2)).toMatchObject([
      { current: 91, target: 215, state: 'heating' },
      { current: 86.6, target: 90, state: 'heating' },
    ]);
  });

  it('marks old timestamped readings stale and hides values from unavailable sensors', () => {
    const now = 1_000_000 + 31_000;
    const readings = getPrinterTemperatureTelemetry({
      activeExtruderId: 'nozzle',
      sensors: [
        sensor(),
        sensor({
          id: 'bed',
          displayName: 'Bed',
          kind: 'Bed',
          lastUpdated: new Date(now).toISOString(),
          readings: [
            { quantity: 'Temperature', value: 80, unit: 'Celsius' },
            { quantity: 'TargetTemperature', value: 80, unit: 'Celsius' },
          ],
        }),
        sensor({ id: 'chamber', displayName: 'Chamber', kind: 'Chamber', available: false }),
      ],
    }, now);

    expect(readings.map(({ id, state, current }) => [id, state, current])).toEqual([
      ['nozzle', 'stale', 247.8],
      ['bed', 'at', 80],
      ['chamber', 'missing', null],
    ]);
  });

  it('does not present undated sensors or bare scalar DTOs as live without an observation receipt', () => {
    const [hotend] = getPrinterTemperatureTelemetry({ sensors: [sensor({ lastUpdated: null })] }, 1_000_000);

    expect(hotend).toMatchObject({ current: 247.8, target: 250, state: 'stale', updatedAt: null });
    expect(getPrinterTemperatureTelemetry({ bedTemp: 60, bedTarget: 60 }, 1_000_000)[0])
      .toMatchObject({ current: 60, state: 'stale', updatedAt: null });
  });

  it('does not present an invalid sensor timestamp as a live observation', () => {
    const [hotend] = getPrinterTemperatureTelemetry({ sensors: [sensor({ lastUpdated: 'not a timestamp' })] });
    expect(hotend.state).toBe('stale');
  });

  it('ages a device reading from its own measurement, not from snapshot delivery', () => {
    const snapshot = { sensors: [sensor()] };
    expect(getPrinterTemperatureTelemetry(snapshot, 995_000)[0].state).toBe('at');
    expect(getPrinterTemperatureTelemetry(snapshot, 1_045_000)[0]).toMatchObject({ state: 'stale', updatedAt: 1_000_000 });
  });

  it('selects the active nozzle, bed and chamber, and exposes other nozzles separately', () => {
    const printer = {
      activeExtruderId: 'tool-2',
      sensors: [
        sensor({ id: 'tool-1', displayName: 'Tool 1' }),
        sensor({ id: 'tool-2', displayName: 'Tool 2' }),
        sensor({ id: 'bed', displayName: 'Bed', kind: 'Bed' }),
        sensor({ id: 'chamber', displayName: 'Chamber', kind: 'Chamber' }),
      ],
    };

    expect(getPrinterTemperatureTelemetry(printer, 1_000_000).map(({ id }) => id))
      .toEqual(['tool-2', 'bed', 'chamber']);
    expect(getOtherNozzleTemperatures(printer, 1_000_000).map(({ id, label }) => [id, label]))
      .toEqual([['tool-1', 'T1']]);
  });

  it.each([undefined, null, 'unmatched'])('does not substitute any nozzle for an unknown active identity (%s)', activeExtruderId => {
    const printer = { activeExtruderId, hotendTemp: 250, sensors: [
      sensor({ id: 'tool-1', displayName: 'Tool 1' }), sensor({ id: 'tool-0', displayName: 'Tool 0' }),
    ] };
    expect(getPrinterTemperatureTelemetry(printer, 1_000_000)[0]).toMatchObject({ state: 'unknown-tool', current: null, target: null });
    expect(getOtherNozzleTemperatures(printer, 1_000_000).map(({ id }) => id)).toEqual(['tool-0', 'tool-1']);
  });

  it('disambiguates identical nozzle names using the reported ids', () => {
    const printer = { activeExtruderId: 'T1', sensors: [sensor({ id: 'T0' }), sensor({ id: 'T1' })] };
    expect(getPrinterTemperatureTelemetry(printer, 1_000_000)[0]).toMatchObject({ label: 'T1', activeTool: true });
    expect(getOtherNozzleTemperatures(printer, 1_000_000)[0]).toMatchObject({ label: 'T0' });
  });

  it.each([24, 200])('does not infer a missing target from a %d degree reading', current => {
    const source = { hotendTemp: current, hotendObservedAtUtc: new Date(1_000_000).toISOString() };
    expect(getPrinterTemperatureTelemetry(source, 1_000_000)[0]).toMatchObject({ target: null, state: 'unknown-target' });
    expect(getPrinterTemperatureTelemetry({ ...source, hotendTarget: 0 }, 1_000_000)[0])
      .toMatchObject({ target: 0, state: current === 24 ? 'off' : 'cooling' });
  });

  it('shows a chamber only when the printer reports a chamber sensor', () => {
    const noChamber = getPrinterTemperatureTelemetry({ hotendTemp: 24, bedTemp: 23 }, 1_000_000);

    expect(noChamber.map(({ kind }) => kind)).toEqual(['Nozzle', 'Bed']);
    expect(getTemperaturePlaceholders({ sensors: [] }).map(({ kind }) => kind)).toEqual(['Nozzle', 'Bed']);
    expect(getTemperaturePlaceholders({ sensors: [sensor({ kind: 'Chamber', id: 'c' })] }).map(({ kind }) => kind))
      .toEqual(['Nozzle', 'Bed', 'Chamber']);
  });
});