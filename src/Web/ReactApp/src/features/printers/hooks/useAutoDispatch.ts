import { useEffect, useEffectEvent, useLayoutEffect, useRef, useState } from 'react';
import { QueryClient, replaceEqualDeep, useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { stableBedClearIdempotencyKey } from '@/features/printers/utils/bedClearIdempotencyKey';
import {
  getAutoDispatchStatus,
  getPrinterDispatchStatus,
  setAutoDispatchEnabled,
  setAutoDispatchGlobalEnabled,
  confirmAutoDispatchReady,
  acknowledgeBedClearAndStart,
  skipAutoDispatchJob,
  cancelAutoDispatch,
  preClearAutoDispatchBed,
  getPrinterBedClear,
  markPrinterBedClear,
} from '@/services/api/autoDispatchApi';
import { printerSignalRService } from '@/services/printer-signalr';
import { apiClient, type QueueJobRevisions } from '@/services/api';
import { manualStartDeadline, needsStartCheck } from '@/services/api/manualStart';
import type { StartCheckState } from '@/features/queue/components/StartCheckStatus';
import {
  mutationErrorMessage,
  mutationErrorStatus,
} from '@/common/utils/mutationError';
import { queueSummariesFleetQueryKey } from '@/features/printers/hooks/useQueueSummariesFleet';
import type {
  AutoDispatchGlobalStatus,
  AutoDispatchReadyResult,
  AutoDispatchStatus,
  BedClearAcknowledgementResult,
} from '@/types/api';

const KEYS = {
  all: ['auto-dispatch'] as const,
  status: (printerId: string) => [...KEYS.all, 'status', printerId] as const,
  bedClear: (printerId: string) => [...KEYS.all, 'bed-clear', printerId] as const,
  // Single cache key for the full AutoDispatchGlobalStatus payload. Both the
  // per-printer/all-printers list views and the dashboard's global status view
  // derive from this one cached value via `select`, so there is only one
  // request to GET /api/auto-dispatch/status per poll interval regardless of
  // how many consumers are mounted.
  globalStatus: ['auto-dispatch', 'global-status'] as const,
};

const autoDispatchQueryClients = new Set<QueryClient>();
let autoDispatchSignalRUnsubscribe: (() => void) | undefined;

// Shared freshness window for the KEYS.globalStatus query. All consumers
// (useAutoDispatchGlobalStatus, useAutoDispatchStatus, useAllAutoDispatchStatuses)
// must agree on the same staleTime/refetchInterval so that whichever one mounts
// first and whichever one mounts second draw the identical "is this still
// fresh?" conclusion. Divergent per-hook staleTime values previously let a
// later-mounting consumer decide the shared cache entry was already stale
// and re-trigger a fetch (#1547).
export const GLOBAL_STATUS_STALE_TIME_MS = 8_000;
const GLOBAL_STATUS_REFETCH_INTERVAL_MS = 10_000;

// Single-flight guard around the GET /api/auto-dispatch/status request itself.
// TanStack Query already dedupes concurrent fetches for observers that share
// one Query instance in one QueryClient, but that guarantee only holds once
// every mounted consumer has actually subscribed to the *same* in-flight
// fetch. On a cold navigation, Layout's useAllAutoDispatchStatuses and the
// lazy-loaded dashboard's useAutoDispatchGlobalStatus can each independently
// decide (via shouldFetchOnMount) to call queryFn before the other has
// subscribed, producing two real HTTP requests moments apart (#1547). This
// wrapper collapses any overlapping calls into the one underlying request
// regardless of the exact observer-mount timing that triggered them.
let inflightGlobalStatusRequest: Promise<AutoDispatchGlobalStatus> | null = null;

function fetchAutoDispatchGlobalStatus(): Promise<AutoDispatchGlobalStatus> {
  if (!inflightGlobalStatusRequest) {
    const request: Promise<AutoDispatchGlobalStatus> = getAutoDispatchStatus().finally(() => {
      // Only clear the guard if it still points at *this* request. A forced
      // refresh (see resetAutoDispatchGlobalStatusInFlight below) may have
      // already replaced it with a newer in-flight request by the time this
      // older one settles; clearing unconditionally here would wipe out
      // tracking for that newer, still-pending request.
      if (inflightGlobalStatusRequest === request) {
        inflightGlobalStatusRequest = null;
      }
    });
    inflightGlobalStatusRequest = request;
  }
  return inflightGlobalStatusRequest;
}

/**
 * Drops the single-flight guard so the next call to
 * fetchAutoDispatchGlobalStatus() issues a brand-new HTTP request instead of
 * reusing whatever request (e.g. a still-pending background poll) happened
 * to be in flight. Explicit mutation invalidation/refetch must never be
 * satisfied by a pre-mutation response, so every mutation success/error
 * handler that invalidates or refetches KEYS.globalStatus (or the broader
 * KEYS.all prefix, which includes it) calls this first.
 */
function resetAutoDispatchGlobalStatusInFlight() {
  inflightGlobalStatusRequest = null;
}

/**
 * Test-only escape hatch. Vitest does not reset this module's top-level
 * state between `it()` blocks within the same test file, so a leftover
 * in-flight promise reference from one test could otherwise leak into the
 * next and mask real dedup regressions. Call this in `beforeEach`.
 */
export function __resetAutoDispatchGlobalStatusSingleFlightForTests() {
  resetAutoDispatchGlobalStatusInFlight();
}

function mergeStatusSnapshot<T extends AutoDispatchStatus>(
  previousStatus: T | undefined,
  nextStatus: AutoDispatchStatus,
): T {
  return {
    ...previousStatus,
    ...nextStatus,
    printerName: nextStatus.printerName ?? previousStatus?.printerName,
    isReady: nextStatus.isReady ?? previousStatus?.isReady,
    currentJobName: nextStatus.currentJobName ?? previousStatus?.currentJobName,
    lastActivity: nextStatus.lastActivity ?? previousStatus?.lastActivity,
    bedPreConfirmed: nextStatus.bedPreConfirmed ?? previousStatus?.bedPreConfirmed,
    readyGateChecks: nextStatus.readyGateChecks ?? previousStatus?.readyGateChecks,
    attentionMessage: nextStatus.attentionMessage ?? previousStatus?.attentionMessage,
    attentionReason: nextStatus.attentionReason ?? previousStatus?.attentionReason,
    operatorAction: nextStatus.operatorAction ?? previousStatus?.operatorAction,
  } as T;
}

function upsertStatus<T extends AutoDispatchStatus>(statuses: T[], nextStatus: AutoDispatchStatus): T[] {
  const nextStatuses = [...statuses];
  const existingIndex = nextStatuses.findIndex((status) => status.printerId === nextStatus.printerId);

  if (existingIndex >= 0) {
    nextStatuses[existingIndex] = mergeStatusSnapshot(nextStatuses[existingIndex], nextStatus);
    return nextStatuses;
  }

  nextStatuses.push(mergeStatusSnapshot<T>(undefined, nextStatus));
  return nextStatuses;
}

function syncAutoDispatchCaches(queryClient: QueryClient, nextStatus: AutoDispatchStatus) {
  queryClient.setQueryData<AutoDispatchStatus | undefined>(KEYS.status(nextStatus.printerId), (existing) =>
    mergeStatusSnapshot(existing, nextStatus),
  );
  queryClient.setQueryData<AutoDispatchGlobalStatus | undefined>(KEYS.globalStatus, (existing) => {
    if (!existing) {
      return existing;
    }

    return {
      ...existing,
      printers: upsertStatus(existing.printers, nextStatus),
    };
  });
}

/**
 * A printer's row in the shared status that every surface shows. Structural sharing keeps its identity
 * when an update leaves it unchanged, so a new identity means a newer status arrived.
 */
function cachedRow(queryClient: QueryClient, printerId: string) {
  return queryClient.getQueryData<AutoDispatchGlobalStatus>(KEYS.globalStatus)?.printers
    .find(status => status.printerId === printerId);
}

/**
 * The server pushes a dispatch's own status before replying. A row already showing exactly that answer
 * is not newer; revision tags alone can't tell, because another job or queue can share them.
 */
function carriesAnswer(row: AutoDispatchStatus | undefined, answer: AutoDispatchStatus) {
  return !!row && replaceEqualDeep(row, mergeStatusSnapshot(row, answer)) === row;
}

function requireStatusEtag(
  value: string | null | undefined,
  label: string
): string {
  if (!value) throw new Error(`${label} is unavailable; refresh and review again.`);
  return value;
}

export type ConfirmBedClearResult =
  | { kind: 'standard'; result: AutoDispatchReadyResult; superseded: boolean }
  | {
      kind: 'calibration';
      result: Extract<
        BedClearAcknowledgementResult,
        { kind: 'accepted' | 'replayed' }
      >;
    };

export type ConfirmBedClearVariables =
  | AutoDispatchStatus
  | {
      status: AutoDispatchStatus;
      confirmFilamentOverride: true;
      overrideJobETag: string;
      filamentCheckETag: string;
    };

function getReviewedStatus(variables: ConfirmBedClearVariables): AutoDispatchStatus {
  return 'status' in variables ? variables.status : variables;
}

function reviewedMutationError(
  statusCode: number,
  detail: string | undefined,
  errorCode?: string
): Error & { statusCode: number; data: { detail?: string; error?: string } } {
  return Object.assign(
    new Error(detail ?? 'The reviewed mutation was not accepted.'),
    { statusCode, data: { detail, ...(errorCode ? { error: errorCode } : {}) } }
  );
}

const AUTO_DISPATCH_DISABLED_ERROR_CODE = 'auto_dispatch_disabled';

function hasDispatchErrorCode(error: unknown, code: string): boolean {
  if (typeof error !== 'object' || error === null) return false;
  const data = (error as { data?: unknown }).data;
  return (
    typeof data === 'object' &&
    data !== null &&
    (data as { error?: unknown }).error === code
  );
}

async function handleMutationError(
  queryClient: QueryClient,
  error: unknown,
  fallback: string,
  printerId?: string
) {
  const status = mutationErrorStatus(error);
  if (status === 412 || status === 428) {
    // Force a genuinely fresh fetch rather than reusing whatever background
    // poll happened to be in flight when this conflict was detected.
    resetAutoDispatchGlobalStatusInFlight();
    const exactRefetch = printerId
      ? queryClient.refetchQueries({
          queryKey: KEYS.status(printerId),
          exact: true,
          type: 'active',
        })
      : Promise.resolve();
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: KEYS.all }),
      queryClient.invalidateQueries({ queryKey: ['job-queue'] }),
      queryClient.invalidateQueries({ queryKey: queueSummariesFleetQueryKey }),
      queryClient.refetchQueries({
        queryKey: KEYS.globalStatus,
        exact: true,
        type: 'active',
      }),
      exactRefetch,
    ]);
  }
  toast.error(mutationErrorMessage(error, fallback));
}

