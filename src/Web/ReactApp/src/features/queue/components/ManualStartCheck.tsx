import { useEffect, useEffectEvent, useRef, useState } from 'react';
import { Button } from '@/common/components/ui';
import { StartCheckStatus } from '@/features/queue/components/StartCheckStatus';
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
  onSettled: (job: QueueJobRevisions) => void | Promise<void>;
}

/** This component only observes. A late or superseded read cannot launch any command. */
export function ManualStartCheck({
  jobId, printerId, printerName, attemptId, previousAttemptId, reviewedVersion,
  indeterminate, onResolve, onSettled,
}: ManualStartCheckProps) {
  const name = startPrinterName(printerName);
  const settle = useEffectEvent(onSettled);
  const expected = useRef(attemptId);
  const [check, setCheck] = useState(0);
  const [failed, setFailed] = useState(false);
  const [uncertain, setUncertain] = useState<{ printer: string; attempt: string }>();
  const claim = indeterminate && printerId && attemptId ? { printer: printerId, attempt: attemptId } : uncertain;

  useEffect(() => {
    if (indeterminate) return;
    let current = true;
    let timer: ReturnType<typeof setTimeout> | undefined;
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
          timer = setTimeout(read, PENDING_POLL_MS);
          return;
        }
        if (saved.status === 'Starting') {
          if (!attempt?.attemptId || attempt.attemptId === previousAttemptId || !saved.assignedPrinterId) {
            setFailed(true);
            return;
          }
          expected.current = attempt.attemptId;
          if (attempt.outcome === 'Unknown' && attempt.requiresReconciliation) {
            setUncertain({ printer: saved.assignedPrinterId, attempt: attempt.attemptId });
            return;
          }
          timer = setTimeout(read, PENDING_POLL_MS);
          return;
        }
        if (saved.rowVersion === reviewedVersion &&
            (!['Queued', 'Assigned'].includes(saved.status) || saved.hasPendingBedClear !== false ||
             (attempt && (attempt.attemptId !== previousAttemptId || attempt.requiresReconciliation || attempt.outcome === 'InProgress')))) {
          setFailed(true);
          return;
        }
        await manualStartDeadline()(async () => settle(saved));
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

  if (claim) {
    return (
      <div role="alert" className="flex flex-wrap items-center gap-2 text-sm text-pf-warning-text">
        <span>PrintFarmer can&apos;t confirm whether {name} started this print.</span>
        <Button variant="secondary" size="sm" className="min-h-11" aria-label={`Resolve ${name}`}
          onClick={event => { event.stopPropagation(); onResolve(claim.printer, claim.attempt); }}>Resolve</Button>
      </div>
    );
  }
  return <StartCheckStatus printerName={name} failed={failed}
    onCheck={() => { setFailed(false); setCheck(value => value + 1); }} />;
}
