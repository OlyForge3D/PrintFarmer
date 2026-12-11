import { Button } from "@/common/components/ui/Button";
import { mdiRestart, mdiArrowRight } from '@mdi/js';
import { ControlIcon } from '@/common/components/ui/toolbar';
import { Badge } from "@/common/components/ui/Badge";
import { HarvestJobAction } from "@/features/harvest/components/HarvestJobAction";
import type { HistoryJob } from "@/types/queue";
import type { HarvestJobResponse } from "@/types/parts-inventory";

function getCategoryBadgeVariant(category?: string | null): "default" | "primary" | "success" | "warning" | "error" | "info" {
  switch (category) {
    case "material": return "primary";
    case "color": return "info";
    case "nozzle": return "warning";
    default: return "default";
  }
}

function getCategoryIcon(category: string): string {
  switch (category) {
    case "material": return "🧵";
    case "color": return "🎨";
    case "nozzle": return "⊘";
    default: return "🏷";
  }
}

interface HistoryJobCardProps {
  job: HistoryJob;
  onRerun: () => void;
  onViewDetails?: (jobId: string) => void;
  /** Optimistic harvested-badge update from the harvest response (#722 H5). */
  onHarvested?: (response: HarvestJobResponse) => void;
  /** Deferred full refresh, run when the harvest dialog closes (#722 H5). */
  onCloseAfterSuccess?: () => void;
}

/**
 * HistoryJobCard Component
 *
 * Displays a completed, failed, or cancelled print job with:
 * - Job name and printer name
 * - Status badge (color-coded)
 * - Duration and completion details
 * - Failure reason (if failed)
 * - Rerun button for completed jobs
 * - View details button
 */
