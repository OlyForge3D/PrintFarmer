import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Alert } from "@/common/components/ui/Alert";
import { Pagination } from "@/common/components/ui/toolbar";
import HistoryFiltersBar from "./HistoryFiltersBar";
import HistoryStatisticsPanel from "./HistoryStatisticsPanel";
import HistoryJobCard from "./HistoryJobCard";
import HistoryJobTable from "./HistoryJobTable";
import { historySortModes, type HistorySortColumn, type HistorySortMode } from "./history-sort";
import { nextTableSort, type SortState } from "@/common/hooks/useTableSort";
import { ConfirmationModal } from "@/common/components/modals/ConfirmationModal";
import { apiClient } from "@/services/api";
import type { HistoryRerunIdentity } from "@/types/api";
import type { HistoryJob } from "@/types/queue";
import type { HarvestJobResponse } from "@/types/parts-inventory";
import type { QueueHistoryTabProps } from "@/types/components";

export interface HistoryStats {
  totalCompleted: number;
  totalFailed: number;
  totalCancelled: number;
  successRate: number;
  averageDurationMinutes: number;
  failureReasons: Record<string, number>;
}

/**
 * QueueHistoryTab Component
 *
 * Displays completed, failed, and cancelled print jobs with filtering,
 * statistics, and the ability to rerun completed jobs.
 *
 * Features:
 * - Browse job history with pagination
 * - Filter by date range, status, model, material
 * - Sort by various criteria
 * - View statistics and failure reasons
 * - Rerun completed jobs
 */
