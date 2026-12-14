import { useId, useState } from 'react';
import { Button } from '@/common/components/ui';
import type { PrinterTemperatureHistorySample } from '../hooks/usePrinterTemperatureHistory';

export interface TemperatureHistorySeries {
  id: string;
  label: string;
  readings: readonly PrinterTemperatureHistorySample[];
}

const pageSize = 20;
const timeFormat = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit', second: '2-digit' });

interface ReadingsSnapshot {
  at: number;
  rows: { label: string; sample: PrinterTemperatureHistorySample }[];
  page: number;
}

/** Snapshot on request: live updates must not move rows under a reader, and a
 * busy fleet must not mount thousands of table rows just to display a chart. */
export function FocusHistoryReadings({ series, now }: { series: TemperatureHistorySeries[]; now: number }) {
  const [snapshot, setSnapshot] = useState<ReadingsSnapshot | null>(null);
  const panelId = useId();
  function toggle() {
    if (snapshot) return setSnapshot(null);
    const rows = series.flatMap(({ label, readings }) => readings.map(sample => ({ label, sample })));
    rows.sort((a, b) => b.sample.observedAt - a.sample.observedAt || a.label.localeCompare(b.label));
    setSnapshot({ at: now, rows, page: 0 });
  }
  const first = (snapshot?.page ?? 0) * pageSize;
  return (
    <div className="mt-2">
      <Button type="button" size="sm" variant="secondary" className="min-h-11" aria-controls={panelId}
        aria-expanded={!!snapshot} onClick={toggle}>{snapshot ? 'Hide recorded readings' : 'View recorded readings'}</Button>
      <div id={panelId} hidden={!snapshot}>
        {snapshot && <>
          <div className="mt-2 overflow-x-auto">
            <table className="w-full text-left text-xs tabular-nums">
              <caption className="mb-1 text-left text-pf-text-secondary">
                Recorded readings as of {timeFormat.format(snapshot.at)}. Times use the sensor timestamp or fleet receipt.
                Close and reopen for newer readings.
              </caption>
              <thead><tr>{['Time', 'Sensor', 'Measured °C', 'Target °C'].map(col =>
                <th scope="col" key={col} className="px-1 py-1 font-semibold">{col}</th>)}</tr></thead>
              <tbody>
                {snapshot.rows.slice(first, first + pageSize).map(({ label, sample }) => (
                  <tr key={`${sample.sensorId}:${sample.observedAt}`} className="border-t border-pf-border">
                    <td className="px-1 py-1"><time dateTime={new Date(sample.observedAt).toISOString()}>{timeFormat.format(sample.observedAt)}</time></td>
                    <td className="break-all px-1">{label}</td>
                    <td className="px-1">{sample.temperature.toFixed(1)}</td>
                    <td className="px-1">{sample.target === null ? 'Not reported' : sample.target.toFixed(1)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {snapshot.rows.length > pageSize && <div className="mt-2 flex flex-wrap items-center gap-2 text-xs">
            <Button type="button" size="sm" variant="secondary" className="min-h-11" disabled={!snapshot.page}
              onClick={() => setSnapshot({ ...snapshot, page: snapshot.page - 1 })}>Newer readings</Button>
            <Button type="button" size="sm" variant="secondary" className="min-h-11" disabled={first + pageSize >= snapshot.rows.length}
              onClick={() => setSnapshot({ ...snapshot, page: snapshot.page + 1 })}>Older readings</Button>
            <span role="status">{first + 1}–{Math.min(first + pageSize, snapshot.rows.length)} of {snapshot.rows.length}</span>
          </div>}
        </>}
      </div>
    </div>
  );
}
