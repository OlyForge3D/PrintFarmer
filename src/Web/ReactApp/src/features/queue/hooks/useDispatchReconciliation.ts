import { useQuery } from '@tanstack/react-query';
import { apiClient } from '@/services/api';
import { manualStartDeadline } from '@/services/api/manualStart';
import type {
  AutoDispatchEffectiveState,
  DispatchReconciliationRequiredError,
} from '@/types/api';

const RECONCILIATION_STALE_TIME_MS = 30_000;
// While a start stays unconfirmed, re-read so a matching print that appears later is offered.
const UNRESOLVED_CLAIM_POLL_MS = 10_000;
const STARTING_STATE: AutoDispatchEffectiveState = 'Starting';

export const dispatchReconciliationQueryKey = (printerId: string) =>
  ['dispatch-reconciliation', printerId] as const;

/**
 * Reads a printer's dispatch reconciliation resource while `enabled`.
 * A `freshnessKey` gives the caller its own cache entry so it never reuses an older snapshot.
 */
export function useDispatchReconciliation(
  printerId: string | undefined,
  enabled: boolean,
  freshnessKey?: string | null
) {
  const baseKey = dispatchReconciliationQueryKey(printerId ?? '');
  return useQuery({
    queryKey: freshnessKey === undefined ? baseKey : [...baseKey, freshnessKey ?? ''],
    queryFn: () => manualStartDeadline()(() => apiClient.getDispatchReconciliation(printerId!)),
    networkMode: 'always',
    enabled: enabled && !!printerId && freshnessKey !== null,
    staleTime: RECONCILIATION_STALE_TIME_MS,
    refetchInterval: query => query.state.data?.reconciliation.hasIndeterminateClaim ? UNRESOLVED_CLAIM_POLL_MS : false,
    retry: false,
  });
}

/**
 * Printer-card probe: only printers whose current job is still `Starting`
 * can hold an indeterminate claim, so idle and printing cards issue no request.
 */
export function useStuckDispatchClaim(
  printerId: string,
  autoDispatchState: AutoDispatchEffectiveState | string | undefined
) {
  const { data } = useDispatchReconciliation(printerId, autoDispatchState === STARTING_STATE);
  return data?.reconciliation.hasIndeterminateClaim ? data.reconciliation : undefined;
}

/** Narrows a cancel/abort failure to the typed "dispatch reconciliation required" 409. */
export function dispatchReconciliationRequired(
  error: unknown
): (DispatchReconciliationRequiredError & { printerId: string }) | undefined {
  if (typeof error !== 'object' || error === null) return undefined;
  const { statusCode, data } = error as { statusCode?: number; data?: unknown };
  if (statusCode !== 409 || typeof data !== 'object' || data === null) return undefined;
  const body = data as Partial<DispatchReconciliationRequiredError>;
  return body.error === 'dispatch_reconciliation_required' && typeof body.printerId === 'string'
    ? (body as DispatchReconciliationRequiredError & { printerId: string })
    : undefined;
}
