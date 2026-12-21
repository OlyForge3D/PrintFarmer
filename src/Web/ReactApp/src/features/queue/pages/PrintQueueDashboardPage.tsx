import { useEffect, useState, useCallback, useRef, useMemo } from "react";
import { useSearchParams, useParams, useNavigate } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { toast } from "sonner";
import { PageTemplate } from "@/common/components/PageTemplate";
import { Alert } from "@/common/components/ui/Alert";
import { ConfirmationModal } from "@/common/components/modals/ConfirmationModal";
import { withSoftBreaks } from "@/common/utils/softBreaks";
import { Tabs } from "@/common/components/ui/Tabs";
import { useKeyboardNavigation } from "@/common/hooks/useKeyboardNavigation";
import { useKeyboardShortcuts } from "@/common/hooks/useKeyboardShortcuts";
import { TableFiltersBar } from "../components/QueueFiltersBar";
import type { IsJobControlPending, QueueJobControl } from "../components/QueueJobActionButton";
import { QueueJobsTable } from "../components/QueueJobsTable";
import { QueueJobsCardView, QueueJobsListView } from "../components/QueueJobsCollectionViews";
import { QueueViewModeSelector, type QueueViewMode } from "../components/QueueViewModeSelector";
import JobDetailsModal from "../components/JobDetailsModal";
import QueueHistoryTab from "../components/QueueHistoryTab";
import DispatchLogTab from "../components/DispatchLogTab";
import QueueTimelineTab from "../components/QueueTimelineTab";
import QueueDateRangeBar, { defaultDateRange } from "../components/QueueDateRangeBar";
import type { DateRange } from "../components/QueueDateRangeBar";
import { AutoDispatchGlobalToggle } from "../components/AutoDispatchGlobalToggle";
import { DispatchRecoveryDialog } from "../components/DispatchRecoveryDialog";
import { ManualStartCheck, type RenderStartCheck } from "@/features/queue/components/ManualStartCheck";
import { manualStartDeadline, needsStartCheck, startPrinterName } from "@/services/api/manualStart";
import { dispatchReconciliationRequired } from "../hooks/useDispatchReconciliation";
import {
  advanceDispatchUploadFence,
  fenceDispatchAttempt,
} from "../utils/dispatchUploadFence";
import type { DispatchUploadFence } from "../utils/dispatchUploadFence";
import { ScheduleModal } from "@/features/scheduling/components/ScheduleModal";
import { apiClient, type QueueJobRevisions } from "@/services/api";
import { submitHistoryRerun } from "@/services/api/history-rerun-intent";
import { printerSignalRService } from "@/services/printer-signalr";
import { usePageTour } from "@/common/hooks/usePageTour";
import { useAuth } from "@/features/auth/hooks/useAuth";
import { printQueueTour } from "@/features/queue/tours/print-queue.tour";
import { HelpButton } from "@/common/components/HelpButton";
import { mergePrinterProgress, mergePrinterThumbnail } from "@/features/queue/utils/printerProgress";
import {
  mutationErrorMessage,
  mutationErrorStatus,
} from "@/common/utils/mutationError";
import { printControlFailure, printControlWarning } from "@/common/utils/print-control-feedback";
import { isPrinterOccupyingState } from "@/common/utils/printerStateDisplay";
import { queueSummariesFleetQueryKey } from "@/features/printers/hooks/useQueueSummariesFleet";
import { stableBedClearIdempotencyKey } from "@/features/printers/utils/bedClearIdempotencyKey";
import { acknowledgeBedClearAndStart } from "@/services/api/autoDispatchApi";
import { useQueueReordering } from "@/features/queue/hooks/useQueueReordering";
import { canReorderQueueView } from "@/features/queue/utils/queueReordering";
import { PrintJobPriority, type DispatchUploadProgressDto } from "@/types/api";
import type {
  HistoryRerunIdentity,
  QueuedPrintJobWithFileMetaDto,
  QueueStatsDto,
} from "@/types/api";

// localStorage keys for persisting user preferences
const STORAGE_KEY_ACTIVE_TAB = 'printfarmer-queue-active-tab';
const STORAGE_KEY_QUEUE_VIEW_MODE = 'printfarmer-queue-view-mode';
const VALID_TABS = ['print-queue', 'timeline', 'history', 'dispatch-log'] as const;
const VALID_QUEUE_VIEW_MODES: QueueViewMode[] = ["table", "list", "cards"];

interface DispatchTarget {
  jobName?: string;
  printerId?: string;
  printerName?: string;
}

interface ActiveJobTarget {
  jobId: string;
  printerId: string | undefined;
}

type CancelTarget = ActiveJobTarget | { jobId: string; rowVersion: string };

function startSnapshotKey({ job, assignedPrinter, dispatchStateRowVersion, hasPendingBedClear }: QueuedPrintJobWithFileMetaDto) {
  return JSON.stringify([job.id, job.assignedPrinterId ?? assignedPrinter?.id, job.status, job.rowVersion,
    job.dispatchResult?.attemptId, job.dispatchResult?.outcome, dispatchStateRowVersion, hasPendingBedClear]);
}

function activeJobTarget(entry?: QueuedPrintJobWithFileMetaDto): ActiveJobTarget | undefined {
  if (!entry || !isPrinterOccupyingState(entry.job.status)) return undefined;
  const printerId = entry.job.assignedPrinterId ?? entry.assignedPrinter?.id;
  return { jobId: entry.job.id, printerId };
}

interface BedClearPrompt {
  jobId: string;
  reviewedRowVersion: string;
  jobName: string;
  printerId: string;
  printerName: string;
  jobETag: string;
  dispatchStateETag: string;
  printerConfigRevision: number;
}

type QueueError = string | { dispatchMessage: string };

function dispatchMessage(target: DispatchTarget, detail: string, nextStep: string): QueueError {
  const name = target.printerName?.trim() || "The selected printer";
  if (target.printerId && /^[0-9a-f-]+$/i.test(target.printerId) &&
      detail.toLowerCase().includes(target.printerId.toLowerCase())) {
    return { dispatchMessage: `${detail.replace(new RegExp(target.printerId, "gi"), () => name)} ${nextStep}` };
  }
  return { dispatchMessage: `${name}: ${detail} ${nextStep}` };
}

