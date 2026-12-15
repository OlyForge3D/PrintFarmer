import { HistoryStats } from "./QueueHistoryTab";
import { InfoTooltip } from "@/common/components/ui/InfoTooltip";

interface HistoryStatisticsPanelProps {
  stats: HistoryStats;
  isLoading: boolean;
}

/**
 * HistoryStatisticsPanel Component
 *
 * Displays summary statistics for job history:
 * - Total completed, failed, cancelled jobs
 * - Success rate percentage
 * - Average job duration
 * - Top failure reasons
 */
export default function HistoryStatisticsPanel({
  stats,
  isLoading,
}: HistoryStatisticsPanelProps) {
  // Get top 3 failure reasons
  const topFailureReasons = Object.entries(stats.failureReasons)
    .sort(([, a], [, b]) => b - a)
    .slice(0, 3);

  const total = stats.totalCompleted + stats.totalFailed + stats.totalCancelled;

  return (
    <div className="border-b border-pf-border px-3 py-2 space-y-2">
      {/* Main Statistics Grid */}
      <div className="flex flex-wrap gap-x-6 gap-y-2">
        {/* Success Rate */}
        <div className="flex items-baseline gap-2">
          <div className="text-xs font-medium text-pf-text-secondary">
            Success Rate
          </div>
          <div className="text-sm font-bold tabular-nums text-pf-success">{stats.successRate}%</div>
          <InfoTooltip label="Success Rate details" content={`${stats.totalCompleted} of ${total}`} activation="press" />
        </div>

        {/* Completed Count */}
        <div className="flex items-baseline gap-2">
          <div className="text-xs font-medium text-pf-text-secondary">
            Completed
          </div>
          <div className="text-sm font-bold tabular-nums text-pf-success">{stats.totalCompleted}</div>
        </div>

        {/* Failed Count */}
        <div className="flex items-baseline gap-2">
          <div className="text-xs font-medium text-pf-text-secondary">
            Failed
          </div>
          <div className="text-sm font-bold tabular-nums text-pf-error">{stats.totalFailed}</div>
        </div>

        {/* Cancelled Count */}
        <div className="flex items-baseline gap-2">
          <div className="text-xs font-medium text-pf-text-secondary">
            Cancelled
          </div>
          <div className="text-sm font-bold tabular-nums text-pf-warning">{stats.totalCancelled}</div>
        </div>

        {/* Average Duration */}
        <div className="flex items-baseline gap-2">
          <div className="text-xs font-medium text-pf-text-secondary">
            Avg Duration
          </div>
          <div className="text-sm font-bold tabular-nums text-pf-text-primary">{stats.averageDurationMinutes}</div>
          <div className="text-xs text-pf-text-secondary">minutes</div>
        </div>
      </div>

      {/* Top Failure Reasons */}
      {topFailureReasons.length > 0 && (
        <div className="border-t border-pf-border pt-4">
          <div className="text-sm font-medium text-pf-text-primary mb-3">
            Top Failure Reasons
          </div>
          <div className="space-y-2">
            {topFailureReasons.map(([reason, count]) => (
              <div key={reason} className="flex items-center justify-between text-sm">
                <span className="text-pf-text-secondary">{reason}</span>
                <span className="inline-flex items-center gap-1">
                  <span className="bg-pf-error-bg text-pf-error px-2 py-1 rounded-sm text-xs font-medium">
                    {count}
                  </span>
                </span>
              </div>
            ))}
          </div>
        </div>
      )}

      {/* Loading State */}
      {isLoading && (
        <div className="text-center text-sm text-pf-text-secondary">
          Updating statistics...
        </div>
      )}
    </div>
  );
}
