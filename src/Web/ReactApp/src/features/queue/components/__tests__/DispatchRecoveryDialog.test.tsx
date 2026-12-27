import { describe, it, expect, vi, beforeEach } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { DispatchRecoveryDialog } from '../DispatchRecoveryDialog';
import {
  dispatchReconciliationQueryKey,
  dispatchReconciliationRequired,
} from '../../hooks/useDispatchReconciliation';
import { AuthContext } from '@/common/contexts/auth-context';
import type { AuthContextType } from '@/contexts/AuthContextValue';
import type { DispatchReconciliation } from '@/types/api';

const { apiMock, toastMock } = vi.hoisted(() => ({
  apiMock: {
    getDispatchReconciliation: vi.fn(),
    recoverDispatchClaim: vi.fn(),
    confirmDispatchStarted: vi.fn(),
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

function renderDialog(
  queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } }),
  permissions?: string[],
) {
  const onClose = vi.fn();
  const onReleased = vi.fn();
  const auth = permissions && ({
    hasPermission: (resource: string, action: string) => permissions.includes(`${resource}:${action}`),
  } as AuthContextType);
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>
      {auth ? <AuthContext.Provider value={auth}>{children}</AuthContext.Provider> : children}
    </QueryClientProvider>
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

  it('offers no printing confirmation unless the printer is printing this claim\'s file', async () => {
    renderDialog();

    await screen.findByLabelText(CHECKBOX_LABEL);
    expect(screen.queryByRole('button', { name: /is printing this queued job/ })).not.toBeInTheDocument();
  });

  it('confirms in one click that the printer is running this print, then closes', async () => {
    apiMock.getDispatchReconciliation.mockResolvedValue({
      reconciliation: reconciliation({ printingMatchFileName: 'plate.gcode' }), etag: '"rev-7"',
    });
    apiMock.confirmDispatchStarted.mockResolvedValue(undefined);
    const user = userEvent.setup();
    const { onClose, onReleased } = renderDialog();

    expect(await screen.findByText('Voron 2.4 is printing this file.')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'It’s this print: confirm Voron 2.4 is printing this queued job' }));

    await waitFor(() => expect(onClose).toHaveBeenCalledOnce());
    expect(onReleased).toHaveBeenCalledOnce();
    expect(apiMock.confirmDispatchStarted).toHaveBeenCalledWith(PRINTER_ID, '"rev-7"', expect.any(String),
      { dispatchAttemptId: ATTEMPT_ID, claimRevision: 7 });
    expect(apiMock.recoverDispatchClaim).not.toHaveBeenCalled();
    expect(toastMock.success).not.toHaveBeenCalled();
  });

  it('shows a refused confirmation in place and keeps the dialog open', async () => {
    apiMock.getDispatchReconciliation.mockResolvedValue({
      reconciliation: reconciliation({ printingMatchFileName: 'plate.gcode' }), etag: '"rev-7"',
    });
    apiMock.confirmDispatchStarted.mockRejectedValue({ statusCode: 409, data: { error: 'rejected_not_printing_match' } });
    const user = userEvent.setup();
    const { onClose } = renderDialog();

    await user.click(await screen.findByRole('button', { name: 'It’s this print: confirm Voron 2.4 is printing this queued job' }));

    expect(await screen.findByRole('alert')).toHaveTextContent("Voron 2.4 isn't printing this file now.");
    expect(onClose).not.toHaveBeenCalled();
    expect(toastMock.error).not.toHaveBeenCalled();
    // Focus stays in the dialog, on the way forward.
    const checkAgain = screen.getByRole('button', { name: 'Check again for Voron 2.4' });
    expect(checkAgain).toHaveClass('min-h-11');
    expect(checkAgain).toHaveFocus();

    await user.click(checkAgain);

    const confirm = await screen.findByRole('button', { name: 'It’s this print: confirm Voron 2.4 is printing this queued job' });
    expect(screen.queryByText("Voron 2.4 isn't printing this file now.")).not.toBeInTheDocument();
    expect(confirm).toHaveFocus();

    apiMock.confirmDispatchStarted.mockResolvedValue(undefined);
    await user.click(confirm);
    await waitFor(() => expect(onClose).toHaveBeenCalledOnce());
    expect(apiMock.confirmDispatchStarted).toHaveBeenCalledTimes(2);
  });

  it('keeps the dialog from being dismissed while a confirmation is in flight', async () => {
    apiMock.getDispatchReconciliation.mockResolvedValue({
      reconciliation: reconciliation({ printingMatchFileName: 'plate.gcode' }), etag: '"rev-7"',
    });
    let settle!: () => void;
    apiMock.confirmDispatchStarted.mockReturnValue(new Promise<void>(resolve => { settle = resolve; }));
    const user = userEvent.setup();
    const { onClose } = renderDialog();

    await user.click(await screen.findByRole('button', { name: 'It’s this print: confirm Voron 2.4 is printing this queued job' }));

    expect(await screen.findByRole('button', { name: 'Confirming…' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Keep waiting' })).toBeDisabled();
    expect(onClose).not.toHaveBeenCalled();

    settle();
    await waitFor(() => expect(onClose).toHaveBeenCalledOnce());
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
    // Still queued and on hold: say so, but without queue:cancel offer no cancel.
    expect(screen.getByText('Voron 2.4 released. Job still queued and on hold.')).toBeInTheDocument();
    expect(screen.getByRole('dialog', { name: 'Released Voron 2.4' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Close' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Cancel queued job' })).toBeNull();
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

  describe('after a release that left the job on hold', () => {
    const HELD = 'Voron 2.4 released. Job still queued and on hold.';
    const CONFIRM = { name: 'Cancel this job? It leaves the queue. Nothing is sent to Voron 2.4.' };
    const heldJob = (rowVersion = 'row-1') => ({ id: JOB_ID, assignedPrinterId: PRINTER_ID, rowVersion,
      status: 'Queued', blockedReasonCode: 'OperatorRecoveryRequired',
      dispatchResult: { attemptId: ATTEMPT_ID, outcome: 'OperatorRecovered' } });

    async function releaseWithoutResponse(queryClient?: QueryClient) {
      apiMock.recoverDispatchClaim.mockRejectedValueOnce(new DOMException('timeout', 'TimeoutError'));
      const result = renderDialog(queryClient, ['queue:cancel']);
      fireEvent.click(await screen.findByLabelText(CHECKBOX_LABEL));
      apiMock.getDispatchReconciliation.mockResolvedValue({
        reconciliation: reconciliation({ hasIndeterminateClaim: false }), etag: '"rev-8"',
      });
      fireEvent.click(screen.getByRole('button', { name: 'Release printer and cancel job' }));
      return result;
    }

    it('cancels the released job only after confirmation, then reads it back', async () => {
      const user = userEvent.setup();
      const { onClose } = await releaseWithoutResponse();
      expect(await screen.findByText(HELD)).toBeInTheDocument();
      expect(screen.getByRole('dialog', { name: 'Released Voron 2.4' })).toBeInTheDocument();

      await user.click(screen.getByRole('button', { name: 'Check again for Voron 2.4' }));
      await waitFor(() => expect(apiMock.getQueueJob).toHaveBeenCalledTimes(2));
      expect(await screen.findByText(HELD)).toBeInTheDocument();
      expect(apiMock.cancelPrintQueueJob).not.toHaveBeenCalled();

      await user.click(screen.getByRole('button', { name: 'Cancel queued job' }));
      const confirm = screen.getByRole('group', CONFIRM);
      expect(confirm).toHaveTextContent('Cancel this job? It leaves the queue. Nothing is sent to Voron 2.4.');
      expect(within(confirm).getByRole('button', { name: 'Keep job' })).toHaveFocus();
      await user.click(within(confirm).getByRole('button', { name: 'Keep job' }));
      expect(screen.queryByRole('group', CONFIRM)).toBeNull();
      expect(screen.getByRole('button', { name: 'Cancel queued job' })).toHaveFocus();
      expect(apiMock.cancelPrintQueueJob).not.toHaveBeenCalled();

      await user.click(screen.getByRole('button', { name: 'Cancel queued job' }));
      apiMock.getQueueJob.mockResolvedValueOnce({ ...heldJob('row-2'), status: 'Cancelled', blockedReasonCode: null });
      await user.click(within(screen.getByRole('group', CONFIRM))
        .getByRole('button', { name: 'Cancel queued job' }));
      expect(await screen.findByText('Released Voron 2.4 and cancelled the job.')).toBeInTheDocument();
      expect(apiMock.cancelPrintQueueJob).toHaveBeenCalledOnce();
      expect(apiMock.cancelPrintQueueJob).toHaveBeenCalledWith(JOB_ID, 'row-1');
      expect(apiMock.recoverDispatchClaim).toHaveBeenCalledOnce();
      expect(screen.getByRole('button', { name: 'Done' })).toBeInTheDocument();
      expect(screen.getByRole('dialog')).toContainElement(document.activeElement as HTMLElement);
      expect(onClose).not.toHaveBeenCalled();
    });

    it('voids a confirmation when the job revision changes', async () => {
      const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      const user = userEvent.setup();
      await releaseWithoutResponse(queryClient);
      await user.click(await screen.findByRole('button', { name: 'Cancel queued job' }));
      expect(screen.getByRole('group', CONFIRM)).toBeInTheDocument();

      apiMock.getQueueJob.mockResolvedValue(heldJob('row-2'));
      await act(() => queryClient.refetchQueries({ queryKey: ['recovered-job'] }));
      await waitFor(() => expect(screen.queryByRole('group', CONFIRM)).toBeNull());
      expect(apiMock.cancelPrintQueueJob).not.toHaveBeenCalled();

      await user.click(screen.getByRole('button', { name: 'Cancel queued job' }));
      await user.click(screen.getByRole('button', { name: 'Cancel queued job' }));
      await waitFor(() => expect(apiMock.cancelPrintQueueJob).toHaveBeenCalledOnce());
      expect(apiMock.cancelPrintQueueJob).toHaveBeenCalledWith(JOB_ID, 'row-2');
    });

    it('reports a stale cancel without retrying it', async () => {
      apiMock.cancelPrintQueueJob.mockRejectedValueOnce({ statusCode: 412 });
      const user = userEvent.setup();
      await releaseWithoutResponse();
      await user.click(await screen.findByRole('button', { name: 'Cancel queued job' }));
      await user.click(screen.getByRole('button', { name: 'Cancel queued job' }));
      expect(await screen.findByText(HELD)).toBeInTheDocument();
      expect(screen.getByText('The job changed after you reviewed it. Review it again before cancelling.'))
        .toBeInTheDocument();
      expect(apiMock.cancelPrintQueueJob).toHaveBeenCalledOnce();
      expect(apiMock.getQueueJob).toHaveBeenCalledTimes(2);
    });

    it('offers no cancel without queue:cancel', async () => {
      apiMock.recoverDispatchClaim.mockRejectedValueOnce(new DOMException('timeout', 'TimeoutError'));
      renderDialog(undefined, ['queue:read']);
      fireEvent.click(await screen.findByLabelText(CHECKBOX_LABEL));
      apiMock.getDispatchReconciliation.mockResolvedValue({
        reconciliation: reconciliation({ hasIndeterminateClaim: false }), etag: '"rev-8"',
      });
      fireEvent.click(screen.getByRole('button', { name: 'Release printer and cancel job' }));
      expect(await screen.findByText(HELD)).toBeInTheDocument();
      expect(screen.getByRole('button', { name: 'Check again for Voron 2.4' })).toBeInTheDocument();
      expect(screen.queryByRole('button', { name: 'Cancel queued job' })).toBeNull();
    });

    it.each([
      ['recovered by another attempt', { dispatchResult: { attemptId: 'replacement', outcome: 'OperatorRecovered' } }],
      ['printing', { status: 'Printing' }],
      ['on another printer', { assignedPrinterId: 'other-printer' }],
      ['no longer on hold', { blockedReasonCode: null }],
    ])('offers no cancel when the job is %s', async (_, change) => {
      apiMock.getQueueJob.mockResolvedValue({ ...heldJob(), ...change });
      await releaseWithoutResponse();
      expect(await screen.findByText('Can’t confirm Voron 2.4.')).toBeInTheDocument();
      expect(screen.queryByText(HELD)).toBeNull();
      expect(screen.queryByRole('button', { name: 'Cancel queued job' })).toBeNull();
      expect(apiMock.cancelPrintQueueJob).not.toHaveBeenCalled();
    });

    it('stays open on the held job when the follow-up cancel is refused', async () => {
      apiMock.cancelPrintQueueJob.mockRejectedValueOnce({ statusCode: 409, message: 'Job is locked' });
      const user = userEvent.setup();
      const { onClose, onReleased } = renderDialog(undefined, ['queue:cancel']);
      await user.click(await screen.findByLabelText(CHECKBOX_LABEL));
      apiMock.getDispatchReconciliation.mockResolvedValue({
        reconciliation: reconciliation({ hasIndeterminateClaim: false }), etag: '"rev-8"',
      });
      await user.click(screen.getByRole('button', { name: 'Release printer and cancel job' }));
      expect(await screen.findByText(HELD)).toBeInTheDocument();
      expect(screen.getByText('Job is locked')).toBeInTheDocument();
      expect(apiMock.cancelPrintQueueJob).toHaveBeenCalledOnce();
      expect(onReleased).toHaveBeenCalledOnce();
      expect(onClose).not.toHaveBeenCalled();
      expect(toastMock.error).not.toHaveBeenCalled();
    });

    it('does not confirm a cancel from the rest of the double-click that opened it', async () => {
      await releaseWithoutResponse();
      fireEvent.click(await screen.findByRole('button', { name: 'Cancel queued job' }), { detail: 1 });
      const confirm = within(screen.getByRole('group', CONFIRM)).getByRole('button', { name: 'Cancel queued job' });
      fireEvent.click(confirm, { detail: 2 });
      expect(apiMock.cancelPrintQueueJob).not.toHaveBeenCalled();
      fireEvent.click(confirm, { detail: 1 });
      await waitFor(() => expect(apiMock.cancelPrintQueueJob).toHaveBeenCalledOnce());
    });

    it.each([
      [412, 'changed', 'The job changed after you reviewed it. Review it again before cancelling.', true],
      [409, 'changed', 'Job is locked', true],
      [412, 'unreadable', 'The job changed after you reviewed it. Review it again before cancelling.', false],
      [409, 'unreadable', 'Job is locked', false],
    ])('keeps the release and a %s refusal visible when the job is then %s', async (status, _, message, readable) => {
      apiMock.cancelPrintQueueJob.mockRejectedValueOnce({ statusCode: status, message: 'Job is locked' });
      apiMock.getQueueJob.mockResolvedValueOnce(heldJob());
      if (readable) apiMock.getQueueJob.mockResolvedValueOnce({ ...heldJob('row-2'), status: 'Printing' });
      else apiMock.getQueueJob.mockRejectedValueOnce(new Error('offline'));
      const user = userEvent.setup();
      const { onClose } = renderDialog(undefined, ['queue:cancel']);
      await user.click(await screen.findByLabelText(CHECKBOX_LABEL));
      apiMock.getDispatchReconciliation.mockResolvedValue({
        reconciliation: reconciliation({ hasIndeterminateClaim: false }), etag: '"rev-8"',
      });
      await user.click(screen.getByRole('button', { name: 'Release printer and cancel job' }));
      expect(await screen.findByText('Can’t confirm the job.')).toBeInTheDocument();
      expect(screen.getByRole('dialog', { name: 'Released Voron 2.4' })).toBeInTheDocument();
      expect(screen.getByText('Voron 2.4 released. The job wasn’t cancelled. Review it in the queue.'))
        .toBeInTheDocument();
      expect(screen.getByText(message)).toBeInTheDocument();
      expect(screen.getByRole('button', { name: 'Close' })).toBeInTheDocument();
      expect(screen.queryByRole('button', { name: 'Keep waiting' })).toBeNull();
      expect(screen.queryByRole('button', { name: 'Cancel queued job' })).toBeNull();

      // Checking again re-reads the job but keeps the confirmed outcome.
      apiMock.getQueueJob.mockRejectedValueOnce(new Error('offline'));
      await user.click(screen.getByRole('button', { name: 'Check again for Voron 2.4' }));
      await waitFor(() => expect(apiMock.getQueueJob).toHaveBeenCalledTimes(3));
      expect(await screen.findByText('Can’t confirm the job.')).toBeInTheDocument();
      expect(screen.getByText(message)).toBeInTheDocument();
      expect(apiMock.cancelPrintQueueJob).toHaveBeenCalledOnce();
      expect(apiMock.recoverDispatchClaim).toHaveBeenCalledOnce();
      expect(toastMock.error).not.toHaveBeenCalled();
      expect(toastMock.success).not.toHaveBeenCalled();
      expect(onClose).not.toHaveBeenCalled();
    });

    it.each([
      [412, 'printing', 'The job changed after you reviewed it. Review it again before cancelling.', true],
      [409, 'printing', 'Job is locked', true],
      [412, 'unreadable', 'The job changed after you reviewed it. Review it again before cancelling.', false],
      [409, 'unreadable', 'Job is locked', false],
    ])('keeps a confirmed %s refusal visible after a lost release reply when the job is then %s',
      async (status, _, message, readable) => {
        apiMock.cancelPrintQueueJob.mockRejectedValueOnce({ statusCode: status, message: 'Job is locked' });
        apiMock.getQueueJob.mockResolvedValueOnce(heldJob());
        if (readable) apiMock.getQueueJob.mockResolvedValueOnce({ ...heldJob('row-2'), status: 'Printing' });
        else apiMock.getQueueJob.mockRejectedValueOnce(new Error('offline'));
        const user = userEvent.setup();
        const { onClose } = await releaseWithoutResponse();
        await user.click(await screen.findByRole('button', { name: 'Cancel queued job' }));
        await user.click(within(screen.getByRole('group', CONFIRM)).getByRole('button', { name: 'Cancel queued job' }));
        expect(await screen.findByText('Can’t confirm the job.')).toBeInTheDocument();
        expect(screen.getByRole('dialog', { name: 'Released Voron 2.4' })).toBeInTheDocument();
        expect(screen.getByText('Voron 2.4 released. The job wasn’t cancelled. Review it in the queue.'))
          .toBeInTheDocument();
        expect(screen.getByText(message)).toBeInTheDocument();
        expect(screen.getByRole('button', { name: 'Close' })).toBeInTheDocument();
        expect(screen.queryByRole('button', { name: 'Keep waiting' })).toBeNull();
        expect(screen.queryByRole('button', { name: 'Cancel queued job' })).toBeNull();
        expect(apiMock.cancelPrintQueueJob).toHaveBeenCalledOnce();
        expect(apiMock.recoverDispatchClaim).toHaveBeenCalledOnce();
        expect(toastMock.error).not.toHaveBeenCalled();
        expect(toastMock.success).not.toHaveBeenCalled();
        expect(onClose).not.toHaveBeenCalled();
      });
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