function ensureAutoDispatchSignalRSubscription() {
  if (autoDispatchSignalRUnsubscribe) {
    return;
  }

  void printerSignalRService.connect();
  autoDispatchSignalRUnsubscribe = printerSignalRService.onAutoDispatchStateChanged((status) => {
    autoDispatchQueryClients.forEach((queryClient) => {
      syncAutoDispatchCaches(queryClient, status);
    });
  });
}

function useAutoDispatchSignalRSync() {
  const queryClient = useQueryClient();

  useEffect(() => {
    autoDispatchQueryClients.add(queryClient);
    ensureAutoDispatchSignalRSubscription();

    return () => {
      autoDispatchQueryClients.delete(queryClient);

      if (autoDispatchQueryClients.size === 0 && autoDispatchSignalRUnsubscribe) {
        autoDispatchSignalRUnsubscribe();
        autoDispatchSignalRUnsubscribe = undefined;
      }
    };
  }, [queryClient]);
}

/** Dashboard hook — returns full global status including readyGateChecks */
export function useAutoDispatchGlobalStatus() {
  useAutoDispatchSignalRSync();
  return useQuery({
    queryKey: KEYS.globalStatus,
    queryFn: fetchAutoDispatchGlobalStatus,
    staleTime: GLOBAL_STATUS_STALE_TIME_MS,
    refetchInterval: GLOBAL_STATUS_REFETCH_INTERVAL_MS,
  });
}

