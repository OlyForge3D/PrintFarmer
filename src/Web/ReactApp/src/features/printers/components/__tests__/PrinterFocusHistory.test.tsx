import { StrictMode } from 'react';
import { act, fireEvent, render, renderHook, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { PrinterBackend, type Printer, type PrinterSensor } from '@/types/api';
import { PRINTER_TEMPERATURE_HISTORY_MS, usePrinterTemperatureHistory } from '../../hooks/usePrinterTemperatureHistory';
import { PrinterTemperatureTrend } from '../PrinterTemperatureTrend';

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

  it('plots isolated observations and splits both measured and target lines without bridging missing targets', () => {
    const offsets = [-90_000, -89_000, -88_000, -87_000, -86_000, -1_000];
    const samples = offsets.map((offset, i) => ({
      sensorId: 'n', sensorName: 'Nozzle', kind: 'Nozzle' as const, temperature: 220.1,
      target: i === 1 ? null : 220, observedAt: start + offset, startsSegment: i === 3,
    }));
    const { container, rerender } = render(<PrinterTemperatureTrend samples={samples} now={start} />);
    expect(container.querySelectorAll('[data-series="temperature"] polyline')).toHaveLength(2);
    expect(container.querySelectorAll('[data-series="temperature"] circle')).toHaveLength(3);
    expect(container.querySelectorAll('[data-series="target"] polyline')).toHaveLength(1);
    expect(container.querySelectorAll('[data-series="target"] path')).toHaveLength(4);
    rerender(<PrinterTemperatureTrend samples={samples} now={start + PRINTER_TEMPERATURE_HISTORY_MS} />);
    expect(screen.getByText('No temperature readings collected in the last 30 minutes.')).toBeInTheDocument();
  });

  it('labels both nozzles without color and distinguishes an isolated target from a measured point at the same value', () => {
    const sample = { sensorId: 'T0', sensorName: 'Nozzle', kind: 'Nozzle' as const, temperature: 220,
      target: 220, observedAt: start, startsSegment: true };
    render(<PrinterTemperatureTrend samples={[sample, { ...sample, sensorId: 'T1', target: null }]} now={start} />);
    const first = screen.getByRole('img', { name: /Nozzle \(T0\) temperature history/ });
    const second = screen.getByRole('img', { name: /Nozzle \(T1\) temperature history/ });
    expect(first.querySelector('[data-series="temperature"] circle[fill="currentColor"]')).not.toBeNull();
    expect(first.querySelector('[data-series="target"] path[fill="none"]')).not.toBeNull();
    expect(first.querySelector('polyline')).toBeNull();
    expect(second.querySelector('[data-series="target"] path')).toBeNull();
    expect(screen.getByText('Nozzle (T0)')).toBeVisible();
    expect(screen.getByText('Nozzle (T1)')).toBeVisible();
    fireEvent.click(screen.getByRole('button', { name: 'View recorded readings' }));
    const table = within(screen.getByRole('table', { name: /Recorded readings as of/ }));
    expect(table.getByRole('columnheader', { name: 'Measured °C' })).toBeVisible();
    expect(table.getByRole('columnheader', { name: 'Target °C' })).toBeVisible();
    expect(table.getByRole('row', { name: /Nozzle \(T0\) 220\.0 220\.0/ })).toBeVisible();
    expect(table.getByRole('row', { name: /Nozzle \(T1\) 220\.0 Not reported/ })).toBeVisible();
  });

  it('discloses all observed times and values, paginated and stable while fresh telemetry arrives', () => {
    const samples = Array.from({ length: 22 }, (_, i) => ({
      sensorId: 'bed', sensorName: 'Bed', kind: 'Bed' as const, temperature: 40 + i / 10,
      target: i ? 60 : null, observedAt: start - (22 - i) * 1_000, startsSegment: i === 0,
    }));
    const { rerender } = render(<PrinterTemperatureTrend samples={samples} now={start} />);
    const table = () => within(screen.getByRole('table'));
    expect(screen.queryByRole('table')).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'View recorded readings' }));
    expect(table().getAllByRole('row')).toHaveLength(21);
    fireEvent.click(screen.getByRole('button', { name: 'Older readings' }));
    expect(table().getAllByRole('row')).toHaveLength(3);
    const oldest = table().getByRole('row', { name: /Bed 40\.0 Not reported/ });
    expect(oldest.querySelector('time')).toHaveAttribute('datetime', new Date(start - 22_000).toISOString());
    rerender(<PrinterTemperatureTrend samples={[...samples, { ...samples[1], observedAt: start, temperature: 45.7 }]} now={start} />);
    expect(table().getAllByRole('row')).toHaveLength(3);
    fireEvent.click(screen.getByRole('button', { name: 'Hide recorded readings' }));
    fireEvent.click(screen.getByRole('button', { name: 'View recorded readings' }));
    expect(table().getByRole('row', { name: /Bed 45\.7 60\.0/ })).toBeVisible();
  });
});