export function PrintQueueDashboardPage() {
  const queryClient = useQueryClient();
  const [searchParams] = useSearchParams();
  const { tabId } = useParams<{ tabId?: string }>();
  const navigate = useNavigate();
  const { hasPermission, user } = useAuth();
  const { startTour } = usePageTour({ tourId: 'print-queue', steps: printQueueTour });
  const [pageError, setPageError] = useState<{ value: QueueError; revision: number } | null>(null);
  const error = pageError?.value;
  const errorRevision = useRef(0);
  const setError = useCallback((next: QueueError | null) => {
    // A second report with identical text is still a new warning.
    setPageError(next === null ? null : { value: next, revision: ++errorRevision.current });
  }, []);
  const alertRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!error || typeof error === "string" || !alertRef.current) return;
    const bounds = alertRef.current.getBoundingClientRect();
    if (bounds.top < 0 || bounds.bottom > window.innerHeight) {
      alertRef.current.scrollIntoView({ block: "center", behavior: "instant" });
    }
  }, [error]);
  const [statusFilter, setStatusFilter] = useState<string | null>(null);
  const [modelFilter, setModelFilter] = useState<string | null>(null);
  const [materialFilter, setMaterialFilter] = useState<string | null>(null);
  const [sortBy, setSortBy] = useState<"priority" | "deadline" | "deadline_desc">("priority");
  const [dateRange, setDateRange] = useState<DateRange>(defaultDateRange);
  const [timelineRange, setTimelineRange] = useState<DateRange>(() => {
    const now = Date.now();
    return { from: new Date(now - 12 * 60 * 60 * 1000), to: new Date(now + 12 * 60 * 60 * 1000) };
  });
  const [jobToCancel, setJobToCancel] = useState<CancelTarget | null>(null);
  const jobControlLocks = useRef(new Set<string>());
  const [pendingJobControls, setPendingJobControls] = useState<ReadonlySet<string>>(() => new Set());
  const isJobControlPending: IsJobControlPending = (jobId, action) => pendingJobControls.has(`${jobId}:${action}`);
  const [recoveryTarget, setRecoveryTarget] = useState<{
    printerId: string;
    printerName: string | null;
    jobId: string;
    dispatchAttemptId: string;
    blockedJobName?: string;
  } | null>(null);
  const [bedClearPrompt, setBedClearPrompt] = useState<BedClearPrompt | null>(null);
  const [isConfirmingBedClear, setIsConfirmingBedClear] = useState(false);
  const [queueViewMode, setQueueViewModeState] = useState<QueueViewMode>(() => {
    const saved = localStorage.getItem(STORAGE_KEY_QUEUE_VIEW_MODE);
    return saved && VALID_QUEUE_VIEW_MODES.includes(saved as QueueViewMode) ? (saved as QueueViewMode)
      : window.matchMedia("(max-width: 639px)").matches ? "list" : "table";
  });
  
  // Persist active tab — URL path takes priority, then search param, then localStorage
  const [activeTab, setActiveTabState] = useState(() => {
    if (tabId && VALID_TABS.includes(tabId as typeof VALID_TABS[number])) return tabId;
    const fromUrl = searchParams.get('tab');
    if (fromUrl && VALID_TABS.includes(fromUrl as typeof VALID_TABS[number])) return fromUrl;
    const saved = localStorage.getItem(STORAGE_KEY_ACTIVE_TAB);
    return saved && VALID_TABS.includes(saved as typeof VALID_TABS[number]) ? saved : 'print-queue';
  });
  
  const setActiveTab = useCallback((tab: string) => {
    setActiveTabState(tab);
    localStorage.setItem(STORAGE_KEY_ACTIVE_TAB, tab);
    navigate(`/printQueue/${tab}`, { replace: true });
  }, [navigate]);

  const setQueueViewMode = useCallback((mode: QueueViewMode) => {
    setQueueViewModeState(mode);
    localStorage.setItem(STORAGE_KEY_QUEUE_VIEW_MODE, mode);
  }, []);
  
  const [isJobDetailsModalOpen, setIsJobDetailsModalOpen] = useState(false);
  const [selectedJobId, setSelectedJobId] = useState<string | null>(null);
  const [showDetailPanel, setShowDetailPanel] = useState(false);
  const startLocks = useRef(new Set<string>());
  const [dispatching, setDispatching] = useState<ReadonlySet<string>>(() => new Set());
  const [checks, setChecks] = useState<Record<string, string[]>>({});
  const [dispatchUploadProgressByJobId, setDispatchUploadProgressByJobId] = useState<
    Record<string, DispatchUploadProgressDto>
  >({});
  const uploadAttemptFenceByJobId = useRef<
    Record<string, DispatchUploadFence>
  >({});
  const reviewRequiredJobIds = useRef(new Set<string>());
  const [printProgressByPrinterId, setPrintProgressByPrinterId] = useState<Record<string, number>>({});
  const [printThumbnailByPrinterId, setPrintThumbnailByPrinterId] = useState<Record<string, string>>({});
  const [scheduleModalJobId, setScheduleModalJobId] = useState<string | null>(null);

  const queueJobsQueryKey = useMemo(
    () => ['queue-jobs', statusFilter, modelFilter, materialFilter, sortBy] as const,
    [statusFilter, modelFilter, materialFilter, sortBy]
  );
  const { data: listedJobs = [], isLoading: loading, isFetching: isRefreshing, error: jobsError } = useQuery({
    // The active Print Queue reflects current state, so it is intentionally NOT
    // constrained by the page date range (which applies to Timeline/History/Dispatch Log).
    // Date-filtering active jobs previously hid still-queued/assigned jobs older than the
    // window while the stats chiclet still counted them, causing a count/list mismatch.
    queryKey: queueJobsQueryKey,
    queryFn: () => apiClient.getAnalyticsQueueJobs(
      statusFilter || undefined,
      modelFilter || undefined,
      materialFilter || undefined,
      sortBy,
      100,
      0,
      undefined,
      undefined,
    ),
    // No refetchInterval (#3296): the globally mounted QueueRealtimeBridge invalidates
    // ['queue-jobs'] and ['queue-stats'] together on every queue `queueevent` (including
    // PrintFarmer.Queue.JobUpdated.v1 for priority/reorder/edit/rerun), on reconnect, and
    // on its 60s self-heal, so the list and the stats chiclets stay in step.
    staleTime: 10_000,
  });

  // A detail read can get ahead of the collection. Bind it to the snapshot
  // that requested it so a new assignment, revision or attempt always wins.
  const [observations, setObservations] = useState<Record<string, { key: string; saved: QueueJobRevisions }>>({});
  const jobs = useMemo(() => !Object.keys(observations).length ? listedJobs : listedJobs.map(entry => {
    const observation = observations[entry.job.id];
    if (!observation || observation.key !== startSnapshotKey(entry)) return entry;
    const { saved } = observation;
    // Without the same printer the row can't take the read's controls; wait for the collection.
    const listedPrinterId = entry.job.assignedPrinterId ?? entry.assignedPrinter?.id;
    if (!listedPrinterId || saved.assignedPrinterId !== listedPrinterId) return entry;
    return {
      ...entry, hasPendingBedClear: false,
      job: { ...entry.job, status: saved.status ?? entry.job.status, rowVersion: saved.rowVersion, dispatchResult: saved.dispatchResult },
    };
  }), [listedJobs, observations]);

  const { data: stats = null } = useQuery({
    queryKey: ['queue-stats'],
    queryFn: () => apiClient.getAnalyticsQueueStats() as Promise<QueueStatsDto>,
    staleTime: 10_000,
  });

  const refreshQueueQueries = useCallback(async () => {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: ['queue-jobs'] }),
      queryClient.invalidateQueries({ queryKey: ['queue-stats'] }),
      queryClient.invalidateQueries({ queryKey: ['job-queue'] }),
      // Canonical fleet queue-summary key (#1146 item 9): every queue
      // mutation on this page (dispatch, cancel, pause/resume, priority,
      // bulk cancel, etc.) funnels through this one invalidator, so the
      // compact printer cards' "X of Y" labels stay in step with it too.
      queryClient.invalidateQueries({ queryKey: queueSummariesFleetQueryKey }),
    ]);
  }, [queryClient]);

  const invalidateQueue = useCallback(async () => {
    setError(null);
    await refreshQueueQueries();
  }, [refreshQueueQueries, setError]);

  const refreshVisibleQueue = useCallback(async () => {
    await queryClient.invalidateQueries(
      { queryKey: queueJobsQueryKey, exact: true },
      { throwOnError: true }
    );
  }, [queryClient, queueJobsQueryKey]);

  const queueReorderingEnabled = canReorderQueueView({
    canWrite: hasPermission('queue', 'write'),
    isLoading: loading,
    activeTab,
    sortBy,
    statusFilter,
    modelFilter,
    materialFilter,
  });
  const queueReordering = useQueueReordering({
    jobs,
    queryKey: queueJobsQueryKey,
    enabled: queueReorderingEnabled,
    onRefresh: refreshVisibleQueue,
    onError: setError,
  });
  const displayedJobs = queueReordering.jobs;

  const checkStart = useCallback((jobId: string, ...versions: string[]) => {
    setChecks(current => ({ ...current, [jobId]: versions }));
    void refreshQueueQueries();
  }, [refreshQueueQueries]);

  const renderStartCheck: RenderStartCheck = entry => {
    const source = listedJobs.find(row => row.job.id === entry.job.id) ?? entry;
    const { job, assignedPrinter, hasPendingBedClear } = source;
    if (['Printing', 'Paused', 'Completed', 'Cancelled', 'Failed'].includes(entry.job.status)) return null;
    if (hasPendingBedClear && !entry.hasPendingBedClear && entry.job.status !== 'Starting') return null;
    const key = startSnapshotKey(source);
    const observe = (saved: QueueJobRevisions) => {
      setObservations(current => ({ ...current, [job.id]: { key, saved } }));
    };
    const attempt = job.dispatchResult;
    const printerId = job.assignedPrinterId ?? assignedPrinter?.id;
    const printerName = startPrinterName(assignedPrinter?.name);
    const starting = job.status === 'Starting';
    const indeterminate = starting && attempt?.outcome === 'Unknown' && attempt.requiresReconciliation;
    const checking = job.rowVersion && checks[job.id]?.includes(job.rowVersion);
    if (!indeterminate && (dispatching.has(job.id) ||
        (!checking && !hasPendingBedClear && !(starting && attempt?.outcome === 'InProgress')))) return null;
    return (
      <ManualStartCheck
        key={key}
        jobId={job.id}
        printerId={printerId}
        printerName={printerName}
        attemptId={starting ? attempt?.attemptId : undefined}
        previousAttemptId={!starting ? attempt?.attemptId : undefined}
        reviewedVersion={checking && !hasPendingBedClear ? checks[job.id][0] : undefined}
        indeterminate={indeterminate}
        onStarting={observe}
        onResolve={(id, dispatchAttemptId) => setRecoveryTarget({ printerId: id, printerName, jobId: job.id, dispatchAttemptId })}
        onSettled={async saved => {
          if (saved.rowVersion === job.rowVersion && saved.status === job.status &&
              (!hasPendingBedClear || source.dispatchStateRowVersion === saved.dispatchStateRowVersion) &&
              saved.hasPendingBedClear === false && (saved.status === 'Queued' || saved.status === 'Assigned')) {
            // Only a fresh, exact read can release an unchanged row. The next
            // Start is a new operator decision, still conditional on its ETag.
            setChecks(current => {
              if (current[job.id] !== checks[job.id]) return current;
              const next = { ...current };
              delete next[job.id];
              return next;
            });
            if (hasPendingBedClear) observe(saved);
            return true;
          }
          if (saved.status && (isPrinterOccupyingState(saved.status) ||
              ['Completed', 'Cancelled', 'Failed'].includes(saved.status))) {
            observe(saved);
            void refreshQueueQueries();
            return true;
          }
          // A changed waiting revision needs a fresh collection row for review.
          // If the same check is still mounted afterwards, don't leave it spinning.
          await refreshVisibleQueue();
          return false;
        }}
      />
    );
  };

  // Live commands have no ETag. Never carry consent over to a waiting job or
  // a different printer if the queue refreshes while confirmation is open.
  if (jobToCancel && "printerId" in jobToCancel) {
    const current = activeJobTarget(jobs.find(entry => entry.job.id === jobToCancel.jobId));
    if (!current || current.printerId !== jobToCancel.printerId) setJobToCancel(null);
  }

  const requireFreshReview = useCallback(async (
    jobIds: string[],
    message?: QueueError
  ) => {
    jobIds.forEach((jobId) => {
      reviewRequiredJobIds.current.add(jobId);
      delete uploadAttemptFenceByJobId.current[jobId];
    });
    setJobToCancel(current => current && jobIds.includes(current.jobId) ? null : current);
    setDispatchUploadProgressByJobId((previous) => {
      const next = { ...previous };
      jobIds.forEach((jobId) => delete next[jobId]);
      return next;
    });
    await invalidateQueue();
    setError(
      message ??
        "This job changed after you reviewed it. Review refreshed state and confirm again."
    );
  }, [invalidateQueue, setError]);

  /** Opens the recovery dialog when cancel/abort hit an unconfirmed start; returns whether it did. */
  const openDispatchRecovery = useCallback((error: unknown, jobId: string) => {
    const required = dispatchReconciliationRequired(error);
    if (!required) return false;
    setRecoveryTarget({
      printerId: required.printerId,
      printerName: required.printerName ?? null,
      jobId: required.jobId ?? jobId,
      dispatchAttemptId: required.dispatchAttemptId,
    });
    return true;
  }, []);

  const handleReviewedMutationFailure = useCallback(async (
    error: unknown,
    jobIds: string[],
    fallback: string,
    formatMessage?: (message: string) => QueueError
  ) => {
    const status = mutationErrorStatus(error);
    const detail = mutationErrorMessage(error, fallback);
    const message = formatMessage ? formatMessage(detail) : detail;
    if (status === 412 || status === 428) {
      await requireFreshReview(jobIds, message);
      return;
    }
    setError(message);
  }, [requireFreshReview, setError]);

  const confirmRefreshedIntent = useCallback((
    jobIds: string[],
    action: string
  ) => {
    const requiresReview = jobIds.some((jobId) =>
      reviewRequiredJobIds.current.has(jobId)
    );
    if (!requiresReview) {
      return true;
    }
    const confirmed = window.confirm(
      `This job changed after your previous ${action} attempt. Confirm ${action} using the refreshed row?`
    );
    if (confirmed) {
      jobIds.forEach((jobId) => reviewRequiredJobIds.current.delete(jobId));
    }
    return confirmed;
  }, []);

  useEffect(() => {
    const visibleJobIds = new Set(jobs.map((entry) => entry.job.id));
    for (const [jobId] of Object.entries(uploadAttemptFenceByJobId.current)) {
      if (!visibleJobIds.has(jobId)) {
        delete uploadAttemptFenceByJobId.current[jobId];
      }
    }
    for (const entry of jobs) {
      const dispatch = entry.job.dispatchResult;
      if (dispatch?.attemptId && dispatch.attemptNumber != null) {
        uploadAttemptFenceByJobId.current[entry.job.id] =
          fenceDispatchAttempt(
            uploadAttemptFenceByJobId.current[entry.job.id],
            dispatch.attemptId,
            dispatch.attemptNumber
          );
      }
    }
    setDispatchUploadProgressByJobId((previous) => {
      let changed = false;
      const next = { ...previous };
      for (const [jobId, progress] of Object.entries(previous)) {
          const fence = uploadAttemptFenceByJobId.current[jobId];
          if (
            !visibleJobIds.has(jobId) ||
            !fence ||
            fence.attemptId !== progress.attemptId ||
            fence.attemptNumber !== progress.attemptNumber
          ) {
            delete next[jobId];
            changed = true;
          }
      }
      return changed ? next : previous;
    });
  }, [jobs]);

  const displayError = (typeof error === "string" ? error : error?.dispatchMessage)
    || (jobsError ? (jobsError instanceof Error ? jobsError.message : "Failed to load jobs") : null);

  // Keyboard navigation for job list (only for active tab)
  const { selectedIndex } = useKeyboardNavigation(
    jobs,
    (job: QueuedPrintJobWithFileMetaDto) => {
      setSelectedJobId(job.job.id);
      setShowDetailPanel(true);
      setIsJobDetailsModalOpen(true);
    },
    {
      columns: 1,  // Single column table-like layout
      onEscapeKey: () => {
        setShowDetailPanel(false);
        setIsJobDetailsModalOpen(false);
      }
    }
  );

  // Keyboard shortcuts for queue actions
  useKeyboardShortcuts([
    {
      key: 'd',
      handler: () => {
        if (selectedIndex >= 0 && jobs[selectedIndex]) {
          handleCancelJob(jobs[selectedIndex].job.id);
        }
      },
      description: 'Cancel selected job'
    },
    {
      key: 'p',
      handler: async () => {
        if (selectedIndex >= 0 && jobs[selectedIndex]) {
          const job = jobs[selectedIndex];
          if (job.job.status === 'Printing') {
            await handlePauseJob(job.job.id);
          } else if (job.job.status === 'Paused') {
            await handleResumeJob(job.job.id);
          }
        }
      },
      description: 'Pause/resume selected job'
    },
    {
      key: 's',
      handler: async () => {
        if (selectedIndex >= 0 && jobs[selectedIndex]) {
          const job = jobs[selectedIndex];
          // Only dispatch if job is in Queued or Assigned state and has an assigned printer
          if ((job.job.status === 'Queued' || job.job.status === 'Assigned') && job.assignedPrinter) {
            await handleDispatchJob(job.job.id);
          }
        }
      },
      description: 'Start print (dispatch selected job)'
    },
    {
      key: 'v',
      handler: () => {
        setShowDetailPanel(!showDetailPanel);
      },
      description: 'Toggle detail panel visibility'
    }
  ]);

  // Block same-tick repeats before React renders the busy button. Each request
  // releases only its own action, even when commands settle out of order.
  const beginJobControl = useCallback((jobId: string, action: QueueJobControl) => {
    const locks = jobControlLocks.current;
    const key = `${jobId}:${action}`;
    if (locks.has(key)) return;
    locks.add(key);
    setPendingJobControls(new Set(locks));
    return () => {
      locks.delete(key);
      setPendingJobControls(new Set(locks));
    };
  }, []);

  const handleCancelJob = useCallback((jobId: string) => {
    if (jobControlLocks.current.has(`${jobId}:cancel`)) return;
    const entry = jobs.find((entry) => entry.job.id === jobId);
    const active = activeJobTarget(entry);
    if (active) {
      setJobToCancel(active);
      return;
    }
    if (!confirmRefreshedIntent([jobId], "cancellation")) return;
    if (!entry?.job.rowVersion) {
      setError("This job has no reviewed revision. Refresh and review it again.");
      return;
    }
    setJobToCancel({ jobId, rowVersion: entry.job.rowVersion });
  }, [confirmRefreshedIntent, jobs, setError]);

  const runActiveJobControl = useCallback(async (
    action: QueueJobControl, { jobId }: ActiveJobTarget
  ) => {
    const finish = beginJobControl(jobId, action);
    if (!finish) return;
    try {
      const commands = {
        cancel: () => apiClient.cancelActiveJob(jobId),
        abort: () => apiClient.abortPrint(jobId),
        pause: () => apiClient.pauseJob(jobId),
        resume: () => apiClient.resumeJob(jobId),
      };
      const result = await commands[action]();
      if (!result.success) {
        toast.error(printControlFailure(action, result));
        return;
      }
      const warning = printControlWarning(action, result);
      if (warning) toast.warning(warning);
      void invalidateQueue();
    } catch (err) {
      if ((action === "cancel" || action === "abort") && openDispatchRecovery(err, jobId)) return;
      toast.error(printControlFailure(action, err));
    } finally {
      finish();
    }
  }, [beginJobControl, invalidateQueue, openDispatchRecovery]);

  const handleConfirmCancel = useCallback(async () => {
    if (!jobToCancel) return;
    if ("printerId" in jobToCancel) {
      setJobToCancel(null);
      await runActiveJobControl("cancel", jobToCancel);
      return;
    }
    const { jobId } = jobToCancel;
    const finish = beginJobControl(jobId, "cancel");
    if (!finish) return;
    try {
      await apiClient.cancelPrintQueueJob(jobId, jobToCancel.rowVersion);
      setJobToCancel(null);
      void invalidateQueue();
    } catch (err) {
      setJobToCancel(null);
      if (!openDispatchRecovery(err, jobId)) {
        await handleReviewedMutationFailure(err, [jobId], "Failed to cancel job");
      }
    } finally {
      finish();
    }
  }, [jobToCancel, beginJobControl, runActiveJobControl, handleReviewedMutationFailure, invalidateQueue, openDispatchRecovery]);

  const handleJobControl = useCallback(async (action: "pause" | "resume" | "abort", jobId: string) => {
    const active = activeJobTarget(jobs.find(entry => entry.job.id === jobId));
    if (active) await runActiveJobControl(action, active);
  }, [jobs, runActiveJobControl]);

  const handlePauseJob = (jobId: string) => handleJobControl("pause", jobId);
  const handleResumeJob = (jobId: string) => handleJobControl("resume", jobId);
  const handleAbortPrint = (jobId: string) => handleJobControl("abort", jobId);

  /** Actually send the dispatch request for a job (no spool check). */
  const executeDispatch = useCallback(async (
    jobId: string,
    reviewedRowVersion: string,
    target: DispatchTarget
  ) => {
    if (startLocks.current.has(jobId)) return;
    startLocks.current.add(jobId);
    setDispatching(new Set(startLocks.current));
    const wait = manualStartDeadline();
    setDispatchUploadProgressByJobId((prev) => {
      const copy = { ...prev };
      delete copy[jobId];
      return copy;
    });
    try {
      const result = await wait(() => apiClient.dispatchPrintQueueJob(
        jobId,
        reviewedRowVersion
      ));
      if (result.kind === 'unavailable') {
        checkStart(jobId, reviewedRowVersion);
        return;
      }
      if (result.kind === "stale") {
        void requireFreshReview(
          [jobId],
          dispatchMessage(target, "This job changed after you reviewed it.", "Review the refreshed row before confirming again.")
        );
        return;
      }
      // Refresh first: invalidateQueue clears the error banner synchronously,
      // so it must run before any dispatch failure message is shown.
      void invalidateQueue();
      if (result.kind === "conflict" && result.recovery) {
        setRecoveryTarget({
          ...result.recovery,
          blockedJobName: result.recovery.jobId !== jobId ? target.jobName || 'The selected job' : undefined,
        });
        return;
      } else if (result.kind === "reconciliation" && !result.dispatch.attemptId) {
        setError(
          dispatchMessage(target, result.dispatch.errorDetail ?? "The start outcome is unknown.",
            "Check the printer and queue while reconciliation runs.")
        );
      } else if (
        result.kind === "conflict" &&
        result.errorCode === "printer_busy_telemetry" &&
        target.printerId
      ) {
        const printerId = target.printerId;
        // Prefer the state the dispatch gate actually observed; fall back to a status read only
        // for responses that predate the typed claim-denial body.
        const printerState = (
          result.observedPrinterState ??
          (await wait(() => apiClient.getPrinterStatus(printerId))).state
        )?.trim().toLowerCase();
        if (printerState === "complete") {
          try {
            const [freshJob, printer] = await wait(() => Promise.all([
              apiClient.getQueueJob(jobId),
              apiClient.getPrinter(printerId),
            ]));
            if (
              freshJob.id !== jobId || printer.id.toLowerCase() !== printerId.toLowerCase() ||
              freshJob.hasPendingBedClear ||
              (freshJob.status && freshJob.status !== 'Queued' && freshJob.status !== 'Assigned') ||
              freshJob.assignedPrinterId?.toLowerCase() !== printerId.toLowerCase() ||
              !freshJob.rowVersion ||
              !freshJob.dispatchStateRowVersion ||
              typeof printer.configurationRevision !== "number"
            ) {
              throw new Error("The job's current revisions are unavailable.");
            }
            setBedClearPrompt({
              jobId,
              reviewedRowVersion,
              jobName: target.jobName ?? "this job",
              printerId,
              printerName: startPrinterName(printer.name || target.printerName),
              jobETag: freshJob.rowVersion,
              dispatchStateETag: freshJob.dispatchStateRowVersion,
              printerConfigRevision: printer.configurationRevision,
            });
            return;
          } catch (err) {
            if (err instanceof Error && err.name === 'TimeoutError') throw err;
            setError(
              dispatchMessage(target, "Could not load the job's current state to confirm the bed is clear.", "Refresh and review the job before starting.")
            );
          }
        } else {
          setError(
            dispatchMessage(target, `${result.errorCode}: ${result.detail ?? "The printer is not confirmed idle."}`,
              "Check that the printer is idle, then refresh the queue before starting.")
          );
        }
      } else if (result.kind === "conflict" && result.errorCode === "backend_rejected" && result.detail) {
        // The server's backend-rejection detail is a fixed sentence that names the printer and what to do.
        setError({ dispatchMessage: result.detail });
      } else if (result.kind === "conflict") {
        setError(
          dispatchMessage(target, `${result.errorCode}: ${result.detail ?? "Dispatch was not accepted."}`,
            "Check the printer and refresh the queue before trying again.")
        );
      }
      if (
        (result.kind === "accepted" || result.kind === "reconciliation") &&
        result.dispatch.attemptId &&
        result.dispatch.attemptNumber != null
      ) {
        // Keep Start unavailable even if a queue refresh still shows the reviewed row.
        setChecks(current => ({ ...current, [jobId]: [reviewedRowVersion] }));
        uploadAttemptFenceByJobId.current[jobId] = fenceDispatchAttempt(
          uploadAttemptFenceByJobId.current[jobId],
          result.dispatch.attemptId,
          result.dispatch.attemptNumber
        );
      }
    } catch (err) {
      if (needsStartCheck(err)) {
        checkStart(jobId, reviewedRowVersion);
        return;
      }
      void handleReviewedMutationFailure(
        err,
        [jobId],
        "Could not confirm whether the print started.",
        message => dispatchMessage(target, message, "Check the printer and refresh the queue before trying again.")
      );
    } finally {
      startLocks.current.delete(jobId);
      setDispatching(new Set(startLocks.current));
      setDispatchUploadProgressByJobId((prev) => {
        const copy = { ...prev };
        delete copy[jobId];
        return copy;
      });
    }
  }, [checkStart, handleReviewedMutationFailure, invalidateQueue, requireFreshReview, setError]);

  /** Dispatch a reviewed job. Spool and material state never block a start (issue #3947). */
  const handleDispatchJob = useCallback(async (jobId: string) => {
    if (!confirmRefreshedIntent([jobId], "dispatch")) return;
    const jobWrapper = jobs.find(j => j.job.id === jobId);
    const reviewedRowVersion = jobWrapper?.job.rowVersion;
    if (jobWrapper?.hasPendingBedClear || (reviewedRowVersion && checks[jobId]?.includes(reviewedRowVersion)) ||
        (jobWrapper?.job.status && !['Queued', 'Assigned'].includes(jobWrapper.job.status))) return;
    const target = {
      jobName: jobWrapper?.job.name,
      printerId: jobWrapper?.job.assignedPrinterId ?? jobWrapper?.assignedPrinter?.id,
      printerName: startPrinterName(jobWrapper?.assignedPrinter?.name),
    };
    if (!reviewedRowVersion) {
      setError(dispatchMessage(target, "This job has no reviewed revision.", "Refresh and review it again."));
      return;
    }
    await executeDispatch(jobId, reviewedRowVersion, target);
  }, [checks, confirmRefreshedIntent, jobs, executeDispatch, setError]);

  /** Acknowledge the cleared bed for exactly the reviewed job and start it. */
  const handleConfirmBedClear = useCallback(async () => {
    if (!bedClearPrompt) return;
    const prompt = bedClearPrompt;
    if (startLocks.current.has(prompt.jobId)) return;
    startLocks.current.add(prompt.jobId);
    setDispatching(new Set(startLocks.current));
    setIsConfirmingBedClear(true);
    try {
      const result = await manualStartDeadline()(() => acknowledgeBedClearAndStart({
        jobId: prompt.jobId,
        printerId: prompt.printerId,
        jobETag: prompt.jobETag,
        dispatchStateETag: prompt.dispatchStateETag,
        expectedPrinterConfigRevision: prompt.printerConfigRevision,
        idempotencyKey: stableBedClearIdempotencyKey(
          prompt.jobId,
          prompt.jobETag,
          prompt.dispatchStateETag
        ),
      }));
      setBedClearPrompt(null);
      if (result.kind === 'unavailable' && result.errorCode !== 'printer_offline_or_stale') {
        checkStart(prompt.jobId, prompt.jobETag, prompt.reviewedRowVersion);
        return;
      }
      if (result.kind === "stale") {
        void requireFreshReview(
          [prompt.jobId],
          dispatchMessage(prompt, "This job or printer changed after you reviewed it.", "Review the refreshed row before starting again.")
        );
        return;
      }
      void invalidateQueue();
      if (result.kind === 'accepted' || result.kind === 'replayed') {
        setChecks(current => ({ ...current, [prompt.jobId]: [prompt.jobETag, prompt.reviewedRowVersion] }));
      }
      if ("errorCode" in result) {
        setError(
          dispatchMessage(prompt, `${result.errorCode}: ${result.detail ?? "The start was not confirmed."}`,
            "Check the printer and refresh the queue before trying again.")
        );
      }
    } catch (err) {
      setBedClearPrompt(null);
      if (!needsStartCheck(err)) {
        // A 4xx answer means the server rejected the request; nothing started.
        void handleReviewedMutationFailure(
          err,
          [prompt.jobId],
          "The print was not started.",
          message => dispatchMessage(prompt, message, "Review the printer and queue before trying again.")
        );
        return;
      }
      checkStart(prompt.jobId, prompt.jobETag, prompt.reviewedRowVersion);
    } finally {
      startLocks.current.delete(prompt.jobId);
      setDispatching(new Set(startLocks.current));
      setIsConfirmingBedClear(false);
    }
  }, [bedClearPrompt, checkStart, handleReviewedMutationFailure, invalidateQueue, requireFreshReview, setError]);

  // Dispatch upload progress subscription (SignalR)
  useEffect(() => {
    printerSignalRService.connect();
    const unsub = printerSignalRService.onDispatchUploadProgress((progress) => {
      const current = uploadAttemptFenceByJobId.current[progress.jobId];
      const nextFence = advanceDispatchUploadFence(current, progress);
      if (!nextFence) {
        return;
      }

      uploadAttemptFenceByJobId.current[progress.jobId] = nextFence;
      setDispatchUploadProgressByJobId((previous) => {
        if (progress.isCompleted) {
          const next = { ...previous };
          delete next[progress.jobId];
          return next;
        }
        return {
          ...previous,
          [progress.jobId]: progress,
        };
      });
    });
    return () => {
      unsub();
    };
  }, []);

  // Live print progress subscription (SignalR printer status) — keyed by printer id.
  useEffect(() => {
    printerSignalRService.connect();

    const applyStatus = (
      printerId: string,
      progress?: number,
      thumbnailUrl?: string,
      state?: string,
    ) => {
      // Backend progress is "sticky" (a finished printer keeps reporting its last
      // numeric progress), so activeness must be derived from the printer's
      // normalized state, not from progress presence. Only a printer that is
      // actively Printing/Paused should retain a cached live thumbnail; anything
      // else clears it so a finished job's artwork can't bleed into the next job.
      const isActive = state === "Printing" || state === "Paused";
      setPrintProgressByPrinterId((prev) => mergePrinterProgress(prev, printerId, progress));
      setPrintThumbnailByPrinterId((prev) => mergePrinterThumbnail(prev, printerId, thumbnailUrl, isActive));
    };

    // Seed from any statuses already received before this effect mounted.
    printerSignalRService.getLastStatuses().forEach((status, printerId) => {
      applyStatus(printerId, status.progress, status.thumbnailUrl, status.state);
    });

    const unsub = printerSignalRService.onPrinterStatusUpdate((status) => {
      applyStatus(status.id, status.progress, status.thumbnailUrl, status.state);
    });
    return () => {
      unsub();
    };
  }, []);

  const beginRerunReview = () => pageError?.revision ?? 0;
  // History unmounts when another tab is shown, so the page keeps the per-job
  // in-flight guard until each rerun request settles.
  const rerunsInFlight = useRef(new Set<string>());
  const isRerunInFlight = useCallback((jobId: string) => rerunsInFlight.current.has(jobId), []);

  const handleRerunJob = async (
    jobId: string,
    reviewed: HistoryRerunIdentity | null,
    reviewMark?: number
  ) => {
    if (rerunsInFlight.current.has(jobId)) return;
    if (!confirmRefreshedIntent([jobId], "rerun")) return;
    rerunsInFlight.current.add(jobId);
    const reviewedErrorRevision = reviewMark ?? beginRerunReview();
    try {
      if (!reviewed?.fileVersion || !reviewed.printerVersion) {
        throw new Error("Original G-code unavailable or changed. Choose a file in the G-code library to queue a new print.");
      }
      if (!user?.id) throw new Error("An authenticated operator is required to rerun a History job.");
      const copy = await submitHistoryRerun(user.id, jobId, reviewed, request => apiClient.rerunFromHistory(jobId, request));
      if (copy?.replayedExistingCopy) {
        // A retry or an unretired confirmation recovered an earlier result; say so instead of implying a new copy.
        toast.info("This rerun was already queued by an earlier attempt. No new copy was added.");
      }
      // Only clear the alert visible at selection, never a warning that arrived
      // behind the dialog or while the request was in flight.
      setPageError(current => current?.revision === reviewedErrorRevision ? null : current);
      refreshQueueQueries();
    } catch (err) {
      await handleReviewedMutationFailure(
        err,
        [jobId],
        "Failed to rerun job"
      );
    } finally {
      rerunsInFlight.current.delete(jobId);
    }
  };

  const handlePriorityChange = async (jobId: string, newPriority: PrintJobPriority) => {
    if (!confirmRefreshedIntent([jobId], "priority update")) return;
    try {
      const rowVersion = jobs.find((entry) => entry.job.id === jobId)?.job.rowVersion;
      if (!rowVersion) {
        throw new Error("This job has no reviewed revision. Refresh and review again.");
      }
      await apiClient.updateJobPriority(jobId, newPriority, rowVersion);
      invalidateQueue();
    } catch (err) {
      await handleReviewedMutationFailure(
        err,
        [jobId],
        "Failed to update priority"
      );
    }
  };

  const handleCloseJobDetailsModal = () => {
    setIsJobDetailsModalOpen(false);
    setSelectedJobId(null);
  };

  const handleJobDetailsSaved = () => {
    handleCloseJobDetailsModal();
    invalidateQueue();
  };

  return (
    <PageTemplate
      title="Print Queue Dashboard"
      subtitle="View and manage all queued and printing jobs"
      titleWrap
      titleActions={<HelpButton onClick={startTour} />}
    >
      {displayError && (
        <div ref={alertRef}>
          <Alert type="error" className="mb-4">
            {displayError}
          </Alert>
        </div>
      )}

      {/* Tabbed Interface */}
      <Tabs activeTab={activeTab} onTabChange={setActiveTab}>
        <div data-tour="queue-tabs">
          <Tabs.List className="overflow-x-auto">
            <Tabs.Tab id="print-queue">Print Queue</Tabs.Tab>
            <Tabs.Tab id="timeline">Timeline</Tabs.Tab>
            <Tabs.Tab id="history">History</Tabs.Tab>
            <Tabs.Tab id="dispatch-log">Dispatch Log</Tabs.Tab>
          </Tabs.List>
        </div>

        <Tabs.Panels className="p-0! bg-pf-bg-1!">
          {/* Tab 1: Queue */}
          <Tabs.Panel id="print-queue">
            <div className="flex flex-col h-full w-full min-h-0">
              {stats && (
                <div data-tour="queue-stats" className="grid grid-cols-2 sm:grid-cols-4 gap-x-4 gap-y-2 px-3 py-2 border-b border-pf-border">
                  <div className="flex flex-wrap items-baseline gap-x-2">
                    <span className="text-pf-text-secondary text-xs">Queued Jobs</span>
                    <span className="text-lg font-bold tabular-nums text-pf-info">{stats.totalQueued}</span>
                  </div>
                  <div className="flex flex-wrap items-baseline gap-x-2">
                    <span className="text-pf-text-secondary text-xs">Currently Printing</span>
                    <span className="text-lg font-bold tabular-nums text-pf-success">{stats.totalPrinting}</span>
                  </div>
                  <div className="flex flex-wrap items-baseline gap-x-2">
                    <span className="text-pf-text-secondary text-xs">Paused Jobs</span>
                    <span className="text-lg font-bold tabular-nums text-pf-warning">{stats.totalPaused}</span>
                  </div>
                  <div className="flex flex-wrap items-baseline gap-x-2">
                    <span className="text-pf-text-secondary text-xs">Average Wait Time</span>
                    <span className="text-lg font-bold tabular-nums text-pf-text-secondary">{Math.round(stats.averageWaitTimeMinutes)}m</span>
                  </div>
                </div>
              )}
              {/* Filters + Auto-dispatch global toggle */}
              <div data-tour="queue-filters" className="shrink-0">
                    <TableFiltersBar
                      onStatusChange={setStatusFilter}
                      onModelChange={setModelFilter}
                      onMaterialChange={setMaterialFilter}
                      onSortChange={setSortBy}
                      onRefresh={invalidateQueue}
                      isLoading={loading || isRefreshing}
                      viewControls={<QueueViewModeSelector value={queueViewMode} onChange={setQueueViewMode} />}
                      scopeControls={<AutoDispatchGlobalToggle />}
                    />
              </div>

              {/* Queue Jobs */}
              <div data-tour="queue-jobs-table" className={`flex-1 overflow-auto min-h-0 ${queueViewMode === "table" ? "" : "p-3"}`}>
                <span className="sr-only" role="status" aria-live="polite" aria-atomic="true">
                  {queueReordering.announcement}
                </span>
                {queueViewMode === "table" ? (
                  <QueueJobsTable
                    jobs={displayedJobs}
                    canReorder={queueReorderingEnabled}
                    isReordering={queueReordering.isMoving}
                    draggedJobId={queueReordering.draggedJobId}
                    onMoveJob={queueReordering.moveJob}
                    onDragStartJob={queueReordering.startDraggingJob}
                    onDragEndJob={queueReordering.stopDraggingJob}
                    canDropOnJob={queueReordering.canDropOnJob}
                    reorderNeighbors={queueReordering.reorderNeighbors}
                    isLoading={loading}
                    dispatchingJobIds={dispatching}
                    renderStartCheck={renderStartCheck}
                    isJobControlPending={isJobControlPending}
                    dispatchUploadProgressByJobId={dispatchUploadProgressByJobId}
                    printProgressByPrinterId={printProgressByPrinterId}
                    printThumbnailByPrinterId={printThumbnailByPrinterId}
                    onPause={handlePauseJob}
                    onResume={handleResumeJob}
                    onCancel={handleCancelJob}
                    onAbortPrint={handleAbortPrint}
                    onPriority={handlePriorityChange}
                    onDispatch={handleDispatchJob}
                    onSchedule={(jobId) => setScheduleModalJobId(jobId)}
                    onEdit={(jobId) => {
                      setSelectedJobId(jobId);
                      setIsJobDetailsModalOpen(true);
                    }}
                  />
                ) : loading ? (
                  <div className="flex justify-center items-center py-12 bg-pf-bg-1 border border-pf-border rounded-lg">
                    <div className="text-pf-text-secondary">Loading jobs...</div>
                  </div>
                ) : displayedJobs.length === 0 ? (
                  <QueueJobsTable jobs={[]} />
                ) : queueViewMode === "list" ? (
                  <QueueJobsListView
                    jobs={displayedJobs}
                    canReorder={queueReorderingEnabled}
                    isReordering={queueReordering.isMoving}
                    draggedJobId={queueReordering.draggedJobId}
                    onMoveJob={queueReordering.moveJob}
                    onDragStartJob={queueReordering.startDraggingJob}
                    onDragEndJob={queueReordering.stopDraggingJob}
                    canDropOnJob={queueReordering.canDropOnJob}
                    reorderNeighbors={queueReordering.reorderNeighbors}
                    dispatchingJobIds={dispatching}
                    renderStartCheck={renderStartCheck}
                    isJobControlPending={isJobControlPending}
                    dispatchUploadProgressByJobId={dispatchUploadProgressByJobId}
                    printProgressByPrinterId={printProgressByPrinterId}
                    printThumbnailByPrinterId={printThumbnailByPrinterId}
                    onPause={handlePauseJob}
                    onResume={handleResumeJob}
                    onCancel={handleCancelJob}
                    onAbortPrint={handleAbortPrint}
                    onPriority={handlePriorityChange}
                    onDispatch={handleDispatchJob}
                    onSchedule={(jobId) => setScheduleModalJobId(jobId)}
                    onEdit={(jobId) => {
                      setSelectedJobId(jobId);
                      setIsJobDetailsModalOpen(true);
                    }}
                  />
                ) : (
                  <QueueJobsCardView
                    jobs={displayedJobs}
                    canReorder={queueReorderingEnabled}
                    isReordering={queueReordering.isMoving}
                    draggedJobId={queueReordering.draggedJobId}
                    onMoveJob={queueReordering.moveJob}
                    onDragStartJob={queueReordering.startDraggingJob}
                    onDragEndJob={queueReordering.stopDraggingJob}
                    canDropOnJob={queueReordering.canDropOnJob}
                    reorderNeighbors={queueReordering.reorderNeighbors}
                    dispatchingJobIds={dispatching}
                    renderStartCheck={renderStartCheck}
                    isJobControlPending={isJobControlPending}
                    dispatchUploadProgressByJobId={dispatchUploadProgressByJobId}
                    printProgressByPrinterId={printProgressByPrinterId}
                    printThumbnailByPrinterId={printThumbnailByPrinterId}
                    onPause={handlePauseJob}
                    onResume={handleResumeJob}
                    onCancel={handleCancelJob}
                    onAbortPrint={handleAbortPrint}
                    onPriority={handlePriorityChange}
                    onDispatch={handleDispatchJob}
                    onSchedule={(jobId) => setScheduleModalJobId(jobId)}
                    onEdit={(jobId) => {
                      setSelectedJobId(jobId);
                      setIsJobDetailsModalOpen(true);
                    }}
                  />
                )}
              </div>
            </div>
          </Tabs.Panel>

          {/* Tab 2: Timeline */}
          <Tabs.Panel id="timeline">
            <QueueTimelineTab
              stats={stats}
              dateFrom={timelineRange.from}
              dateTo={timelineRange.to}
              onWindowChange={setTimelineRange}
              dateControls={<QueueDateRangeBar inline showRange requireBounds dateFrom={timelineRange.from} dateTo={timelineRange.to} onChange={setTimelineRange} />}
            />
          </Tabs.Panel>

          {/* Tab 3: History */}
          <Tabs.Panel id="history">
            <QueueHistoryTab
              beginRerunReview={beginRerunReview}
              isRerunInFlight={isRerunInFlight}
              onRerun={handleRerunJob}
              onViewDetails={(jobId) => {
                setSelectedJobId(jobId);
                setIsJobDetailsModalOpen(true);
              }}
              dateFrom={dateRange.from}
              dateTo={dateRange.to}
              dateControls={<QueueDateRangeBar inline dateFrom={dateRange.from} dateTo={dateRange.to} onChange={setDateRange} />}
            />
          </Tabs.Panel>

          {/* Tab 4: Dispatch Log */}
          <Tabs.Panel id="dispatch-log">
            <DispatchLogTab
              dateFrom={dateRange.from} dateTo={dateRange.to}
              dateControls={<QueueDateRangeBar inline dateFrom={dateRange.from} dateTo={dateRange.to} onChange={setDateRange} />}
            />
          </Tabs.Panel>
        </Tabs.Panels>
      </Tabs>

      {/* Cancel Confirmation Modal */}
      <ConfirmationModal
        isOpen={jobToCancel !== null}
        title="Cancel Print Job"
        message="Are you sure you want to cancel this print job?"
        confirmButtonText="Cancel Job"
        cancelButtonText="Keep Job"
        isDangerous={true}
        isConfirming={!!jobToCancel && isJobControlPending(jobToCancel.jobId, "cancel")}
        onConfirm={handleConfirmCancel}
        onCancel={() => setJobToCancel(null)}
      />

      {recoveryTarget && (
        <DispatchRecoveryDialog
          key={recoveryTarget.dispatchAttemptId}
          isOpen
          printerId={recoveryTarget.printerId}
          printerName={recoveryTarget.printerName}
          jobId={recoveryTarget.jobId}
          dispatchAttemptId={recoveryTarget.dispatchAttemptId}
          blockedJobName={recoveryTarget.blockedJobName}
          onReleased={() => void invalidateQueue()}
          onClose={() => setRecoveryTarget(null)}
        />
      )}

      {/* Bed-clear confirmation before starting on a printer that finished its last print */}
      <ConfirmationModal
        isOpen={bedClearPrompt !== null}
        title="Confirm bed is clear"
        message={
          bedClearPrompt
            ? `Remove the finished print from ${bedClearPrompt.printerName} before starting:`
            : ""
        }
        confirmButtonText="Bed is clear – Start"
        cancelButtonText="Cancel"
        isConfirming={isConfirmingBedClear}
        onConfirm={handleConfirmBedClear}
        onCancel={() => {
          if (!isConfirmingBedClear) setBedClearPrompt(null);
        }}
      >
        {bedClearPrompt && (
          <p className="font-mono text-sm text-pf-text-primary break-words">
            {withSoftBreaks(bedClearPrompt.jobName)}
          </p>
        )}
      </ConfirmationModal>

      {/* Mobile Fallback Modal - only show on mobile or if modal explicitly requested */}
      {isJobDetailsModalOpen && (
        <JobDetailsModal
          jobId={selectedJobId || ""}
          isOpen={isJobDetailsModalOpen}
          onClose={handleCloseJobDetailsModal}
          onSave={handleJobDetailsSaved}
        />
      )}

      {/* Schedule Modal */}
      <ScheduleModal
        isOpen={scheduleModalJobId !== null}
        onClose={() => setScheduleModalJobId(null)}
        jobId={scheduleModalJobId || undefined}
      />
    </PageTemplate>
  );
}