export default function QueueHistoryTab({
  beginRerunReview,
  isRerunInFlight,
  onRerun,
  onViewDetails,
  dateFrom,
  dateTo,
  dateControls,
}: QueueHistoryTabProps & { dateControls?: ReactNode }) {
  // State
  const [jobs, setJobs] = useState<HistoryJob[]>([]);
  const [totalCount, setTotalCount] = useState(0);
  const [serverStats, setServerStats] = useState<{
    totalCompleted: number;
    totalFailed: number;
    totalCancelled: number;
    successRate: number;
    averageDurationMinutes: number;
    totalPrintTimeMinutes: number;
  } | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  
  // Date range comes from the global bar (props); local state is no longer needed.
  const dateStart = dateFrom;
  const dateEnd = dateTo;

  const [selectedStatuses, setSelectedStatuses] = useState<string[]>(["completed", "failed", "cancelled"]);
  const [sortBy, setSortBy] = useState<HistorySortMode>("newest");
  const [sortState, setSortState] = useState<SortState<HistorySortColumn>>({ column: null, direction: null });
  
  // Pagination
  const [currentPage, setCurrentPage] = useState(0);
  const pageSize = 50;

  const handleSort = (column: string) => {
    if (!(column in historySortModes)) return;
    const next = nextTableSort(sortState, column as HistorySortColumn);
    setSortState(next);
    setSortBy(next.column && next.direction
      ? historySortModes[next.column][next.direction === "asc" ? 0 : 1]
      : "newest");
    setCurrentPage(0);
  };

  const handleSortChange = (mode: HistorySortMode) => {
    setSortBy(mode);
    const column = (Object.keys(historySortModes) as HistorySortColumn[])
      .find(key => historySortModes[key].some(value => value === mode));
    setSortState(column
      ? { column, direction: historySortModes[column][0] === mode ? "asc" : "desc" }
      : { column: null, direction: null });
    setCurrentPage(0);
  };
  
  // A refresh behind the dialog must not substitute a different file or printer.
  const [rerunTarget, setRerunTarget] = useState<{
    id: string;
    reviewed: HistoryRerunIdentity | null;
    reviewMark?: number;
  } | null>(null);
  const rerunsInFlight = useRef(new Set<string>());
  const selectRerunTarget = (id: string, reviewed: HistoryRerunIdentity | null) =>
    setRerunTarget({ id, reviewed, reviewMark: beginRerunReview?.() });
  
  // View mode (cards or table) - persisted to localStorage
  const STORAGE_KEY_VIEW_MODE = 'printfarmer-queue-history-viewmode';
  const [viewMode, setViewModeState] = useState<"cards" | "table">(() => {
    const saved = localStorage.getItem(STORAGE_KEY_VIEW_MODE);
    return saved === 'cards' || saved === 'table' ? saved
      : window.matchMedia("(max-width: 639px)").matches ? 'cards' : 'table';
  });
  
  const setViewMode = useCallback((mode: "cards" | "table") => {
    setViewModeState(mode);
    localStorage.setItem(STORAGE_KEY_VIEW_MODE, mode);
  }, []);

  /**
   * Load history from API with filters
   */
  const loadHistory = useCallback(async () => {
    try {
      setLoading(true);
      setError(null);
      
      // Pass all filters to API
      const response = await apiClient.getAnalyticsQueueHistory(
        pageSize,
        currentPage * pageSize,
        sortBy,
        selectedStatuses.length > 0 ? selectedStatuses : undefined,
        dateStart?.toISOString() ?? null,
        dateEnd?.toISOString() ?? null
      );
      
      // Convert API response to HistoryJob format
      interface HistoryEntryResponse {
        id: string;
        rerunIdentity?: HistoryRerunIdentity | null;
        jobName: string;
        printerName?: string;
        status?: string;
        completionPercentage?: number;
        startedAtUtc?: string;
        completedAtUtc?: string;
        actualPrintTimeSeconds?: number;
        failureReason?: string;
        toolheadUsages?: import('@/types/api').PrintJobToolheadUsage[];
        actualFilamentUsageGrams?: number | null;
        estimatedFilamentUsageGrams?: number | null;
        materialType?: string | null;
        materialCostUsd?: number | null;
        totalCostUsd?: number | null;
        costIsEstimated?: boolean;
        tags?: { id: string; name: string; category?: string | null; isAutoGenerated: boolean; color?: string | null }[];
        harvestedAt?: string | null;
      }
      
      const entries = (response?.entries || []) as HistoryEntryResponse[];
      const historyJobs: HistoryJob[] = entries.map((job) => ({
        id: job.id,
        rerunIdentity: job.rerunIdentity ?? null,
        name: job.jobName,
        printerName: job.printerName || "Unknown",
        status: (job.status?.toLowerCase() || "completed") as "completed" | "failed" | "cancelled",
        completionPercentage: job.completionPercentage || 0,
        startedAt: job.startedAtUtc || new Date().toISOString(),
        completedAt: job.completedAtUtc || null,
        durationSeconds: job.actualPrintTimeSeconds || 0,
        failureReason: job.failureReason,
        toolheadUsages: job.toolheadUsages,
        actualFilamentUsageGrams: job.actualFilamentUsageGrams,
        estimatedFilamentUsageGrams: job.estimatedFilamentUsageGrams,
        materialType: job.materialType,
        materialCostUsd: job.materialCostUsd,
        totalCostUsd: job.totalCostUsd,
        costIsEstimated: job.costIsEstimated,
        tags: job.tags,
        harvestedAt: job.harvestedAt ?? null,
      }));
      
      setJobs(historyJobs);
      setTotalCount(response?.totalCount || 0);
      setServerStats(response?.stats || null);
    } catch (err) {
      setError(
        err instanceof Error
          ? err.message
          : "Failed to load history. Please try again."
      );
      console.error("Error loading history:", err);
    } finally {
      setLoading(false);
    }
  }, [currentPage, sortBy, pageSize, selectedStatuses, dateStart, dateEnd]);

  /**
   * Load history on mount and when filters change
   * Reset to first page when filters change (except pagination)
   */
  useEffect(() => {
    loadHistory();
  }, [loadHistory]);

  /**
   * Optimistically flip a row's harvested badge after a successful harvest,
   * without triggering a full history reload. The reload (which unmounts the
   * open dialog) is deferred to dialog close via `onCloseAfterSuccess` so the
   * operator can finish reading the harvest output details (#722 H5).
   */
  const handleHarvested = useCallback((response: HarvestJobResponse) => {
    setJobs((prev) =>
      prev.map((job) =>
        job.id === response.printJobId
          ? { ...job, harvestedAt: response.harvestedAt }
          : job,
      ),
    );
  }, []);

  /**
   * Reset to first page when filters change
   */
  useEffect(() => {
    setCurrentPage(0);
  }, [selectedStatuses, dateStart, dateEnd, sortBy]);

  /**
   * Use server-side statistics for the full filtered result set
   * Falls back to client-side calculation if server stats unavailable
   */
  const stats = useMemo(() => {
    // Use server-side stats if available (covers entire filtered result set)
    if (serverStats) {
      return {
        totalCompleted: serverStats.totalCompleted,
        totalFailed: serverStats.totalFailed,
        totalCancelled: serverStats.totalCancelled,
        successRate: serverStats.successRate,
        averageDurationMinutes: serverStats.averageDurationMinutes,
        failureReasons: {} as { [key: string]: number }, // Not available from server yet
      };
    }
    
    // Fallback to client-side calculation (only for current page)
    const completed = jobs.filter(j => j.status === "completed").length;
    const failed = jobs.filter(j => j.status === "failed").length;
    const cancelled = jobs.filter(j => j.status === "cancelled").length;
    const total = completed + failed + cancelled;
    
    const successRate = total > 0 ? Math.round((completed / total) * 100) : 0;
    
    const avgDuration = jobs.length > 0
      ? Math.round(jobs.reduce((sum, j) => sum + j.durationSeconds, 0) / jobs.length / 60)
      : 0;
    
    const failureReasons: { [key: string]: number } = {};
    jobs.forEach(job => {
      if (job.failureReason && job.status === "failed") {
        failureReasons[job.failureReason] = (failureReasons[job.failureReason] || 0) + 1;
      }
    });
    
    return {
      totalCompleted: completed,
      totalFailed: failed,
      totalCancelled: cancelled,
      successRate,
      averageDurationMinutes: avgDuration,
      failureReasons,
    };
  }, [serverStats, jobs]);

  /**
   * Jobs are now filtered server-side, so we use them directly
   * (Client-side filtering removed - all filtering done in API)
   */
  const filteredJobs = jobs;

  /**
   * Handle rerun confirmation
   */
  const handleRerunConfirm = async () => {
    // Suppress only a repeat confirmation for a job whose rerun is already in
    // flight, including one submitted before History remounted; a different
    // job submits on its own first confirmation.
    if (
      !rerunTarget ||
      rerunsInFlight.current.has(rerunTarget.id) ||
      isRerunInFlight?.(rerunTarget.id)
    ) return;
    const submitted = rerunTarget;
    rerunsInFlight.current.add(submitted.id);

    try {
      if (onRerun) {
        await onRerun(submitted.id, submitted.reviewed, submitted.reviewMark);
      }
      // Close only the selection that was submitted, never a dialog opened since.
      setRerunTarget((current) => (current === submitted ? null : current));
      // Reload history after rerun
      await loadHistory();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to rerun job");
    } finally {
      rerunsInFlight.current.delete(submitted.id);
    }
  };

  const totalPages = Math.ceil(totalCount / pageSize);

  return (
    <div className="min-w-0">
      {/* Error Alert */}
      {error && (
        <Alert type="error">
          {error}
        </Alert>
      )}

      {/* Filters */}
      <HistoryFiltersBar
        selectedStatuses={selectedStatuses}
        onStatusChange={setSelectedStatuses}
        sortBy={sortBy}
        onSortChange={handleSortChange}
        onRefresh={loadHistory}
        isLoading={loading}
        viewMode={viewMode}
        onViewModeChange={setViewMode}
        dateControls={dateControls}
      />

      {/* Statistics Panel */}
      <HistoryStatisticsPanel stats={stats} isLoading={loading} />

      {/* History Jobs Grid */}
      {loading ? (
        <div className="text-center py-8">
          <div className="text-pf-text-secondary">Loading history...</div>
        </div>
      ) : filteredJobs.length === 0 ? (
        <div className="flex flex-col justify-center items-center py-16 bg-pf-bg-1 border border-pf-border rounded-lg">
          <div className="flex flex-col items-center gap-4 text-center">
            <div className="w-16 h-16 rounded-full bg-pf-bg-2 flex items-center justify-center">
              <span className="text-3xl">📜</span>
            </div>
            <div>
              <h3 className="text-lg font-semibold text-pf-text-primary mb-2">No Job History</h3>
              <p className="text-pf-text-secondary max-w-md">
                Completed and failed jobs will appear here. Start by queueing and printing a job.
              </p>
            </div>
          </div>
        </div>
      ) : (
        <>
          {viewMode === "table" ? (
            <HistoryJobTable
              jobs={filteredJobs}
              onRerun={(jobId) => selectRerunTarget(
                jobId,
                filteredJobs.find((job) => job.id === jobId)?.rerunIdentity ?? null
              )}
              onViewDetails={onViewDetails}
              onHarvested={handleHarvested}
              onCloseAfterSuccess={loadHistory}
              sortState={sortState}
              onSort={handleSort}
            />
          ) : (
            <div className="grid grid-cols-1 lg:grid-cols-2 gap-3 p-3">
              {filteredJobs.map((job) => (
                <HistoryJobCard
                  key={job.id}
                  job={job}
                  onRerun={() => selectRerunTarget(job.id, job.rerunIdentity ?? null)}
                  onViewDetails={onViewDetails}
                  onHarvested={handleHarvested}
                  onCloseAfterSuccess={loadHistory}
                />
              ))}
            </div>
          )}

          {/* Pagination */}
          <div className="py-4">
            <div className="text-sm text-pf-text-secondary">
              {totalCount} total jobs
            </div>
            <Pagination page={currentPage + 1} totalPages={Math.max(1, totalPages)}
              onPageChange={page => setCurrentPage(page - 1)} disabled={loading} />
          </div>
        </>
      )}

      {/* Rerun Confirmation Modal */}
      <ConfirmationModal
        isOpen={rerunTarget !== null}
        title="Rerun Print Job"
        message="Are you sure you want to rerun this completed job? It will be added to the print queue."
        confirmButtonText="Rerun Job"
        cancelButtonText="Cancel"
        isDangerous={false}
        onConfirm={handleRerunConfirm}
        onCancel={() => setRerunTarget(null)}
      />
    </div>
  );
}
