import { useState } from "react";
import { ProgressBar, Select } from "@/common/components/ui";
import clsx from "clsx";
import { AlertTriangle, Clock, DollarSign, FolderOpen, Layers, Palette, Timer } from "lucide-react";
import type { QueuedPrintJobWithFileMetaDto } from "@/services/printQueueService";
import { PrintJobPriority, type DispatchUploadProgressDto } from "@/types/api";
import { QueueJobReorderControls } from "@/features/queue/components/QueueJobReorderControls";
import { QueueJobActionButton, type IsJobControlPending } from "@/features/queue/components/QueueJobActionButton";
import type { QueueReorderInteractions } from "@/features/queue/components/QueueJobReorderControls";
import type { RenderStartCheck } from "@/features/queue/components/ManualStartCheck";

const DUE_SOON_HOURS = 24;

interface QueueJobsCollectionViewProps extends QueueReorderInteractions {
  jobs: QueuedPrintJobWithFileMetaDto[];
  renderStartCheck?: RenderStartCheck;
  dispatchingJobIds?: ReadonlySet<string>;
  isJobControlPending?: IsJobControlPending;
  dispatchUploadProgressByJobId?: Record<string, DispatchUploadProgressDto>;
  /** Live print progress (0-100) keyed by assigned printer id, from SignalR printer status. */
  printProgressByPrinterId?: Record<string, number>;
  /** Live printer-side thumbnail URL keyed by assigned printer id, from SignalR printer status. */
  printThumbnailByPrinterId?: Record<string, string>;
  onPause?: (jobId: string) => void;
  onResume?: (jobId: string) => void;
  onCancel?: (jobId: string) => void;
  onAbortPrint?: (jobId: string) => void;
  onPriority?: (jobId: string, priority: PrintJobPriority) => void;
  onDispatch?: (jobId: string) => void;
  onSchedule?: (jobId: string) => void;
  onEdit?: (jobId: string) => void;
}

function formatDuration(seconds: number): string {
  const hours = Math.floor(seconds / 3600);
  const minutes = Math.floor((seconds % 3600) / 60);
  if (hours > 0) return minutes > 0 ? `${hours}h ${minutes}m` : `${hours}h`;
  return `${minutes}m`;
}

function formatDateTime(iso?: string | null): string {
  if (!iso) return "-";
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return "-";
  return date.toLocaleString(undefined, {
    year: "2-digit",
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
  });
}

function getDeadlineState(deadlineAtUtc: string | undefined, status: string): "none" | "due-soon" | "overdue" {
  if (!deadlineAtUtc) return "none";
  if (["Completed", "Cancelled", "Failed"].includes(status)) return "none";
  const deadlineTs = new Date(deadlineAtUtc).getTime();
  if (Number.isNaN(deadlineTs)) return "none";
  if (deadlineTs < Date.now()) return "overdue";
  return deadlineTs - Date.now() <= DUE_SOON_HOURS * 60 * 60 * 1000 ? "due-soon" : "none";
}

function getStatusColor(status: string): string {
  switch (status) {
    case "Queued":
      return "bg-pf-info-bg text-pf-info-text";
    case "Assigned":
      return "bg-pf-accent/20 text-pf-accent";
    case "Starting":
      return "bg-pf-warning-bg text-pf-warning-text";
    case "Printing":
      return "bg-pf-success-bg text-pf-success-text";
    case "Paused":
      return "bg-pf-warning-bg text-pf-warning-text";
    case "Failed":
      return "bg-pf-error-bg text-pf-error-text";
    default:
      return "bg-pf-bg-2 text-pf-text-secondary";
  }
}

