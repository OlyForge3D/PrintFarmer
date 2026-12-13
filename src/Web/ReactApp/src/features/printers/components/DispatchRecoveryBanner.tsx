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
}

/** Printer-card entry to the recovery dialog when a start was never confirmed. */
export function DispatchRecoveryBanner({
  printerId,
  printerName,
  autoDispatchState,
}: DispatchRecoveryBannerProps) {
  const queryClient = useQueryClient();
  const claim = useStuckDispatchClaim(printerId, autoDispatchState);
  const [openedClaim, setOpenedClaim] = useState<typeof claim>();

  if (!claim && !openedClaim) return null;

  const name = claim?.printerName || printerName || 'this printer';

  return (
    <>
      {claim && (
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
