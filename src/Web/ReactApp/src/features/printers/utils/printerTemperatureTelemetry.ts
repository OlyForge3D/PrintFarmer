import type { Printer, PrinterSensor, PrinterSensorReading } from '@/types/api';

export const PRINTER_TEMPERATURE_STALE_AFTER_MS = 30_000;
const MAX_EXTRA_NOZZLES = 5;

export type TemperatureState =
  | 'heating'
  | 'at'
  | 'cooling'
  | 'over'
  | 'off'
  | 'passive'
  | 'stale'
  | 'missing';

export interface TemperatureTelemetry {
  id: string;
  /** Short role label shown above the gauge (Hotend, Bed, Chamber, or the tool name). */
  label: string;
  /** Name reported by the backend, kept for tooltips and accessible descriptions. */
  sensorName: string;
  kind: 'Nozzle' | 'Bed' | 'Chamber';
  current: number | null;
  target: number | null;
  /** Backend report time, or first local receipt of an undated sensor snapshot. */
  updatedAt: number | null;
  max: number;
  state: TemperatureState;
}

type TemperatureSource = Pick<Printer, 'sensors' | 'activeExtruderId' | 'hotendTemp' | 'hotendTarget' | 'bedTemp' | 'bedTarget'>
  & { sensorSnapshotReceivedAt?: number | null };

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
  // A timestamp is optional; when present it must be recent for the value to read as live.
  if (updatedAt !== null && (updatedAt > now + 5_000 || now - updatedAt > PRINTER_TEMPERATURE_STALE_AFTER_MS)) {
    return 'stale';
  }
  if (kind === 'Chamber' && (target === null || target <= 0)) return 'passive';
  if (target !== null && target > 0) {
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
    state: current !== null && updatedAt === null && (sensor.lastUpdated != null || receipt === null)
      ? 'stale' : classify(kind, current, target, updatedAt, sensor.lastUpdated == null ? Math.max(now, receipt ?? now) : now),
  };
}

function fromLegacyField(
  kind: 'Nozzle' | 'Bed',
  current: number | null | undefined,
  target: number | null | undefined,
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
    updatedAt: null,
    max: Math.max(fallbackMax, reading, setpoint ?? 0),
    state: classify(kind, reading, setpoint, null, now),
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
  const nozzles = sensors.filter((sensor) => sensor.kind === 'Nozzle').sort(byName);
  const activeNozzle = nozzles.find((sensor) => sensor.id === printer.activeExtruderId) ?? nozzles[0];
  const bed = sensors.find((sensor) => sensor.kind === 'Bed');
  const chamber = sensors.find((sensor) => sensor.kind === 'Chamber');

  const hotend = activeNozzle
    ? fromSensor(activeNozzle, now, printer.sensorSnapshotReceivedAt)
    : fromLegacyField('Nozzle', printer.hotendTemp, printer.hotendTarget, now);
  const bedTelemetry = bed
    ? fromSensor(bed, now, printer.sensorSnapshotReceivedAt)
    : fromLegacyField('Bed', printer.bedTemp, printer.bedTarget, now);

  return [
    ...(hotend ? [hotend] : []),
    ...(bedTelemetry ? [bedTelemetry] : []),
    ...(chamber ? [fromSensor(chamber, now, printer.sensorSnapshotReceivedAt)] : []),
  ];
}

/** Inactive tools on a multi-head printer, capped at five. */
export function getOtherNozzleTemperatures(
  printer: TemperatureSource,
  now = Date.now(),
): TemperatureTelemetry[] {
  const nozzles = temperatureSensors(printer.sensors).filter((sensor) => sensor.kind === 'Nozzle').sort(byName);
  if (nozzles.length < 2) return [];
  const activeId = nozzles.some((sensor) => sensor.id === printer.activeExtruderId)
    ? printer.activeExtruderId
    : nozzles[0].id;

  return nozzles
    .filter((sensor) => sensor.id !== activeId)
    .slice(0, MAX_EXTRA_NOZZLES)
    .map((sensor) => ({ ...fromSensor(sensor, now, printer.sensorSnapshotReceivedAt), label: sensor.displayName }));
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