function QueueJobActions({
  jobId,
  jobContext,
  status,
  hasAssignedPrinter,
  dispatching,
  isJobControlPending,
  dispatchUploadProgressByJobId,
  onPause,
  onResume,
  onCancel,
  onAbortPrint,
  onDispatch,
  onSchedule,
}: {
  jobId: string;
  jobContext?: string;
  status: string;
  hasAssignedPrinter: boolean;
  dispatching: boolean;
  isJobControlPending?: IsJobControlPending;
  dispatchUploadProgressByJobId?: Record<string, DispatchUploadProgressDto>;
  onPause?: (jobId: string) => void;
  onResume?: (jobId: string) => void;
  onCancel?: (jobId: string) => void;
  onAbortPrint?: (jobId: string) => void;
  onDispatch?: (jobId: string) => void;
  onSchedule?: (jobId: string) => void;
}) {
  const dispatchProgress = dispatchUploadProgressByJobId?.[jobId];
  const canStart = (status === "Queued" || status === "Assigned") && hasAssignedPrinter;
  const dispatchProgressText = (() => {
    if (!canStart || !dispatching) return undefined;
    if (!dispatchProgress || dispatchProgress.isCompleted) {
      if (dispatchProgress?.isFailed) return "Failed";
      return "Starting...";
    }
    if (dispatchProgress.stage === "StartingPrint") return "Starting print...";
    if (dispatchProgress.stage === "Processing") return "Processing...";
    return `Uploading ${dispatchProgress.percentage}%...`;
  })();

  const buttons = (
    <div className="flex gap-1.5 flex-wrap">
      {canStart && (
        <QueueJobActionButton action="Start print" jobContext={jobContext}
          onActivate={() => onDispatch?.(jobId)}
          progressText={dispatchProgressText}
        />
      )}
      {(status === "Queued" || status === "Assigned") && onSchedule && (
        <QueueJobActionButton action="Schedule" jobContext={jobContext} onActivate={() => onSchedule(jobId)} />
      )}
      {status === "Printing" && (
        <QueueJobActionButton action="Pause" onActivate={() => onPause?.(jobId)}
          busy={isJobControlPending?.(jobId, "pause")}
        />
      )}
      {status === "Paused" && (
        <QueueJobActionButton action="Resume" onActivate={() => onResume?.(jobId)}
          busy={isJobControlPending?.(jobId, "resume")}
        />
      )}
      {(status === "Printing" || status === "Starting" || status === "Paused") && (
        <QueueJobActionButton action="Abort" onActivate={() => onAbortPrint?.(jobId)}
          busy={isJobControlPending?.(jobId, "abort")}
        />
      )}
      {status !== "Completed" && status !== "Cancelled" && (
        <QueueJobActionButton action="Cancel" jobContext={jobContext}
          onActivate={() => onCancel?.(jobId)}
          busy={isJobControlPending?.(jobId, "cancel")}
        />
      )}
    </div>
  );
  return (
    <>
      {buttons}
      {jobContext && dispatchProgressText && (
        <span className="basis-full text-xs text-pf-text-secondary">{dispatchProgressText}</span>
      )}
    </>
  );
}

