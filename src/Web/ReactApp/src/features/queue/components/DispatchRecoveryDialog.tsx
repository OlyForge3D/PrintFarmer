import { useEffect, useRef, useState, type ReactNode } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { Modal } from '@/common/components/modals/Modal';
import { Alert, Button, Checkbox } from '@/common/components/ui';
import { StartCheckStatus } from '@/features/queue/components/StartCheckStatus';
import { manualStartDeadline, needsStartCheck, startPrinterName } from '@/services/api/manualStart';
import { mutationErrorMessage } from '@/common/utils/mutationError';
import { apiClient } from '@/services/api';
import { generateUUID } from '@/utils/uuid';
import {
  dispatchReconciliationQueryKey,
  useDispatchReconciliation,
} from '@/features/queue/hooks/useDispatchReconciliation';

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
  const [lastPrinter, setLastPrinter] = useState<{ id: string; name: string }>();
  const {
    data,
    isPending,
    error: loadError,
  } = useDispatchReconciliation(printerId, isOpen, openNonce);
  const [physicalVersion, setPhysicalVersion] = useState('');
  const [isolationVersion, setIsolationVersion] = useState('');
  const [pendingAction, setPendingAction] = useState<'finish' | 'release' | null>(null);
  const [checkCancellation, setCheckCancellation] = useState(false);
  const actionLock = useRef(false);
  const submitting = pendingAction !== null;
  const [error, setError] = useState<string | null>(null);
  const [idempotencyKey, setIdempotencyKey] = useState('');

  useEffect(() => {
    if (isOpen) {
      setPhysicalVersion('');
      setIsolationVersion('');
      setError(null);
      setCheckCancellation(false);
      setIdempotencyKey(generateUUID());
      setOpenNonce(generateUUID());
    } else {
      setOpenNonce(null);
    }
  }, [isOpen, printerId, jobId, dispatchAttemptId]);

  const reconciliation = data?.reconciliation;
  const fallback = lastPrinter?.id === printerId ? lastPrinter.name : printerName;
  const name = startPrinterName(reconciliation?.printerId === printerId ? reconciliation.printerName || fallback : fallback);
  const claimJobId = reconciliation?.jobId;
  const canRecover = reconciliation?.recoveryPermission === true;
  const hasClaim = reconciliation?.hasIndeterminateClaim === true &&
    reconciliation.printerId === printerId && reconciliation.dispatchAttemptId === dispatchAttemptId &&
    (claimJobId ?? null) === (jobId ?? null) && !!dispatchAttemptId;
  const version = hasClaim && data?.etag?.trim() && reconciliation.claimRevision != null
    ? `${dispatchAttemptId}:${reconciliation.claimRevision}:${data.etag}` : '';
  const needsIsolation = reconciliation?.senderSettled !== true;
  const checked = !!version && physicalVersion === version;
  const isolated = !!version && isolationVersion === version;
  const ready = canRecover && checked && (!needsIsolation || isolated) && !submitting && !loadError;
  const canMarkFinished = !!claimJobId && reconciliation?.canMarkFinished === true;

  // Losing a claim proves neither that we released it nor that queue-only
  // cancellation succeeded. Never continue the write sequence from a read.
  const verifyCancellation = checkCancellation && !hasClaim && !isPending && !loadError &&
    reconciliation?.printerId === printerId && typeof reconciliation.hasIndeterminateClaim === 'boolean';
  const cancellation = useQuery({
    queryKey: ['recovered-job', printerId, jobId, dispatchAttemptId, openNonce],
    enabled: isOpen && verifyCancellation && !!jobId,
    queryFn: () => manualStartDeadline()(() => apiClient.getQueueJob(jobId!)),
    networkMode: 'always',
    retry: false,
  });
  const saved = cancellation.data;
  const cancelled = !cancellation.error && saved?.id === jobId && saved?.assignedPrinterId === printerId &&
    !!saved.rowVersion && saved.dispatchResult?.attemptId === dispatchAttemptId &&
    saved.dispatchResult?.outcome === 'OperatorRecovered' && saved.status === 'Cancelled';

  const checkAgain = () => {
    setLastPrinter({ id: printerId, name });
    setPhysicalVersion('');
    setIsolationVersion('');
    setOpenNonce(generateUUID());
    void queryClient.invalidateQueries({ queryKey: ['queue-jobs'] });
    void queryClient.invalidateQueries({ queryKey: ['auto-dispatch'] });
  };

  const handleRelease = async (finished: boolean) => {
    if (actionLock.current || !ready || !reconciliation?.dispatchAttemptId || reconciliation.claimRevision == null || !data ||
        (finished && !canMarkFinished)) return;
    actionLock.current = true;
    setPendingAction(finished ? 'finish' : 'release');
    setError(null);
    const wait = manualStartDeadline();
    const { dispatchAttemptId: attempt, claimRevision } = reconciliation;
    let released = false;
    try {
      await wait(() => apiClient.recoverDispatchClaim(printerId, data.etag, idempotencyKey, {
        dispatchAttemptId: attempt,
        claimRevision,
        physicalCheckConfirmed: true,
        senderIsolationConfirmed: needsIsolation && isolated,
        ...(finished && { completedPrintConfirmed: true }),
      }));
      released = true;
      if (finished) {
        toast.success(`One copy marked finished on ${name}. Check the bed before another start.`);
      } else if (claimJobId) {
        const job = await wait(() => apiClient.getQueueJob(claimJobId));
        const rowVersion = job.rowVersion;
        if (job.id !== claimJobId || !rowVersion || job.status !== 'Queued' ||
            job.blockedReasonCode !== 'OperatorRecoveryRequired' || job.assignedPrinterId !== printerId ||
            job.dispatchResult?.attemptId !== attempt || job.dispatchResult.outcome !== 'OperatorRecovered') {
          toast.error(`Released ${name}, but the recovered job changed. Review it in the queue.`);
        } else {
          await wait(() => apiClient.cancelPrintQueueJob(claimJobId, rowVersion));
          toast.success(`Released ${name} and cancelled the job`);
        }
      } else {
        toast.success(`Released ${name}`);
      }
    } catch (err) {
      if (needsStartCheck(err)) {
        setCheckCancellation(!finished && !!claimJobId);
        checkAgain();
        return;
      }
      if (!released) {
        setError(recoveryFailureMessage(err, name));
        setPhysicalVersion('');
        setIsolationVersion('');
        setIdempotencyKey(generateUUID());
        return;
      }
      toast.error(`Released ${name}, but failed to cancel the job: ${mutationErrorMessage(err, 'Unknown error')}`);
    } finally {
      void queryClient.invalidateQueries({ queryKey: dispatchReconciliationQueryKey(printerId) });
      actionLock.current = false;
      setPendingAction(null);
      if (released) onReleased?.();
    }
    onClose();
  };

  // A verified cancellation is settled: nothing is pending, so don't ask to keep waiting.
  const resolved = verifyCancellation && cancelled;
  const title = resolved ? `Released ${name}` : blockedJobName ? `Resolve the previous print on ${name}` :
    `PrintFarmer can't confirm whether ${name} started this print.`;
  const pendingText = pendingAction === 'finish' ? 'Recording one finished copy…' :
    pendingAction === 'release' ? 'Releasing the printer…' : '';

  const footer = (
    <div className="flex flex-wrap justify-end gap-2 [&_button]:min-h-11">
      <span className="sr-only" role="status">{pendingText}</span>
      <Button variant="secondary" onClick={onClose} disabled={submitting}>
        {resolved ? 'Done' : 'Keep waiting'}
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
  if (isPending || loadError || !reconciliation || reconciliation.printerId !== printerId ||
      typeof reconciliation.hasIndeterminateClaim !== 'boolean' || (hasClaim && canRecover && !version)) {
    body = <StartCheckStatus printerName={name} failed={!isPending || !!loadError} onCheck={checkAgain} />;
  } else if (verifyCancellation) {
    body = cancelled
      ? <p role="status" className="text-sm text-pf-text-primary">Released {name} and cancelled the job.</p>
      : <StartCheckStatus printerName={name} failed={!cancellation.isPending} onCheck={checkAgain} />;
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