/**
 * Per-printer auto-dispatch status derived from the shared global-status query.
 * Uses `select` so all cards share one query instead of N+1 individual calls.
 */
export function useAutoDispatchStatus(printerId: string) {
  useAutoDispatchSignalRSync();
  return useQuery({
    queryKey: KEYS.globalStatus,
    queryFn: fetchAutoDispatchGlobalStatus,
    select: (data: AutoDispatchGlobalStatus) =>
      data.printers.find(s => s.printerId === printerId),
    enabled: !!printerId,
    refetchInterval: GLOBAL_STATUS_REFETCH_INTERVAL_MS,
    staleTime: GLOBAL_STATUS_STALE_TIME_MS,
  });
}

export function useSetAutoDispatchEnabled() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: async ({
      printerId,
      enabled,
      dispatchStateETag,
      printerETag,
    }: {
      printerId: string;
      enabled: boolean;
      dispatchStateETag: string;
      printerETag: string;
    }) => {
      await setAutoDispatchEnabled(
        printerId,
        enabled,
        dispatchStateETag,
        printerETag
      );
    },
    onSuccess: () => {
      resetAutoDispatchGlobalStatusInFlight();
      qc.invalidateQueries({ queryKey: KEYS.globalStatus });
    },
    onError: (error, variables) =>
      handleMutationError(
        qc,
        error,
        'Failed to update auto-dispatch',
        variables.printerId
      ),
  });
}

/**
 * Derives the flat printer-status list from the shared global-status query via
 * `select`, so this hook shares one cached request with useAutoDispatchGlobalStatus
 * instead of polling GET /api/auto-dispatch/status a second time.
 */
export function useAllAutoDispatchStatuses() {
  const qc = useQueryClient();
  useAutoDispatchSignalRSync();
  const query = useQuery({
    queryKey: KEYS.globalStatus,
    queryFn: fetchAutoDispatchGlobalStatus,
    select: (data: AutoDispatchGlobalStatus) => data.printers ?? [],
    staleTime: GLOBAL_STATUS_STALE_TIME_MS,
    refetchInterval: GLOBAL_STATUS_REFETCH_INTERVAL_MS,
  });

  const data = query.data;
  useEffect(() => {
    if (data) {
      for (const status of data) {
        qc.setQueryData(KEYS.status(status.printerId), status);
      }
    }
  }, [data, qc]);

  return query;
}

export function useSetAllAutoDispatchEnabled() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: async ({
      enabled,
      statuses,
    }: {
      enabled: boolean;
      statuses: AutoDispatchStatus[];
    }) => {
      await setAutoDispatchGlobalEnabled(enabled, statuses);
    },
    onSuccess: () => {
      resetAutoDispatchGlobalStatusInFlight();
      qc.invalidateQueries({ queryKey: KEYS.all });
    },
    onError: (error) =>
      handleMutationError(qc, error, 'Failed to update farm auto-dispatch'),
  });
}

// Do not turn validation failures before the POST into an uncertain hand-off.
function unconfirmedBedClear(error: unknown) {
  if (hasDispatchErrorCode(error, 'printer_offline_or_stale')) return false;
  return needsStartCheck(error) && (mutationErrorStatus(error) !== undefined ||
    (error instanceof DOMException && error.name === 'TimeoutError') ||
    (typeof error === 'object' && error !== null && ('isAxiosError' in error || 'isTimeout' in error)));
}

interface ActiveCalibration {
  jobETag: string;
  dispatchStateETag: string;
  jobDispatchETag?: string | null;
  state: 'Printing' | 'Paused';
}

interface BedClearCheck extends StartCheckState {
  reviewed?: AutoDispatchStatus;
  activeCalibration?: ActiveCalibration;
  candidate?: AutoDispatchStatus;
  verified?: boolean;
}

const HELD_CHECK_TEXT = 'Checking needs bed-clear acknowledgement and start permissions.';

function pendingCalibration(status: AutoDispatchStatus) {
  return status.enabled === true && status.state === 'PendingReady' && !status.isReady &&
    !status.currentJobName && status.queueDepth > 0 && status.nextJobKind === 'FilamentCalibration';
}

function sameOccurrence(a: AutoDispatchStatus, b: AutoDispatchStatus) {
  return a.printerId === b.printerId && a.nextJobId === b.nextJobId &&
    a.nextJobETag === b.nextJobETag && a.dispatchStateETag === b.dispatchStateETag &&
    a.nextJobPrinterConfigRevision === b.nextJobPrinterConfigRevision;
}

function requeueCandidate(status: AutoDispatchStatus, reviewed: AutoDispatchStatus, active: ActiveCalibration) {
  return pendingCalibration(status) && status.nextJobId === reviewed.nextJobId &&
    !!status.nextJobETag && status.nextJobETag !== reviewed.nextJobETag && status.nextJobETag !== active.jobETag &&
    !!status.dispatchStateETag && status.dispatchStateETag !== reviewed.dispatchStateETag &&
    status.dispatchStateETag !== active.dispatchStateETag && status.dispatchStateETag !== active.jobDispatchETag;
}

