import { useId } from 'react';
import { Button } from '@/common/components/ui';
import { CheckCircleIcon, SkipForwardIcon, CloseIcon } from '@/common/components/icons/MdiIcons';
import { useSkipNextJob, useCancelAutoDispatch } from '@/features/printers/hooks/useAutoDispatch';
import { useBedClearReadyFlow } from '@/features/printers/hooks/useBedClearReadyFlow';
import { requiresBedClearConfirmation } from '@/common/utils/printerStateDisplay';
import { toast } from 'sonner';
import type { AutoDispatchStatus, Printer } from '@/types/api';
import { FilamentOverrideModal } from '@/features/printers/components/FilamentOverrideModal';
import { StartCheckStatus } from '@/features/queue/components/StartCheckStatus';

interface BedClearBannerProps {
  printerId: string;
  printerName: string;
  autoDispatchStatus: AutoDispatchStatus | undefined;
  printerState?: string | null;
  focusPrinter?: Printer;
  canConfirmBedClear?: boolean;
  canCancelDispatch?: boolean;
}

export function BedClearBanner({
  printerId,
  printerName,
  autoDispatchStatus,
  printerState,
  focusPrinter,
  canConfirmBedClear = true,
  canCancelDispatch = true,
}: BedClearBannerProps) {
  const skipNextJob = useSkipNextJob();
  const cancelAutoDispatch = useCancelAutoDispatch();
  const reasonId = useId();

  const visible = requiresBedClearConfirmation(autoDispatchStatus, printerState);
  const confirmable = visible && canConfirmBedClear ? autoDispatchStatus : undefined;
  // Hiding the banner or losing confirm permission retires any override it was showing;
  // only losing the permission pauses calibration reads.
  const readyFlow = useBedClearReadyFlow(printerId, confirmable, canConfirmBedClear,
    focusPrinter && { view: 'focus', printer: focusPrinter });

  // Keep outstanding checks across occupancy.
  if (!visible || !autoDispatchStatus) return null;

  const check = readyFlow.checkFor?.(autoDispatchStatus);
  const isConfirmPending = readyFlow.confirmation.isPending || readyFlow.markBedClear.isPending;
  const isAnyPending = isConfirmPending || skipNextJob.isPending || cancelAutoDispatch.isPending;
  // Skip and Cancel act on auto-dispatch, so they have nothing to do while it is off.
  const showAutoDispatchActions = autoDispatchStatus.enabled !== false;
  // Denied actions stay focusable and say why in visible text, for keyboard and touch alike.
  const confirmDenied = !check && !canConfirmBedClear;
  const cancelDenied = showAutoDispatchActions && !canCancelDispatch;
  const confirmReasonId = `${reasonId}-confirm`;
  const cancelReasonId = `${reasonId}-cancel`;

  const handleConfirm = async () => {
    if (!canConfirmBedClear || isAnyPending) return;
    try {
      await readyFlow.confirmReady(autoDispatchStatus, printerName);
    } catch {
      // The mutation's onError handler displays the typed server failure.
    }
  };

  const handleFilamentOverride = async () => {
    if (!canConfirmBedClear || isAnyPending) return;
    try {
      await readyFlow.confirmFilamentOverride();
    } catch {
      // The mutation's onError handler displays the typed server failure.
    }
  };

  const handleSkip = async () => {
    if (!canCancelDispatch || isAnyPending) return;
    try {
      await skipNextJob.mutateAsync(autoDispatchStatus);
      toast.info('Skipped next queued job');
    } catch {
      toast.error('Failed to skip job');
    }
  };

  const handleCancel = async () => {
    if (!canCancelDispatch || isAnyPending) return;
    try {
      await cancelAutoDispatch.mutateAsync(autoDispatchStatus);
      toast.info('Auto-dispatch cancelled');
    } catch {
      toast.error('Failed to cancel auto-dispatch');
    }
  };

  return (
    <>
      <div
        className="rounded-lg border border-pf-warning/30 bg-pf-warning/10 p-2.5"
        role="group"
        aria-label="Bed clear confirmation required"
        tabIndex={-1}
        data-start-check-focus
      >
        {check ? <StartCheckStatus printerName={printerName} {...check} /> : <p role="alert" className="text-xs font-medium text-pf-warning mb-0.5">
          Confirm bed is clear before the next print
        </p>}
        {autoDispatchStatus.queueDepth > 0 && (
          <p className="text-[10px] text-pf-text-secondary mb-2">
            {autoDispatchStatus.queueDepth} job{autoDispatchStatus.queueDepth !== 1 ? 's' : ''} queued
          </p>
        )}
        <div className="flex gap-2">
          {!check && <Button
            variant="success"
            size="sm"
            onClick={handleConfirm}
            loading={isConfirmPending}
            disabled={isAnyPending || !canConfirmBedClear}
            // Staying focusable while its own request is pending lets the consent it opens return focus here.
            explainedDisabled={!canConfirmBedClear || isConfirmPending}
            aria-describedby={confirmDenied ? confirmReasonId : undefined}
            iconCenter={<CheckCircleIcon className="h-4 w-4" />}
            aria-label={`Confirm bed clear for ${printerName}`}
            title={canConfirmBedClear ? 'Confirm bed is clear' : 'Bed-clear acknowledgement and start permissions required'}
            className="flex-1 h-9 max-md:min-h-11 p-0!"
          />}
          {showAutoDispatchActions && (
            <>
              <Button
                variant="primary"
                size="sm"
                onClick={handleSkip}
                loading={skipNextJob.isPending}
                disabled={isAnyPending || !canCancelDispatch}
                explainedDisabled={!canCancelDispatch}
                aria-describedby={cancelDenied ? cancelReasonId : undefined}
                iconCenter={<SkipForwardIcon className="h-4 w-4" />}
                aria-label="Skip next queued job"
                title={canCancelDispatch ? 'Skip this job' : 'Queue cancel permission required'}
                className="flex-1 h-9 max-md:min-h-11 p-0!"
              />
              <Button
                variant="secondary"
                size="sm"
                onClick={handleCancel}
                loading={cancelAutoDispatch.isPending}
                disabled={isAnyPending || !canCancelDispatch}
                explainedDisabled={!canCancelDispatch}
                aria-describedby={cancelDenied ? cancelReasonId : undefined}
                iconCenter={<CloseIcon className="h-4 w-4" />}
                aria-label="Cancel auto-dispatch"
                title={canCancelDispatch ? 'Cancel auto-dispatch' : 'Queue cancel permission required'}
                className="flex-1 h-9 max-md:min-h-11 p-0!"
              />
            </>
          )}
        </div>
        {(confirmDenied || cancelDenied) && (
          <p className="mt-2 text-xs text-pf-text-secondary">
            {confirmDenied && <span id={confirmReasonId}>Confirming needs bed-clear acknowledgement and start permissions.</span>}
            {confirmDenied && cancelDenied && ' '}
            {cancelDenied && <span id={cancelReasonId}>Skip and Cancel need queue cancel permission.</span>}
          </p>
        )}
      </div>

      <FilamentOverrideModal
        isOpen={canConfirmBedClear && readyFlow.challenge !== null}
        filamentCheck={readyFlow.challenge?.result.filamentCheck ?? null}
        isPending={readyFlow.confirmation.isPending}
        onCancel={readyFlow.cancelFilamentOverride}
        onConfirm={handleFilamentOverride}
      />
    </>
  );
}
