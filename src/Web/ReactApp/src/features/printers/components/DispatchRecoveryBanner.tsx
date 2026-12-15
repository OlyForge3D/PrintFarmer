import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Button } from '@/common/components/ui';
import { queryKeys } from '@/common/hooks/useApi';
import { DispatchRecoveryDialog } from '@/features/queue/components/DispatchRecoveryDialog';
import { useStuckDispatchClaim } from '@/features/queue/hooks/useDispatchReconciliation';
import type { AutoDispatchEffectiveState } from '@/types/api';

interface DispatchRecoveryBannerProps {
  printerId: string;
  printerName?: string | null;
  autoDispatchState: AutoDispatchEffectiveState | string | undefined;
  /** `slot` is the compact card's action-slot presentation; the dialog is identical. */
  variant?: 'banner' | 'slot';
  /** Slot only: keep the held control in place, disabled with this reason, after the claim clears. */
  frozenReason?: string;
}

/** Printer-card entry to the recovery dialog when a start was never confirmed. */
export function DispatchRecoveryBanner({
  autoDispatchState,
  ...props
}: DispatchRecoveryBannerProps) {
  const claim = useStuckDispatchClaim(props.printerId, autoDispatchState);
  return <DispatchRecoveryControl {...props} claim={claim} />;
}

export function DispatchRecoveryControl({
  printerId,
  printerName,
  claim,
  variant = 'banner',
  frozenReason,
  showAction = true,
}: Omit<DispatchRecoveryBannerProps, 'autoDispatchState'> & {
  claim: ReturnType<typeof useStuckDispatchClaim>;
  showAction?: boolean;
}) {
  const queryClient = useQueryClient();
  const [openedClaim, setOpenedClaim] = useState<typeof claim>();
  const showFrozenSlot = variant === 'slot' && !claim && !!frozenReason;

  if (!claim && !openedClaim && !showFrozenSlot) return null;

  const name = claim?.printerName || printerName || 'this printer';

  return (
    <>
      {variant === 'slot' && showAction && (claim || showFrozenSlot) && (
        <div className="flex min-w-0 items-center gap-2">
          <span className="min-w-0 truncate text-xs font-medium text-pf-warning-text">
            <span aria-hidden="true">⚠ </span>Start unconfirmed
          </span>
          <Button
            variant="secondary"
            size="sm"
            className="min-h-11 shrink-0"
            onClick={() => {
              if (claim) setOpenedClaim(claim);
            }}
            aria-label={`Resolve ${name}`}
            disabled={!claim}
            explainedDisabled
            aria-describedby={claim ? undefined : `${printerId}-dispatch-frozen`}
            title={claim ? undefined : frozenReason}
          >
            Resolve
          </Button>
          {!claim && <span id={`${printerId}-dispatch-frozen`} className="sr-only">{frozenReason}</span>}
        </div>
      )}
      {variant === 'banner' && claim && (
        <div
          className="rounded-lg border border-pf-warning/30 bg-pf-warning/10 p-2.5"
          role="alert"
        >
          <p className="mb-2 text-xs font-medium text-pf-warning">
            PrintFarmer can&apos;t confirm whether {name} started this print.
          </p>
          <Button
            variant="secondary"
            size="sm"
            onClick={() => setOpenedClaim(claim)}
            aria-label={`Resolve ${name}`}
          >
            Resolve
          </Button>
        </div>
      )}
      <DispatchRecoveryDialog
        isOpen={!!openedClaim}
        printerId={printerId}
        printerName={name}
        jobId={openedClaim?.jobId}
        dispatchAttemptId={openedClaim?.dispatchAttemptId}
        onClose={() => setOpenedClaim(undefined)}
        onReleased={() => {
          void queryClient.invalidateQueries({ queryKey: ['auto-dispatch'] });
          void queryClient.invalidateQueries({ queryKey: queryKeys.printers });
        }}
      />
    </>
  );
}