function confirmedQueuedCalibration(job: QueueJobRevisions, status: AutoDispatchStatus, afterActivity: boolean) {
  if (job.status !== 'Queued' || job.hasPendingBedClear !== false || !pendingCalibration(status) ||
      job.id !== status.nextJobId || job.rowVersion !== status.nextJobETag ||
      job.dispatchStateRowVersion !== status.dispatchStateETag ||
      !('jobKind' in job) || job.jobKind !== 'FilamentCalibration') return false;
  const result = job.dispatchResult;
  // Once a print was observed, an omitted result can't prove the attempt ended.
  if (!result) return !afterActivity;
  if (afterActivity && (!result.attemptId?.trim() || !result.jobRevision || !result.dispatchStateRevision)) return false;
  // Abort terminalizes external ownership without changing the historical Accepted outcome.
  return result.requiresReconciliation === false &&
    ['Accepted', 'Rejected', 'FailedBeforeStart', 'OperatorRecovered'].includes(result.outcome) &&
    (result.jobRevision == null || result.jobRevision === job.rowVersion) &&
    (result.dispatchStateRevision == null || result.dispatchStateRevision === job.dispatchStateRowVersion);
}

function useBedClearChecks(printerOnly: boolean, visible?: readonly AutoDispatchStatus[], permitted = true) {
  const qc = useQueryClient();
  const [checks, setChecks] = useState<Record<string, BedClearCheck>>({});
  // One entry per read in flight; identity, not value, says which read is current, so a read
  // that was retired can't become current again when a later check reuses its reviewed value.
  const reading = useRef(new Map<string, { reviewed?: AutoDispatchStatus; candidate?: AutoDispatchStatus }>());
  // Calibration reads need bed-clear acknowledgement and start permissions. Losing them retires
  // every calibration read, including the first after an acknowledgement, so an answer to one
  // sent before a revoke can't settle anything after a regrant. Hiding a row is not a revoke.
  const readable = useRef(permitted);
  // Signing out or switching account unmounts every surface but keeps the shared caches. Unmounting
  // likewise retires calibration reads, and a confirmation that answers later starts none. This
  // assumes hosts are not hidden while mounted (Suspense re-suspend, <Activity hidden>): a hide, or
  // a development Fast Refresh, also retires a read in flight and leaves its check pending, with no
  // write, until the host mounts again.
  const alive = useRef(false);
  useLayoutEffect(() => {
    const attempts = reading.current;
    alive.current = true;
    return () => {
      alive.current = false;
      if (printerOnly) return;
      for (const [id, attempt] of attempts) {
        if (attempt.reviewed?.nextJobKind === 'FilamentCalibration') attempts.delete(id);
      }
    };
  }, [printerOnly]);

  const heldCheck = (
    printerId: string, reviewed: AutoDispatchStatus, activeCalibration?: ActiveCalibration,
  ): BedClearCheck => ({
    reviewed, activeCalibration, held: true, failed: false, poll: false, pendingText: HELD_CHECK_TEXT,
    onCheck: () => { void check(printerId, reviewed, activeCalibration); },
  });

  const check = async (
    printerId: string, reviewed?: AutoDispatchStatus,
    activeCalibration?: ActiveCalibration, candidate?: AutoDispatchStatus,
  ) => {
    // A poll or Check again saved before the revoke does nothing: no read, and no change to the held check.
    // Neither does any calibration check, such as a confirmation's hand-off, after unmount.
    if (!printerOnly && (!readable.current || !alive.current) &&
        reviewed?.nextJobKind === 'FilamentCalibration') return;
    const active = reading.current.get(printerId);
    if (active && active.reviewed === reviewed && active.candidate === candidate) return;
    const attempt = { reviewed, candidate };
    reading.current.set(printerId, attempt);
    const current = () => reading.current.get(printerId) === attempt;
    const onCheck = () => { void check(printerId, reviewed, activeCalibration, candidate); };
    const update = (result: Omit<BedClearCheck, 'onCheck' | 'reviewed' | 'candidate'>) =>
      setChecks(previous => ({
        ...previous, [printerId]: { ...attempt, activeCalibration, onCheck, ...result },
      }));
    // A background poll keeps the last confirmed text; only a first or operator check says Checking.
    setChecks(previous => {
      const prior: BedClearCheck | undefined = previous[printerId];
      const kept = prior && !prior.held && prior.reviewed === reviewed && prior.candidate === candidate && !prior.failed
        ? prior.pendingText : undefined;
      return { ...previous, [printerId]: { ...attempt, activeCalibration, failed: false, onCheck, pendingText: kept } };
    });
    const wait = manualStartDeadline();
    try {
      // A status poll already in flight when the operator clicked is not
      // evidence of the result. Only issue fresh reads, never retry the POST.
      const key = printerOnly ? KEYS.bedClear(printerId) : KEYS.status(printerId);
      const previous = qc.getQueryData(key);
      const previousGlobal = qc.getQueryData(KEYS.globalStatus);
      let pendingText: string | undefined;
      let poll = false;
      let observed = activeCalibration;
      if (printerOnly) {
        const bed = await wait(() => getPrinterBedClear(printerId));
        if (!current()) return;
        if (bed?.printerId !== printerId || typeof bed.confirmed !== 'boolean') {
          throw new Error('Bed confirmation unavailable');
        }
        if (qc.getQueryData(key) === previous) qc.setQueryData(key, bed);
        if (bed.confirmed && reviewed) pendingText = 'Bed marked clear';
      } else {
        const jobId = reviewed?.nextJobKind === 'FilamentCalibration' ? reviewed.nextJobId : undefined;
        const [status, job] = await wait(() => Promise.all([
          getPrinterDispatchStatus(printerId),
          jobId ? apiClient.getQueueJob(jobId) : undefined,
        ]));
        if (!current()) return;
        if (status?.printerId !== printerId || !status.state || !status.dispatchStateETag) {
          throw new Error('Dispatch status unavailable');
        }
        if (jobId) {
          if (job?.id !== jobId || job.assignedPrinterId !== printerId || !job.rowVersion ||
              !job.status || typeof job.hasPendingBedClear !== 'boolean') {
            throw new Error('Calibration status unavailable');
          }
          if (job.hasPendingBedClear) pendingText = 'Waiting in queue';
          else if (job.status === 'Starting' || job.status === 'Printing' || job.status === 'Paused') {
            pendingText = job.status;
          }
          poll = job.hasPendingBedClear || job.status === 'Starting';
          if (!poll && (job.status === 'Printing' || job.status === 'Paused')) {
            // Abort can land between the two GETs. Don't record the printer's
            // post-Abort revision as active when the job supplies its own.
            const printerShowsQueue = pendingCalibration(status) && status.nextJobId === jobId;
            if (candidate && printerShowsQueue &&
                (job.rowVersion !== status.nextJobETag || job.dispatchStateRowVersion !== status.dispatchStateETag)) {
              throw new Error('Active calibration and queued printer revisions disagree');
            }
            observed = {
              state: job.status, jobETag: job.rowVersion,
              dispatchStateETag: printerShowsQueue && job.dispatchStateRowVersion
                ? job.dispatchStateRowVersion : status.dispatchStateETag,
              jobDispatchETag: job.dispatchStateRowVersion,
            };
          }
          const global = qc.getQueryData<AutoDispatchGlobalStatus>(KEYS.globalStatus);
          const currentRow = global?.printers.find(row => row.printerId === printerId);
          if (!pendingText && (!confirmedQueuedCalibration(job, status, !!activeCalibration) ||
              (global !== previousGlobal && (!currentRow || !pendingCalibration(currentRow) || !sameOccurrence(currentRow, status))))) {
            throw new Error('Calibration requeue unconfirmed');
          }
          if (candidate) {
            // A recheck only answers this displayed occurrence. Never write its potentially
            // superseded snapshots into the shared dashboard or printer caches.
            if (!pendingCalibration(status) || !sameOccurrence(candidate, status)) {
              throw new Error('Calibration revisions changed');
            }
            if (pendingText) return update({ failed: false, pendingText, poll, activeCalibration: observed });
            return update({ failed: false, verified: true });
          }
        }
        if (qc.getQueryData(key) === previous && (!jobId || qc.getQueryData(KEYS.globalStatus) === previousGlobal)) {
          syncAutoDispatchCaches(qc, status);
        }
      }
      resetAutoDispatchGlobalStatusInFlight();
      void qc.invalidateQueries({ queryKey: KEYS.globalStatus });
      void qc.invalidateQueries({ queryKey: ['queue-jobs'] });
      void qc.invalidateQueries({ queryKey: ['job-queue'] });
      void qc.invalidateQueries({ queryKey: queueSummariesFleetQueryKey });
      if (pendingText) {
        update({ failed: false, pendingText, poll, activeCalibration: observed });
        return;
      }
      setChecks(previous => {
        const next = { ...previous };
        delete next[printerId];
        return next;
      });
    } catch {
      if (current()) update({ failed: true });
    } finally {
      if (current()) reading.current.delete(printerId);
    }
  };
  // A changed row authorizes only a read. Retire its answer (including an
  // in-flight one) when it leaves the visible, authorized set, even if the
  // same ID and revisions later reappear.
  const observeRequeues = useEffectEvent(() => {
    const shown = permitted ? visible : undefined;
    for (const [id, entry] of Object.entries(checks)) {
      const { activeCalibration, reviewed, candidate } = entry;
      if (!activeCalibration || !reviewed || entry.held) continue;
      const row = shown?.find(status => status.printerId === id);
      if (row && requeueCandidate(row, reviewed, activeCalibration)) {
        if (!candidate || !sameOccurrence(candidate, row)) void check(id, reviewed, activeCalibration, row);
      } else if (candidate) {
        if (reading.current.get(id)?.candidate === candidate) reading.current.delete(id);
        setChecks(previous => previous[id] !== entry ? previous : {
          ...previous,
          [id]: { reviewed, activeCalibration, failed: false, pendingText: activeCalibration.state, onCheck: entry.onCheck },
        });
      }
    }
  });
  useEffect(() => { observeRequeues(); }, [checks, visible, permitted]);

  // At commit, so no later render or handler can use an earlier period's read.
  const syncPeriod = useEffectEvent((allowed: boolean) => {
    if (printerOnly || allowed === readable.current) return;
    readable.current = allowed;
    if (!allowed) {
      for (const [id, attempt] of reading.current) {
        if (attempt.reviewed?.nextJobKind === 'FilamentCalibration') reading.current.delete(id);
      }
      setChecks(previous => {
        const next = { ...previous };
        for (const [id, entry] of Object.entries(previous)) {
          if (!entry.held && entry.reviewed?.nextJobKind === 'FilamentCalibration') {
            next[id] = heldCheck(id, entry.reviewed, entry.activeCalibration);
          }
        }
        return next;
      });
      return;
    }
    // Only fresh reads resume verification; an observed print waits for its own requeue.
    for (const [id, entry] of Object.entries(checks)) {
      const { held, reviewed, activeCalibration } = entry;
      if (!held || !reviewed) continue;
      if (!activeCalibration) {
        void check(id, reviewed);
        continue;
      }
      setChecks(previous => previous[id] !== entry ? previous : {
        ...previous,
        [id]: {
          reviewed, activeCalibration, failed: false, pendingText: activeCalibration.state,
          onCheck: () => { void check(id, reviewed, activeCalibration); },
        },
      });
    }
  });
  useLayoutEffect(() => { syncPeriod(permitted); }, [permitted]);

  const recordClear = (printerId: string, reviewed: AutoDispatchStatus) => {
    reading.current.delete(printerId);
    setChecks(previous => ({
      ...previous,
      [printerId]: {
        reviewed, failed: false, pendingText: 'Bed marked clear',
        onCheck: () => { void check(printerId, reviewed); },
      },
    }));
  };
  /** Starts checking after a POST answer. Unlike a saved callback, it still records a held check while denied. */
  const handOff = (printerId: string, reviewed: AutoDispatchStatus) => {
    // After unmount an answer starts nothing, not even a held check.
    if (!printerOnly && !alive.current && reviewed.nextJobKind === 'FilamentCalibration') return;
    if (!printerOnly && !readable.current && reviewed.nextJobKind === 'FilamentCalibration') {
      reading.current.delete(printerId);
      setChecks(previous => ({ ...previous, [printerId]: heldCheck(printerId, reviewed) }));
      return;
    }
    void check(printerId, reviewed);
  };
  /** Drops a check that a newer read already answered; its own read, if pending, is ignored. */
  const settleCheck = (printerId: string) => {
    reading.current.delete(printerId);
    setChecks(previous => {
      if (!(printerId in previous)) return previous;
      const next = { ...previous };
      delete next[printerId];
      return next;
    });
  };
  return { checks, check, handOff, recordClear, settleCheck };
}

