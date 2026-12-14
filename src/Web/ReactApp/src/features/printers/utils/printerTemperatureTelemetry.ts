import type { Printer, PrinterSensor, PrinterSensorReading } from '@/types/api';

export const PRINTER_TEMPERATURE_STALE_AFTER_MS = 30_000;
// The shared display clock ticks every 10 seconds; a just-received observation may lead it by one tick.
const CLOCK_TICK_MS = 10_000;
export type TemperatureState =
  | 'heating'
  | 'at'
  | 'cooling'
  | 'over'
  | 'off'
  | 'passive'
  | 'unknown-target'
  | 'unknown-tool'
  | 'stale'
  | 'missing';

export interface TemperatureTelemetry {
  id: string;
  /** Short role label shown above the gauge (Hotend, Bed, Chamber, or the tool name). */
  label: string;
  /** Name reported by the backend, kept for tooltips and accessible descriptions. */
  sensorName: string;
  activeTool?: boolean;
  kind: 'Nozzle' | 'Bed' | 'Chamber';
  current: number | null;
  target: number | null;
  /** Backend report time, or the immutable local receipt of the reading. */
  updatedAt: number | null;
  max: number;
  state: TemperatureState;
}

type TemperatureSource = Pick<Printer, 'sensors' | 'activeExtruderId' | 'hotendTemp' | 'hotendTarget' | 'bedTemp' | 'bedTarget'>
  & { sensorSnapshotReceivedAt?: number | null; hotendReceivedAt?: number | null; bedReceivedAt?: number | null };

function findReading(sensor: PrinterSensor, quantity: PrinterSensorReading['quantity']): number | null {
  const value = sensor.readings.find((reading) => reading.quantity === quantity)?.value;
  return typeof value === 'number' && Number.isFinite(value) ? value : null;
}

function finiteOrNull(value: number | null | undefined): number | null {
  return typeof value === 'number' && Number.isFinite(value) ? value : null;
}

function classify(
  kind: TemperatureTelemetry['kind'],
  current: number | null,
  target: number | null,
  updatedAt: number | null,
  now: number,
): TemperatureState {
  if (current === null) return 'missing';
  if (updatedAt === null || !Number.isFinite(updatedAt) || updatedAt > now + CLOCK_TICK_MS || now - updatedAt > PRINTER_TEMPERATURE_STALE_AFTER_MS) {
    return 'stale';
  }
  if (target === null) return 'unknown-target';
  if (kind === 'Chamber' && target === 0) return 'passive';
  if (target > 0) {
    if (current > target + 10) return 'over';
    if (Math.abs(current - target) <= 3) return 'at';
    if (current < target) return 'heating';
    return 'cooling';
  }
  return current > 45 ? 'cooling' : 'off';
}

function roleLabel(kind: TemperatureTelemetry['kind']): string {
  return kind === 'Nozzle' ? 'Hotend' : kind;
}

function fromSensor(sensor: PrinterSensor, now: number, receipt: number | null | undefined): TemperatureTelemetry {
  const kind = sensor.kind as TemperatureTelemetry['kind'];
  const parsedUpdatedAt = sensor.lastUpdated ? Date.parse(sensor.lastUpdated) : Number.NaN;
  const updatedAt = sensor.lastUpdated == null ? receipt ?? null : Number.isFinite(parsedUpdatedAt) ? parsedUpdatedAt : null;
  // An unavailable sensor is no longer reported, so its last values are never shown.
  const current = sensor.available ? findReading(sensor, 'Temperature') : null;
  const target = sensor.available ? findReading(sensor, 'TargetTemperature') : null;
  const writableMax = sensor.writable?.find((descriptor) => descriptor.quantity === 'TargetTemperature')?.max;
  const fallbackMax = kind === 'Bed' ? 120 : kind === 'Chamber' ? 80 : 300;
  const max = Math.max(
    typeof writableMax === 'number' && Number.isFinite(writableMax) && writableMax > 0 ? writableMax : fallbackMax,
    current ?? 0,
    target ?? 0,
  );

  return {
    id: sensor.id,
    label: roleLabel(kind),
    sensorName: sensor.displayName,
    kind,
    current,
    target,
    updatedAt,
    max,
    state: classify(kind, current, target, updatedAt, now),
  };
}

function fromLegacyField(
  kind: 'Nozzle' | 'Bed',
  current: number | null | undefined,
  target: number | null | undefined,
  receipt: number | null | undefined,
  now: number,
): TemperatureTelemetry | null {
  const reading = finiteOrNull(current);
  if (reading === null) return null;
  const setpoint = finiteOrNull(target);
  const fallbackMax = kind === 'Bed' ? 120 : 300;
  return {
    id: kind === 'Nozzle' ? 'hotend' : 'bed',
    label: roleLabel(kind),
    sensorName: roleLabel(kind),
    kind,
    current: reading,
    target: setpoint,
    updatedAt: receipt ?? null,
    max: Math.max(fallbackMax, reading, setpoint ?? 0),
    state: classify(kind, reading, setpoint, receipt ?? null, now),
  };
}

