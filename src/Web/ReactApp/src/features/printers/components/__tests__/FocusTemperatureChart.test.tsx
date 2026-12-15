import { fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { PrinterTemperatureHistorySample } from '../../hooks/usePrinterTemperatureHistory';
import { buildFocusChart, type ChartSensor, type FocusChartModel } from '../../utils/focusTemperatureChart';
import { PRINTER_TEMPERATURE_STALE_AFTER_MS } from '../../utils/printerTemperatureTelemetry';
import { FocusTemperatureChart } from '../FocusTemperatureChart';

const t0 = Date.UTC(2026, 0, 5, 11, 30);
const hotend: ChartSensor = { id: 'extruder', label: 'Hotend', kind: 'Nozzle', toolIndex: null, active: false };
const bed: ChartSensor = { id: 'heater_bed', label: 'Bed', kind: 'Bed', toolIndex: null, active: false };
const chamber: ChartSensor = { id: 'chamber', label: 'Chamber', kind: 'Chamber', toolIndex: null, active: false };

function sample(sensorId: string, at: number, temperature: number, target: number | null, startsSegment = false): PrinterTemperatureHistorySample {
  return { sensorId, sensorName: sensorId, kind: sensorId === 'heater_bed' ? 'Bed' : sensorId === 'chamber' ? 'Chamber' : 'Nozzle', observedAt: at, temperature, target, startsSegment };
}

/** Ten minutes of 5-second readings for each sensor. */
function run(sensors: ChartSensor[], values: Record<string, [number, number | null]>, count = 120, startOffset = 0) {
  return Array.from({ length: count }, (_, i) => i).flatMap(i => sensors.map(({ id }) =>
    sample(id, t0 + startOffset + i * 5_000, values[id][0], values[id][1], i === 0)));
}

function chart(model: FocusChartModel, live = true) {
  return render(<FocusTemperatureChart model={model} live={live} idleTools={false} />);
}

afterEach(() => vi.unstubAllGlobals());

describe('FocusTemperatureChart', () => {
  it('waits for the first report without drawing an empty plot', () => {
    chart(buildFocusChart({ sensors: [hotend], live: [] }));
    expect(screen.getByRole('heading', { name: 'Temperature history' })).toBeVisible();
    expect(screen.getByRole('status')).toHaveTextContent('Waiting for readings');
    expect(screen.getByRole('status')).toHaveTextContent('History starts here when the printer reports.');
    expect(screen.queryByRole('img')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /recorded readings/ })).not.toBeInTheDocument();
  });

  it('shows the first reading as a single dashed marker, without an elapsed-time axis', () => {
    chart(buildFocusChart({ sensors: [hotend, bed], live: [sample('extruder', t0, 137.6, 215), sample('heater_bed', t0, 60, 60)] }));
    expect(screen.getByRole('heading', { name: 'First reading' })).toBeVisible();
    const plot = screen.getByRole('img');
    expect(within(plot).getByText('First sample')).toBeVisible();
    expect(within(plot).queryByText('Now')).not.toBeInTheDocument();
    expect(within(plot).getAllByText(/^(Hotend|Bed)$/)).toHaveLength(4);
    expect(plot).toHaveAccessibleName(/Hotend: 137\.6 degrees Celsius, target 215 degrees Celsius\. Bed: 60\.0 degrees Celsius, target 60 degrees Celsius\./);
  });

  it('labels every trace at the right edge, omits an absent chamber target, and separates coinciding values', () => {
    const live = run([hotend, bed, chamber], { extruder: [248, 250], heater_bed: [80, 80], chamber: [38, null] });
    const { container } = chart(buildFocusChart({ sensors: [hotend, bed, chamber], live }));
    expect(screen.getByRole('heading', { name: 'Last 10 minutes' })).toBeVisible();
    const plot = screen.getByRole('img');
    expect(within(plot).getByText('248.0°')).toBeVisible();
    expect(within(plot).getByText('250°')).toBeVisible();
    expect(within(plot).getByText('38.0°')).toBeVisible();
    expect(within(plot).getByText('Now')).toBeVisible();
    expect(container.querySelectorAll('[data-end-label="measured"]')).toHaveLength(3);
    expect(container.querySelectorAll('[data-end-label="target"]')).toHaveLength(2);
    expect(container.querySelector('[data-series="chamber"] path[stroke-dasharray]')).toBeNull();
    expect(plot).toHaveAccessibleName(/Chamber: 38\.0 degrees Celsius, no target reported\./);

    // Hotend and Bed targets differ by 170°, but Bed's measured and target sit on the same row: their labels are still apart.
    const rows = [...container.querySelectorAll('[data-end-label] text:first-of-type')].map(text => Number(text.getAttribute('y')));
    const sorted = [...rows].sort((a, b) => a - b);
    sorted.slice(1).forEach((y, index) => expect(y - sorted[index]).toBeGreaterThanOrEqual(21));
  });

  it('marks a known disconnect as Offline and an unexplained one as No data, never bridging either', () => {
    const live = [
      ...run([hotend], { extruder: [250, 250] }, 36),
      ...run([hotend], { extruder: [246, 250] }, 36, 36 * 5_000 + 180_000),
    ];
    const offline = chart(buildFocusChart({ sensors: [hotend], live, disconnectedAt: [t0 + 36 * 5_000] }));
    const gap = within(screen.getByTestId('chart-gap'));
    expect(gap.getByText('Offline')).toBeVisible();
    expect(gap.getByText(/^\d+ min$/)).toBeVisible();
    expect(offline.container.querySelectorAll('[data-series="extruder"] path[stroke-width="2.8"]')).toHaveLength(2);
    expect(screen.getByRole('img')).toHaveAccessibleName(/^Printer offline between /);
    offline.unmount();

    chart(buildFocusChart({ sensors: [hotend], live }));
    expect(within(screen.getByTestId('chart-gap')).getByText('No data')).toBeVisible();
    expect(screen.getByRole('img')).toHaveAccessibleName(/^No data between /);
  });

  it('keeps full labels but only the duration inside a gap on a phone-width plot', () => {
    vi.stubGlobal('ResizeObserver', class { constructor(private callback: () => void) {} observe() { this.callback(); } disconnect() {} });
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue({ width: 390 } as DOMRect);
    const live = [
      ...run([hotend], { extruder: [250, 250] }, 36),
      ...run([hotend], { extruder: [246, 250] }, 36, 36 * 5_000 + 180_000),
    ];
    chart(buildFocusChart({ sensors: [hotend], live, disconnectedAt: [t0 + 36 * 5_000] }));
    const gap = within(screen.getByTestId('chart-gap'));
    expect(gap.getByText(/^\d+ min$/)).toBeVisible();
    expect(gap.queryByText('Offline')).not.toBeInTheDocument();
    expect(screen.getByRole('img')).toHaveAccessibleName(/^Printer offline between /);
  });

  it('still names an unexplained gap on a phone-width plot', () => {
    vi.stubGlobal('ResizeObserver', class { constructor(private callback: () => void) {} observe() { this.callback(); } disconnect() {} });
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue({ width: 390 } as DOMRect);
    const live = [
      ...run([hotend], { extruder: [250, 250] }, 36),
      ...run([hotend], { extruder: [246, 250] }, 36, 36 * 5_000 + 120_000),
    ];
    chart(buildFocusChart({ sensors: [hotend], live }));
    expect(within(screen.getByTestId('chart-gap')).getByText('No data')).toBeVisible();
  });

  it('does not claim "Now" when the printer is not live', () => {
    chart(buildFocusChart({ sensors: [hotend], live: run([hotend], { extruder: [30, 0] }) }), false);
    expect(within(screen.getByRole('img')).queryByText('Now')).not.toBeInTheDocument();
  });

  it('stops presenting values as current once a live feed stalls', () => {
    const model = buildFocusChart({ sensors: [hotend, bed], live: run([hotend, bed], { extruder: [248, 250], heater_bed: [80, 80] }) });
    const view = (now: number) => <FocusTemperatureChart model={model} live idleTools={false} now={now} />;
    const { container, rerender } = render(view(model.end + 10_000));
    expect(container.querySelectorAll('[data-end-label]')).toHaveLength(4);
    expect(within(screen.getByRole('img')).getByText('Now')).toBeVisible();

    rerender(view(model.end + 45_000));
    expect(container.querySelectorAll('[data-end-label="measured"][data-stale]')).toHaveLength(2);
    expect(container.querySelectorAll('[data-end-label="target"]')).toHaveLength(0);
    expect(within(screen.getByRole('img')).queryByText('Now')).not.toBeInTheDocument();
    expect(screen.getByRole('img')).toHaveAccessibleName(/Hotend: last reported 248\.0 degrees Celsius at .*, no longer current\./);
  });

  it('keeps a stalled sensor named with its last value, dimmed, beside an unchanged live one', () => {
    const live = [
      ...run([hotend], { extruder: [248, 250] }),
      ...run([bed], { heater_bed: [60, 60] }, 60),
    ];
    const { container } = chart(buildFocusChart({ sensors: [hotend, bed], live }));
    const plot = screen.getByRole('img');
    expect(container.querySelectorAll('[data-end-label="target"]')).toHaveLength(1);
    expect(within(plot).queryByText('60°')).not.toBeInTheDocument();
    expect(plot).toHaveAccessibleName(/Bed: last reported 60\.0 degrees Celsius at .*, no longer current\./);

    const stalledLabel = container.querySelector('[data-end-label="measured"][data-stale]')!;
    const stalled = within(stalledLabel as HTMLElement);
    for (const text of [stalled.getByText('Bed'), stalled.getByText('60.0°')]) {
      expect(text).toHaveClass('fill-pf-text-secondary', 'italic');
      expect(text).not.toHaveClass('fill-pf-text-primary');
      expect(text).not.toHaveClass('font-semibold');
    }
    expect(document.body).toHaveTextContent('A dimmed label shows the last value from a sensor that has stopped reporting.');

    const currentLabel = container.querySelector('[data-end-label="measured"]:not([data-stale])')!;
    const current = within(currentLabel as HTMLElement);
    expect(current.getByText('Hotend')).toHaveClass('fill-pf-text-primary', 'font-semibold');
    expect(current.getByText('248.0°')).toHaveClass('fill-pf-text-primary', 'font-semibold');
    expect(current.getByText('Hotend')).not.toHaveClass('italic');

    // Nothing is drawn across the silent stretch: the stalled connector starts in the margin, like the live one.
    const connectorStart = (label: Element) => Number(label.querySelector('line')!.getAttribute('x1'));
    const stalledEnd = Number(stalledLabel.querySelector('circle[r="3.6"]')!.getAttribute('cx'));
    expect(connectorStart(stalledLabel)).toBe(connectorStart(currentLabel));
    expect(connectorStart(stalledLabel) - stalledEnd).toBeGreaterThan(100);
  });

  it('marks a stale first sample with a dot and its dimmed label', () => {
    const { container } = chart(buildFocusChart({ sensors: [hotend, bed], live: [sample('extruder', t0, 137.6, 215), sample('heater_bed', t0 - 60_000, 41, 60)] }));
    expect(screen.getByRole('heading', { name: 'First reading' })).toBeVisible();
    expect(container.querySelectorAll('[data-series="heater_bed"] circle')).toHaveLength(1);
    expect(container.querySelectorAll('[data-end-label="target"]')).toHaveLength(1);
    const stalled = within(container.querySelector('[data-end-label="measured"][data-stale]') as HTMLElement);
    expect(stalled.getByText('Bed')).toHaveClass('fill-pf-text-secondary');
    expect(stalled.getByText('41.0°')).toHaveClass('fill-pf-text-secondary');
  });

  it('never pairs a stalled reading with a live one at the same temperature', () => {
    const live = [
      ...run([hotend], { extruder: [60, null] }, 60),
      ...run([bed], { heater_bed: [60, null] }),
    ];
    const { container } = chart(buildFocusChart({ sensors: [hotend, bed], live }));
    for (const selector of ['[data-end-label="measured"]:not([data-stale])', '[data-end-label="measured"][data-stale]']) {
      const markers = [...container.querySelector(selector)!.querySelectorAll('circle')].map(circle => circle.getAttribute('r'));
      expect(markers).toEqual(['3.5', '3.6']);
    }
  });

  it('keeps a reading exactly at the stale limit current', () => {
    const model = buildFocusChart({ sensors: [hotend], live: run([hotend], { extruder: [248, 250] }) });
    const view = (now: number) => <FocusTemperatureChart model={model} live idleTools={false} now={now} />;
    const { container, rerender } = render(view(model.end + PRINTER_TEMPERATURE_STALE_AFTER_MS));
    expect(container.querySelectorAll('[data-end-label]:not([data-stale])')).toHaveLength(2);
    expect(within(screen.getByRole('img')).getByText('Now')).toBeVisible();

    rerender(view(model.end + PRINTER_TEMPERATURE_STALE_AFTER_MS + 1));
    expect(container.querySelectorAll('[data-end-label="measured"][data-stale]')).toHaveLength(1);
    expect(container.querySelectorAll('[data-end-label="target"]')).toHaveLength(0);
  });

  it('announces a target of zero as off, and keeps "no target reported" for a heater that reports none', () => {
    chart(buildFocusChart({ sensors: [hotend, bed], live: run([hotend, bed], { extruder: [30, 0], heater_bed: [25, null] }) }));
    const plot = screen.getByRole('img');
    expect(plot).toHaveAccessibleName(/Hotend: 30\.0 degrees Celsius, target 0 degrees Celsius, heater off\./);
    expect(plot).toHaveAccessibleName(/Bed: 25\.0 degrees Celsius, no target reported\./);
  });

  it('explains how to read the chart in an info tip', () => {
    chart(buildFocusChart({ sensors: [hotend], live: run([hotend], { extruder: [30, 0] }) }));
    const help = screen.getByRole('button', { name: 'How to read this chart' });
    expect(help).toBeVisible();
    expect(document.body).toHaveTextContent('Solid lines and filled circles show measurements. Dashes and open diamonds show targets.');
    expect(document.body).not.toHaveTextContent('A dimmed label');
  });

  it('opens a fixed snapshot of every reading, paged newest first, and keeps focus when a pager button disables', () => {
    const live = run([hotend], { extruder: [248, null] }, 22);
    const { rerender } = chart(buildFocusChart({ sensors: [hotend], live }));
    expect(screen.queryByRole('table')).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'View recorded readings' }));
    const table = () => within(screen.getByRole('table'));
    expect(table().getAllByRole('row')).toHaveLength(10);
    expect(table().getAllByRole('row')[1]).toHaveTextContent(/Hotend\s*248\.0\s*Not reported/);
    expect(screen.getByRole('status')).toHaveTextContent('1–9 of 22');
    expect(screen.getByRole('button', { name: 'Newer readings' })).toBeDisabled();

    fireEvent.click(screen.getByRole('button', { name: 'Older readings' }));
    fireEvent.click(screen.getByRole('button', { name: 'Older readings' }));
    expect(screen.getByRole('status')).toHaveTextContent('19–22 of 22');
    expect(screen.getByRole('button', { name: 'Older readings' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Newer readings' })).toHaveFocus();

    rerender(<FocusTemperatureChart model={buildFocusChart({ sensors: [hotend], live: [...live, sample('extruder', t0 + 200_000, 249, null)] })} live idleTools={false} />);
    expect(screen.getByRole('status')).toHaveTextContent('19–22 of 22');
    fireEvent.click(screen.getByRole('button', { name: 'Hide recorded readings' }));
    fireEvent.click(screen.getByRole('button', { name: 'View recorded readings' }));
    expect(screen.getByRole('status')).toHaveTextContent('1–9 of 23');
  });

  it('shows a target of zero as 0.0 and a missing one as Not reported', () => {
    chart(buildFocusChart({ sensors: [hotend, bed], live: [
      sample('extruder', t0, 30, 0), sample('extruder', t0 + 5_000, 30, 0), sample('heater_bed', t0, 25, null), sample('heater_bed', t0 + 5_000, 25, null),
    ] }));
    fireEvent.click(screen.getByRole('button', { name: 'View recorded readings' }));
    const rows = within(screen.getByRole('table')).getAllByRole('row').slice(1);
    expect(rows[0]).toHaveTextContent(/Hotend\s*30\.0\s*0\.0/);
    expect(rows[1]).toHaveTextContent(/Bed\s*25\.0\s*Not reported/);
  });
});
