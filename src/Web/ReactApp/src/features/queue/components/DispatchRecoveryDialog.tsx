import { useEffect, useState, type ReactNode } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { Modal } from '@/common/components/modals/Modal';
import { Alert, Button, Checkbox, Spinner } from '@/common/components/ui';
import { mutationErrorMessage } from '@/common/utils/mutationError';
import { apiClient } from '@/services/api';
import { generateUUID } from '@/utils/uuid';
import {
  dispatchReconciliationQueryKey,
  useDispatchReconciliation,
} from '@/features/queue/hooks/useDispatchReconciliation';

const FALLBACK_PRINTER_NAME = 'this printer';
const CHECKBOX_ID = 'dispatch-recovery-physical-check';

export interface DispatchRecoveryDialogProps {
  isOpen: boolean;
  printerId: string;
  /** Name known to the caller; the reconciliation resource's name wins when present. */
  printerName?: string | null;
  /** Job the operator tried to cancel; the claim's own job wins when present. */
  jobId?: string | null;
  onClose: () => void;
  /** Called after the printer was released (whether or not the follow-up cancel succeeded). */
  onReleased?: () => void;
}

function recoveryErrorCode(error: unknown): string | undefined {
  const data = (error as { data?: { error?: unknown } } | null)?.data;
  return typeof data?.error === 'string' ? data.error : undefined;
}

function recoveryFailureMessage(error: unknown, printerName: string): string {
  switch (recoveryErrorCode(error)) {
    case 'rejected_stale':
      return `${printerName}'s status changed. Check ${printerName} again before releasing it.`;
    case 'rejected_sender_live':
    case 'rejected_sender_isolation_required':
      return `PrintFarmer is still sending this print to ${printerName}. Wait a few minutes and try again.`;
    case 'rejected_not_indeterminate':
      return `${printerName} is no longer waiting on this print.`;
    default:
      return mutationErrorMessage(error, `Failed to release ${printerName}`);
  }
}

export function DispatchRecoveryDialog({
  isOpen,
  printerId,
  printerName,
  jobId,
  onClose,
  onReleased,
}: DispatchRecoveryDialogProps) {
  const queryClient = useQueryClient();
  // Each opening reads its own snapshot: a cached card probe may predate the 409 that opened us.
  const [openNonce, setOpenNonce] = useState<string | null>(null);
  const {
    data,
    isPending,
    error: loadError,
    refetch,
  } = useDispatchReconciliation(printerId, isOpen, openNonce);
  const [checked, setChecked] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [idempotencyKey, setIdempotencyKey] = useState('');

  useEffect(() => {
    if (isOpen) {
      setChecked(false);
      setError(null);
      setIdempotencyKey(generateUUID());
      setOpenNonce(generateUUID());
    } else {
      setOpenNonce(null);
    }
  }, [isOpen, printerId]);

  const reconciliation = data?.reconciliation;
  const name = reconciliation?.printerName || printerName || FALLBACK_PRINTER_NAME;
  const claimJobId = reconciliation?.jobId ?? jobId ?? null;
  const canRecover = reconciliation?.recoveryPermission === true;
  const hasClaim = reconciliation?.hasIndeterminateClaim === true;

  const handleRelease = async () => {
    if (!reconciliation?.dispatchAttemptId || reconciliation.claimRevision == null || !data) return;
    setSubmitting(true);
    setError(null);
    try {
      await apiClient.recoverDispatchClaim(printerId, data.etag, idempotencyKey, {
        dispatchAttemptId: reconciliation.dispatchAttemptId,
        claimRevision: reconciliation.claimRevision,
        physicalCheckConfirmed: true,
        senderIsolationConfirmed: false,
        clientReportedAtUtc: new Date().toISOString(),
      });
    } catch (err) {
      setError(recoveryFailureMessage(err, name));
      setIdempotencyKey(generateUUID());
      setSubmitting(false);
      await queryClient.invalidateQueries({ queryKey: dispatchReconciliationQueryKey(printerId) });
      return;
    }

    try {
      if (claimJobId) {
        const job = await apiClient.getQueueJob(claimJobId);
        if (!job.rowVersion) throw new Error('Refresh the queue and cancel the job again.');
        await apiClient.cancelPrintQueueJob(claimJobId, job.rowVersion);
      }
      toast.success(`Released ${name} and cancelled the job`);
    } catch (err) {
      toast.error(`Released ${name}, but failed to cancel the job: ${mutationErrorMessage(err, 'Unknown error')}`);
    } finally {
      setSubmitting(false);
      await queryClient.invalidateQueries({ queryKey: dispatchReconciliationQueryKey(printerId) });
      onReleased?.();
      onClose();
    }
  };

  const title = `PrintFarmer can't confirm whether ${name} started this print.`;

  const footer = (
    <div className="flex flex-wrap justify-end gap-2">
      <Button variant="secondary" onClick={onClose} disabled={submitting}>
        Keep waiting
      </Button>
      {hasClaim && canRecover && (
        <Button
          variant="danger"
          onClick={handleRelease}
          loading={submitting}
          disabled={!checked || submitting}
        >
          Release printer and cancel job
        </Button>
      )}
    </div>
  );

  let body: ReactNode;
  if (isPending && !loadError) {
    body = <Spinner size="md" role="img" aria-label={`Loading ${name}'s status`} />;
  } else if (loadError || !reconciliation) {
    body = (
      <Alert variant="error">
        {mutationErrorMessage(loadError, `Failed to load ${name}'s status`)}{' '}
        <Button variant="link" size="sm" onClick={() => void refetch()}>
          Retry
        </Button>
      </Alert>
    );
  } else if (!hasClaim) {
    body = <p className="text-sm text-pf-text-secondary">{name} is no longer waiting on this print.</p>;
  } else if (!canRecover) {
    body = <p className="text-sm text-pf-text-primary">Ask an admin to release {name}.</p>;
  } else {
    body = (
      <div className="space-y-4">
        <p className="text-sm text-pf-text-primary">
          Check {name}. If it isn&apos;t printing, you can release it and cancel the job.
        </p>
        <Checkbox
          id={CHECKBOX_ID}
          label={`I checked ${name} and it is not printing this job`}
          checked={checked}
          disabled={submitting}
          onChange={(event) => setChecked(event.target.checked)}
        />
        {error && <Alert variant="error">{error}</Alert>}
      </div>
    );
  }

  return (
    <Modal isOpen={isOpen} onClose={onClose} title={title} size="md" footer={footer} isDisabled={submitting}>
      {body}
    </Modal>
  );
}

export default DispatchRecoveryDialog;
