import { useMemo } from 'react';
import type { Printer, PrinterStatusUpdate, MmuStatus } from '@/types/api';
import { PrinterBackend } from '@/types/api';
import { usePrinterStatusUpdates } from '@/common/hooks/useSignalR';
import { isPrinterOccupyingState } from '@/common/utils/printerStateDisplay';

/**
 * Consolidated printer display data that merges API printer data with real-time SignalR status.
 * This is the single source of truth for what state a printer should display.
 *
 * Rules:
 * - Always prefer SignalR status when available (it's real-time)
 * - Fall back to API printer data when SignalR hasn't sent an update yet
 * - Never show undefined values - always provide sensible defaults
 */
export interface PrinterDisplay extends Printer {
  /** Whether this printer's real-time status came from SignalR (vs. stale API data) */
  isRealtimeStatus: boolean;
  /** First local receipt of this sensor array while online; null if first seen unavailable. */
  sensorSnapshotReceivedAt?: number | null;
  /** Local receipts are independent: observing one heater does not renew the other. */
  hotendReceivedAt?: number | null;
  bedReceivedAt?: number | null;
  /** Raw SignalR update if available, for debugging/inspection */
  signalRStatus: PrinterStatusUpdate | undefined;
  /** MMU/ERCF status from real-time updates (only present when an MMU is detected) */
  mmuStatus?: MmuStatus;
}

// A card can unmount during virtualization. Keep the receipt with the snapshot,
// not the card, so scrolling or an unrelated update cannot renew an old reading.
const sensorReceipts = new WeakMap<NonNullable<Printer['sensors']>, number | null>();

type ScalarReceipts = Pick<PrinterDisplay, 'hotendReceivedAt' | 'bedReceivedAt'>;
type ScalarSnapshot = Pick<Printer, 'hotendTemp' | 'bedTemp'> & ScalarReceipts;
const scalarReceipts = new WeakMap<Printer | PrinterStatusUpdate, ScalarSnapshot>();

function observeScalars(source: Printer | PrinterStatusUpdate, online: boolean, previous?: ScalarSnapshot): ScalarSnapshot {
  const cached = scalarReceipts.get(source);
  if (cached) return cached;
  const { hotendTemp, bedTemp } = source;
  const now = online ? Date.now() : null;
  const result = {
    hotendTemp, bedTemp,
    hotendReceivedAt: !Number.isFinite(hotendTemp) ? null : previous && previous.hotendTemp === hotendTemp ? previous.hotendReceivedAt : now,
    bedReceivedAt: !Number.isFinite(bedTemp) ? null : previous && previous.bedTemp === bedTemp ? previous.bedReceivedAt : now,
  };
  scalarReceipts.set(source, result);
  return result;
}

