import { useState } from 'react';

/**
 * Every disconnect time the printer has reported while Focus is open (plus the latest one it already had),
 * so a gap in the chart can be attributed to a disconnect. Earlier disconnects are not reported by the
 * printer record, so their gaps stay "No data" rather than being guessed.
 */
export function usePrinterDisconnects(lastDisconnectedUtc?: string | null): readonly number[] {
  const latest = Date.parse(lastDisconnectedUtc ?? '');
  const [seen, setSeen] = useState<readonly number[]>(() => Number.isFinite(latest) ? [latest] : []);
  if (Number.isFinite(latest) && !seen.includes(latest)) setSeen([...seen, latest]);
  return seen;
}
