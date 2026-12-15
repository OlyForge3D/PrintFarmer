import { useEffect, useId, useRef, useState } from 'react';
import { ChevronRight } from 'lucide-react';
import { Button } from '@/common/components/ui';
import { InfoTooltip } from '@/common/components/ui/InfoTooltip';
import { listReadings, type ChartSeries, type ReadingRow } from '@/features/printers/utils/focusTemperatureChart';

const pageSize = 9;
const timeFormat = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit', second: '2-digit' });
const countFormat = new Intl.NumberFormat('en-US');

interface ReadingsSnapshot {
  at: number;
  rows: ReadingRow[];
  page: number;
}

/**
 * Exact values behind the chart. The snapshot is taken when opened: live updates must not move rows
 * under a reader, and thousands of table rows are only built on request.
 */
export function FocusHistoryReadings({ series, at, source }: { series: readonly ChartSeries[]; at: number; source: string }) {
  const [snapshot, setSnapshot] = useState<ReadingsSnapshot | null>(null);
  const panelId = useId();
  const newer = useRef<HTMLButtonElement>(null);
  const older = useRef<HTMLButtonElement>(null);
  const refocus = useRef<'newer' | 'older' | null>(null);
  const first = (snapshot?.page ?? 0) * pageSize;

  function toggle() {
    setSnapshot(snapshot ? null : { at, rows: listReadings(series), page: 0 });
  }
  function turn(step: 1 | -1) {
    if (!snapshot) return;
    const page = snapshot.page + step;
    setSnapshot({ ...snapshot, page });
    // A button that disables itself on press would drop keyboard focus.
    const exhausted = step === 1 ? (page + 1) * pageSize >= snapshot.rows.length : page === 0;
    if (exhausted) refocus.current = step === 1 ? 'newer' : 'older';
  }
  useEffect(() => {
    if (!refocus.current) return;
    (refocus.current === 'newer' ? newer : older).current?.focus();
    refocus.current = null;
  }, [snapshot]);

  return (
    <div className="mt-1">
      <div className="flex flex-wrap items-center justify-between gap-x-3 text-[13px] text-pf-text-secondary">
        <Button type="button" variant="ghost" size="sm" aria-controls={panelId} aria-expanded={!!snapshot} onClick={toggle}
          iconLeft={<ChevronRight aria-hidden="true" className={`size-4 transition-transform ${snapshot ? 'rotate-90' : ''}`} />}
          className="min-h-11 px-0 font-semibold text-pf-accent-text">
          {snapshot ? 'Hide recorded readings' : 'View recorded readings'}
        </Button>
        <span className="tabular-nums">{source}</span>
      </div>
      <div id={panelId} hidden={!snapshot}>
        {snapshot && <>
          <div className="my-1 flex items-center justify-between text-[13px] text-pf-text-secondary">
            <span>Snapshot · <span className="tabular-nums">{timeFormat.format(snapshot.at)}</span></span>
            <InfoTooltip activation="press" touchTarget label="About the snapshot" className="right-0 left-auto w-72"
              content="Times are local, using the sensor timestamp or fleet receipt. Close and reopen to refresh the snapshot. “Not reported” is different from a target of zero." />
          </div>
          <div className="overflow-x-auto">
            <table className="w-full border-collapse text-left text-xs tabular-nums">
              <caption className="sr-only">
                Recorded temperatures at {timeFormat.format(snapshot.at)}, newest first. Times are local.
              </caption>
              <thead>
                <tr className="bg-pf-bg-2 text-pf-text-primary">
                  <th scope="col" className="px-2 py-1.5 font-semibold">Time</th>
                  <th scope="col" className="px-2 py-1.5 font-semibold">Sensor</th>
                  <th scope="col" className="px-2 py-1.5 text-right font-semibold">Measured °C</th>
                  <th scope="col" className="px-2 py-1.5 text-right font-semibold">Target °C</th>
                </tr>
              </thead>
              <tbody>
                {snapshot.rows.slice(first, first + pageSize).map(row => (
                  <tr key={row.key} className="border-b border-pf-border">
                    <th scope="row" className="px-2 py-1.5 font-normal">
                      <time dateTime={new Date(row.at).toISOString()}>{timeFormat.format(row.at)}</time>
                    </th>
                    <td className="px-2 py-1.5">{row.sensor}</td>
                    <td className="px-2 py-1.5 text-right">{row.temperature.toFixed(1)}</td>
                    <td className={`px-2 py-1.5 text-right ${row.target === null ? 'text-pf-text-secondary' : ''}`}>
                      {row.target === null ? 'Not reported' : row.target.toFixed(1)}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {snapshot.rows.length > pageSize && (
            <div className="mt-2 flex flex-wrap items-center gap-2 text-[13px] text-pf-text-secondary">
              <span role="status" className="mr-auto tabular-nums">
                {countFormat.format(first + 1)}–{countFormat.format(Math.min(first + pageSize, snapshot.rows.length))} of {countFormat.format(snapshot.rows.length)}
              </span>
              <Button ref={newer} type="button" size="sm" variant="secondary" className="min-h-11" disabled={!snapshot.page}
                onClick={() => turn(-1)}>Newer readings</Button>
              <Button ref={older} type="button" size="sm" variant="secondary" className="min-h-11"
                disabled={first + pageSize >= snapshot.rows.length} onClick={() => turn(1)}>Older readings</Button>
            </div>
          )}
        </>}
      </div>
    </div>
  );
}
