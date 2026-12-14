import { useMemo } from 'react';
import type { PrinterDisplay } from '@/common/hooks/usePrinterDisplay';
import { formatPrinterState } from '@/common/utils/printerStateDisplay';
import { usePrinterDisconnects } from '@/features/printers/hooks/usePrinterDisconnects';
import type { PrinterTemperatureHistorySample } from '@/features/printers/hooks/usePrinterTemperatureHistory';
import { useStoredPrinterTemperatureHistory } from '@/features/printers/hooks/useStoredPrinterTemperatureHistory';
import { buildFocusChart, selectChartSensors } from '@/features/printers/utils/focusTemperatureChart';
import type { PrinterCardState } from '@/features/printers/utils/printerCardState';
import {
  formatEta, formatTimeLeft, getBedClearJobProgress, getProgressPercent, getReportedLayers, getSecondsLeft,
} from '@/features/printers/utils/printJobFormat';
import {
  getOtherNozzleTemperatures, getPrinterTemperatureTelemetry, getTemperaturePlaceholders,
  type TemperatureTelemetry,
} from '@/features/printers/utils/printerTemperatureTelemetry';
import { FocusTemperatureChart } from './FocusTemperatureChart';
import { TemperatureArcGauge } from './TemperatureArcGauge';

interface FocusTelemetryProps {
  printer: PrinterDisplay;
  state: PrinterCardState;
  now: number;
}

export function FocusJob({ printer, state, now }: FocusTelemetryProps) {
  const file = printer.fileName || printer.jobName;
  if (state.kind !== 'printing' && state.kind !== 'pending-ready') {
    const offline = state.kind === 'offline';
    const disabled = state.kind === 'out-of-service';
    return (
      <section aria-label="Job">
        <h2 className="pf-focus-label">Job</h2>
        <p className="text-2xl font-semibold">{offline ? 'Live status unavailable' : disabled ? 'Out of service' : state.isFault ? state.label : 'No active print'}</p>
        <p className="mt-1 break-words text-sm text-pf-text-secondary">
          {offline ? file ? `Last known file: ${file}` : 'Printer is offline.'
            : disabled ? 'Deliberately removed from fleet work. Not monitored.'
            : state.isFault ? 'Printer needs attention.'
            : ['Idle', 'Ready'].includes(state.label) ? 'Ready for the next job.' : state.label}
        </p>
      </section>
    );
  }
  const pendingBedClear = state.kind === 'pending-ready';
  const reportedState = formatPrinterState(printer.state);
  const outcome = ['Complete', 'Completed'].includes(reportedState) ? 'Print complete'
    : ['Cancelled', 'Canceled'].includes(reportedState) ? 'Print cancelled' : null;
  const percent = pendingBedClear ? getBedClearJobProgress(printer.state, printer.progress) : getProgressPercent(printer.progress);
  const layers = !pendingBedClear && getReportedLayers(printer.currentLayer, printer.totalLayers);
  const seconds = getSecondsLeft(printer.printTimeLeftSeconds, printer.estimatedCompletionTimeUtc, now);
  const eta = formatEta(printer.estimatedCompletionTimeUtc, seconds, now);
  return (
    <section aria-label="Job">
      <h2 className="pf-focus-label">Job</h2>
      {percent !== null && <p className="text-4xl font-semibold tabular-nums">{Math.round(percent)}<small className="text-xl">%</small></p>}
      <div className="my-1 flex flex-wrap items-baseline gap-x-2 gap-y-1 text-sm text-pf-text-secondary">
        {pendingBedClear ? <span>{outcome ? `${outcome} · bed not cleared` : 'Bed not cleared'}</span> : <>
          {seconds !== null && <strong className="text-[13px] font-semibold text-pf-text-primary">{formatTimeLeft(seconds)}</strong>}
          {eta && <span>{eta}</span>}
          {layers && <span>Layer {layers.current}/{layers.total}</span>}
        </>}
      </div>
      <p className="break-words font-medium" title={file}>{file || 'File name unavailable'}</p>
      {percent === null ? <p className="text-sm text-pf-text-secondary">Progress not reported</p> : (
        <div data-pf-progress-track className="mt-2 h-2 overflow-hidden rounded-full bg-pf-bg-2" role="progressbar"
          aria-label="Print progress" aria-valuenow={percent} aria-valuemin={0} aria-valuemax={100}>
          <div data-pf-progress-fill className={`h-full rounded-full ${pendingBedClear ? 'bg-pf-warning' : 'bg-pf-success'}`} style={{ width: `${percent}%` }} />
        </div>
      )}
    </section>
  );
}

export function FocusTemperatures({ printer, state, now, samples }: FocusTelemetryProps & {
  samples: readonly PrinterTemperatureHistorySample[];
}) {
  const live = state.kind !== 'offline' && state.kind !== 'out-of-service';
  const reported = live ? getPrinterTemperatureTelemetry(printer, now) : getTemperaturePlaceholders(printer);
  const nozzles = live ? getOtherNozzleTemperatures(printer, now) : [];
  // A tool being heated gets a full gauge beside the active one, even while the active tool is unknown; idle tools stay small.
  const heating = nozzles.filter(reading => (reading.target ?? 0) > 0);
  const gauges = heating.length ? [...reported.slice(0, 1), ...heating, ...reported.slice(1)] : reported;
  const others = nozzles.filter(reading => !heating.includes(reading));
  const stored = useStoredPrinterTemperatureHistory(printer.id);
  const disconnectedAt = usePrinterDisconnects(printer.id, printer.lastDisconnectedUtc);
  const { sensors, idleTools } = useMemo(
    () => selectChartSensors({ sensors: printer.sensors, activeExtruderId: printer.activeExtruderId }),
    [printer.sensors, printer.activeExtruderId],
  );
  const chart = useMemo(
    () => buildFocusChart({ sensors, stored: stored.data, live: samples, disconnectedAt }),
    [sensors, stored.data, samples, disconnectedAt],
  );
  function gauge(reading: TemperatureTelemetry, size: 'focus' | 'mini') {
    return <TemperatureArcGauge key={reading.id} telemetry={reading}
      precision={1} size={size} now={now} unavailableLabel={state.kind === 'out-of-service' ? 'not monitored' : undefined} />;
  }
  return (
    <>
      <section aria-label="Temperatures">
        <h2 className="pf-focus-label">Temperatures</h2>
        {/* Full gauges only fit three abreast in the Focus column, so more wrap rather than overlap. */}
        {gauges.length ? <div className={`grid gap-1 [&_svg]:max-w-full ${gauges.length > 3 ? 'grid-cols-3 gap-y-3' : 'auto-cols-fr grid-flow-col'}`}>
          {gauges.map(reading => gauge(reading, 'focus'))}
        </div> : <p className="text-sm text-pf-text-secondary">No temperature data reported.</p>}
        {others.length > 0 && <>
          <h3 className="mt-3 mb-2 text-xs font-medium text-pf-text-secondary">{gauges.some(g => g.state === 'unknown-tool') ? 'Reported nozzles' : 'Other nozzles'}</h3>
          <div className="flex flex-wrap gap-3">{others.map(reading => gauge(reading, 'mini'))}</div>
        </>}
      </section>
      <section aria-label="Temperature history">
        {!live && <p className="mb-1 text-xs text-pf-text-secondary">Historical readings only · no live data</p>}
        <FocusTemperatureChart model={chart} live={live} idleTools={idleTools} now={now} />
      </section>
    </>
  );
}
