import { act, fireEvent, render, screen, within } from '@testing-library/react';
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

const clockSeconds = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit', second: '2-digit' });

function legendNames() {
  return within(screen.getByRole('list', { name: 'Chart legend' })).getAllByRole('listitem').map(item => item.textContent);
}

/** The tooltip's time, then one "name + value" row per plotted sensor. */
function tooltipRows() {
  return [...screen.getByTestId('chart-tooltip').children].map(child => child.textContent);
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('FocusTemperatureChart', () => {
  it('waits for the first report without drawing an empty plot', () => {
    chart(buildFocusChart({ sensors: [hotend], live: [] }));
    expect(screen.getByRole('heading', { name: 'Temperature history' })).toBeVisible();
    expect(screen.getByRole('status')).toHaveTextContent('Waiting for readings');
    expect(screen.getByRole('status')).toHaveTextContent('History starts here when the printer reports.');
    expect(screen.queryByRole('img')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /recorded readings/ })).not.toBeInTheDocument();
  });

  it('draws no plot or reading markers until a sensor has a second reading to join', () => {
    for (const bedAt of [t0, t0 - 60_000]) {
      const { container, unmount } = chart(buildFocusChart({ sensors: [hotend, bed], live: [sample('extruder', t0, 137.6, 215), sample('heater_bed', bedAt, 60, 60)] }));
      expect(screen.getByRole('heading', { name: 'Temperature history' })).toBeVisible();
      expect(screen.getByRole('status')).toHaveTextContent('The graph starts with the next reading.');
      expect(screen.queryByRole('img')).not.toBeInTheDocument();
      expect(container.querySelector('circle')).toBeNull();
      expect(screen.queryByText(/First (reading|sample)/)).not.toBeInTheDocument();
      expect(screen.getByRole('button', { name: 'View recorded readings' })).toBeVisible();
      // No plot to point at, so the help must not offer chart interactions.
      expect(document.body).toHaveTextContent('Readings accumulate while this page is open.');
      expect(document.body).not.toHaveTextContent(/Point at or tap the chart|arrow keys/);
      unmount();
    }
  });

  it('never draws a lone reading between gaps, and falls back to the waiting message when no line can be drawn', () => {
    const lone = [0, 5, 9].map(minute => sample('heater_bed', t0 + minute * 60_000, 60, 60, true));
    const { container, unmount } = chart(buildFocusChart({ sensors: [hotend, bed], live: [...run([hotend], { extruder: [215, 215] }), ...lone] }));
    expect(screen.getByRole('img')).toBeVisible();
    expect(container.querySelector('[data-series="extruder"] path')).not.toBeNull();
    expect(container.querySelector('[data-series="heater_bed"] path')).toBeNull();
    expect(container.querySelector('svg[role="img"] circle')).toBeNull();
    unmount();
    chart(buildFocusChart({ sensors: [bed], live: lone }));
    expect(screen.getByRole('status')).toHaveTextContent('Readings are too far apart to draw a line yet.');
    expect(screen.getByRole('status')).not.toHaveTextContent('next reading');
    expect(screen.queryByRole('img')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'View recorded readings' })).toBeVisible();
  });

  it('plots measurements only and names every sensor, stalled or not, in a legend below the plot', () => {
    const live = [
      ...run([hotend, bed], { extruder: [248, 250], heater_bed: [80, 80] }),
      ...run([chamber], { chamber: [38, null] }, 60),
    ];
    const { container } = chart(buildFocusChart({ sensors: [hotend, bed, chamber], live }));
    expect(screen.getByRole('heading', { name: 'Last 10 minutes' })).toBeVisible();
    const plot = screen.getByRole('img');
    expect(within(plot).getByText('Now')).toBeVisible();
    expect(plot).toHaveAccessibleName(/Chamber: last reported 38\.0 degrees Celsius at .*, no longer current\./);

    const legend = screen.getByRole('list', { name: 'Chart legend' });
    expect(legendNames()).toEqual(['Hotend', 'Bed', 'Chamber']);
    expect(plot.compareDocumentPosition(legend) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(legend.compareDocumentPosition(screen.getByRole('button', { name: 'View recorded readings' })) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();

    // No targets, end labels or measured/target key: only the measured traces, which now reach the right edge.
    expect(container.querySelectorAll('[data-series] path')).toHaveLength(3);
    expect(container.querySelectorAll('[data-series] path:not([stroke-width="2.8"])')).toHaveLength(0);
    // Each measured trace has its own line pattern, never colour alone; the legend matches it.
    const dashes = ['extruder', 'heater_bed', 'chamber'].map(id => container.querySelector(`[data-series="${id}"] path`)?.getAttribute('stroke-dasharray') ?? null);
    expect(dashes).toEqual([null, '9 5', '0.1 5.5']);
    expect(['extruder', 'heater_bed', 'chamber'].map(id => legend.querySelector(`[data-swatch="${id}"] path`)?.getAttribute('stroke-dasharray') ?? null)).toEqual(dashes);
    // Gap bands may dash their edges, but no other path in the plot is dashed.
    expect([...container.querySelectorAll('svg[role="img"] path[stroke-dasharray]')].filter(path => !path.closest('[data-series]'))).toHaveLength(0);
    expect(within(plot).queryByText(/Hotend|Bed|Chamber|\d\.\d°/)).not.toBeInTheDocument();
    expect(screen.queryByText('Measured')).not.toBeInTheDocument();
    expect(screen.queryByText('Target')).not.toBeInTheDocument();
    // One smooth line per trace, ending at the newest reading, with no per-reading or end markers.
    expect(container.querySelector('svg[role="img"] circle')).toBeNull();
    expect(container.querySelector('[data-series="extruder"] path')?.getAttribute('d')).toMatch(/^M39\.00 [\d.]+C.*468\.00 [\d.]+$/);
    expect(screen.queryByTestId('chart-tooltip')).not.toBeInTheDocument();
  });
  it('gives every toolhead, the bed and the chamber a distinct line pattern on its trace, legend and tooltip', () => {
    const tools: ChartSensor[] = [0, 1, 2, 3].map(i => ({ id: `extruder${i || ''}`, label: `T${i}`, kind: 'Nozzle', toolIndex: i, active: i === 0 }));
    const sensors = [...tools, bed, chamber];
    const values = Object.fromEntries(sensors.map(({ id }) => [id, [200, 210] as [number, number]]));
    const { container } = chart(buildFocusChart({ sensors, live: run(sensors, values) }));
    const style = (path: Element | null) => [path?.getAttribute('stroke-dasharray') ?? 'solid', path?.getAttribute('stroke-linecap')];
    const traces = sensors.map(({ id }) => style(container.querySelector(`[data-series="${id}"] path`)));
    expect(traces).toEqual([
      ['solid', 'butt'], ['12 4 2 4', 'butt'], ['4 4', 'butt'], ['12 4 2 4 2 4', 'butt'], ['9 5', 'butt'], ['0.1 5.5', 'round'],
    ]);

    fireEvent.focus(screen.getByRole('slider', { name: 'Readings at a time' }));
    const legend = screen.getByRole('list', { name: 'Chart legend' });
    const tooltip = screen.getByTestId('chart-tooltip');
    for (const swatches of [legend, tooltip]) {
      const paths = sensors.map(({ id }) => swatches.querySelector(`[data-swatch="${id}"] path`)!);
      expect(paths.map(style)).toEqual(traces);
      // What the swatch actually draws over its length: the patterns must differ there, not only in their attributes.
      const drawn = paths.map(path => {
        const length = Number(/H([\d.]+)/.exec(path.getAttribute('d')!)![1]) - Number(/M([\d.]+)/.exec(path.getAttribute('d')!)![1]);
        const pattern = (path.getAttribute('stroke-dasharray') ?? `${length} 0`).split(' ').map(Number);
        const dashes: string[] = [];
        for (let at = 0, i = 0; at < length; at += pattern[i % pattern.length], i++) {
          if (i % 2 === 0) dashes.push(`${at}-${Math.min(length, at + pattern[i % pattern.length])}`);
        }
        return dashes.join(',');
      });
      expect(new Set(drawn).size).toBe(sensors.length);
    }
  });

  it('repeats the line patterns after four tools, as the colours do', () => {
    const t5: ChartSensor = { id: 'extruder5', label: 'T5', kind: 'Nozzle', toolIndex: 5, active: false };
    const t1: ChartSensor = { id: 'extruder1', label: 'T1', kind: 'Nozzle', toolIndex: 1, active: false };
    const sensors = [t1, t5];
    const { container } = chart(buildFocusChart({ sensors, live: run(sensors, { extruder1: [200, 210], extruder5: [190, 210] }) }));
    expect(container.querySelector('[data-series="extruder5"] path')).toHaveAttribute('stroke-dasharray', '12 4 2 4');
    expect(container.querySelector('[data-series="extruder5"]')).toHaveClass('text-pf-series-t1');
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
    const { rerender } = render(view(model.end + 10_000));
    expect(within(screen.getByRole('img')).getByText('Now')).toBeVisible();
    expect(screen.getByRole('img')).toHaveAccessibleName(/Hotend: 248\.0 degrees Celsius, target 250 degrees Celsius\./);

    rerender(view(model.end + 45_000));
    expect(within(screen.getByRole('img')).queryByText('Now')).not.toBeInTheDocument();
    expect(screen.getByRole('img')).toHaveAccessibleName(/Hotend: last reported 248\.0 degrees Celsius at .*, no longer current\./);
    expect(legendNames()).toEqual(['Hotend', 'Bed']);

    // The spoken reading at the newest time says it is no longer current; an older time is plainly historical.
    const slider = screen.getByRole('slider');
    fireEvent.focus(slider);
    expect(slider).toHaveAttribute('aria-valuetext', expect.stringContaining('Hotend: 248.0 degrees Celsius, target 250 degrees Celsius, no longer current.'));
    fireEvent.keyDown(slider, { key: 'ArrowLeft' });
    expect(slider.getAttribute('aria-valuetext')).not.toContain('no longer current');
    rerender(view(model.end + 10_000));
    fireEvent.keyDown(slider, { key: 'End' });
    expect(slider.getAttribute('aria-valuetext')).not.toContain('no longer current');
  });

  it('keeps a reading exactly at the stale limit current', () => {
    const model = buildFocusChart({ sensors: [hotend], live: run([hotend], { extruder: [248, 250] }) });
    const view = (now: number) => <FocusTemperatureChart model={model} live idleTools={false} now={now} />;
    const { rerender } = render(view(model.end + PRINTER_TEMPERATURE_STALE_AFTER_MS));
    expect(within(screen.getByRole('img')).getByText('Now')).toBeVisible();
    expect(screen.getByRole('img')).toHaveAccessibleName(/Hotend: 248\.0 degrees Celsius, target 250 degrees Celsius\./);

    rerender(view(model.end + PRINTER_TEMPERATURE_STALE_AFTER_MS + 1));
    expect(within(screen.getByRole('img')).queryByText('Now')).not.toBeInTheDocument();
    expect(screen.getByRole('img')).toHaveAccessibleName(/Hotend: last reported 248\.0 degrees Celsius/);
  });

  it('shows every sensor at one time in a shared tooltip, with a dash for one that stopped reporting', () => {
    const live = [...run([hotend], { extruder: [248, 250] }), ...run([bed], { heater_bed: [60, 60] }, 60)];
    const { container } = chart(buildFocusChart({ sensors: [hotend, bed], live }));
    const slider = screen.getByRole('slider', { name: 'Readings at a time' });
    expect(slider).toHaveAttribute('aria-valuenow', '119');

    fireEvent.focus(slider);
    expect(tooltipRows()).toEqual([clockSeconds.format(t0 + 119 * 5_000), 'Hotend248.0 / 250°C', 'Bed—']);
    const tooltip = screen.getByTestId('chart-tooltip');
    expect(tooltip.querySelector('[data-swatch="extruder"] path')).not.toHaveAttribute('stroke-dasharray');
    expect(tooltip.querySelector('[data-swatch="heater_bed"] path')).toHaveAttribute('stroke-dasharray', '9 5');
    expect(slider).toHaveAttribute('aria-valuetext', `${clockSeconds.format(t0 + 119 * 5_000)}. Hotend: 248.0 degrees Celsius, target 250 degrees Celsius. Bed: no reading.`);
    expect(container.querySelectorAll('[data-testid="chart-guide"]')).toHaveLength(1);
    expect(screen.getByTestId('chart-guide')).toHaveAttribute('x1', '468');

    fireEvent.keyDown(slider, { key: 'Home' });
    expect(tooltipRows()).toEqual([clockSeconds.format(t0), 'Hotend248.0 / 250°C', 'Bed60.0 / 60°C']);
    expect(screen.getByTestId('chart-guide')).toHaveAttribute('x1', '39');
  });

  it('shows the target recorded with each reading, never the current one', () => {
    const live = Array.from({ length: 120 }, (_, i) => sample('extruder', t0 + i * 5_000, i < 60 ? 190 : 248, i < 60 ? 200 : 250, i === 0));
    chart(buildFocusChart({ sensors: [hotend], live }));
    const slider = screen.getByRole('slider');
    fireEvent.focus(slider);
    expect(tooltipRows()[1]).toBe('Hotend248.0 / 250°C');
    fireEvent.keyDown(slider, { key: 'Home' });
    expect(tooltipRows()[1]).toBe('Hotend190.0 / 200°C');
    expect(slider).toHaveAttribute('aria-valuetext', `${clockSeconds.format(t0)}. Hotend: 190.0 degrees Celsius, target 200 degrees Celsius.`);
  });

  it('never carries a reading across a sensor’s silence', () => {
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue({ left: 0, width: 480 } as DOMRect);
    const live = Array.from({ length: 31 }, (_, i) => i * 10_000).flatMap(offset => [
      ...(offset > 60_000 && offset < 200_000 ? [] : [sample('extruder', t0 + offset, 250, 250)]),
      sample('heater_bed', t0 + offset, 80, null),
    ]);
    chart(buildFocusChart({ sensors: [hotend, bed], live }));
    // 130 s into a 300 s plot that runs from x 39 to x 468.
    fireEvent.pointerMove(screen.getByRole('slider'), { clientX: 225, pointerType: 'mouse' });
    expect(tooltipRows()).toEqual([clockSeconds.format(t0 + 130_000), 'Hotend—', 'Bed80.0°C']);
    // Before the silence, both sensors report at the same times.
    fireEvent.pointerMove(screen.getByRole('slider'), { clientX: 69, pointerType: 'mouse' });
    expect(tooltipRows()).toEqual([clockSeconds.format(t0 + 20_000), 'Hotend250.0 / 250°C', 'Bed80.0°C']);
  });

  it('keeps a reading for exactly the stale limit when sensors report at different times', () => {
    const hotendAt = [...Array.from({ length: 11 }, (_, i) => i * 10_000), 132_000, 132_001, 140_000];
    const live = [
      ...hotendAt.map(offset => sample('extruder', t0 + offset, 250, 250)),
      ...Array.from({ length: 11 }, (_, i) => sample('heater_bed', t0 + 2_000 + i * 10_000, 80, null)),
    ];
    chart(buildFocusChart({ sensors: [hotend, bed], live }));
    const slider = screen.getByRole('slider');
    fireEvent.focus(slider);
    fireEvent.keyDown(slider, { key: 'Home' });
    fireEvent.keyDown(slider, { key: 'ArrowRight' });
    expect(tooltipRows()).toEqual([clockSeconds.format(t0 + 2_000), 'Hotend250.0 / 250°C', 'Bed80.0°C']);
    fireEvent.keyDown(slider, { key: 'ArrowRight' });
    expect(tooltipRows()).toEqual([clockSeconds.format(t0 + 10_000), 'Hotend250.0 / 250°C', 'Bed80.0°C']);
    // The bed last reported at 102 s.
    fireEvent.keyDown(slider, { key: 'End' });
    fireEvent.keyDown(slider, { key: 'ArrowLeft' });
    fireEvent.keyDown(slider, { key: 'ArrowLeft' });
    expect(tooltipRows()).toEqual([clockSeconds.format(t0 + 132_000), 'Hotend250.0 / 250°C', 'Bed80.0°C']);
    fireEvent.keyDown(slider, { key: 'ArrowRight' });
    expect(tooltipRows()[2]).toBe('Bed—');
  });

  it('moves the guide with the arrow, page, Home and End keys, and hides it on Escape and blur', () => {
    chart(buildFocusChart({ sensors: [hotend], live: run([hotend], { extruder: [248, 250] }) }));
    const slider = screen.getByRole('slider');
    const now = () => Number(slider.getAttribute('aria-valuenow'));
    fireEvent.focus(slider);
    expect(now()).toBe(119);
    fireEvent.keyDown(slider, { key: 'ArrowRight' });
    expect(now()).toBe(119);
    fireEvent.keyDown(slider, { key: 'ArrowLeft' });
    fireEvent.keyDown(slider, { key: 'ArrowDown' });
    expect(now()).toBe(117);
    fireEvent.keyDown(slider, { key: 'ArrowUp' });
    expect(now()).toBe(118);
    fireEvent.keyDown(slider, { key: 'PageDown' });
    expect(now()).toBe(106);
    fireEvent.keyDown(slider, { key: 'PageUp' });
    fireEvent.keyDown(slider, { key: 'PageUp' });
    expect(now()).toBe(119);
    fireEvent.keyDown(slider, { key: 'Home' });
    expect(now()).toBe(0);
    expect(tooltipRows()[0]).toBe(clockSeconds.format(t0));
    fireEvent.keyDown(slider, { key: 'End' });
    expect(now()).toBe(119);

    fireEvent.keyDown(slider, { key: 'Escape' });
    expect(screen.queryByTestId('chart-tooltip')).not.toBeInTheDocument();
    expect(screen.queryByTestId('chart-guide')).not.toBeInTheDocument();
    fireEvent.keyDown(slider, { key: 'ArrowLeft' });
    expect(now()).toBe(118);
    fireEvent.blur(slider);
    expect(screen.queryByTestId('chart-tooltip')).not.toBeInTheDocument();
  });

  it('follows a hovering mouse and a dragging finger, keeping a tapped reading until focus moves', () => {
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue({ left: 0, width: 480 } as DOMRect);
    chart(buildFocusChart({ sensors: [hotend], live: run([hotend], { extruder: [248, 250] }) }));
    const slider = screen.getByRole('slider');
    fireEvent.pointerMove(slider, { clientX: 39, pointerType: 'mouse' });
    expect(tooltipRows()[0]).toBe(clockSeconds.format(t0));
    fireEvent.pointerLeave(slider, { pointerType: 'mouse' });
    expect(screen.queryByTestId('chart-tooltip')).not.toBeInTheDocument();

    fireEvent.pointerMove(slider, { clientX: 39, pointerType: 'touch' });
    expect(screen.queryByTestId('chart-tooltip')).not.toBeInTheDocument();
    fireEvent.pointerDown(slider, { clientX: 468, pointerType: 'touch', pointerId: 2 });
    expect(tooltipRows()[0]).toBe(clockSeconds.format(t0 + 119 * 5_000));
    fireEvent.pointerMove(slider, { clientX: 39, pointerType: 'touch', pointerId: 2 });
    expect(tooltipRows()[0]).toBe(clockSeconds.format(t0));
    fireEvent.pointerUp(slider, { pointerType: 'touch', pointerId: 2 });
    expect(slider).toHaveFocus();
    fireEvent.pointerLeave(slider, { pointerType: 'touch', pointerId: 2 });
    fireEvent.pointerMove(slider, { clientX: 468, pointerType: 'touch', pointerId: 3 });
    expect(tooltipRows()[0]).toBe(clockSeconds.format(t0));
    fireEvent.blur(slider);
    expect(screen.queryByTestId('chart-tooltip')).not.toBeInTheDocument();
  });

  it('lets Escape put away a hover reading, and keeps a focused reading when the pointer leaves', () => {
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue({ left: 0, width: 480 } as DOMRect);
    chart(buildFocusChart({ sensors: [hotend], live: run([hotend], { extruder: [248, 250] }) }));
    const slider = screen.getByRole('slider');
    const tooltip = () => screen.queryByTestId('chart-tooltip');
    fireEvent.pointerMove(slider, { clientX: 200, pointerType: 'mouse' });
    expect(tooltip()).toBeInTheDocument();
    expect(slider).not.toHaveFocus();
    fireEvent.keyDown(document.body, { key: 'Escape' });
    expect(tooltip()).not.toBeInTheDocument();
    fireEvent.pointerMove(slider, { clientX: 210, pointerType: 'mouse' });
    expect(tooltip()).not.toBeInTheDocument();
    fireEvent.pointerLeave(slider, { pointerType: 'mouse' });
    fireEvent.pointerMove(slider, { clientX: 210, pointerType: 'mouse' });
    expect(tooltip()).toBeInTheDocument();
    fireEvent.pointerLeave(slider, { pointerType: 'mouse' });

    act(() => slider.focus());
    expect(tooltipRows()[0]).toBe(clockSeconds.format(t0 + 119 * 5_000));
    fireEvent.pointerMove(slider, { clientX: 39, pointerType: 'mouse' });
    fireEvent.pointerLeave(slider, { pointerType: 'mouse' });
    expect(tooltipRows()[0]).toBe(clockSeconds.format(t0));
    fireEvent.keyDown(slider, { key: 'Escape' });
    expect(tooltip()).not.toBeInTheDocument();
    fireEvent.keyDown(slider, { key: 'End' });
    expect(tooltip()).toBeInTheDocument();
    act(() => slider.blur());
    expect(tooltip()).not.toBeInTheDocument();
  });

  it('lets a mouse that comes back in or clicks read again after Escape', () => {
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue({ left: 0, width: 480 } as DOMRect);
    chart(buildFocusChart({ sensors: [hotend], live: run([hotend], { extruder: [248, 250] }) }));
    const slider = screen.getByRole('slider');
    const tooltip = () => screen.queryByTestId('chart-tooltip');
    // A browser delivers a mouse's enter and its first move together, before React re-renders.
    const enter = (clientX: number) => act(() => {
      fireEvent.pointerEnter(slider, { pointerType: 'mouse' });
      fireEvent.pointerMove(slider, { clientX, pointerType: 'mouse' });
    });
    // Tab in with the mouse elsewhere, Escape, then hover.
    act(() => slider.focus());
    fireEvent.keyDown(slider, { key: 'Escape' });
    expect(tooltip()).not.toBeInTheDocument();
    enter(39);
    expect(tooltipRows()[0]).toBe(clockSeconds.format(t0));
    fireEvent.keyDown(slider, { key: 'Escape' });
    // ...or tab away before the mouse arrives.
    act(() => slider.blur());
    enter(39);
    expect(tooltipRows()[0]).toBe(clockSeconds.format(t0));

    // Escape a hover, then click without leaving: the click's time, not the newest.
    fireEvent.keyDown(document.body, { key: 'Escape' });
    expect(tooltip()).not.toBeInTheDocument();
    fireEvent.pointerDown(slider, { clientX: 39, pointerType: 'mouse' });
    act(() => slider.focus());
    expect(tooltipRows()[0]).toBe(clockSeconds.format(t0));
    fireEvent.pointerMove(slider, { clientX: 468, pointerType: 'mouse' });
    expect(tooltipRows()[0]).toBe(clockSeconds.format(t0 + 119 * 5_000));
  });

  it('drops the reading when a touch turns into a page scroll', () => {
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue({ left: 0, width: 480 } as DOMRect);
    chart(buildFocusChart({ sensors: [hotend], live: run([hotend], { extruder: [248, 250] }) }));
    const slider = screen.getByRole('slider');
    fireEvent.pointerDown(slider, { clientX: 200, pointerType: 'touch', pointerId: 4 });
    expect(screen.getByTestId('chart-tooltip')).toBeInTheDocument();
    fireEvent.pointerCancel(slider, { pointerType: 'touch', pointerId: 4 });
    expect(screen.queryByTestId('chart-tooltip')).not.toBeInTheDocument();
    expect(screen.queryByTestId('chart-guide')).not.toBeInTheDocument();
    expect(slider).not.toHaveFocus();
  });

  it('keeps the tooltip inside a phone-width chart wherever the guide is', () => {
    vi.stubGlobal('ResizeObserver', class { constructor(private callback: () => void) {} observe() { this.callback(); } disconnect() {} });
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue({ left: 0, width: 320 } as DOMRect);
    vi.spyOn(HTMLElement.prototype, 'offsetWidth', 'get').mockReturnValue(180);
    chart(buildFocusChart({ sensors: [hotend], live: run([hotend], { extruder: [248, 250] }) }));
    const slider = screen.getByRole('slider');
    const left = () => parseFloat(screen.getByTestId('chart-tooltip').style.left);
    const placements = [39, 150, 160, 170, 308].map(clientX => {
      fireEvent.pointerMove(slider, { clientX, pointerType: 'mouse' });
      return left();
    });
    for (const position of placements) {
      expect(position).toBeGreaterThanOrEqual(0);
      expect(position + 180).toBeLessThanOrEqual(320);
    }
    // With room, it sits 12 px beside the guide: right of it on the left half, left of it on the right half.
    expect(placements[0]).toBe(51);
    expect(placements[4]).toBe(116);
  });

  it('announces a target of zero as off, and keeps "no target reported" for a heater that reports none', () => {
    chart(buildFocusChart({ sensors: [hotend, bed], live: run([hotend, bed], { extruder: [30, 0], heater_bed: [25, null] }) }));
    const plot = screen.getByRole('img');
    expect(plot).toHaveAccessibleName(/Hotend: 30\.0 degrees Celsius, target 0 degrees Celsius, heater off\./);
    expect(plot).toHaveAccessibleName(/Bed: 25\.0 degrees Celsius, no target reported\./);
    fireEvent.focus(screen.getByRole('slider'));
    expect(tooltipRows().slice(1)).toEqual(['Hotend30.0 / 0°C', 'Bed25.0°C']);
  });

  it('explains how to read the chart in an info tip', () => {
    chart(buildFocusChart({ sensors: [hotend], live: run([hotend], { extruder: [30, 0] }) }));
    const help = screen.getByRole('button', { name: 'How to read this chart' });
    expect(help).toBeVisible();
    expect(document.body).toHaveTextContent('Point at or tap the chart, or focus it and use the arrow keys, to read every sensor and its target at one time.');
    expect(document.body).not.toHaveTextContent('Dashes and open diamonds');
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
