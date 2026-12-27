import { useContext, useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { Modal } from '@/common/components/modals/Modal';
import { AuthContext } from '@/common/contexts/auth-context';
import { Alert, Button, Checkbox } from '@/common/components/ui';
import { StartCheckStatus } from '@/features/queue/components/StartCheckStatus';
import { useActionFocus } from '@/features/queue/hooks/useActionFocus';
import { canConfirmStarted, confirmStartedFailureText, useConfirmDispatchStarted } from '@/features/queue/hooks/useConfirmDispatchStarted';
import { manualStartDeadline, needsStartCheck, startPrinterName } from '@/services/api/manualStart';
import { mutationErrorMessage, mutationErrorStatus } from '@/common/utils/mutationError';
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

function cancelFailureMessage(error: unknown): string {
  const status = mutationErrorStatus(error);
  return status === 412 || status === 428
    ? 'The job changed after you reviewed it. Review it again before cancelling.'
    : mutationErrorMessage(error, 'Failed to cancel the job');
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
  // Without an auth provider we can't prove queue:cancel, so offer no cancel.
  const canCancelJob = useContext(AuthContext)?.hasPermission('queue', 'cancel') === true;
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
  const [pendingAction, setPendingAction] = useState<'finish' | 'release' | 'cancel' | null>(null);
  const [checkCancellation, setCheckCancellation] = useState(false);
  const actionLock = useRef(false);
  const submitting = pendingAction !== null;
  const [error, setError] = useState<string | null>(null);
  const [idempotencyKey, setIdempotencyKey] = useState('');
  const [confirmCancel, setConfirmCancel] = useState<string | null>(null);
  const [cancelError, setCancelError] = useState<string | null>(null);
  // This dialog's own release succeeded, so later reads can't make it uncertain again.
  const [releaseConfirmed, setReleaseConfirmed] = useState(false);
  const confirmation = useConfirmDispatchStarted(printerId, dispatchAttemptId);
  const resetConfirmation = confirmation.reset;
  const { holder: confirmHolder, action: confirmAction } = useActionFocus<HTMLDivElement>();
  const confirmQuestionId = useId();
  const keepJobRef = useRef<HTMLButtonElement>(null);
  const cancelJobRef = useRef<HTMLButtonElement>(null);
  const focusAfterConfirm = useRef<'keep' | 'cancel' | null>(null);

  useEffect(() => {
    if (isOpen) {
      setPhysicalVersion('');
      setIsolationVersion('');
      setError(null);
      setCheckCancellation(false);
      setConfirmCancel(null);
      setCancelError(null);
      setReleaseConfirmed(false);
      resetConfirmation();
      setIdempotencyKey(generateUUID());
      setOpenNonce(generateUUID());
    } else {
      setOpenNonce(null);
    }
  }, [isOpen, printerId, jobId, dispatchAttemptId, resetConfirmation]);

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
  const ready = canRecover && checked && (!needsIsolation || isolated) && !submitting && !loadError && !confirmation.pending;
  const canMarkFinished = !!claimJobId && reconciliation?.canMarkFinished === true;
  const offerConfirm = hasClaim && canConfirmStarted(reconciliation, printerId, dispatchAttemptId);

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
  // Only the exact job this attempt released; anything else is a different job.
  const exact = !cancellation.error && saved?.id === jobId && saved?.assignedPrinterId === printerId &&
    !!saved.rowVersion && saved.dispatchResult?.attemptId === dispatchAttemptId &&
    saved.dispatchResult?.outcome === 'OperatorRecovered';
  const cancelled = exact && saved.status === 'Cancelled';
  const heldQueued = verifyCancellation && exact && saved.status === 'Queued' &&
    saved.blockedReasonCode === 'OperatorRecoveryRequired';
  // A confirmation covers one read; Check again or a changed revision voids it.
  const reviewedJob = heldQueued ? `${openNonce}:${saved.rowVersion}` : null;
  const confirming = !!reviewedJob && confirmCancel === reviewedJob;

  useEffect(() => {
    // The held read proves this attempt's release, even when the release reply was lost.
    if (heldQueued) setReleaseConfirmed(true);
  }, [heldQueued]);

  useLayoutEffect(() => {
    const target = focusAfterConfirm.current;
    focusAfterConfirm.current = null;
    if (target === 'keep') keepJobRef.current?.focus();
    else if (target === 'cancel') cancelJobRef.current?.focus();
  }, [confirming]);

  const reread = () => {
    setLastPrinter({ id: printerId, name });
    setPhysicalVersion('');
    setIsolationVersion('');
    setConfirmCancel(null);
    setOpenNonce(generateUUID());
    void queryClient.invalidateQueries({ queryKey: ['queue-jobs'] });
    void queryClient.invalidateQueries({ queryKey: ['auto-dispatch'] });
  };

  const checkAgain = () => {
    setCancelError(null);
    reread();
  };

  const cancelQueuedJob = async () => {
    const rowVersion = saved?.rowVersion;
    if (actionLock.current || !confirming || !jobId || !rowVersion) return;
    actionLock.current = true;
    setPendingAction('cancel');
    setCancelError(null);
    try {
      await manualStartDeadline()(() => apiClient.cancelPrintQueueJob(jobId, rowVersion));
    } catch (err) {
      // An unconfirmed cancel is settled by the re-read below, never by retrying.
      if (!needsStartCheck(err)) setCancelError(cancelFailureMessage(err));
    } finally {
      actionLock.current = false;
      setPendingAction(null);
      void queryClient.invalidateQueries({ queryKey: dispatchReconciliationQueryKey(printerId) });
      reread();
    }
  };

  const confirmStarted = async () => {
    if (actionLock.current || !offerConfirm) return;
    actionLock.current = true;
    try {
      if (await confirmation.confirm()) {
        onReleased?.();
        onClose();
      }
    } finally {
      actionLock.current = false;
    }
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
        setReleaseConfirmed(released);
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
      // Released, but the follow-up read or cancel failed: show what the queue holds now.
      setCheckCancellation(!finished && !!claimJobId);
      setReleaseConfirmed(true);
      setCancelError(cancelFailureMessage(err));
      reread();
      return;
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
  const title = resolved || heldQueued || releaseConfirmed ? `Released ${name}` : blockedJobName ? `Resolve the previous print on ${name}` :
    `PrintFarmer can't confirm whether ${name} started this print.`;
  const pendingText = pendingAction === 'finish' ? 'Recording one finished copy…' :
    pendingAction === 'release' ? 'Releasing the printer…' :
    pendingAction === 'cancel' ? 'Cancelling the job…' : '';

  const footer = (
    <div className="flex flex-wrap justify-end gap-2 [&_button]:min-h-11">
      <span className="sr-only" role="status">{pendingText}</span>
      <Button variant="secondary" onClick={onClose} disabled={submitting || confirmation.pending}>
        {resolved ? 'Done' : heldQueued || releaseConfirmed ? 'Close' : 'Keep waiting'}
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
  if (verifyCancellation && cancelled) {
    body = <p role="status" className="text-sm text-pf-text-primary">Released {name} and cancelled the job.</p>;
  } else if (heldQueued) {
    body = (
      <div className="space-y-3 [&_button]:min-h-11">
        <p role="status" className="text-sm text-pf-text-primary">{name} released. Job still queued and on hold.</p>
        {cancelError && <Alert variant="error">{cancelError}</Alert>}
        {confirming ? (
          <div role="group" aria-labelledby={confirmQuestionId} className="space-y-2">
            <p id={confirmQuestionId} className="text-sm text-pf-text-primary">
              Cancel this job? It leaves the queue. Nothing is sent to {name}.
            </p>
            <div className="flex flex-wrap gap-2">
              <Button ref={keepJobRef} variant="secondary" disabled={submitting}
                onClick={() => {
                  focusAfterConfirm.current = 'cancel';
                  setConfirmCancel(null);
                }}>
                Keep job
              </Button>
              <Button variant="danger" disabled={submitting}
                onClick={event => {
                  // The rest of the double-click that opened this must not confirm it.
                  if (event.detail > 1) return;
                  void cancelQueuedJob();
                }}>
                {pendingAction === 'cancel' ? pendingText : 'Cancel queued job'}
              </Button>
            </div>
          </div>
        ) : (
          <div className="flex flex-wrap gap-2">
            <Button variant="secondary" disabled={submitting} onClick={checkAgain} aria-label={`Check again for ${name}`}>
              Check again
            </Button>
            {canCancelJob && (
              <Button ref={cancelJobRef} variant="danger" disabled={submitting}
                onClick={() => {
                  focusAfterConfirm.current = 'keep';
                  setConfirmCancel(reviewedJob);
                }}>
                Cancel queued job
              </Button>
            )}
          </div>
        )}
      </div>
    );
  } else if (releaseConfirmed) {
    // Keep the refusal on screen across re-reads; only the job's state is uncertain.
    body = (
      <div className="space-y-3">
        <p role="status" className="text-sm text-pf-text-primary">
          {name} released.{cancelError && ' The job wasn’t cancelled. Review it in the queue.'}
        </p>
        {cancelError && <Alert variant="error">{cancelError}</Alert>}
        <StartCheckStatus printerName={name} onCheck={reread} autoFocus
          failed={!(verifyCancellation ? cancellation.isPending : isPending)}
          checkingText="Checking the job…" failedText="Can’t confirm the job." />
      </div>
    );
  } else if (isPending || loadError || !reconciliation || reconciliation.printerId !== printerId ||
      typeof reconciliation.hasIndeterminateClaim !== 'boolean' || (hasClaim && canRecover && !version)) {
    body = <StartCheckStatus printerName={name} failed={!isPending || !!loadError} onCheck={checkAgain} autoFocus />;
  } else if (verifyCancellation) {
    body = <StartCheckStatus printerName={name} failed={!cancellation.isPending} onCheck={checkAgain} autoFocus />;
  } else if (!hasClaim) {
    body = <p className="text-sm text-pf-text-secondary">{name} is no longer waiting on this print.</p>;
  } else if (!canRecover) {
    body = <p className="text-sm text-pf-text-primary">Ask an admin to release {name}.</p>;
  } else {
    body = (
      <div className="space-y-3 [&_label]:min-h-11 [&_label]:w-full">
        {(offerConfirm || confirmation.failure) && (
          <div ref={confirmHolder} tabIndex={-1} className="space-y-2 focus-ring">
            {confirmation.failure ? (
              // Mounted fresh so the refusal is announced.
              <div key="failure" role="alert" className="space-y-2">
                <p className="text-sm text-pf-text-primary">{confirmStartedFailureText(confirmation.failure, name)}</p>
                <Button ref={confirmAction} variant="secondary" className="min-h-11" disabled={submitting}
                  onClick={confirmation.checkAgain} aria-label={`Check again for ${name}`}>
                  Check again
                </Button>
              </div>
            ) : (
              <p key="offer" className="text-sm text-pf-text-primary">{name} is printing this file.</p>
            )}
            {offerConfirm && !confirmation.failure && (
              <Button
                ref={confirmAction}
                variant="primary"
                className="min-h-11"
                disabled={confirmation.pending || submitting}
                onClick={() => void confirmStarted()}
                aria-label={confirmation.pending ? undefined : `It’s this print: confirm ${name} is printing this queued job`}
              >
                {confirmation.pending ? 'Confirming…' : 'It’s this print'}
              </Button>
            )}
          </div>
        )}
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
    <Modal isOpen={isOpen} onClose={onClose} title={title} size="md" footer={footer} isDisabled={submitting || confirmation.pending}>
      <div data-start-check-focus tabIndex={-1} className="focus-ring">{body}</div>
    </Modal>
  );
}

export default DispatchRecoveryDialog;
