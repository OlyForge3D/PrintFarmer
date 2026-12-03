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

interface MarkBedClearButtonProps {
  printerId: string;
  printerName: string;
  isOnline: boolean;
  state: string;
  variant: 'icon' | 'full';
}

const CONFIRMED_TITLE =
  'Bed confirmed clear. A new print, going offline, or a state change will require confirming again.';

export function MarkBedClearButton({
  printerId,
  printerName,
  isOnline,
  state,
  variant,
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
    isOnline &&
    isComplete &&
    !queueSummaryPending &&
    !hasActiveJob &&
    !requiresBedClearConfirmation(autoDispatchStatus, state);

  const { data: bedClear } = usePrinterBedClear(printerId, isEligible);

  if (!isEligible) {
    return null;
  }

  const isConfirmed = bedClear?.confirmed ?? false;
  const label = isConfirmed ? 'Bed marked clear' : 'Mark bed clear';

  const handleConfirm = () => {
    markBedClear.mutate(printerId, {
      onSettled: () => setIsConfirmOpen(false),
    });
  };

  return (
    <>
      {variant === 'icon' ? (
        <Button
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
        />
      ) : (
        <Button
          type="button"
          variant={isConfirmed ? 'secondary' : 'primary'}
          size="sm"
          onClick={() => setIsConfirmOpen(true)}
          disabled={isConfirmed || markBedClear.isPending}
          className="w-full justify-center"
          title={isConfirmed ? CONFIRMED_TITLE : undefined}
          iconLeft={<CheckCircle className="h-4 w-4" aria-hidden="true" />}
        >
          {label}
        </Button>
      )}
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
