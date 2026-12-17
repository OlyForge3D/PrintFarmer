import { useState } from 'react';

/**
 * Every disconnect time the printer has reported while Focus is open (plus the latest one it already had),
 * so a gap in the chart can be attributed to a disconnect. Earlier disconnects are not reported by the
 * printer record, so their gaps stay "No data" rather than being guessed. Evidence belongs to one printer:
 * opening another resets it.
 */
export function usePrinterDisconnects(printerId: string, lastDisconnectedUtc?: string | null): readonly number[] {
  const latest = Date.parse(lastDisconnectedUtc ?? '');
  const initial = () => ({ printerId, seen: Number.isFinite(latest) ? [latest] : [] as number[] });
  const [state, setState] = useState(initial);
  if (state.printerId !== printerId) {
    const next = initial();
    setState(next);
    return next.seen;
  }
  if (Number.isFinite(latest) && !state.seen.includes(latest)) {
    const seen = [...state.seen, latest];
    setState({ printerId, seen });
    return seen;
  }
  return state.seen;
}
