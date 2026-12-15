import type { AutoDispatchStatus } from '@/types/api';
import { formatPrinterState, requiresBedClearConfirmation } from '@/common/utils/printerStateDisplay';
import { getStatusHeaderClassName, isPrinterStateShutdown } from '@/features/printers/utils/statusColors';

/** The five card presentations from the approved design. */
export type PrinterCardStateKind = 'printing' | 'idle' | 'pending-ready' | 'offline' | 'out-of-service';

export interface PrinterCardState {
  kind: PrinterCardStateKind;
  /** The printer's real state word, so Paused, Starting or Error are never relabelled. */
  label: string;
  /** Non-colour cue shown before the word. */
  glyph: string;
  headerClassName: string;
  /** True for Error, Shutdown and Halted: idle layout with Troubleshoot in the action slot. */
  isFault: boolean;
  isPaused: boolean;
}

interface PrinterCardStateInput {
  state: string | null | undefined;
  isOnline: boolean;
  isEnabled: boolean | undefined;
  autoDispatchStatus?: AutoDispatchStatus | null;
}

/**
 * Out of service wins over Offline: a deliberately disabled printer never reads as
 * an unexpected outage. Pending ready only applies while the printer is reachable.
 */
export function getPrinterCardState({
  state,
  isOnline,
  isEnabled,
  autoDispatchStatus,
}: PrinterCardStateInput): PrinterCardState {
  const rawState = state ?? 'Unknown';
  const lower = rawState.toLowerCase();

  if (isEnabled === false) {
    return {
      kind: 'out-of-service',
      label: 'Out of service',
      glyph: '⏻',
      headerClassName: 'bg-slate-500/15 pf-card-hatched',
      isFault: false,
      isPaused: false,
    };
  }

  if (!isOnline) {
    return {
      kind: 'offline',
      label: 'Offline',
      glyph: '○',
      headerClassName: getStatusHeaderClassName({ state: rawState, isOnline: false }),
      isFault: false,
      isPaused: false,
    };
  }

  if (requiresBedClearConfirmation(autoDispatchStatus ?? undefined, rawState)) {
    return {
      kind: 'pending-ready',
      label: 'Pending ready',
      glyph: '◐',
      headerClassName: 'bg-orange-500/25',
      isFault: false,
      isPaused: false,
    };
  }

  const isPrinting = lower.includes('printing');
  const isPaused = lower.includes('paused');
  const isStarting = lower.includes('starting');
  const isFault = !isPrinting && !isPaused && !isStarting && isPrinterStateShutdown(rawState);
  const headerClassName = getStatusHeaderClassName({
    state: rawState,
    isOnline: true,
    isPrinting: isPrinting || isStarting,
    isPaused,
    isShutdown: isFault,
  });

  if (isPrinting || isPaused || isStarting) {
    return {
      kind: 'printing',
      label: formatPrinterState(rawState),
      glyph: isPaused ? '❚❚' : '▶',
      headerClassName,
      isFault: false,
      isPaused,
    };
  }

  return {
    kind: 'idle',
    label: formatPrinterState(rawState),
    glyph: isFault ? '⚠' : '●',
    headerClassName,
    isFault,
    isPaused: false,
  };
}
