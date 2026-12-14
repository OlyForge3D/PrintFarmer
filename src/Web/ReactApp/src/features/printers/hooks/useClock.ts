import { useSyncExternalStore } from 'react';

const CLOCK_INTERVAL_MS = 10_000;
const listeners = new Set<() => void>();
let now = Date.now();
let timer: ReturnType<typeof setInterval> | undefined;

function ensureTimer() {
  if (timer) return;
  now = Date.now();
  timer = setInterval(() => {
    now = Date.now();
    listeners.forEach((notify) => notify());
  }, CLOCK_INTERVAL_MS);
  (timer as { unref?: () => void }).unref?.();
}

function subscribe(listener: () => void) {
  ensureTimer();
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
    if (!listeners.size) {
      clearInterval(timer);
      timer = undefined;
    }
  };
}

const noopSubscribe = () => () => undefined;
const readNow = () => now;

/**
 * A shared clock with 10-second resolution, so readings can age into "stale"
 * without new data arriving. One interval serves every subscriber.
 */
export function useClock(enabled: boolean): number {
  return useSyncExternalStore(enabled ? subscribe : noopSubscribe, readNow);
}
