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

  it('treats available sensors without a backend timestamp as current readings', () => {
    const [hotend] = getPrinterTemperatureTelemetry({ sensors: [sensor({ lastUpdated: null })] }, 1_000_000);

    expect(hotend).toMatchObject({ current: 247.8, target: 250, state: 'at', updatedAt: null });
  });

  it('does not present an invalid sensor timestamp as a live observation', () => {
    const [hotend] = getPrinterTemperatureTelemetry({ sensors: [sensor({ lastUpdated: 'not a timestamp' })] });
    expect(hotend.state).toBe('stale');
  });

  it('ages undated device readings from the snapshot receipt and rejects a snapshot received offline', () => {
    const snapshot = { sensors: [sensor({ lastUpdated: null })], sensorSnapshotReceivedAt: 1_000_000 };
    expect(getPrinterTemperatureTelemetry(snapshot, 995_000)[0].state).toBe('at');
    expect(getPrinterTemperatureTelemetry(snapshot, 1_045_000)[0]).toMatchObject({ state: 'stale', updatedAt: 1_000_000 });
    expect(getPrinterTemperatureTelemetry({ ...snapshot, sensorSnapshotReceivedAt: null }, 1_000_000)[0].state).toBe('stale');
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
      .toEqual([['tool-1', 'Tool 1']]);
  });

  it('shows a chamber only when the printer reports a chamber sensor', () => {
    const noChamber = getPrinterTemperatureTelemetry({ hotendTemp: 24, bedTemp: 23 }, 1_000_000);

    expect(noChamber.map(({ kind }) => kind)).toEqual(['Nozzle', 'Bed']);
    expect(getTemperaturePlaceholders({ sensors: [] }).map(({ kind }) => kind)).toEqual(['Nozzle', 'Bed']);
    expect(getTemperaturePlaceholders({ sensors: [sensor({ kind: 'Chamber', id: 'c' })] }).map(({ kind }) => kind))
      .toEqual(['Nozzle', 'Bed', 'Chamber']);
  });
});