function temperatureSensors(sensors: PrinterSensor[] | undefined): PrinterSensor[] {
  return (sensors ?? []).filter(
    (sensor) => sensor.kind === 'Nozzle' || sensor.kind === 'Bed' || sensor.kind === 'Chamber',
  );
}

function byName(left: PrinterSensor, right: PrinterSensor) {
  return left.displayName.localeCompare(right.displayName, undefined, { numeric: true });
}

function toolLabel(sensor: PrinterSensor, nozzles: PrinterSensor[]) {
  return sensor.displayName && !nozzles.some(other => other.id !== sensor.id && other.displayName === sensor.displayName)
    ? sensor.displayName : sensor.id;
}

/**
 * Primary gauges for a printer: the active hotend, the bed and, only when the
 * printer reports one, the chamber. Values come only from what the backend
 * reports; nothing is interpolated or invented.
 */
export function getPrinterTemperatureTelemetry(
  printer: TemperatureSource,
  now = Date.now(),
): TemperatureTelemetry[] {
  const sensors = temperatureSensors(printer.sensors);
  const nozzles = sensors.filter((sensor) => sensor.kind === 'Nozzle');
  const activeNozzle = nozzles.find((sensor) => sensor.id === printer.activeExtruderId);
  // A lone sensor can be displayed as a measurement without claiming it's active.
  const solo = nozzles.length === 1 && printer.activeExtruderId === undefined ? nozzles[0] : undefined;
  const bed = sensors.find((sensor) => sensor.kind === 'Bed');
  const chamber = sensors.find((sensor) => sensor.kind === 'Chamber');

  let hotend: TemperatureTelemetry | null;
  if (activeNozzle) {
    const reading = fromSensor(activeNozzle, now, printer.sensorSnapshotReceivedAt);
    hotend = nozzles.length > 1 ? { ...reading, label: toolLabel(activeNozzle, nozzles), activeTool: true } : reading;
  } else if (solo) {
    hotend = { ...fromSensor(solo, now, printer.sensorSnapshotReceivedAt), label: solo.displayName };
  } else if (nozzles.length) {
    hotend = { id: 'unidentified-active-tool', label: 'Active tool', sensorName: 'Active tool', kind: 'Nozzle',
      current: null, target: null, updatedAt: null, max: 300, state: 'unknown-tool' };
  } else {
    hotend = fromLegacyField('Nozzle', printer.hotendTemp, printer.hotendTarget, printer.hotendReceivedAt, now);
  }
  const bedTelemetry = bed
    ? fromSensor(bed, now, printer.sensorSnapshotReceivedAt)
    : fromLegacyField('Bed', printer.bedTemp, printer.bedTarget, printer.bedReceivedAt, now);

  return [
    ...(hotend ? [hotend] : []),
    ...(bedTelemetry ? [bedTelemetry] : []),
    ...(chamber ? [fromSensor(chamber, now, printer.sensorSnapshotReceivedAt)] : []),
  ];
}

/** All remaining nozzle reports, including every nozzle when the active identity is unknown. */
export function getOtherNozzleTemperatures(
  printer: TemperatureSource,
  now = Date.now(),
): TemperatureTelemetry[] {
  const nozzles = temperatureSensors(printer.sensors).filter((sensor) => sensor.kind === 'Nozzle').sort(byName);
  if (nozzles.length === 1 && printer.activeExtruderId === undefined) return [];

  return nozzles
    .filter((sensor) => sensor.id !== printer.activeExtruderId)
    .map((sensor) => ({ ...fromSensor(sensor, now, printer.sensorSnapshotReceivedAt), label: toolLabel(sensor, nozzles) }));
}

/** Gauge placeholders for printers whose readings must not be shown (offline or out of service). */
export function getTemperaturePlaceholders(printer: TemperatureSource): TemperatureTelemetry[] {
  const sensors = temperatureSensors(printer.sensors);
  const hasChamber = sensors.some((sensor) => sensor.kind === 'Chamber');
  const kinds: TemperatureTelemetry['kind'][] = ['Nozzle', 'Bed', ...(hasChamber ? ['Chamber' as const] : [])];
  return kinds.map((kind) => ({
    id: `placeholder-${kind}`,
    label: roleLabel(kind),
    sensorName: roleLabel(kind),
    kind,
    current: null,
    target: null,
    updatedAt: null,
    max: kind === 'Bed' ? 120 : kind === 'Chamber' ? 80 : 300,
    state: 'missing',
  }));
}