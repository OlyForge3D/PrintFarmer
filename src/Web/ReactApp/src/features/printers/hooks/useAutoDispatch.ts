import { useEffect, useEffectEvent, useLayoutEffect, useRef, useState } from 'react';
import { notifyManager, QueryClient, replaceEqualDeep, useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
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
import { getPrinterJobReadRevision, listPredatesPrinterRun } from '@/services/printerJobSnapshots';
import { apiClient, type QueueJobRevisions } from '@/services/api';
import { queryKeys } from '@/common/hooks/queryKeys';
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
  Printer,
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
 * A known list without this printer means removal (null). Only in the absence of a shared snapshot
 * can a standalone banner use the individual record, which may itself be unloaded (undefined).
 */
function cachedRow(queryClient: QueryClient, printerId: string) {
  const shared = queryClient.getQueryData<AutoDispatchGlobalStatus>(KEYS.globalStatus);
  return shared ? shared.printers.find(status => status.printerId === printerId) ?? null
    : queryClient.getQueryData<AutoDispatchStatus>(KEYS.status(printerId));
}

/**
 * The server pushes a dispatch's own status before replying. A row already showing exactly that answer
 * is not newer; revision tags alone can't tell, because another job or queue can share them.
 */
function carriesAnswer(row: AutoDispatchStatus | undefined, answer: AutoDispatchStatus) {
  return !!row && replaceEqualDeep(row, mergeStatusSnapshot(row, answer)) === row;
}

/**
 * Whether the printer's list row, detail record and live job report are still the ones a request was sent
 * against. Live reports replace each other with every reading, so only the job one shows counts, and
 * whether the printer started a run since sending (even one that has already ended).
 */
function watchPrinter(queryClient: QueryClient, printerId: string) {
  const listRow = () => queryClient.getQueryData<Printer[]>(queryKeys.printers)?.find(p => p.id === printerId);
  const detailRow = () => queryClient.getQueryData<Printer>(queryKeys.printer(printerId));
  const liveJob = () => {
    const s = printerSignalRService.getLastStatus(printerId);
    return JSON.stringify(s && [s.isOnline, s.state, s.jobName, s.fileName, s.progress, s.currentJobThumbnailUrl]);
  };
  const listed = listRow();
  const detail = detailRow();
  const live = liveJob();
  const runRevision = getPrinterJobReadRevision();
  return () => listRow() === listed && detailRow() === detail && liveJob() === live &&
    !listPredatesPrinterRun(printerSignalRService.getLastStatus(printerId), runRevision);
}

/** The queued job a status offers; consent for one occurrence never answers a replacement, revision or requeue. */
function jobOccurrence(status: AutoDispatchStatus) {
  return JSON.stringify([status.nextJobId ?? null, status.nextJobETag ?? null]);
}

function requireStatusEtag(
  value: string | null | undefined,
  label: string
): string {
  if (!value) throw new Error(`${label} is unavailable; refresh and review again.`);
  return value;
}

export type ConfirmBedClearResult =
  | { kind: 'retired' }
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
      canSubmit: (client: QueryClient) => boolean;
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

/** Shows a dispatch as starting on the views that will display it; called only for an answer that still applies. */
type ShowDispatchFeedback = (jobName: string) => void;

export function useConfirmBedClear(
  visible?: readonly AutoDispatchStatus[], permitted = true, showStarting?: ShowDispatchFeedback,
  acceptsChallenge?: (status: AutoDispatchStatus) => boolean,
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
      // TanStack can defer the mutation after the click. Recheck here, with no await before transport.
      if (confirmFilamentOverride && !variables.canSubmit(qc)) return { kind: 'retired' };
      const dispatchStateETag = requireStatusEtag(
        status.dispatchStateETag,
        'Dispatch-state ETag'
      );
      if (status.nextJobKind !== 'FilamentCalibration') {
        const sent = cachedRow(qc, status.printerId);
        const printerUnchanged = watchPrinter(qc, status.printerId);
        const result = await wait(() => confirmFilamentOverride
          ? confirmAutoDispatchReady(
              status.printerId,
              dispatchStateETag,
              true,
              variables.overrideJobETag,
              variables.filamentCheckETag
            )
          : confirmAutoDispatchReady(status.printerId, dispatchStateETag));
        // Apply the answer only over the status it answers and the printer it was sent to, before the
        // post-request refresh; a newer row, record or job report on that printer keeps it out of every cache.
        const current = cachedRow(qc, status.printerId);
        const superseded = current === null || sent === null ||
          (current !== sent && !carriesAnswer(current, result.status)) || !printerUnchanged() ||
          (result.requiresFilamentOverride === true && acceptsChallenge?.(result.status) === false);
        if (!superseded) {
          syncAutoDispatchCaches(qc, result.status);
          if (showStarting && result.dispatchInitiated === true && result.nextJob &&
              !result.dispatchReconciliationPending && !result.filamentCheckChanged) {
            showStarting(result.nextJob.name);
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
    onSuccess: (response, variables) => {
      if (response.kind === 'retired') return;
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
  /** The queued job occurrence offered when the request was sent. */
  job: string;
  /** The dispatch-state revision the request was sent at. */
  sent: string | null;
}

function readyOffer(status: AutoDispatchStatus) {
  return { job: jobOccurrence(status), revision: status.dispatchStateETag ?? null };
}

function cachedOffer(client: QueryClient, id: string, visible: readonly AutoDispatchStatus[] | undefined) {
  const snapshot = client.getQueryState<AutoDispatchGlobalStatus>(KEYS.globalStatus);
  if (snapshot) return snapshot.status === 'success' ? snapshot.data?.printers.find(p => p.printerId === id) : undefined;
  // A standalone banner may only have props and an individual record with partial fields.
  const row = visible?.find(p => p.printerId === id);
  const individual = client.getQueryData<AutoDispatchStatus>(KEYS.status(id));
  return individual ? mergeStatusSnapshot(row, individual) : row;
}

// Two dispatch updates can land in one render. Only listen while a request or consent is outstanding.
function watchOffer(client: QueryClient, id: string, observe: () => void) {
  return client.getQueryCache().subscribe(event => {
    if (event.type !== 'updated' || (event.action.type !== 'success' && event.action.type !== 'error')) return;
    const [prefix, key, printerId] = event.query.queryKey;
    if (prefix === KEYS.all[0] && (key === KEYS.globalStatus[1] || (key === 'status' && printerId === id))) observe();
  });
}

interface PendingOffer {
  job: string;
  sent: string | null;
  revisions: Set<string | null>;
  unsubscribe: () => void;
}

// A challenge may push its own revision before the reply. No other intervening revision belongs
// to this request, even if a stale read has already restored the original offer.
function acceptsRevision(scope: PendingOffer, status: AutoDispatchStatus) {
  return [...scope.revisions].every(revision => revision === scope.sent || revision === (status.dispatchStateETag ?? null));
}

// The view can still show the request revision until the challenge's own status arrives.
function answerable({ status, job, sent }: FilamentOverrideChallenge, offer: ReturnType<typeof readyOffer> | undefined) {
  return offer?.job === job && (offer.revision === (status.dispatchStateETag ?? null) || offer.revision === sent);
}

/**
 * @param showStarting Optimistic feedback for a dispatch whose answer still applies.
 * @param visible Rows whose ready action is offered right now.
 * @param permitted Whether the operator holds bed-clear acknowledgement and start permissions.
 * @param offersReady Reapply this view's ready action rules to a cached row not yet rendered.
 */
export function useAutoDispatchReadyFlow(
  showStarting: ShowDispatchFeedback | undefined,
  visible: readonly AutoDispatchStatus[] | undefined,
  permitted: boolean,
  offersReady: (status: AutoDispatchStatus) => boolean,
) {
  const client = useQueryClient();
  const scopes = useRef(new Map<string, PendingOffer>());
  const confirmation = useConfirmBedClear(visible, permitted, showStarting, status => {
    const scope = scopes.current.get(status.printerId);
    return !!scope && acceptsRevision(scope, status);
  });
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
  // Consent belongs to the ready action that asked for it, for the queued job it offered. Only a request
  // sent while that printer's action is offered, with auto-dispatch on, to an operator who may answer can
  // install a challenge. Each offer has its own identity and denial has none, so neither an answer to a
  // request sent while denied nor one sent before the action went away (revoke, occupancy, filter,
  // removal, auto-dispatch switched off) or its job changed (replacement, revision, requeue) can open
  // consent, even when the same row returns. Retiring at commit keeps it out of every later render and handler.
  const offered = new Map(permitted && visible
    ? visible.filter(status => status.enabled).map(status => [status.printerId, readyOffer(status)] as const)
    : []);
  const offeredKey = JSON.stringify([...offered]);
  const live = challenge && answerable(challenge, offered.get(challenge.status.printerId)) ? challenge : null;
  const shown = useRef({ live, offersReady, visible });
  useLayoutEffect(() => { shown.current = { live, offersReady, visible }; });
  const currentOffer = (id: string) => {
    const row = cachedOffer(client, id, shown.current.visible);
    return row?.enabled ? readyOffer(row) : undefined;
  };
  const retireScope = (id: string) => {
    scopes.current.get(id)?.unsubscribe();
    scopes.current.delete(id);
  };
  const observeOffer = (id: string, offer: ReturnType<typeof readyOffer> | undefined) => {
    const scope = scopes.current.get(id);
    if (!scope) return;
    if (offer?.job !== scope.job) retireScope(id);
    else scope.revisions.add(offer.revision);
  };
  const beginOffer = (status: AutoDispatchStatus, job: string) => {
    if (!permitted || status.nextJobKind === 'FilamentCalibration') return;
    const id = status.printerId;
    const observe = () => observeOffer(id, currentOffer(id));
    const scope: PendingOffer = {
      job, sent: status.dispatchStateETag ?? null, revisions: new Set(),
      unsubscribe: watchOffer(client, id, observe),
    };
    scopes.current.set(id, scope);
    observeOffer(id, offered.get(id));
    observe();
    return scope;
  };
  const consent = useRef<{ reviewed: FilamentOverrideChallenge; unsubscribe: () => void } | null>(null);
  const closeChallenge = (reviewed = consent.current?.reviewed, fromCache = false) => {
    if (!reviewed || consent.current?.reviewed !== reviewed) return;
    consent.current.unsubscribe();
    consent.current = null;
    const dismiss = () => setChallenge(previous => previous === reviewed ? null : previous);
    // A visible dialog closes with the query observers so focus follows the updated row.
    // Withdraw queued consent immediately, before its first render.
    if (fromCache && shown.current.live === reviewed) notifyManager.schedule(dismiss);
    else dismiss();
  };
  const openChallenge = (reviewed: FilamentOverrideChallenge) => {
    const id = reviewed.status.printerId;
    const observe = () => {
      if (!answerable(reviewed, currentOffer(id))) closeChallenge(reviewed, true);
    };
    // Subscribe before releasing the request's observer, not after React commits the dialog.
    consent.current?.unsubscribe();
    consent.current = { reviewed, unsubscribe: watchOffer(client, id, observe) };
    setChallenge(reviewed);
    observe();
  };
  const retireScopes = useEffectEvent(() => {
    for (const id of scopes.current.keys()) observeOffer(id, offered.get(id));
    const reviewed = consent.current?.reviewed;
    if (reviewed && !answerable(reviewed, offered.get(reviewed.status.printerId))) closeChallenge(reviewed);
  });
  useLayoutEffect(() => { retireScopes(); }, [offeredKey, challenge]);
  // Signing out or switching account unmounts this page; a late answer must not warn the next session.
  const mounted = useRef(false);
  useLayoutEffect(() => {
    mounted.current = true;
    const pending = scopes.current;
    return () => {
      mounted.current = false;
      consent.current?.unsubscribe();
      consent.current = null;
      for (const scope of pending.values()) scope.unsubscribe();
      pending.clear();
    };
  }, []);

  const handleStandardResult = (
    { result, superseded }: Extract<ConfirmBedClearResult, { kind: 'standard' }>,
    printerName: string,
    printerId: string,
    scope: PendingOffer | undefined,
  ) => {
    if (!result.nextJob) {
      toast.success(`Bed clear confirmed for ${printerName} — no jobs queued`);
      return;
    }

    const dispatchInitiated = result.dispatchInitiated === true;
    if (result.requiresFilamentOverride && !dispatchInitiated) {
      if (scope && scope === scopes.current.get(printerId) && acceptsRevision(scope, result.status)) {
        openChallenge({ status: result.status, printerName, result, job: scope.job, sent: scope.sent });
      } else if (scope) {
        if (consent.current?.reviewed.status.printerId === printerId) closeChallenge();
      } else if (mounted.current) {
        // Accurate before or after a regrant: this request was sent while denied and can't be confirmed.
        toast.warning(
          `${printerName} needs a filament override, but this request was sent without both bed-clear acknowledgement and start permissions, so it can't be confirmed. With both permissions, use Mark Ready again to review it.`,
          { duration: 10000 }
        );
      }
      return;
    }

    if (result.filamentCheckChanged) {
      closeChallenge();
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

    closeChallenge();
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

  const submit = async (variables: ConfirmBedClearVariables, printerName: string, job: string) => {
    const status = getReviewedStatus(variables);
    const pending = beginOffer(status, job);
    try {
      const response = await confirmation.mutateAsync(variables);
      if (response.kind === 'calibration') {
        // Accepted and replayed acknowledge an outbox command, not a print.
        confirmation.handOff(status.printerId, status);
      } else if (response.kind === 'standard') {
        handleStandardResult(response, printerName, status.printerId, pending);
      }
      return response;
    } finally {
      retireScope(status.printerId);
    }
  };

  const confirmReady = async (status: AutoDispatchStatus, printerName: string) => {
    const id = status.printerId;
    if (checkFor(status) || locks.current.has(id)) return;
    locks.current.add(id);
    try {
      const wait = manualStartDeadline();
      if (status.enabled) {
        try {
          await submit(status, printerName, jobOccurrence(status));
          return;
        } catch (error) {
          if (!hasDispatchErrorCode(error, AUTO_DISPATCH_DISABLED_ERROR_CODE)) throw error;
        }
      }
      // With auto-dispatch off (including a stale enabled row), only record the clear bed (#4027).
      await markBedClear.mutateAsync({ printerId: id, wait, reviewed: status });
    } finally {
      locks.current.delete(id);
    }
  };

  const confirmFilamentOverride = async () => {
    const reviewed = live;
    if (!reviewed || !mounted.current || shown.current.live !== reviewed) return;
    const id = reviewed.status.printerId;
    if (checkFor(reviewed.status) || locks.current.has(id)) return;
    locks.current.add(id);
    try {
      const response = await submit({
        status: reviewed.status,
        confirmFilamentOverride: true,
        canSubmit: currentClient => {
          const view = shown.current;
          if (!mounted.current || view.live !== reviewed || consent.current?.reviewed !== reviewed) return false;
          const row = cachedOffer(currentClient, id, view.visible);
          return !!row?.enabled && view.offersReady(row) && answerable(reviewed, readyOffer(row));
        },
        overrideJobETag:
          reviewed.result.nextJob?.jobETag ??
          reviewed.status.nextJobETag ??
          '',
        filamentCheckETag: reviewed.result.filamentCheckETag ?? '',
      }, reviewed.printerName, reviewed.job);
      if (response.kind === 'retired') closeChallenge(reviewed);
    } catch (error) {
      // A rejected dispatch invalidates this consent; the operator must review
      // the refreshed printer state and confirm bed clear again.
      closeChallenge(reviewed);
      throw error;
    } finally {
      locks.current.delete(id);
    }
  };

  return {
    checkFor,
    challenge: live,
    confirmation,
    markBedClear,
    confirmReady,
    confirmFilamentOverride,
    cancelFilamentOverride: () => closeChallenge(),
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