type PrepareDispatchFeedback = () => (jobName: string) => boolean;

export function useConfirmBedClear(
  visible?: readonly AutoDispatchStatus[], permitted = true, prepareFeedback?: PrepareDispatchFeedback,
) {
  const qc = useQueryClient();
  const { checks, handOff } = useBedClearChecks(false, visible, permitted);
  const mutation = useMutation({
    networkMode: 'always',
    retry: false,
    mutationFn: async (variables: ConfirmBedClearVariables): Promise<ConfirmBedClearResult> => {
      const wait = manualStartDeadline();
      const status = getReviewedStatus(variables);
      const confirmFilamentOverride =
        'status' in variables && variables.confirmFilamentOverride;
      const dispatchStateETag = requireStatusEtag(
        status.dispatchStateETag,
        'Dispatch-state ETag'
      );
      if (status.nextJobKind !== 'FilamentCalibration') {
        // Without the shared status, the printer's own record is the newest status to protect.
        const row = () => cachedRow(qc, status.printerId) ??
          qc.getQueryData<AutoDispatchStatus>(KEYS.status(status.printerId));
        const sent = row();
        const showStarting = prepareFeedback?.();
        const result = await wait(() => confirmFilamentOverride
          ? confirmAutoDispatchReady(
              status.printerId,
              dispatchStateETag,
              true,
              variables.overrideJobETag,
              variables.filamentCheckETag
            )
          : confirmAutoDispatchReady(status.printerId, dispatchStateETag));
        // Apply the answer only over the status it answers, before the post-request refresh.
        const current = row();
        let superseded = current !== sent && !carriesAnswer(current, result.status);
        if (!superseded) {
          syncAutoDispatchCaches(qc, result.status);
          if (showStarting && result.dispatchInitiated === true && result.nextJob &&
              !result.dispatchReconciliationPending && !result.filamentCheckChanged) {
            superseded = !showStarting(result.nextJob.name);
          }
        }
        return { kind: 'standard', result, superseded };
      }
      const jobId = status.nextJobId;
      const jobETag = requireStatusEtag(status.nextJobETag, 'Job ETag');
      if (!jobId) throw new Error('The exact calibration job is unavailable.');
      const result = await wait(() => acknowledgeBedClearAndStart({
        jobId,
        printerId: status.printerId,
        jobETag,
        dispatchStateETag,
        expectedPrinterConfigRevision: status.nextJobPrinterConfigRevision,
        requireAutoDispatchEnabled: true,
        idempotencyKey: stableBedClearIdempotencyKey(jobId, jobETag, dispatchStateETag),
      }));
      if (result.kind !== 'accepted' && result.kind !== 'replayed') {
        throw reviewedMutationError(
          result.httpStatus,
          'detail' in result ? result.detail : undefined,
          'errorCode' in result ? result.errorCode : undefined
        );
      }
      return {
        kind: 'calibration',
        result,
      };
    },
    onSuccess: (_, variables) => {
      const status = getReviewedStatus(variables);
      resetAutoDispatchGlobalStatusInFlight();
      qc.invalidateQueries({ queryKey: KEYS.status(status.printerId) });
      qc.invalidateQueries({ queryKey: KEYS.globalStatus });
      qc.invalidateQueries({ queryKey: ['job-queue'] });
      // Confirming bed-clear dispatches the next queued job, changing that
      // printer's (and potentially others') "X of Y" queue-summary label.
      qc.invalidateQueries({ queryKey: queueSummariesFleetQueryKey });
    },
    onError: (error, variables) => {
      const reviewed = getReviewedStatus(variables);
      const printerId = reviewed.printerId;
      if (unconfirmedBedClear(error)) {
        handOff(printerId, reviewed);
        return;
      }
      // Any rejection leaves the reviewed state unknown; refresh it so the
      // banner reflects why dispatch did not start.
      qc.invalidateQueries({ queryKey: KEYS.status(printerId) });
      if (hasDispatchErrorCode(error, AUTO_DISPATCH_DISABLED_ERROR_CODE)) {
        // The ready flow records a printer-level bed clear instead (issue #4027).
        if (!('status' in variables && variables.confirmFilamentOverride)) return;
        // A filament override has no such fallback, so nothing was recorded and its refusal is reported.
        // Every view still shows auto-dispatch on; read it afresh, not from a refresh begun before the refusal.
        resetAutoDispatchGlobalStatusInFlight();
        qc.invalidateQueries({ queryKey: KEYS.globalStatus });
      }
      void handleMutationError(
        qc,
        error,
        'Failed to acknowledge the clear bed. Review the printer and confirm again.',
        printerId
      );
    },
  });
  return { ...mutation, checks, handOff };
}