export default function HistoryJobCard({
  job,
  onRerun,
  onViewDetails,
  onHarvested,
  onCloseAfterSuccess,
}: HistoryJobCardProps) {
  const durationMinutes = Math.round(job.durationSeconds / 60);
  const durationHours = Math.floor(durationMinutes / 60);
  const durationMins = durationMinutes % 60;

  const formatDuration = () => {
    if (durationHours > 0) {
      return `${durationHours}h ${durationMins}m`;
    }
    return `${durationMins}m`;
  };

  const getStatusColor = () => {
    switch (job.status) {
      case "completed":
        return "bg-pf-success-bg text-pf-success border border-pf-success";
      case "failed":
        return "bg-pf-error-bg text-pf-error border border-pf-error";
      case "cancelled":
        return "bg-pf-warning-bg text-pf-warning border border-pf-warning";
      default:
        return "bg-pf-bg-0 text-pf-text-secondary border border-pf-border";
    }
  };

  const getStatusLabel = () => {
    const showProgress =
      (job.status === "failed" || job.status === "cancelled") &&
      typeof job.completionPercentage === "number" &&
      job.completionPercentage > 0 &&
      job.completionPercentage < 100;
    const progressSuffix = showProgress ? ` @ ${Math.round(job.completionPercentage!)}%` : "";
    switch (job.status) {
      case "completed":
        return "✓ Completed";
      case "failed":
        return `✗ Failed${progressSuffix}`;
      case "cancelled":
        return `◯ Cancelled${progressSuffix}`;
      default:
        return job.status;
    }
  };

  const getCompletionTimeText = () => {
    if (!job.completedAt) return "In progress";
    
    const completedDate = new Date(job.completedAt);
    
    const now = new Date();
    const diffMs = now.getTime() - completedDate.getTime();
    const diffDays = Math.floor(diffMs / (1000 * 60 * 60 * 24));
    const diffHours = Math.floor(diffMs / (1000 * 60 * 60));
    const diffMins = Math.floor(diffMs / (1000 * 60));
    
    if (diffDays > 0) return `${diffDays} day${diffDays > 1 ? "s" : ""} ago`;
    if (diffHours > 0) return `${diffHours} hour${diffHours > 1 ? "s" : ""} ago`;
    if (diffMins > 0) return `${diffMins} minute${diffMins > 1 ? "s" : ""} ago`;
    return "Just now";
  };

  return (
    <div className="flex flex-col min-w-0 bg-pf-bg-1 border border-pf-border rounded-lg p-3 hover:border-pf-border-strong transition-colors">
      {/* Header: Name and Status */}
      <div className="flex flex-col sm:flex-row items-start justify-between gap-2 mb-2">
        <div className="min-w-0 flex-1 w-full">
          <h3 className="font-medium text-pf-text-primary break-all sm:break-normal" title={job.name}>{job.name}</h3>
          <p className="text-sm text-pf-text-secondary">{job.printerName}</p>
        </div>
        <span className={`px-2 py-1 rounded-sm text-xs font-medium whitespace-nowrap ${getStatusColor()}`}>
          {getStatusLabel()}
        </span>
      </div>

      {/* Details Grid */}
      <div className="order-2 grid grid-cols-2 gap-3 mb-3">
        <div>
          <div className="text-xs text-pf-text-secondary mb-1">Duration</div>
          <div className="text-sm font-medium text-pf-text-primary">
            {formatDuration()}
          </div>
        </div>
        <div>
          <div className="text-xs text-pf-text-secondary mb-1">Completed</div>
          <div className="text-sm font-medium text-pf-text-primary">
            {getCompletionTimeText()}
          </div>
        </div>
      </div>

      {/* Tags */}
      {job.tags && job.tags.length > 0 && (
        <div className="order-3 flex flex-wrap gap-1.5 mb-3">
          {job.tags.map((tag) => (
            <Badge
              key={tag.id}
              variant={getCategoryBadgeVariant(tag.category)}
              shape="tag"
              size="sm"
            >
              {tag.category && (
                <span className="opacity-60 mr-0.5">{getCategoryIcon(tag.category)}</span>
              )}
              {tag.name}
            </Badge>
          ))}
        </div>
      )}

      {/* Failure Reason (if failed) */}
      {job.status === "failed" && job.failureReason && (
        <div className="order-4 mb-3 p-3 bg-pf-error-bg border border-pf-error rounded-sm text-sm text-pf-text-primary">
          <div className="font-medium text-pf-error mb-1">Failure Reason:</div>
          <div className="text-pf-text-secondary">{job.failureReason}</div>
        </div>
      )}

      {/* Per-Toolhead Filament Usage and Cost */}
      {job.toolheadUsages && job.toolheadUsages.length > 0 && (
        <div className="order-5">
          <div className="text-xs text-pf-text-secondary mb-2">Filament Usage</div>
          <div className="space-y-1.5">
            {job.toolheadUsages.map((usage, idx) => {
              const usageGrams = usage.filamentUsageGrams?.toFixed(1) ?? '—';
              const costUsd = usage.materialCostUsd?.toFixed(2) ?? '—';
              return (
                <div key={usage.id || idx} className="flex items-center gap-2 text-xs">
                  <span className="font-mono text-pf-text-primary w-6">T{usage.toolheadIndex}</span>
                  <div className="flex items-center gap-1.5 flex-1 min-w-0">
                    {usage.filamentColor && (
                      <span
                        className="w-3 h-3 rounded-full border border-pf-border shrink-0"
                        style={{ backgroundColor: usage.filamentColor }}
                        title={usage.filamentColor}
                      />
                    )}
                    <span className="text-pf-text-primary truncate">
                      {usage.filamentName || 'Unknown'}
                    </span>
                  </div>
                  <div className="flex items-center gap-2 text-pf-text-secondary shrink-0">
                    <span className="font-medium tabular-nums">{usageGrams}g</span>
                    {usage.materialCostUsd != null && (
                      <span className="text-pf-text-tertiary tabular-nums">${costUsd}</span>
                    )}
                  </div>
                </div>
              );
            })}
            {/* Total Row */}
            {job.toolheadUsages.length > 1 && (() => {
              const totalGrams = job.toolheadUsages.reduce(
                (sum, u) => sum + (u.filamentUsageGrams ?? 0),
                0
              );
              const totalCost = job.toolheadUsages.reduce(
                (sum, u) => sum + (u.materialCostUsd ?? 0),
                0
              );
              return (
                <div className="flex items-center gap-2 text-xs pt-1.5 border-t border-pf-border/50">
                  <span className="font-medium text-pf-text-primary w-6">Total</span>
                  <div className="flex-1" />
                  <div className="flex items-center gap-2 shrink-0">
                    <span className="font-medium text-pf-text-primary tabular-nums">{totalGrams.toFixed(1)}g</span>
                    {totalCost > 0 && (
                      <span className="font-medium text-pf-text-primary tabular-nums">${totalCost.toFixed(2)}</span>
                    )}
                  </div>
                </div>
              );
            })()}
          </div>
        </div>
      )}

      {/* Aggregate Filament Usage / Cost fallback (no per-toolhead usage records) */}
      {(!job.toolheadUsages || job.toolheadUsages.length === 0) &&
        ((job.actualFilamentUsageGrams != null && job.actualFilamentUsageGrams > 0) ||
          (job.estimatedFilamentUsageGrams != null && job.estimatedFilamentUsageGrams > 0) ||
          (job.materialCostUsd != null && job.materialCostUsd > 0)) && (
          <div className="order-5">
            <div className="text-xs text-pf-text-secondary mb-2">Filament Usage</div>
            <div className="flex items-center gap-2 text-xs">
              <span className="text-pf-text-primary flex-1 min-w-0 truncate">
                {job.actualFilamentUsageGrams != null && job.actualFilamentUsageGrams > 0
                  ? "Actual usage"
                  : "Estimated usage"}
              </span>
              <div className="flex items-center gap-2 text-pf-text-secondary shrink-0">
                {job.actualFilamentUsageGrams != null && job.actualFilamentUsageGrams > 0 ? (
                  <span className="font-medium tabular-nums">
                    {job.actualFilamentUsageGrams.toFixed(1)}g
                  </span>
                ) : job.estimatedFilamentUsageGrams != null && job.estimatedFilamentUsageGrams > 0 ? (
                  <span className="font-medium tabular-nums inline-flex items-baseline gap-1" title="Slicer estimate (no actual usage reported)">
                    {job.estimatedFilamentUsageGrams.toFixed(1)}g
                    <span className="text-[10px] uppercase tracking-wide text-pf-text-muted">est</span>
                  </span>
                ) : null}
                {job.materialCostUsd != null && job.materialCostUsd > 0 && (
                  <span
                    className="tabular-nums text-pf-text-tertiary"
                    title={
                      job.totalCostUsd != null && Math.abs(job.totalCostUsd - job.materialCostUsd) > 0.005
                        ? `${job.costIsEstimated ? 'Estimated material cost' : 'Material cost'}. Total incl. energy/labor: $${job.totalCostUsd.toFixed(2)}`
                        : job.costIsEstimated
                        ? 'Estimated material cost'
                        : 'Material cost'
                    }
                  >
                    ${job.materialCostUsd.toFixed(2)}
                    {job.costIsEstimated ? ' (est.)' : ''}
                  </span>
                )}
              </div>
            </div>
          </div>
        )}

      {/* Actions */}
      <div className="order-1 flex flex-wrap gap-2 mb-3">
        {job.status === "completed" && (
          <HarvestJobAction
            job={{ id: job.id, name: job.name, harvestedAt: job.harvestedAt }}
            variant="card"
            onHarvested={onHarvested}
            onCloseAfterSuccess={onCloseAfterSuccess}
          />
        )}
        {(job.status === "completed" || job.status === "cancelled") && (
          <Button
            onClick={onRerun}
            className="flex-1 px-3 py-2 rounded-sm text-sm font-medium"
            variant="secondary"
            iconLeft={<ControlIcon path={mdiRestart} />}
          >
            Rerun
          </Button>
        )}
        {onViewDetails && (
          <Button
            onClick={() => onViewDetails(job.id)}
            className="flex-1 px-3 py-2 rounded-sm text-sm font-medium"
            variant="secondary"
            iconRight={<ControlIcon path={mdiArrowRight} />}
          >
            View Details
          </Button>
        )}
      </div>
    </div>
  );
}
