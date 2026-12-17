import { mutationErrorStatus } from '@/common/utils/mutationError';

// Bound the operator's wait, not the lifetime of the server's claimed transfer.
export const MANUAL_START_WAIT_MS = 10_000;

export function startPrinterName(name?: string | null) {
  const label = name?.trim();
  return label && !/^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i.test(label) ? label : 'this printer';
}

export function manualStartDeadline() {
  const end = performance.now() + MANUAL_START_WAIT_MS;
  return async function wait<T>(request: () => Promise<T>): Promise<T> {
    const remaining = end - performance.now();
    const expired = new DOMException('Manual start wait expired', 'TimeoutError');
    if (remaining <= 0) throw expired;
    let timer: ReturnType<typeof setTimeout> | undefined;
    try {
      const result = await Promise.race([
        request(),
        new Promise<never>((_, reject) => {
          timer = setTimeout(() => reject(expired), remaining);
        }),
      ]);
      if (performance.now() >= end) throw expired;
      return result;
    } finally {
      clearTimeout(timer);
    }
  };
}

export function needsStartCheck(error: unknown) {
  const status = mutationErrorStatus(error);
  return status === undefined || status === 408 || status >= 500;
}
