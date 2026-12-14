import type { Printer, PrinterSensor, PrinterStatusUpdate } from '@/types/api';

interface HeaterObservation {
  value: number;
  target: number | undefined;
  tool: string | null | undefined;
  at: number;
}

interface ThermalObservations {
  hotend?: HeaterObservation;
  bed?: HeaterObservation;
  sensors?: { value: PrinterSensor[]; at: number };
}

// Each immutable transport snapshot keeps the evidence for that printer, including
// across cache replays. The service's existing status cache owns its lifetime.
const observations = new WeakMap<PrinterStatusUpdate, ThermalObservations>();

function matchingHeater(value: number | undefined, target: number | undefined, tool: string | null | undefined, previous?: HeaterObservation) {
  return previous && previous.value === value && previous.target === target && previous.tool === tool ? previous : undefined;
}

function observeHeater(value: number | undefined, target: number | undefined, tool: string | null | undefined,
  at: number | null, previous?: HeaterObservation): HeaterObservation | undefined {
  if (value === undefined) return previous;
  if (!Number.isFinite(value)) return undefined;
  if (at !== null) return { value, target, tool, at };
  return matchingHeater(value, target, tool, previous);
}

function observeSensors(sensors: PrinterSensor[] | undefined, at: number | null, previous?: ThermalObservations['sensors']) {
  if (!sensors) return previous;
  if (!sensors.length) return undefined;
  if (at !== null) return { value: sensors, at };
  // Only an identical cached snapshot can reuse the local receipt. Individual
  // sensors carrying lastUpdated always use their own backend time instead.
  return previous && JSON.stringify(sensors) === JSON.stringify(previous.value) ? previous : undefined;
}

export function recordPrinterThermalReceipt(status: PrinterStatusUpdate, previous: PrinterStatusUpdate | undefined, replay: boolean) {
  const prior = status.isOnline && previous ? observations.get(previous) : undefined;
  const at = status.isOnline && !replay && status.isBackendUpdate === true ? Date.now() : null;
  observations.set(status, {
    hotend: observeHeater(status.hotendTemp, status.hotendTarget, status.activeExtruderId, at, prior?.hotend),
    bed: observeHeater(status.bedTemp, status.bedTarget, undefined, at, prior?.bed),
    sensors: observeSensors(status.sensors, at, prior?.sensors),
  });
}

export function getPrinterThermalReceipts(status: PrinterStatusUpdate | undefined, fallback: Printer) {
  const observed = status && observations.get(status);
  // An unrelated delta can leave the list's scalar on screen. Only reuse a receipt
  // for that fallback if the value, setpoint and (for the nozzle) tool still match.
  const hotend = status?.hotendTemp !== undefined ? observed?.hotend :
    matchingHeater(fallback.hotendTemp, fallback.hotendTarget, fallback.activeExtruderId, observed?.hotend);
  const bed = status?.bedTemp !== undefined ? observed?.bed :
    matchingHeater(fallback.bedTemp, fallback.bedTarget, undefined, observed?.bed);
  return {
    hotendReceivedAt: hotend?.at ?? null,
    bedReceivedAt: bed?.at ?? null,
    sensorSnapshotReceivedAt: status?.sensors ? observed?.sensors?.at ?? null : null,
  };
}

export function samePrinterThermalReceipts(left: PrinterStatusUpdate, right: PrinterStatusUpdate) {
  const a = observations.get(left);
  const b = observations.get(right);
  return a?.hotend?.at === b?.hotend?.at && a?.bed?.at === b?.bed?.at && a?.sensors?.at === b?.sensors?.at;
}
