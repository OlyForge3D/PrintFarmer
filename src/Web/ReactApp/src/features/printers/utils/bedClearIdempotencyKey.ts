import { generateUUID } from '@/utils/uuid';

/**
 * Returns a stable idempotency key for one reviewed bed-clear acknowledgement,
 * so a retried confirmation for the same job and revisions replays instead of
 * starting twice.
 */
export function stableBedClearIdempotencyKey(
  jobId: string | null | undefined,
  jobETag: string | null | undefined,
  dispatchStateETag: string | null | undefined
): string {
  const storageKey = `printfarmer:bed-clear:${jobId ?? 'missing'}:${jobETag ?? 'missing'}:${dispatchStateETag ?? 'missing'}`;
  const existing = localStorage.getItem(storageKey);
  if (existing) return existing;
  const created = generateUUID();
  localStorage.setItem(storageKey, created);
  return created;
}
