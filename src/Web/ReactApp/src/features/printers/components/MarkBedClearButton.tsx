import { useState } from 'react';
import { CheckCircle } from 'lucide-react';
import { Button } from '@/common/components/ui';
import { ConfirmationModal } from '@/common/components/modals/ConfirmationModal';
import { useAuth } from '@/features/auth/hooks/useAuth';
import {
  useAutoDispatchStatus,
  useMarkPrinterBedClear,
  usePrinterBedClear,
} from '@/features/printers/hooks/useAutoDispatch';
import { useQueueSummaryFromFleet } from '@/features/printers/hooks/useQueueSummariesFleet';
import { requiresBedClearConfirmation } from '@/common/utils/printerStateDisplay';
import { StartCheckStatus } from '@/features/queue/components/StartCheckStatus';

interface MarkBedClearButtonProps {
  printerId: string;
  printerName: string;
  isOnline: boolean;
  state: string;
  /** Extra classes for the persistent wrapper, e.g. to span a toolbar grid. */
  className?: string;
}

const CONFIRMED_TITLE =
  'Bed confirmed clear. A new print, going offline, or a state change will require confirming again.';

export function MarkBedClearButton({
  printerId,
  printerName,
  isOnline,
  state,
  className,
}: MarkBedClearButtonProps) {
  const { hasPermission } = useAuth();
  const [isConfirmOpen, setIsConfirmOpen] = useState(false);
  const { data: autoDispatchStatus } = useAutoDispatchStatus(printerId);
  const { data: queueSummary, isPending: queueSummaryPending } =
    useQueueSummaryFromFleet(printerId);
  const markBedClear = useMarkPrinterBedClear();

  const isComplete = state.trim().toLowerCase() === 'complete';
  const hasActiveJob = (queueSummary?.printingCount ?? 0) > 0;
  const isEligible =
    hasPermission('queue', 'acknowledge-bed-clear') &&
    hasPermission('queue', 'start') &&
    isOnline &&
    isComplete &&
    !queueSummaryPending &&
    !hasActiveJob &&
    !requiresBedClearConfirmation(autoDispatchStatus, state);

  const { data: bedClear } = usePrinterBedClear(printerId, isEligible);

  if (!isEligible) {
    return null;
  }

  const check = markBedClear.checks?.[printerId];
  const isConfirmed = bedClear?.confirmed ?? false;
  const label = isConfirmed ? 'Bed marked clear' : 'Mark bed clear';

  const handleConfirm = () => {
    markBedClear.mutate({ printerId }, {
      onSettled: () => setIsConfirmOpen(false),
    });
  };

  return (
    <>
      {/* Persists across the check so focus has somewhere to return when it ends. */}
      <span role="group" aria-label={`Bed clear for ${printerName}`} tabIndex={-1} data-start-check-focus className={`inline-flex min-w-0 ${className ?? ''}`}>
      {check ? <StartCheckStatus printerName={printerName} {...check} /> : <Button
        type="button"
        variant="ghost"
        size="sm"
        onClick={() => setIsConfirmOpen(true)}
        disabled={isConfirmed || markBedClear.isPending}
        className={`h-11 w-11 p-0 ${
          isConfirmed
            ? 'text-pf-success-text'
            : 'text-pf-text-secondary enabled:hover:text-pf-text-primary'
        }`}
        aria-label={isConfirmed ? `Bed marked clear for ${printerName}` : `Mark bed clear for ${printerName}`}
        title={isConfirmed ? CONFIRMED_TITLE : label}
        iconCenter={<CheckCircle className="h-4 w-4" aria-hidden="true" />}
      />}
      </span>
      <ConfirmationModal
        isOpen={isConfirmOpen}
        title="Mark bed clear?"
        message={`Confirm that the build plate on ${printerName} is empty and ready for the next print. Eligible queued jobs may start immediately after you confirm.`}
        confirmButtonText="Mark bed clear"
        cancelButtonText="Cancel"
        isConfirming={markBedClear.isPending}
        onConfirm={handleConfirm}
        onCancel={() => setIsConfirmOpen(false)}
      />
    </>
  );
}