interface FilamentOverrideChallenge {
  status: AutoDispatchStatus;
  printerName: string;
  result: AutoDispatchReadyResult;
}

/**
 * @param visible Rows whose ready action is offered right now.
 * @param permitted Whether the operator holds bed-clear acknowledgement and start permissions.
 */
export function useAutoDispatchReadyFlow(
  prepareFeedback: PrepareDispatchFeedback | undefined,
  visible: readonly AutoDispatchStatus[] | undefined,
  permitted: boolean,
) {
  const confirmation = useConfirmBedClear(visible, permitted, prepareFeedback);
  const markBedClear = useMarkPrinterBedClear();
  const locks = useRef(new Set<string>());
  const checkFor = (status: AutoDispatchStatus): StartCheckState | undefined => {
    const id = status.printerId;
    const confirmed = confirmation.checks[id];
    // With auto-dispatch off, confirming only records a clear bed (issue #4027), which no calibration
    // check answers. Set such a check aside rather than drop it: once auto-dispatch is back on, an
    // observed print still needs a fresh read of its requeue.
    const asked = status.enabled || confirmed?.reviewed?.nextJobKind !== 'FilamentCalibration' ? confirmed : undefined;
    return [asked, markBedClear.checks[id]].find(check => {
      const reviewed = check?.reviewed;
      if (check?.activeCalibration && reviewed?.nextJobId === status.nextJobId) {
        return !check.verified || !check.candidate || !pendingCalibration(status) ||
          !sameOccurrence(check.candidate, status);
      }
      return reviewed && reviewed.nextJobId === status.nextJobId &&
        (reviewed.dispatchStateETag === status.dispatchStateETag ||
          (check === confirmed && reviewed.nextJobKind === 'FilamentCalibration'));
    });
  };
  const [challenge, setChallenge] = useState<FilamentOverrideChallenge | null>(null);
  // Consent belongs to the ready action that asked for it. Only a request sent while that printer's
  // action is offered, with auto-dispatch on, to an operator who may answer can install a challenge.
  // Each offer has its own identity and denial has none, so neither an answer to a request sent while
  // denied nor one sent before the action went away (revoke, occupancy, filter, removal, auto-dispatch
  // switched off) can open consent, even when the same row returns. Retiring at commit keeps it out of
  // every later render and handler.
  const offered = permitted && visible ? visible.filter(status => status.enabled).map(status => status.printerId) : [];
  const offeredKey = offered.join('\n');
  const scopes = useRef(new Map<string, object>());
  const scopeFor = (printerId: string) => {
    if (!permitted) return null;
    let scope = scopes.current.get(printerId);
    if (!scope) {
      scope = {};
      if (offered.includes(printerId)) scopes.current.set(printerId, scope);
    }
    return scope;
  };
  const retireScopes = useEffectEvent(() => {
    for (const printerId of [...scopes.current.keys()]) {
      if (!offered.includes(printerId)) scopes.current.delete(printerId);
    }
    setChallenge(previous => previous && !offered.includes(previous.status.printerId) ? null : previous);
  });
  useLayoutEffect(() => { retireScopes(); }, [offeredKey]);
  const live = challenge && offered.includes(challenge.status.printerId) ? challenge : null;
  // Signing out or switching account unmounts this page; a late answer must not warn the next session.
  const mounted = useRef(false);
  useLayoutEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);

  const handleStandardResult = (
    { result, superseded }: Extract<ConfirmBedClearResult, { kind: 'standard' }>,
    printerName: string,
    printerId: string,
    scope: object | null,
  ) => {
    if (!result.nextJob) {
      toast.success(`Bed clear confirmed for ${printerName} — no jobs queued`);
      return;
    }

    const dispatchInitiated = result.dispatchInitiated === true;
    if (result.requiresFilamentOverride && !dispatchInitiated) {
      if (scope && scope === scopes.current.get(printerId)) {
        setChallenge({ status: result.status, printerName, result });
      } else if (!scope && mounted.current) {
        // Accurate before or after a regrant: this request was sent while denied and can't be confirmed.
        toast.warning(
          `${printerName} needs a filament override, but this request was sent without both bed-clear acknowledgement and start permissions, so it can't be confirmed. With both permissions, use Mark Ready again to review it.`,
          { duration: 10000 }
        );
      }
      return;
    }

    if (result.filamentCheckChanged) {
      setChallenge(null);
      toast.warning(
        'Filament conditions changed after review. Check the current details and confirm again.',
        { duration: 8000 }
      );
      return;
    }

    if (!dispatchInitiated) {
      toast.warning(
        `Job was not dispatched: ${
          result.filamentCheck?.message ?? 'the server did not initiate dispatch'
        }`,
        { duration: 8000 }
      );
      return;
    }

    setChallenge(null);
    if (result.dispatchReconciliationPending) {
      toast.warning(
        printerName
          ? `Print sent to ${printerName}; waiting for the printer to confirm it started.`
          : 'Print sent; waiting for the printer to confirm it started.',
        { duration: 8000 }
      );
      return;
    }

    if (superseded) {
      const override = result.filamentOverrideApplied ? ' (filament override confirmed)' : '';
      toast.info(`Dispatch was requested for "${result.nextJob.name}"${override}. ${printerName} has a newer status.`);
      return;
    }
    toast.success(
      result.filamentOverrideApplied
        ? `Dispatching "${result.nextJob.name}" to ${printerName} (filament override confirmed)`
        : `Dispatching "${result.nextJob.name}" to ${printerName}`
    );
  };

  const submit = async (
    status: AutoDispatchStatus,
    printerName: string
  ) => {
    const wait = manualStartDeadline();
    const scope = scopeFor(status.printerId);
    // With auto-dispatch off, confirming only records the clear bed; the
    // operator starts the next job manually (issue #4027).
    if (!status.enabled) {
      await markBedClear.mutateAsync({ printerId: status.printerId, wait, reviewed: status });
      return;
    }

    let response: ConfirmBedClearResult;
    try {
      response = await confirmation.mutateAsync(status);
    } catch (error) {
      // The cached status still said auto-dispatch was on.
      if (!hasDispatchErrorCode(error, AUTO_DISPATCH_DISABLED_ERROR_CODE)) throw error;
      await markBedClear.mutateAsync({ printerId: status.printerId, wait, reviewed: status });
      return;
    }
    if (response.kind === 'calibration') {
      // Accepted and replayed acknowledge an outbox command, not a print.
      confirmation.handOff(status.printerId, status);
      return;
    }

    handleStandardResult(response, printerName, status.printerId, scope);
  };

  const confirmReady = async (status: AutoDispatchStatus, printerName: string) => {
    const id = status.printerId;
    if (checkFor(status) || locks.current.has(id)) return;
    locks.current.add(id);
    try {
      await submit(status, printerName);
    } finally {
      locks.current.delete(id);
    }
  };

  const confirmFilamentOverride = async () => {
    const reviewed = live;
    if (!reviewed) return;
    const id = reviewed.status.printerId;
    if (checkFor(reviewed.status) || locks.current.has(id)) return;
    locks.current.add(id);
    const scope = scopeFor(id);
    let response: ConfirmBedClearResult;
    try {
      response = await confirmation.mutateAsync({
        status: reviewed.status,
        confirmFilamentOverride: true,
        overrideJobETag:
          reviewed.result.nextJob?.jobETag ??
          reviewed.status.nextJobETag ??
          '',
        filamentCheckETag: reviewed.result.filamentCheckETag ?? '',
      });
    } catch (error) {
      // A rejected dispatch invalidates this consent; the operator must review
      // the refreshed printer state and confirm bed clear again.
      setChallenge(null);
      throw error;
    } finally {
      locks.current.delete(id);
    }
    if (response.kind === 'standard') {
      handleStandardResult(
        response,
        reviewed.printerName,
        id,
        scope
      );
    }
  };

  return {
    checkFor,
    challenge: live,
    confirmation,
    markBedClear,
    confirmReady,
    confirmFilamentOverride,
    cancelFilamentOverride: () => setChallenge(null),
  };
}

