import { useEffect, useEffectEvent, useRef, useState } from 'react';
import { StartCheckStatus } from '@/features/queue/components/StartCheckStatus';
import { canConfirmStarted, confirmStartedFailureText, useConfirmDispatchStarted } from '@/features/queue/hooks/useConfirmDispatchStarted';
import { useDispatchReconciliation } from '@/features/queue/hooks/useDispatchReconciliation';
import { apiClient, type QueueJobRevisions } from '@/services/api';
import { manualStartDeadline, startPrinterName } from '@/services/api/manualStart';
import type { QueuedPrintJobWithFileMetaDto } from '@/types/api';

const PENDING_POLL_MS = 3_000;

export interface StartCheckTarget {
  jobId: string;
  printerId?: string;
  printerName?: string;
  attemptId?: string | null;
  previousAttemptId?: string | null;
  reviewedVersion?: string | null;
}

export type RenderStartCheck = (entry: QueuedPrintJobWithFileMetaDto) => React.ReactNode;

interface ManualStartCheckProps extends StartCheckTarget {
  indeterminate?: boolean;
  onResolve: (printerId: string, attemptId: string) => void;
  onStarting?: (job: QueueJobRevisions) => void;
  centered?: boolean;
  onSettled: (job: QueueJobRevisions) => void | Promise<boolean>;
}

/** This component only observes. A late or superseded read cannot launch any command. */
export function ManualStartCheck({
  jobId, printerId, printerName, attemptId, previousAttemptId, reviewedVersion,
  indeterminate, onResolve, onStarting, onSettled, centered,
}: ManualStartCheckProps) {
  const name = startPrinterName(printerName);
  const settle = useEffectEvent(onSettled);
  const starting = useEffectEvent((saved: QueueJobRevisions) => onStarting?.(saved));
  const expected = useRef(attemptId);
  const [check, setCheck] = useState(0);
  const [failed, setFailed] = useState(false);
  const [pendingText, setPendingText] = useState<string>();
  const [uncertain, setUncertain] = useState<{ printer: string; attempt: string }>();
  const claim = indeterminate && printerId && attemptId ? { printer: printerId, attempt: attemptId } : uncertain;
  const { data: reconciliation } = useDispatchReconciliation(claim?.printer, !!claim);
  const confirmation = useConfirmDispatchStarted(claim?.printer, claim?.attempt);
  const offered = canConfirmStarted(reconciliation?.reconciliation, claim?.printer, claim?.attempt);

  useEffect(() => {
    if (indeterminate) return;
    let current = true;
    let timer: ReturnType<typeof setTimeout> | undefined;
    // Background polls keep the last confirmed text; only a new check says Checking.
    const read = async () => {
      try {
        const saved = await manualStartDeadline()(() => apiClient.getQueueJob(jobId));
        if (!current) return;
        const attempt = saved.dispatchResult;
        if (saved.id !== jobId || !saved.status || !saved.rowVersion ||
            (printerId && saved.assignedPrinterId !== printerId) ||
            (expected.current && attempt?.attemptId !== expected.current)) {
          setFailed(true);
          return;
        }
        if (saved.hasPendingBedClear) {
          setPendingText('Waiting in queue');
          timer = setTimeout(read, PENDING_POLL_MS);
          return;
        }
        if (saved.status === 'Starting') {
          if (!attempt?.attemptId || attempt.attemptId === previousAttemptId || !saved.assignedPrinterId) {
            setFailed(true);
            return;
          }
          expected.current = attempt.attemptId;
          starting(saved);
          if (attempt.outcome === 'Unknown' && attempt.requiresReconciliation) {
            const unresolved = { printer: saved.assignedPrinterId, attempt: attempt.attemptId };
            setUncertain(prior => prior?.printer === unresolved.printer && prior.attempt === unresolved.attempt ? prior : unresolved);
            // Keep reading the saved job: automatic reconciliation or another operator may still resolve it.
            timer = setTimeout(read, PENDING_POLL_MS);
            return;
          }
          setUncertain(undefined);
          setPendingText('Starting');
          timer = setTimeout(read, PENDING_POLL_MS);
          return;
        }
        setUncertain(undefined);
        if (saved.rowVersion === reviewedVersion &&
            (!['Queued', 'Assigned'].includes(saved.status) || saved.hasPendingBedClear !== false ||
             (attempt && (attempt.attemptId !== previousAttemptId || attempt.requiresReconciliation || attempt.outcome === 'InProgress')))) {
          setFailed(true);
          return;
        }
        const matched = await manualStartDeadline()(async () => settle(saved));
        if (current && matched === false) setFailed(true);
      } catch {
        if (current) setFailed(true);
      }
    };
    queueMicrotask(() => { if (current) void read(); });
    return () => {
      current = false;
      clearTimeout(timer);
    };
  }, [jobId, printerId, attemptId, previousAttemptId, reviewedVersion, indeterminate, check]);

  return <StartCheckStatus printerName={name} failed={failed} pendingText={pendingText} centered={centered}
    onResolve={claim ? () => onResolve(claim.printer, claim.attempt) : undefined}
    // A confirmation in flight keeps its control even if the offer lapses, so Resolve stays disabled until it settles.
    confirmStarted={claim && (offered || confirmation.pending || confirmation.failure) ? {
      offered: offered || confirmation.pending,
      pending: confirmation.pending,
      failureText: confirmation.failure && confirmStartedFailureText(confirmation.failure, name),
      onConfirm: () => void confirmation.confirm().then(confirmed => {
        if (!confirmed) return;
        // The start is no longer uncertain; read the job again so the check settles as started.
        setUncertain(undefined);
        setCheck(value => value + 1);
      }),
      onCheckAgain: confirmation.checkAgain,
    } : undefined}
    onCheck={() => { setFailed(false); setPendingText(undefined); setCheck(value => value + 1); }} />;
}
