import { describe, it, expect, vi, beforeEach } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { DispatchRecoveryDialog } from '../DispatchRecoveryDialog';
import {
  dispatchReconciliationQueryKey,
  dispatchReconciliationRequired,
} from '../../hooks/useDispatchReconciliation';
import type { DispatchReconciliation } from '@/types/api';

const { apiMock, toastMock } = vi.hoisted(() => ({
  apiMock: {
    getDispatchReconciliation: vi.fn(),
    recoverDispatchClaim: vi.fn(),
    getQueueJob: vi.fn(),
    cancelPrintQueueJob: vi.fn(),
  },
  toastMock: { success: vi.fn(), error: vi.fn() },
}));

vi.mock('@/services/api', () => ({ apiClient: apiMock }));
vi.mock('sonner', () => ({ toast: toastMock }));

const PRINTER_ID = '11111111-1111-1111-1111-111111111111';
const JOB_ID = '22222222-2222-2222-2222-222222222222';
const ATTEMPT_ID = '33333333-3333-3333-3333-333333333333';
const CHECKBOX_LABEL = 'I checked Voron 2.4 and it is idle';

function reconciliation(overrides: Partial<DispatchReconciliation> = {}): DispatchReconciliation {
  return {
    printerId: PRINTER_ID,
    printerName: 'Voron 2.4',
    hasIndeterminateClaim: true,
    jobId: JOB_ID,
    jobName: 'First plate',
    canMarkFinished: true,
    dispatchAttemptId: ATTEMPT_ID,
    claimRevision: 7,
    senderSettled: true,
    recoveryPermission: true,
    ...overrides,
  };
}

function renderDialog(queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })) {
  const onClose = vi.fn();
  const onReleased = vi.fn();
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
  );
  render(
    <DispatchRecoveryDialog
      isOpen
      printerId={PRINTER_ID}
      printerName="Fallback"
      jobId={JOB_ID}
      dispatchAttemptId={ATTEMPT_ID}
      onClose={onClose}
      onReleased={onReleased}
    />,
    { wrapper }
  );
  return { onClose, onReleased };
}

