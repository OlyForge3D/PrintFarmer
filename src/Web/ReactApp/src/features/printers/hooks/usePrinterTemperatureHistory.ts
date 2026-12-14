import { useEffect, useEffectEvent, useRef, useState } from 'react';
import type { PrinterDisplay } from '@/common/hooks/usePrinterDisplay';
import type { Printer, PrinterSensor } from '@/types/api';

export const PRINTER_TEMPERATURE_HISTORY_MS = 30 * 60_000;

export interface PrinterTemperatureHistorySample {
  sensorId: string;
  sensorName: string;
  kind: 'Nozzle' | 'Bed' | 'Chamber';
  observedAt: number;
  temperature: number;
  target: number | null;
  /** Do not join across an unavailable/absent sensor or disconnected printer. */
  startsSegment: boolean;
}

export type PrinterTemperatureHistory = Readonly<Record<string, readonly PrinterTemperatureHistorySample[]>>;
const EMPTY_HISTORY: PrinterTemperatureHistory = {};

interface SensorCursor {
  sensors: Printer['sensors'];
  lastObservation: Map<string, number>;
  continuous: Set<string>;
}

type SensorSource = Pick<PrinterDisplay, 'id' | 'sensors' | 'isOnline' | 'isEnabled' | 'sensorSnapshotReceivedAt'>;

function readTemperature(sensor: PrinterSensor, quantity: 'Temperature' | 'TargetTemperature') {
  const value = sensor.readings.find(reading => reading.quantity === quantity)?.value;
  return typeof value === 'number' && Number.isFinite(value) ? value : null;
}

function prune(history: PrinterTemperatureHistory, cutoff: number): PrinterTemperatureHistory {
  let next: Record<string, readonly PrinterTemperatureHistorySample[]> | undefined;
  for (const [id, samples] of Object.entries(history)) {
    if (!samples.some(sample => sample.observedAt < cutoff)) continue;
    next ??= { ...history };
    const recent = samples.filter(sample => sample.observedAt >= cutoff);
    if (recent.length) next[id] = recent;
    else delete next[id];
  }
  return next ?? history;
}

/**
 * Call once with the unfiltered, live fleet (before switching between grid and Focus).
 * A timestamp-less reading is dated on receipt of a new complete sensor array,
 * never on a clock tick, unrelated printer update, or change in scalar temperature.
 * Without a focused id this is a write-only buffer: no React state updates.
 * With an id, publish only its samples. Changing selection never resets collection.
 */
export function usePrinterTemperatureHistory(printers: readonly SensorSource[], focusedPrinterId?: string): PrinterTemperatureHistory {
  const [history, setHistory] = useState<PrinterTemperatureHistory>(EMPTY_HISTORY);
  const collected = useRef<PrinterTemperatureHistory>({});
  const cursors = useRef(new Map<string, SensorCursor>());
  const published = useRef<PrinterTemperatureHistory>(EMPTY_HISTORY);

  // Read the latest selection without restarting the eviction clock on navigation.
  const publish = useEffectEvent(() => {
    if (!focusedPrinterId) return;
    const samples = collected.current[focusedPrinterId];
    if (published.current[focusedPrinterId] === samples && (samples || published.current === EMPTY_HISTORY)) return;
    published.current = samples ? { [focusedPrinterId]: samples } : EMPTY_HISTORY;
    setHistory(published.current);
  });

  useEffect(() => {
    const receivedAt = Date.now();
    const additions = new Map<string, PrinterTemperatureHistorySample[]>();
    const missingPrinters = new Set(cursors.current.keys());
    for (const printer of printers) {
      missingPrinters.delete(printer.id);
      const { sensors } = printer;
      const connected = printer.isOnline && printer.isEnabled !== false;
      let cursor = cursors.current.get(printer.id);
      if (!cursor) {
        cursor = { sensors: undefined, lastObservation: new Map(), continuous: new Set() };
        cursors.current.set(printer.id, cursor);
      }
      if (!connected) cursor.continuous.clear();
      const newSnapshot = cursor.sensors !== sensors;
      cursor.sensors = sensors;
      // Reconnecting with the same cached snapshot is not a new observation.
      if (!connected || !newSnapshot) continue;

      const present = new Set<string>();
      const samples: PrinterTemperatureHistorySample[] = [];
      // Respect the fleet's first receipt, including null ("first seen unavailable").
      // Older sources lacking this metadata can still be dated on first array receipt.
      const snapshotTime = printer.sensorSnapshotReceivedAt === undefined ? receivedAt : printer.sensorSnapshotReceivedAt;
      for (const sensor of sensors ?? []) {
        const { id, kind } = sensor;
        if (!sensor.available || (kind !== 'Nozzle' && kind !== 'Bed' && kind !== 'Chamber')) continue;
        const temperature = readTemperature(sensor, 'Temperature');
        const observedAt = sensor.lastUpdated == null ? snapshotTime : Date.parse(sensor.lastUpdated);
        if (temperature === null || observedAt === null || !Number.isFinite(observedAt) || observedAt > receivedAt ||
            observedAt < receivedAt - PRINTER_TEMPERATURE_HISTORY_MS) continue;
        const previous = cursor.lastObservation.get(id);
        if (previous !== undefined && observedAt <= previous) {
          // A repeated timestamp preserves continuity only if there was no intervening gap.
          if (cursor.continuous.has(id)) present.add(id);
          continue;
        }
        samples.push({
          sensorId: id, sensorName: sensor.displayName, kind, observedAt, temperature,
          target: readTemperature(sensor, 'TargetTemperature'),
          startsSegment: !cursor.continuous.has(id),
        });
        cursor.lastObservation.set(id, observedAt);
        present.add(id);
      }
      cursor.continuous = present;
      if (samples.length) additions.set(printer.id, samples);
    }

    for (const id of missingPrinters) cursors.current.delete(id);
    if (additions.size || missingPrinters.size) {
      const next = { ...collected.current };
      for (const id of missingPrinters) delete next[id];
      for (const [id, samples] of additions) next[id] = [...(next[id] ?? []), ...samples];
      collected.current = next;
    }
    publish();
  }, [printers, focusedPrinterId]);

  useEffect(() => {
    // Evict old data even if every device stopped reporting. Never generate samples here.
    const timer = setInterval(() => {
      const cutoff = Date.now() - PRINTER_TEMPERATURE_HISTORY_MS;
      collected.current = prune(collected.current, cutoff);
      publish();
      for (const cursor of cursors.current.values()) {
        for (const [id, time] of cursor.lastObservation) {
          if (time < cutoff) {
            cursor.lastObservation.delete(id);
            cursor.continuous.delete(id);
          }
        }
      }
    }, 60_000);
    return () => clearInterval(timer);
  }, []);

  return focusedPrinterId && history[focusedPrinterId] ? history : EMPTY_HISTORY;
}
