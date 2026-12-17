import { useState } from 'react';
import { useAuth } from '@/features/auth/hooks/useAuth';
import {
  useAutoDispatchStatus,
  useMarkPrinterBedClear,
  usePrinterBedClear,
} from '@/features/printers/hooks/useAutoDispatch';
import { useQueueSummaryFromFleet } from '@/features/printers/hooks/useQueueSummariesFleet';
import { requiresBedClearConfirmation } from '@/common/utils/printerStateDisplay';

/**
 * Shared state for the toolbar icon and the banner that reports an unconfirmed mark, so
 * the check can sit in the card's banner area while the icon stays in the toolbar.
 */
export function useMarkBedClearControl(printerId: string, printerName: string, isOnline: boolean, state: string) {
  const { hasPermission } = useAuth();
  const [isConfirmOpen, setIsConfirmOpen] = useState(false);
  // Where focus returns when the banner holding it goes away.
  const [focusHolder, setFocusHolder] = useState<HTMLElement | null>(null);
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
  const isConfirmed = bedClear?.confirmed ?? false;

  return {
    printerName,
    isEligible,
    isConfirmed,
    // The mark can only start while unconfirmed, so a confirmed read since then settles it.
    check: isEligible && !isConfirmed ? markBedClear.checks?.[printerId] : undefined,
    isPending: markBedClear.isPending,
    isConfirmOpen,
    setIsConfirmOpen,
    focusHolder,
    setFocusHolder,
    confirm: () => markBedClear.mutate({ printerId }, {
      onSettled: () => setIsConfirmOpen(false),
    }),
  };
}

export type MarkBedClearControl = ReturnType<typeof useMarkBedClearControl>;