describe('DispatchRecoveryDialog', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    apiMock.getDispatchReconciliation.mockResolvedValue({ reconciliation: reconciliation(), etag: '"rev-7"' });
    apiMock.recoverDispatchClaim.mockResolvedValue(undefined);
    apiMock.getQueueJob.mockResolvedValue({ id: JOB_ID, assignedPrinterId: PRINTER_ID, rowVersion: 'row-1',
      status: 'Queued', blockedReasonCode: 'OperatorRecoveryRequired',
      dispatchResult: { attemptId: ATTEMPT_ID, outcome: 'OperatorRecovered' } });
    apiMock.cancelPrintQueueJob.mockResolvedValue(undefined);
  });

  it('shows the approved copy without exposing identifiers', async () => {
    renderDialog();

    expect(
      await screen.findByText("PrintFarmer can't confirm whether Voron 2.4 started this print.")
    ).toBeInTheDocument();
    expect(screen.getByText('First plate')).toBeInTheDocument();
    expect(screen.getByLabelText(CHECKBOX_LABEL)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Keep waiting' })).toBeInTheDocument();
    for (const id of [PRINTER_ID, JOB_ID, ATTEMPT_ID]) {
      expect(document.body.textContent).not.toContain(id);
    }
  });

  it('requires sender isolation before marking the old copy finished without cancelling it', async () => {
    let finishRecovery: () => void = () => { throw new Error('Recovery did not start'); };
    apiMock.recoverDispatchClaim.mockImplementationOnce(() => new Promise<void>(resolve => { finishRecovery = resolve; }));
    apiMock.getDispatchReconciliation.mockResolvedValue({
      reconciliation: reconciliation({ senderSettled: false }), etag: '"rev-7"',
    });
    const user = userEvent.setup();
    const { onReleased } = renderDialog();
    const finish = await screen.findByRole('button', { name: 'Mark finished' });
    await user.click(screen.getByLabelText(CHECKBOX_LABEL));
    expect(finish).toBeDisabled();
    await user.click(screen.getByLabelText(/original sender can no longer deliver/));
    await user.click(finish);
    expect(screen.getByRole('status')).toHaveTextContent('Recording one finished copy');
    expect(finish).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Release printer and cancel job' })).toBeDisabled();
    finishRecovery();
    await waitFor(() => expect(onReleased).toHaveBeenCalledOnce());
    expect(apiMock.recoverDispatchClaim).toHaveBeenCalledWith(PRINTER_ID, '"rev-7"', expect.any(String),
      expect.objectContaining({ dispatchAttemptId: ATTEMPT_ID, claimRevision: 7, physicalCheckConfirmed: true,
        completedPrintConfirmed: true, senderIsolationConfirmed: true }));
    expect(apiMock.getQueueJob).not.toHaveBeenCalled();
    expect(apiMock.cancelPrintQueueJob).not.toHaveBeenCalled();
  });

  it('refuses a replacement attempt, even for the same printer and job', async () => {
    apiMock.getDispatchReconciliation.mockResolvedValue({
      reconciliation: reconciliation({ dispatchAttemptId: 'replacement' }), etag: '"new"',
    });
    renderDialog();
    expect(await screen.findByText('Voron 2.4 is no longer waiting on this print.')).toBeInTheDocument();
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Mark finished' })).not.toBeInTheDocument();
  });

  it('releases the printer then cancels the job only after the physical check is confirmed', async () => {
    const user = userEvent.setup();
    const { onClose, onReleased } = renderDialog();

    const release = await screen.findByRole('button', { name: 'Release printer and cancel job' });
    expect(release).toBeDisabled();

    await user.click(screen.getByLabelText(CHECKBOX_LABEL));
    expect(release).toBeEnabled();
    await user.click(release);

    await waitFor(() => expect(apiMock.cancelPrintQueueJob).toHaveBeenCalledWith(JOB_ID, 'row-1'));
    expect(apiMock.recoverDispatchClaim).toHaveBeenCalledWith(
      PRINTER_ID,
      '"rev-7"',
      expect.any(String),
      expect.objectContaining({ dispatchAttemptId: ATTEMPT_ID, claimRevision: 7, physicalCheckConfirmed: true })
    );
    expect(apiMock.recoverDispatchClaim.mock.invocationCallOrder[0]).toBeLessThan(
      apiMock.getQueueJob.mock.invocationCallOrder[0]
    );
    expect(apiMock.getQueueJob.mock.invocationCallOrder[0]).toBeLessThan(
      apiMock.cancelPrintQueueJob.mock.invocationCallOrder[0]
    );
    await waitFor(() => expect(onClose).toHaveBeenCalled());
    expect(onReleased).toHaveBeenCalled();
    expect(toastMock.success).toHaveBeenCalled();
  });

  it('does not cancel a replacement recovery of the same job', async () => {
    apiMock.getQueueJob.mockResolvedValue({ id: JOB_ID, assignedPrinterId: PRINTER_ID, rowVersion: 'row-2',
      status: 'Queued', blockedReasonCode: 'OperatorRecoveryRequired',
      dispatchResult: { attemptId: 'replacement', outcome: 'OperatorRecovered' } });
    const { onReleased } = renderDialog();
    fireEvent.click(await screen.findByLabelText(CHECKBOX_LABEL));
    fireEvent.click(screen.getByRole('button', { name: 'Release printer and cancel job' }));
    await waitFor(() => expect(onReleased).toHaveBeenCalledOnce());
    expect(apiMock.cancelPrintQueueJob).not.toHaveBeenCalled();
    expect(toastMock.error).toHaveBeenCalled();
  });

  it('bounds the entire Resolve action and never cancels after a late release', async () => {
    let complete!: () => void;
    apiMock.recoverDispatchClaim.mockReturnValueOnce(new Promise<void>(resolve => { complete = resolve; }));
    renderDialog();
    fireEvent.click(await screen.findByLabelText(CHECKBOX_LABEL));
    vi.useFakeTimers();
    try {
      apiMock.getDispatchReconciliation.mockReturnValue(new Promise(() => {}));
      fireEvent.click(screen.getByRole('button', { name: 'Release printer and cancel job' }));
      await act(() => vi.advanceTimersByTimeAsync(10_000));
      expect(screen.getByRole('button', { name: 'Keep waiting' })).toBeEnabled();
      expect(screen.getByText('Checking Voron 2.4…')).toBeInTheDocument();
      await act(async () => complete());
      await act(() => vi.advanceTimersByTimeAsync(10_010));
      fireEvent.click(screen.getByRole('button', { name: /Check again/ }));
      expect(apiMock.recoverDispatchClaim).toHaveBeenCalledTimes(1);
      expect(apiMock.cancelPrintQueueJob).not.toHaveBeenCalled();
      expect(toastMock.success).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it.each(['read', 'cancel'])('checks the released job after a lost %s without retrying either write', async step => {
    const lost = new DOMException('timeout', 'TimeoutError');
    if (step === 'read') apiMock.getQueueJob.mockRejectedValueOnce(lost);
    else apiMock.cancelPrintQueueJob.mockRejectedValueOnce(lost);
    renderDialog();
    fireEvent.click(await screen.findByLabelText(CHECKBOX_LABEL));
    apiMock.getDispatchReconciliation.mockResolvedValue({
      reconciliation: reconciliation({ hasIndeterminateClaim: false }), etag: '"rev-8"',
    });
    fireEvent.click(screen.getByRole('button', { name: 'Release printer and cancel job' }));
    const retry = await screen.findByLabelText('Check again for Voron 2.4');
    expect(screen.queryByText(/no longer waiting/)).toBeNull();
    expect(apiMock.getQueueJob).toHaveBeenNthCalledWith(2, JOB_ID);
    expect(toastMock.success).not.toHaveBeenCalled();
    apiMock.getQueueJob.mockResolvedValueOnce({
      id: JOB_ID, assignedPrinterId: PRINTER_ID, rowVersion: 'row-2', status: 'Cancelled',
      dispatchResult: { attemptId: ATTEMPT_ID, outcome: 'OperatorRecovered' },
    });
    fireEvent.click(retry);
    expect(await screen.findByText('Released Voron 2.4 and cancelled the job.')).toBeInTheDocument();
    expect(screen.getByRole('dialog', { name: 'Released Voron 2.4' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Done' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Keep waiting' })).toBeNull();
    expect(apiMock.recoverDispatchClaim).toHaveBeenCalledTimes(1);
    expect(apiMock.cancelPrintQueueJob).toHaveBeenCalledTimes(step === 'read' ? 0 : 1);
  });

  it('ignores a fresh cached snapshot and reads the current claim when opened', async () => {
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    queryClient.setQueryData(dispatchReconciliationQueryKey(PRINTER_ID), {
      reconciliation: reconciliation({ hasIndeterminateClaim: false }),
      etag: '"rev-6"',
    });

    renderDialog(queryClient);

    expect(
      await screen.findByRole('button', { name: 'Release printer and cancel job' })
    ).toBeInTheDocument();
    expect(apiMock.getDispatchReconciliation).toHaveBeenCalledWith(PRINTER_ID);
    expect(screen.queryByText('Voron 2.4 is no longer waiting on this print.')).not.toBeInTheDocument();
  });

  it('tells operators without recovery permission to ask an admin', async () => {
    apiMock.getDispatchReconciliation.mockResolvedValue({
      reconciliation: reconciliation({ recoveryPermission: false }),
      etag: '"rev-7"',
    });
    renderDialog();

    expect(await screen.findByText('Ask an admin to release Voron 2.4.')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Release printer and cancel job' })).not.toBeInTheDocument();
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
  });

  it('keeps the dialog open and does not cancel when the claim changed', async () => {
    const user = userEvent.setup();
    apiMock.recoverDispatchClaim.mockRejectedValue({ statusCode: 412, data: { error: 'rejected_stale' } });
    const { onClose } = renderDialog();

    await user.click(await screen.findByLabelText(CHECKBOX_LABEL));
    await user.click(screen.getByRole('button', { name: 'Release printer and cancel job' }));

    expect(
      await screen.findByText("Voron 2.4's status changed. Check Voron 2.4 again before releasing it.")
    ).toBeInTheDocument();
    expect(apiMock.cancelPrintQueueJob).not.toHaveBeenCalled();
    expect(onClose).not.toHaveBeenCalled();
  });
});

describe('dispatchReconciliationRequired', () => {
  it('recognises the typed cancel/abort conflict', () => {
    const body = { error: 'dispatch_reconciliation_required', printerId: PRINTER_ID, printerName: 'Voron 2.4' };
    expect(dispatchReconciliationRequired({ statusCode: 409, data: body })).toEqual(body);
  });

  it('ignores other conflicts and errors', () => {
    expect(
      dispatchReconciliationRequired({ statusCode: 409, data: { error: 'concurrency_conflict' } })
    ).toBeUndefined();
    expect(
      dispatchReconciliationRequired({
        statusCode: 500,
        data: { error: 'dispatch_reconciliation_required', printerId: PRINTER_ID },
      })
    ).toBeUndefined();
    expect(dispatchReconciliationRequired(new Error('boom'))).toBeUndefined();
  });
});