/** Merge API printer data with a real-time SignalR status, preferring the SignalR values. */
function mergePrinterDisplay(printer: Printer, signalRStatus: PrinterStatusUpdate | undefined, apiScalars: ScalarReceipts): PrinterDisplay {
  const isRealtimeStatus = signalRStatus !== undefined;
  const isOnline = signalRStatus?.isOnline ?? printer.isOnline ?? false;
  const sensors = signalRStatus?.sensors ?? printer.sensors;
  if (sensors && !sensorReceipts.has(sensors)) {
    sensorReceipts.set(sensors, isOnline && printer.isEnabled !== false ? Date.now() : null);
  }
  // Moonraker publishes complete heater snapshots; WhenWritingNull omits cleared fields.
  const hasMoonrakerSnapshot = printer.backend === PrinterBackend.Moonraker && signalRStatus?.sensors !== undefined;
  // Cached SignalR seeds have no receipt unless this client actually observed the packet.
  const statusScalars = signalRStatus && scalarReceipts.get(signalRStatus);
  const statusHotend = hasMoonrakerSnapshot || signalRStatus?.hotendTemp !== undefined;
  const statusBed = hasMoonrakerSnapshot || signalRStatus?.bedTemp !== undefined;
  // Nullable job fields are omitted on the wire. Never fill them from a different
  // or unidentified print (including a rerun with a different versioned preview).
  const identities = [
    [signalRStatus?.jobName, printer.jobName],
    [signalRStatus?.fileName, printer.fileName],
    [signalRStatus?.currentJobThumbnailUrl, printer.currentJobThumbnailUrl],
  ];
  // A file (and even its versioned preview) can be reused by the next run.
  // Do not carry run-specific fields across a completion or a new start.
  const liveState = signalRStatus?.state?.trim().toLowerCase();
  const listedState = printer.state?.trim().toLowerCase();
  const compatibleStates = liveState === listedState
    || (isPrinterOccupyingState(liveState) && isPrinterOccupyingState(listedState) && liveState !== 'starting');
  const sameJob = compatibleStates && identities.some(([live, listed]) => !!live && live === listed)
    && !identities.some(([live, listed]) => !!live && !!listed && live !== listed)
    && !(signalRStatus?.progress != null && printer.progress != null && signalRStatus.progress < printer.progress);
  const listedJob = !signalRStatus || sameJob ? printer : undefined;
  const lastKnownJob = !isOnline && !signalRStatus?.jobName && !signalRStatus?.fileName ? printer : listedJob;

  return {
    ...printer,
    // Always prefer SignalR values when available; provide sensible defaults if neither source has the value
    isOnline,
    // An offline event describes its own outage, never the older one retained by the list.
    lastDisconnectedUtc: signalRStatus?.isOnline === false
      ? signalRStatus.lastDisconnectedUtc ?? null
      : printer.lastDisconnectedUtc,
    state: signalRStatus?.state !== undefined ? signalRStatus.state : (printer.state ?? 'Unknown'),
    progress: signalRStatus?.progress ?? listedJob?.progress,
    jobName: signalRStatus?.jobName ?? lastKnownJob?.jobName,
    fileName: signalRStatus?.fileName ?? lastKnownJob?.fileName,
    thumbnailUrl: signalRStatus?.thumbnailUrl ?? listedJob?.thumbnailUrl,
    currentJobThumbnailUrl: signalRStatus?.currentJobThumbnailUrl ?? listedJob?.currentJobThumbnailUrl,
    currentLayer: signalRStatus?.currentLayer ?? listedJob?.currentLayer,
    totalLayers: signalRStatus?.totalLayers ?? listedJob?.totalLayers,
    cameraStreamUrl: signalRStatus?.cameraStreamUrl !== undefined ? signalRStatus.cameraStreamUrl : printer.cameraStreamUrl,
    cameraSnapshotUrl: signalRStatus?.cameraSnapshotUrl !== undefined ? signalRStatus.cameraSnapshotUrl : printer.cameraSnapshotUrl,
    homedAxes: hasMoonrakerSnapshot || signalRStatus?.homedAxes !== undefined ? signalRStatus?.homedAxes : printer.homedAxes,
    x: signalRStatus?.x !== undefined ? signalRStatus.x : printer.x,
    y: signalRStatus?.y !== undefined ? signalRStatus.y : printer.y,
    z: signalRStatus?.z !== undefined ? signalRStatus.z : printer.z,
    hotendTemp: statusHotend ? signalRStatus?.hotendTemp : printer.hotendTemp,
    hotendReceivedAt: statusHotend ? statusScalars?.hotendReceivedAt : apiScalars.hotendReceivedAt,
    activeExtruderId: hasMoonrakerSnapshot ? signalRStatus?.activeExtruderId ?? null
      : signalRStatus?.activeExtruderId !== undefined ? signalRStatus.activeExtruderId : printer.activeExtruderId,
    bedTemp: statusBed ? signalRStatus?.bedTemp : printer.bedTemp,
    bedReceivedAt: statusBed ? statusScalars?.bedReceivedAt : apiScalars.bedReceivedAt,
    hotendTarget: statusHotend || signalRStatus?.hotendTarget !== undefined ? signalRStatus?.hotendTarget : printer.hotendTarget,
    bedTarget: statusBed || signalRStatus?.bedTarget !== undefined ? signalRStatus?.bedTarget : printer.bedTarget,
    spoolInfo: signalRStatus?.spoolInfo !== undefined ? signalRStatus.spoolInfo : printer.spoolInfo,
    // Each event carries the complete sensor list, so a reported list replaces the API one
    sensors,
    sensorSnapshotReceivedAt: sensors ? sensorReceipts.get(sensors) : undefined,
    // MMU status (only available from SignalR)
    mmuStatus: signalRStatus?.mmuStatus,
    // Pass through printTimeLeftSeconds from SignalR for ETA derivation
    printTimeLeftSeconds: signalRStatus?.printTimeLeftSeconds ?? listedJob?.printTimeLeftSeconds,
    // Prefer API-computed ETA (more accurate); SignalR provides printTimeLeftSeconds for live updates
    estimatedCompletionTimeUtc: signalRStatus?.estimatedCompletionTimeUtc ?? listedJob?.estimatedCompletionTimeUtc,
    // Expose for debugging/inspection
    isRealtimeStatus,
    signalRStatus,
  } as PrinterDisplay;
}

