import { useCallback, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/useApi';
import { apiClient } from '@/services/api';
import { manualStartDeadline } from '@/services/api/manualStart';
import { generateUUID } from '@/utils/uuid';
import type { DispatchReconciliation } from '@/types/api';
import { dispatchReconciliationQueryKey } from './useDispatchReconciliation';

export type ConfirmStartedFailure = 'not_printing' | 'failed';

/** True when the server offers the "this is the queued print" confirmation for this exact claim. */
export function canConfirmStarted(
  reconciliation: DispatchReconciliation | undefined,
  printerId: string | undefined,
  dispatchAttemptId: string | null | undefined,
): boolean {
  return !!reconciliation && !!dispatchAttemptId && reconciliation.printerId === printerId &&
    reconciliation.hasIndeterminateClaim && reconciliation.dispatchAttemptId === dispatchAttemptId &&
    reconciliation.recoveryPermission && !!reconciliation.printingMatchFileName;
}

export function confirmStartedFailureText(failure: ConfirmStartedFailure, printerName: string): string {
  return failure === 'not_printing'
    ? `${printerName} isn't printing this file now.`
    : `Couldn't confirm ${printerName}.`;
}

function errorCode(error: unknown): string | undefined {
  const data = (error as { data?: { error?: unknown } } | null)?.data;
  return typeof data?.error === 'string' ? data.error : undefined;
}

/**
 * Confirms that the printer is running the unconfirmed start's print. Each click reads a fresh
 * reconciliation snapshot for its ETag and revision; the server re-checks the printer itself.
 */
export function useConfirmDispatchStarted(printerId: string | undefined, dispatchAttemptId: string | null | undefined) {
  const queryClient = useQueryClient();
  const lock = useRef(false);
  const [pending, setPending] = useState(false);
  // A failure belongs to the claim it was shown for; a newer claim never inherits it.
  const claimKey = `${printerId ?? ''}:${dispatchAttemptId ?? ''}`;
  const [shown, setShown] = useState<{ claim: string; failure: ConfirmStartedFailure }>();
  const failure = shown?.claim === claimKey ? shown.failure : undefined;
  const setFailure = useCallback((value: ConfirmStartedFailure | undefined) => {
    setShown(value ? { claim: claimKey, failure: value } : undefined);
  }, [claimKey]);

  const refresh = useCallback(async () => {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: dispatchReconciliationQueryKey(printerId ?? '') }),
      queryClient.invalidateQueries({ queryKey: ['auto-dispatch'] }),
      queryClient.invalidateQueries({ queryKey: queryKeys.printers }),
      queryClient.invalidateQueries({ queryKey: ['queue-jobs'] }),
      queryClient.invalidateQueries({ queryKey: ['job-queue'] }),
    ]);
  }, [queryClient, printerId]);

  const confirm = useCallback(async (): Promise<boolean> => {
    if (lock.current || !printerId || !dispatchAttemptId) return false;
    lock.current = true;
    setPending(true);
    setFailure(undefined);
    try {
      // The read and the confirmation each get a full budget; the server's own printer read is
      // bounded well under it, so the UI never reports failure for a decision still being made.
      const { reconciliation, etag } = await manualStartDeadline()(() => apiClient.getDispatchReconciliation(printerId));
      if (!canConfirmStarted(reconciliation, printerId, dispatchAttemptId) || reconciliation.claimRevision == null) {
        setFailure('not_printing');
        return false;
      }

      await manualStartDeadline()(() => apiClient.confirmDispatchStarted(printerId, etag, generateUUID(), {
        dispatchAttemptId,
        claimRevision: reconciliation.claimRevision!,
      }));
      return true;
    } catch (error) {
      setFailure(errorCode(error) === 'rejected_not_printing_match' ? 'not_printing' : 'failed');
      return false;
    } finally {
      lock.current = false;
      setPending(false);
      void refresh();
    }
  }, [printerId, dispatchAttemptId, refresh, setFailure]);

  /** Clears a shown failure and re-reads, so a still-valid match is offered again. */
  const checkAgain = useCallback(() => {
    setFailure(undefined);
    void refresh();
  }, [refresh, setFailure]);

  const reset = useCallback(() => setShown(undefined), []);

  return { confirm, pending, failure, checkAgain, reset };
}
