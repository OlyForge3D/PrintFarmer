import { StrictMode } from 'react';
import { act, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { PrinterBackend, type Printer, type PrinterSensor } from '@/types/api';
import { PRINTER_TEMPERATURE_HISTORY_MS, usePrinterTemperatureHistory } from '../../hooks/usePrinterTemperatureHistory';

const start = Date.UTC(2026, 0, 5, 10);
const stamp = (offset: number) => new Date(start + offset).toISOString();
function sensor(overrides: Partial<PrinterSensor> = {}): PrinterSensor {
  return {
    id: 'tool:0', displayName: 'Tool 0', kind: 'Nozzle', available: true, lastUpdated: stamp(0),
    readings: [{ quantity: 'Temperature', value: 210.1, unit: 'Celsius' }], ...overrides,
  };
}
function printer(sensors?: PrinterSensor[], overrides: Partial<Printer> = {}): Printer {
  return { id: 'p', name: 'Test printer', backend: PrinterBackend.Moonraker, backendUrl: 'test',
    isOnline: true, isEnabled: true, sensors, hotendTemp: 210.1, ...overrides };
}

describe('in-page fleet temperature history', () => {
  beforeEach(() => { vi.useFakeTimers(); vi.setSystemTime(start); });
  afterEach(() => vi.useRealTimers());

  it('records each sensor observation once, not ticks, replays, legacy fields, or unrelated updates', () => {
    const snapshot = [sensor(), sensor({ id: 'bed', kind: 'Bed', lastUpdated: stamp(-500) })];
    const { result, rerender } = renderHook(({ p }) => usePrinterTemperatureHistory(p, 'p'), {
      initialProps: { p: [printer(snapshot), printer(undefined, { id: 'legacy' })] },
      wrapper: StrictMode,
    });
    expect(result.current.p.map(s => s.observedAt)).toEqual([start, start - 500]);
    expect(result.current.legacy).toBeUndefined();
    act(() => vi.advanceTimersByTime(4_000));
    rerender({ p: [printer(snapshot, { progress: 50 })] });
    expect(result.current.p).toHaveLength(2);
    rerender({ p: [printer([...snapshot])] });
    expect(result.current.p).toHaveLength(2);
    rerender({ p: [printer([sensor({ lastUpdated: stamp(4_000) }), snapshot[1]])] });
    expect(result.current.p.map(s => s.observedAt)).toEqual([start, start - 500, start + 4_000]);
    expect(result.current.p[2].startsSegment).toBe(false);
  });

  it('breaks at missing reports and disconnects; never samples a cached snapshot on reconnect', () => {
    const initial = [sensor()];
    const { result, rerender } = renderHook(({ p }) => usePrinterTemperatureHistory([p], 'p'), { initialProps: { p: printer(initial) } });
    rerender({ p: printer(initial, { isOnline: false }) });
    act(() => vi.advanceTimersByTime(1_000));
    rerender({ p: printer(initial) });
    expect(result.current.p).toHaveLength(1);
    rerender({ p: printer([sensor({ lastUpdated: stamp(500) })]) });
    const disabledSnapshot = [sensor({ lastUpdated: stamp(1_000) })];
    rerender({ p: printer(disabledSnapshot, { isEnabled: false }) });
    act(() => vi.advanceTimersByTime(1_000));
    rerender({ p: printer(disabledSnapshot) });
    expect(result.current.p).toHaveLength(2);
    rerender({ p: printer([sensor({ available: false })]) });
    rerender({ p: printer([sensor({ lastUpdated: stamp(2_000) })]) });
    rerender({ p: printer([]) });
    act(() => vi.advanceTimersByTime(1_000));
    rerender({ p: printer([sensor({ lastUpdated: stamp(3_000) })]) });
    expect(result.current.p.map(s => [s.temperature, s.startsSegment])).toEqual(Array(4).fill([210.1, true]));
  });

  it('keeps readings from a server clock slightly ahead, plots them at receipt, and still ignores replays', () => {
    const { result, rerender } = renderHook(({ lastUpdated }: { lastUpdated: string }) =>
      usePrinterTemperatureHistory([printer([sensor({ lastUpdated })])], 'p'),
    { initialProps: { lastUpdated: stamp(2_000) } });
    expect(result.current.p.map(sample => sample.observedAt)).toEqual([start]);
    act(() => vi.advanceTimersByTime(1_000));
    rerender({ lastUpdated: stamp(2_000) });
    expect(result.current.p).toHaveLength(1);
    rerender({ lastUpdated: stamp(3_000) });
    expect(result.current.p.map(sample => sample.observedAt)).toEqual([start, start + 1_000]);
    rerender({ lastUpdated: stamp(24 * 60 * 60_000) });
    expect(result.current.p).toHaveLength(2);
  });

  it('skips undated readings and uses the sensor’s original observation time on a delayed report', () => {
    const { result, rerender } = renderHook(({ lastUpdated }: { lastUpdated: string | null }) =>
      usePrinterTemperatureHistory([printer([sensor({ lastUpdated })])], 'p'),
    { initialProps: { lastUpdated: null as string | null } });
    expect(result.current).toEqual({});
    rerender({ lastUpdated: stamp(-60_000) });
    expect(result.current.p.map(sample => sample.observedAt)).toEqual([start - 60_000]);
    act(() => vi.advanceTimersByTime(4_000));
    rerender({ lastUpdated: stamp(-60_000) });
    expect(result.current.p).toHaveLength(1);
  });

  it('only buffers while in fleet, even when the caller allocates fresh arrays every render', () => {
    let renders = 0;
    const { result, rerender, unmount } = renderHook(({ focus }: { focus?: string }) => {
      renders++;
      return usePrinterTemperatureHistory([printer([sensor({ lastUpdated: stamp(-500) })])], focus);
    }, { initialProps: {} });
    const empty = result.current;
    expect(renders).toBe(1);
    rerender({});
    act(() => vi.advanceTimersByTime(60_000));
    expect(renders).toBe(2);
    expect(result.current).toBe(empty);
    rerender({ focus: 'p' });
    expect(result.current.p).toHaveLength(1);
    rerender({});
    expect(result.current).toBe(empty);
    unmount();
    expect(vi.getTimerCount()).toBe(0);
  });

  it('rejects invalid/future/expired readings, keeps collecting other printers in Focus, and expires without new data', () => {
    const fleet = [printer([
      sensor({ lastUpdated: 'not a date' }), sensor({ id: 'future', lastUpdated: stamp(20_000) }),
      sensor({ id: 'expired', lastUpdated: stamp(-PRINTER_TEMPERATURE_HISTORY_MS - 1) }),
    ]), printer([sensor()], { id: 'other' })];
    const { result, rerender } = renderHook(({ id }) => usePrinterTemperatureHistory(fleet, id), { initialProps: { id: 'p' } });
    expect(result.current).toEqual({});
    rerender({ id: 'other' });
    expect(result.current.other).toHaveLength(1);
    act(() => vi.advanceTimersByTime(PRINTER_TEMPERATURE_HISTORY_MS + 60_000));
    expect(result.current).toEqual({});
  });
});
