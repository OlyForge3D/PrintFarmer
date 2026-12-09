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
  /** Identity observed at the entry point; never recover a replacement claim. */
  jobId?: string | null;
  dispatchAttemptId?: string | null;
  blockedJobName?: string;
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
  dispatchAttemptId,
  blockedJobName,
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
  const [physicalVersion, setPhysicalVersion] = useState('');
  const [isolationVersion, setIsolationVersion] = useState('');
  const [pendingAction, setPendingAction] = useState<'finish' | 'release' | null>(null);
  const submitting = pendingAction !== null;
  const [error, setError] = useState<string | null>(null);
  const [idempotencyKey, setIdempotencyKey] = useState('');

  useEffect(() => {
    if (isOpen) {
      setPhysicalVersion('');
      setIsolationVersion('');
      setError(null);
      setIdempotencyKey(generateUUID());
      setOpenNonce(generateUUID());
    } else {
      setOpenNonce(null);
    }
  }, [isOpen, printerId]);

  const reconciliation = data?.reconciliation;
  const name = reconciliation?.printerName || printerName || FALLBACK_PRINTER_NAME;
  const claimJobId = reconciliation?.jobId;
  const canRecover = reconciliation?.recoveryPermission === true;
  const hasClaim = reconciliation?.hasIndeterminateClaim === true &&
    reconciliation.printerId === printerId && reconciliation.dispatchAttemptId === dispatchAttemptId &&
    (claimJobId ?? null) === (jobId ?? null) && !!dispatchAttemptId;
  const version = hasClaim && data?.etag ? `${dispatchAttemptId}:${reconciliation.claimRevision}:${data.etag}` : '';
  const needsIsolation = reconciliation?.senderSettled !== true;
  const checked = !!version && physicalVersion === version;
  const isolated = !!version && isolationVersion === version;
  const ready = canRecover && checked && (!needsIsolation || isolated) && !submitting;
  const canMarkFinished = !!claimJobId && reconciliation?.canMarkFinished === true;

  const handleRelease = async (finished: boolean) => {
    if (!ready || !reconciliation?.dispatchAttemptId || reconciliation.claimRevision == null || !data ||
        (finished && !canMarkFinished)) return;
    setPendingAction(finished ? 'finish' : 'release');
    setError(null);
    try {
      await apiClient.recoverDispatchClaim(printerId, data.etag, idempotencyKey, {
        dispatchAttemptId: reconciliation.dispatchAttemptId,
        claimRevision: reconciliation.claimRevision,
        physicalCheckConfirmed: true,
        senderIsolationConfirmed: needsIsolation && isolated,
        ...(finished && { completedPrintConfirmed: true }),
      });
    } catch (err) {
      setError(recoveryFailureMessage(err, name));
      setPhysicalVersion('');
      setIsolationVersion('');
      setIdempotencyKey(generateUUID());
      await queryClient.invalidateQueries({ queryKey: dispatchReconciliationQueryKey(printerId) });
      setPendingAction(null);
      return;
    }

    try {
      if (finished) {
        toast.success(`One copy marked finished on ${name}. Check the bed before another start.`);
      } else if (claimJobId) {
        const job = await apiClient.getQueueJob(claimJobId);
        if (job.id !== claimJobId || !job.rowVersion || job.status !== 'Queued' ||
            job.blockedReasonCode !== 'OperatorRecoveryRequired') {
          throw new Error('The recovered job changed. Review it in the queue.');
        }
        await apiClient.cancelPrintQueueJob(claimJobId, job.rowVersion);
        toast.success(`Released ${name} and cancelled the job`);
      } else {
        toast.success(`Released ${name}`);
      }
    } catch (err) {
      toast.error(`Released ${name}, but failed to cancel the job: ${mutationErrorMessage(err, 'Unknown error')}`);
    } finally {
      await queryClient.invalidateQueries({ queryKey: dispatchReconciliationQueryKey(printerId) });
      setPendingAction(null);
      onReleased?.();
      onClose();
    }
  };

  const title = blockedJobName ? `Resolve the previous print on ${name}` :
    `PrintFarmer can't confirm whether ${name} started this print.`;
  const pendingText = pendingAction === 'finish' ? 'Recording one finished copy…' :
    pendingAction === 'release' ? 'Releasing the printer…' : '';

  const footer = (
    <div className="flex flex-wrap justify-end gap-2 [&_button]:min-h-11">
      <span className="sr-only" role="status">{pendingText}</span>
      <Button variant="secondary" onClick={onClose} disabled={submitting}>
        Keep waiting
      </Button>
      {hasClaim && canRecover && canMarkFinished && (
        <Button variant="primary" onClick={() => void handleRelease(true)} disabled={!ready}>
          {pendingAction === 'finish' ? pendingText : 'Mark finished'}
        </Button>
      )}
      {hasClaim && canRecover && (
        <Button
          variant="danger"
          onClick={() => void handleRelease(false)}
          disabled={!ready}
        >
          {pendingAction === 'release' ? pendingText : claimJobId ? 'Release printer and cancel job' : 'Release printer'}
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
      <div className="space-y-3 [&_label]:min-h-11 [&_label]:w-full">
        {blockedJobName && (
          <p className="break-words text-sm text-pf-text-primary">
            <strong>{blockedJobName}</strong> was not started. It will stay queued.
          </p>
        )}
        <p className="text-sm text-pf-text-primary">
          {reconciliation.jobName && <>{blockedJobName ? 'Previous job' : 'Job to check'}: <strong className="break-words">{reconciliation.jobName}</strong>. </>}
          Check {name} in person. {canMarkFinished && 'Mark finished records one copy. '}
          {claimJobId && 'Release and cancel applies only to this job. '}Neither action starts another print.
        </p>
        <Checkbox
          id={CHECKBOX_ID}
          label={`I checked ${name} and it is idle`}
          checked={checked}
          disabled={submitting}
          onChange={(event) => setPhysicalVersion(event.target.checked ? version : '')}
        />
        {needsIsolation && (
          <div className="space-y-2">
            <p className="text-sm text-pf-text-secondary">
              The original start request may still arrive. Closing this page does not stop it.
              If you cannot verify the sending process has stopped, keep waiting.
            </p>
            <Checkbox
              id="dispatch-recovery-sender-isolation"
              label="I verified the original sender can no longer deliver this start"
              checked={isolated}
              disabled={submitting}
              onChange={(event) => setIsolationVersion(event.target.checked ? version : '')}
            />
          </div>
        )}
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