export function useSkipNextJob() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: async (status: AutoDispatchStatus) => {
      await skipAutoDispatchJob(
        status.printerId,
        requireStatusEtag(status.dispatchStateETag, 'Dispatch-state ETag'),
        requireStatusEtag(status.nextJobETag, 'Job ETag')
      );
    },
    onSuccess: (_data, status) => {
      resetAutoDispatchGlobalStatusInFlight();
      qc.invalidateQueries({ queryKey: KEYS.status(status.printerId) });
      qc.invalidateQueries({ queryKey: KEYS.globalStatus });
    },
    onError: (error) =>
      handleMutationError(qc, error, 'Failed to skip the reviewed job'),
  });
}

export function useCancelAutoDispatch() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: async (status: AutoDispatchStatus) => {
      await cancelAutoDispatch(
        status.printerId,
        requireStatusEtag(status.dispatchStateETag, 'Dispatch-state ETag')
      );
    },
    onSuccess: (_data, status) => {
      resetAutoDispatchGlobalStatusInFlight();
      qc.invalidateQueries({ queryKey: KEYS.status(status.printerId) });
      qc.invalidateQueries({ queryKey: KEYS.globalStatus });
    },
    onError: (error) =>
      handleMutationError(qc, error, 'Failed to cancel auto-dispatch'),
  });
}

