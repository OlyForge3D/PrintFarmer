import { useMemo } from 'react';
import type { Printer, PrinterStatusUpdate, MmuStatus } from '@/types/api';
import { PrinterBackend } from '@/types/api';
import { usePrinterStatusUpdates } from '@/common/hooks/useSignalR';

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
  /** Raw SignalR update if available, for debugging/inspection */
  signalRStatus: PrinterStatusUpdate | undefined;
  /** MMU/ERCF status from real-time updates (only present when an MMU is detected) */
  mmuStatus?: MmuStatus;
}

// A card can unmount during virtualization. Keep the receipt with the snapshot,
// not the card, so scrolling or an unrelated update cannot renew an old reading.
const sensorReceipts = new WeakMap<NonNullable<Printer['sensors']>, number | null>();

/** Merge API printer data with a real-time SignalR status, preferring the SignalR values. */
function mergePrinterDisplay(printer: Printer, signalRStatus: PrinterStatusUpdate | undefined): PrinterDisplay {
  const isRealtimeStatus = signalRStatus !== undefined;
  const isOnline = signalRStatus?.isOnline ?? printer.isOnline ?? false;
  const sensors = signalRStatus?.sensors ?? printer.sensors;
  if (sensors && !sensorReceipts.has(sensors)) {
    sensorReceipts.set(sensors, isOnline && printer.isEnabled !== false ? Date.now() : null);
  }
  // Moonraker publishes complete heater snapshots; WhenWritingNull omits cleared fields.
  const hasMoonrakerSnapshot = printer.backend === PrinterBackend.Moonraker && signalRStatus?.sensors !== undefined;

  return {
    ...printer,
    // Always prefer SignalR values when available; provide sensible defaults if neither source has the value
    isOnline,
    state: signalRStatus?.state !== undefined ? signalRStatus.state : (printer.state ?? 'Unknown'),
    progress: signalRStatus?.progress !== undefined ? signalRStatus.progress : printer.progress,
    jobName: signalRStatus?.jobName !== undefined ? signalRStatus.jobName : printer.jobName,
    fileName: signalRStatus?.fileName !== undefined ? signalRStatus.fileName : printer.fileName,
    thumbnailUrl: signalRStatus?.thumbnailUrl !== undefined ? signalRStatus.thumbnailUrl : printer.thumbnailUrl,
    currentJobThumbnailUrl: signalRStatus?.currentJobThumbnailUrl !== undefined ? signalRStatus.currentJobThumbnailUrl : printer.currentJobThumbnailUrl,
    currentLayer: signalRStatus?.currentLayer !== undefined ? signalRStatus.currentLayer : printer.currentLayer,
    totalLayers: signalRStatus?.totalLayers !== undefined ? signalRStatus.totalLayers : printer.totalLayers,
    cameraStreamUrl: signalRStatus?.cameraStreamUrl !== undefined ? signalRStatus.cameraStreamUrl : printer.cameraStreamUrl,
    cameraSnapshotUrl: signalRStatus?.cameraSnapshotUrl !== undefined ? signalRStatus.cameraSnapshotUrl : printer.cameraSnapshotUrl,
    homedAxes: hasMoonrakerSnapshot || signalRStatus?.homedAxes !== undefined ? signalRStatus?.homedAxes : printer.homedAxes,
    x: signalRStatus?.x !== undefined ? signalRStatus.x : printer.x,
    y: signalRStatus?.y !== undefined ? signalRStatus.y : printer.y,
    z: signalRStatus?.z !== undefined ? signalRStatus.z : printer.z,
    hotendTemp: hasMoonrakerSnapshot || signalRStatus?.hotendTemp !== undefined ? signalRStatus?.hotendTemp : printer.hotendTemp,
    activeExtruderId: hasMoonrakerSnapshot ? signalRStatus?.activeExtruderId ?? null
      : signalRStatus?.activeExtruderId !== undefined ? signalRStatus.activeExtruderId : printer.activeExtruderId,
    bedTemp: hasMoonrakerSnapshot || signalRStatus?.bedTemp !== undefined ? signalRStatus?.bedTemp : printer.bedTemp,
    hotendTarget: hasMoonrakerSnapshot || signalRStatus?.hotendTarget !== undefined ? signalRStatus?.hotendTarget : printer.hotendTarget,
    bedTarget: hasMoonrakerSnapshot || signalRStatus?.bedTarget !== undefined ? signalRStatus?.bedTarget : printer.bedTarget,
    spoolInfo: signalRStatus?.spoolInfo !== undefined ? signalRStatus.spoolInfo : printer.spoolInfo,
    // Each event carries the complete sensor list, so a reported list replaces the API one
    sensors,
    sensorSnapshotReceivedAt: sensors ? sensorReceipts.get(sensors) : undefined,
    // MMU status (only available from SignalR)
    mmuStatus: signalRStatus?.mmuStatus,
    // Pass through printTimeLeftSeconds from SignalR for ETA derivation
    printTimeLeftSeconds: signalRStatus?.printTimeLeftSeconds ?? printer.printTimeLeftSeconds,
    // Prefer API-computed ETA (more accurate); SignalR provides printTimeLeftSeconds for live updates
    estimatedCompletionTimeUtc: signalRStatus?.estimatedCompletionTimeUtc ?? printer.estimatedCompletionTimeUtc,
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

function mergePrinterDisplayCached(printer: Printer, signalRStatus: PrinterStatusUpdate | undefined): PrinterDisplay {
  const cached = mergeCache.get(printer);
  if (cached && cached.signalRStatus === signalRStatus) {
    return cached.result;
  }
  const result = mergePrinterDisplay(printer, signalRStatus);
  mergeCache.set(printer, { signalRStatus, result });
  return result;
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
  const printerIds = useMemo(() => [printer.id], [printer.id]);
  const { printerStatuses } = usePrinterStatusUpdates(undefined, printerIds);
  const signalRStatus = printerStatuses.get(printer.id);

  // Compute display values - prefer SignalR, fall back to API
  return useMemo(
    () => mergePrinterDisplay(printer, signalRStatus),
    [printer, signalRStatus]
  );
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
  const { printerStatuses } = usePrinterStatusUpdates(undefined, printerIds);

  return useMemo(
    () => printers.map((printer) => mergePrinterDisplayCached(printer, printerStatuses.get(printer.id))),
    [printers, printerStatuses]
  );
}