function QueueJobCommon({
  jobWrapper,
  renderStartCheck,
  dispatchingJobIds,
  isJobControlPending,
  dispatchUploadProgressByJobId,
  printProgressByPrinterId,
  printThumbnailByPrinterId,
  onPause,
  onResume,
  onCancel,
  onAbortPrint,
  onPriority,
  onDispatch,
  onSchedule,
  onEdit,
  compact = false,
  canReorder = false,
  isReordering = false,
  draggedJobId = null,
  onMoveJob,
  onDragStartJob,
  onDragEndJob,
  canDropOnJob,
  reorderNeighbors,
}: QueueJobsCollectionViewProps & { jobWrapper: QueuedPrintJobWithFileMetaDto; compact?: boolean }) {
  const job = jobWrapper.job;
  const startCheck = renderStartCheck?.(jobWrapper);
  const jobId = job.id;
  const fileName = jobWrapper.gcodeFile?.name || jobWrapper.gcodeFile?.fileName || job.name || "Unknown File";
  const printerName = jobWrapper.assignedPrinter?.name || "Unknown Printer";
  const status = job.status || "Unknown";
  const moveNeighbors = reorderNeighbors?.get(jobId);
  const hasJobRevision = typeof job.rowVersion === "string" && job.rowVersion.trim().length > 0;
  const canMoveUp =
    canReorder &&
    status === "Queued" &&
    hasJobRevision &&
    Boolean(moveNeighbors?.previous?.job.rowVersion?.trim());
  const canMoveDown =
    canReorder &&
    status === "Queued" &&
    hasJobRevision &&
    Boolean(moveNeighbors?.next?.job.rowVersion?.trim());
  const canDrag =
    canReorder &&
    !isReordering &&
    status === "Queued" &&
    hasJobRevision &&
    Boolean(moveNeighbors?.previous || moveNeighbors?.next);
  const priority = job.priority;
  const projectName = job.projectName;
  const material = jobWrapper.gcodeFile?.materialType || job.requiredMaterialType || "";
  const deadlineAtUtc = job.deadlineAtUtc;
  const deadlineState = getDeadlineState(deadlineAtUtc, status);
  const deadlineDisplay = formatDateTime(deadlineAtUtc);
  const estimatedTimeSeconds = job.estimatedPrintTimeSeconds || jobWrapper.gcodeFile?.estimatedPrintTimeSeconds;
  const estimatedTimeDisplay = estimatedTimeSeconds ? formatDuration(estimatedTimeSeconds) : "—";
  const filamentGrams = job.estimatedFilamentUsageGrams || jobWrapper.gcodeFile?.estimatedFilamentUsageGrams;
  const estimatedCost = job.estimatedCost;

  const livePrinterId = jobWrapper.assignedPrinter?.id;
  const liveThumbnailUrl =
    (status === "Printing" || status === "Paused") && livePrinterId
      ? printThumbnailByPrinterId?.[livePrinterId]
      : undefined;
  const thumbnailUrl = jobWrapper.gcodeFile?.thumbnailUrl || liveThumbnailUrl;
  const [thumbnailFailedUrl, setThumbnailFailedUrl] = useState<string | undefined>();
  const liveProgressRaw = livePrinterId ? printProgressByPrinterId?.[livePrinterId] : undefined;
  const showLiveProgress =
    (status === "Printing" || status === "Paused") && typeof liveProgressRaw === "number";
  const liveProgressPct = showLiveProgress ? Math.min(Math.max(liveProgressRaw!, 0), 100) : 0;
  const liveProgressRounded = Math.round(liveProgressPct);

  return (
    <article
      role="listitem"
      data-start-check-focus
      aria-label={`Print job: ${fileName}${deadlineState === "overdue" ? ", overdue deadline" : deadlineState === "due-soon" ? ", due soon" : ""}`}
      tabIndex={0}
      {...(canDrag ? { draggable: true } : {})}
      onDragStart={(event) => {
        if (!canDrag) {
          event.preventDefault();
          return;
        }
        event.dataTransfer.effectAllowed = "move";
        event.dataTransfer.setData("text/plain", jobId);
        onDragStartJob?.(jobId);
      }}
      onDragOver={(event) => {
        if (draggedJobId && canDropOnJob?.(draggedJobId, jobId)) {
          event.preventDefault();
          event.dataTransfer.dropEffect = "move";
        }
      }}
      onDrop={(event) => {
        event.preventDefault();
        const sourceId = draggedJobId || event.dataTransfer.getData("text/plain");
        if (!sourceId || !canDropOnJob?.(sourceId, jobId)) return;
        const bounds = event.currentTarget.getBoundingClientRect();
        const placement = event.clientY < bounds.top + bounds.height / 2 ? "before" : "after";
        onMoveJob?.(sourceId, jobId, placement);
        onDragEndJob?.();
      }}
      onDragEnd={onDragEndJob}
      onClick={() => onEdit?.(jobId)}
      onKeyDown={(e) => {
        if (e.target !== e.currentTarget) return;
        if (e.key === "Enter" || e.key === " ") {
          e.preventDefault();
          onEdit?.(jobId);
        }
      }}
      className={clsx(
        "rounded-lg border border-pf-border bg-pf-bg-1 hover:bg-pf-bg-2/60 transition-colors p-3",
        deadlineState === "due-soon" && "bg-pf-warning/5",
        deadlineState === "overdue" && "bg-pf-error/10"
      )}
    >
      <div className={clsx("flex gap-3", compact ? "items-start" : "items-start")}>
        <div className="w-10 h-10 sm:w-14 sm:h-14 shrink-0 rounded bg-pf-bg-2 overflow-hidden flex items-center justify-center">
          {thumbnailUrl && thumbnailUrl !== thumbnailFailedUrl ? (
            <img
              src={thumbnailUrl}
              alt={`Thumbnail for ${fileName}`}
              className="w-full h-full object-cover"
              onError={() => setThumbnailFailedUrl(thumbnailUrl)}
            />
          ) : (
            <span className="text-pf-text-tertiary text-xs">—</span>
          )}
        </div>
        <div className="min-w-0 flex-1 flex flex-col gap-2">
          <div className="flex flex-wrap items-start justify-between gap-2">
            <div className="min-w-0">
              <h3 className="text-sm font-medium text-pf-text-primary break-all sm:break-normal sm:truncate" title={fileName}>{fileName}</h3>
              <p className="text-xs text-pf-text-secondary truncate">{printerName}</p>
            </div>
            <span className={clsx("inline-flex px-2 py-0.5 rounded-xs text-xs font-medium shrink-0", getStatusColor(status))}>
              {status}
            </span>
          </div>

          {showLiveProgress && (
            <div className="flex items-center gap-2" title={`${liveProgressRounded}% complete`}>
              <ProgressBar
                value={liveProgressPct}
                ariaLabel="Print progress"
                showPercent={false}
                size="xs"
                className="flex-1"
              />
              <span className="text-xs tabular-nums text-pf-text-secondary shrink-0">{liveProgressRounded}%</span>
            </div>
          )}

          <div className="order-3 flex flex-wrap gap-x-3 gap-y-1 text-xs text-pf-text-secondary">
            <span className="inline-flex items-center gap-1"><Clock className="h-3 w-3" aria-hidden="true" />{deadlineDisplay === "-" ? "No deadline" : deadlineDisplay}</span>
            <span className="inline-flex items-center gap-1"><Timer className="h-3 w-3" aria-hidden="true" />Est {estimatedTimeDisplay}</span>
            {material && <span className="inline-flex items-center gap-1"><Layers className="h-3 w-3" aria-hidden="true" />{material}</span>}
            {filamentGrams != null && <span className="inline-flex items-center gap-1"><Palette className="h-3 w-3" aria-hidden="true" />{filamentGrams.toFixed(1)}g</span>}
            {estimatedCost != null && <span className="inline-flex items-center gap-1"><DollarSign className="h-3 w-3" aria-hidden="true" />${estimatedCost.toFixed(2)}</span>}
            {projectName && <span className="inline-flex items-center gap-1"><FolderOpen className="h-3 w-3" aria-hidden="true" />{projectName}</span>}
            {deadlineState !== "none" && (
              <span className={clsx("inline-flex items-center gap-1 font-medium", deadlineState === "overdue" ? "text-pf-error" : "text-pf-warning")}>
                <AlertTriangle className="h-3 w-3" aria-hidden="true" />
                {deadlineState === "overdue" ? "Overdue" : "Due soon"}
              </span>
            )}
          </div>

          <div className="order-2 flex items-center gap-2 flex-wrap" onClick={(e) => e.stopPropagation()}>
            {canReorder && status === "Queued" && (
              <QueueJobReorderControls
                fileName={fileName}
                enabled
                busy={isReordering}
                canMoveUp={canMoveUp}
                canMoveDown={canMoveDown}
                onMoveUp={
                  moveNeighbors?.previous
                    ? () => onMoveJob?.(jobId, moveNeighbors.previous!.job.id, "before")
                    : undefined
                }
                onMoveDown={
                  moveNeighbors?.next
                    ? () => onMoveJob?.(jobId, moveNeighbors.next!.job.id, "after")
                    : undefined
                }
              />
            )}
            <Select
              value={priority}
              onChange={(e) => onPriority?.(jobId, e.target.value as PrintJobPriority)}
              className="text-xs w-28"
              containerClassName="w-auto!"
              aria-label="Job priority"
            >
              <option value={PrintJobPriority.Low}>Low</option>
              <option value={PrintJobPriority.Normal}>Normal</option>
              <option value={PrintJobPriority.High}>High</option>
              <option value={PrintJobPriority.Urgent}>Urgent</option>
            </Select>
            <QueueJobActions
              jobId={jobId}
              jobContext={compact ? undefined : `${fileName} on ${printerName} ${status}`}
              status={status}
              hasAssignedPrinter={!startCheck && Boolean(jobWrapper.assignedPrinter)}
              dispatching={dispatchingJobIds?.has(jobId) ?? false}
              isJobControlPending={isJobControlPending}
              dispatchUploadProgressByJobId={dispatchUploadProgressByJobId}
              onPause={onPause}
              onResume={onResume}
              onCancel={onCancel}
              onAbortPrint={onAbortPrint}
              onDispatch={onDispatch}
              onSchedule={onSchedule}
            />
            {startCheck}
          </div>
        </div>
      </div>
    </article>
  );
}

export function QueueJobsListView(props: QueueJobsCollectionViewProps) {
  return (
    <div role="list" aria-label="Print job queue list" className="space-y-3">
      {props.jobs.map((job) => (
        <QueueJobCommon key={job.job.id} {...props} jobWrapper={job} compact />
      ))}
    </div>
  );
}

export function QueueJobsCardView(props: QueueJobsCollectionViewProps) {
  return (
    <div role="list" aria-label="Print job queue cards" className="grid grid-cols-1 xl:grid-cols-2 2xl:grid-cols-3 gap-3">
      {props.jobs.map((job) => (
        <QueueJobCommon key={job.job.id} {...props} jobWrapper={job} />
      ))}
    </div>
  );
}