export function usePreClearBed() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (status: AutoDispatchStatus) =>
      preClearAutoDispatchBed(
        status.printerId,
        requireStatusEtag(status.dispatchStateETag, 'Dispatch-state ETag')
      ),
    onSuccess: (result, status) => {
      resetAutoDispatchGlobalStatusInFlight();
      qc.invalidateQueries({ queryKey: KEYS.status(status.printerId) });
      qc.invalidateQueries({ queryKey: KEYS.globalStatus });
      if (result.bedPreConfirmed) {
        toast.success('Bed pre-cleared — ready for immediate dispatch');
      } else {
        toast.warning(
          result.attentionMessage ??
            'Bed pre-clear stopped because the queued job needs filament confirmation.'
        );
      }
    },
    onError: (error) =>
      handleMutationError(qc, error, 'Failed to pre-clear bed'),
  });
}

export function usePrinterBedClear(printerId: string, enabled: boolean) {
  return useQuery({
    queryKey: KEYS.bedClear(printerId),
    queryFn: () => getPrinterBedClear(printerId),
    enabled: enabled && Boolean(printerId),
    staleTime: 10_000,
  });
}

export function useMarkPrinterBedClear() {
  const qc = useQueryClient();
  const { checks, check, recordClear, settleCheck } = useBedClearChecks(true);
  const mutation = useMutation({
    networkMode: 'always',
    retry: false,
    mutationFn: ({ printerId, wait = manualStartDeadline() }: {
      printerId: string;
      wait?: ReturnType<typeof manualStartDeadline>;
      reviewed?: AutoDispatchStatus;
    }) => wait(() => markPrinterBedClear(printerId)),
    onSuccess: (result, { printerId, reviewed }) => {
      if (reviewed && result.confirmed && result.printerId === printerId) recordClear(printerId, reviewed);
      resetAutoDispatchGlobalStatusInFlight();
      qc.setQueryData(KEYS.bedClear(printerId), result);
      qc.invalidateQueries({ queryKey: KEYS.status(printerId) });
      qc.invalidateQueries({ queryKey: KEYS.globalStatus });
      qc.invalidateQueries({ queryKey: ['job-queue'] });
      qc.invalidateQueries({ queryKey: queueSummariesFleetQueryKey });
      toast.success(
        result.dispatchInitiated
          ? 'Bed marked clear — starting the next queued job'
          : 'Bed marked clear'
      );
    },
    onError: (error, { printerId, reviewed }) => {
      if (unconfirmedBedClear(error)) {
        void check(printerId, reviewed);
        return;
      }
      void qc.invalidateQueries({ queryKey: KEYS.bedClear(printerId) });
      void handleMutationError(qc, error, 'Failed to mark bed clear', printerId);
    },
  });
  return { ...mutation, checks, settleCheck };
}