/**
 * Result cache for merges, keyed by the API printer object. Reusing the previous
 * merged object when both inputs are reference-equal lets memoized cards skip
 * re-rendering when another printer updates. WeakMap entries are dropped
 * automatically when react-query replaces the printer objects.
 */
const mergeCache = new WeakMap<Printer, { signalRStatus: PrinterStatusUpdate | undefined; result: PrinterDisplay }>();

function mergePrinterDisplayCached(printer: Printer, signalRStatus: PrinterStatusUpdate | undefined, apiScalars: ScalarReceipts): PrinterDisplay {
  const cached = mergeCache.get(printer);
  if (cached && cached.signalRStatus === signalRStatus) {
    return cached.result;
  }
  const result = mergePrinterDisplay(printer, signalRStatus, apiScalars);
  mergeCache.set(printer, { signalRStatus, result });
  return result;
}

// API DTOs can be copied to enrich camera/configuration fields. An unchanged
// scalar on such a copy retains its receipt, independently for each heater.
function createDisplaySelector() {
  let previous = new Map<string, ScalarSnapshot>();
  return (printers: Printer[], statuses: Map<string, PrinterStatusUpdate>) => {
    const next = new Map<string, ScalarSnapshot>();
    const display = printers.map(printer => {
      const status = statuses.get(printer.id);
      const available = printer.isOnline && status?.isOnline !== false && printer.isEnabled !== false;
      const receipts = observeScalars(printer, available, previous.get(printer.id));
      next.set(printer.id, receipts);
      return mergePrinterDisplayCached(printer, status, receipts);
    });
    previous = next;
    return display;
  };
}

function useDisplaySource(printers: Printer[], printerIds: string[]) {
  const select = useMemo(() => createDisplaySelector(), []);
  const enabled = useMemo(() => new Set(printers.filter(p => p.isEnabled !== false).map(p => p.id)), [printers]);
  const { printerStatuses } = usePrinterStatusUpdates(
    status => { observeScalars(status, status.isOnline && enabled.has(status.id)); }, printerIds);
  return { select, printerStatuses };
}

/**
 * Hook to get display-ready printer data that intelligently merges API and SignalR sources.
 *
 * Usage:
 * ```tsx
 * const displayPrinter = usePrinterDisplay(apiPrinter);
 * const isOnline = displayPrinter.isOnline;  // Prefers SignalR, falls back to API
 * const isRealtimeStatus = displayPrinter.isRealtimeStatus;  // true if from SignalR
 * ```
 *
 * @param printer - The base printer data from the API
 * @returns PrinterDisplay object with merged state, ready for UI rendering
 */
export function usePrinterDisplay(printer: Printer): PrinterDisplay {
  const printers = useMemo(() => [printer], [printer]);
  const printerIds = useMemo(() => [printer.id], [printer.id]);
  const { select, printerStatuses } = useDisplaySource(printers, printerIds);
  return select(printers, printerStatuses)[0];
}

/**
 * Hook for bulk display of multiple printers.
 * More efficient than calling usePrinterDisplay N times.
 *
 * Reuses the previous merged object for any printer whose inputs are unchanged,
 * so memoized cards can skip re-rendering when another printer updates.
 *
 * @param printers - Array of API printer objects
 * @returns Array of PrinterDisplay objects
 */
export function usePrinterDisplays(printers: Printer[]): PrinterDisplay[] {
  const printerIds = useMemo(() => printers.map((printer) => printer.id), [printers]);
  const { select, printerStatuses } = useDisplaySource(printers, printerIds);
  return useMemo(() => select(printers, printerStatuses), [printers, printerStatuses, select]);
}
