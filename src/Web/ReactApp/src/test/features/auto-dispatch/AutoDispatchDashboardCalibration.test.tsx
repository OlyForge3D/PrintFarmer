import '@testing-library/jest-dom';
import { defaultScheduler, notifyManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useState } from 'react';
import { flushSync } from 'react-dom';
import { MemoryRouter } from 'react-router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { AutoDispatchDashboardPage } from '@/features/auto-dispatch/pages/AutoDispatchDashboardPage';
import { __resetAutoDispatchGlobalStatusSingleFlightForTests } from '@/features/printers/hooks/useAutoDispatch';
import { apiClient, type QueueJobRevisions } from '@/services/api';
import { recordPrinterJobFrame } from '@/services/printerJobSnapshots';
import {
  acknowledgeBedClearAndStart, cancelAutoDispatch, confirmAutoDispatchReady, getAutoDispatchStatus,
  getPrinterDispatchStatus, markPrinterBedClear, skipAutoDispatchJob,
} from '@/services/api/autoDispatchApi';
import type {
  ApiError, AutoDispatchDetailedStatus, AutoDispatchGlobalStatus, AutoDispatchReadyResult, PrinterStatusUpdate,
} from '@/types/api';
import { toast } from 'sonner';

vi.mock('@/services/api', () => ({ apiClient: { getQueueJob: vi.fn() } }));
vi.mock('@/services/api/autoDispatchApi', () => ({
  acknowledgeBedClearAndStart: vi.fn(),
  cancelAutoDispatch: vi.fn(),
  confirmAutoDispatchReady: vi.fn(),
  getAutoDispatchStatus: vi.fn(),
  getPrinterDispatchStatus: vi.fn(),
  markPrinterBedClear: vi.fn(),
  skipAutoDispatchJob: vi.fn(),
}));
vi.mock('sonner', () => ({ toast: { success: vi.fn(), info: vi.fn(), error: vi.fn(), warning: vi.fn() } }));
const lastStatus = vi.hoisted(() => vi.fn<(printerId: string) => PrinterStatusUpdate | undefined>());
vi.mock('@/services/printer-signalr', () => ({
  printerSignalRService: { connect: vi.fn(), onAutoDispatchStateChanged: () => () => {}, getLastStatus: lastStatus },
}));
const hasPermission = vi.hoisted(() => vi.fn<(resource: string, action: string) => boolean>());
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission }) }));

const initial: AutoDispatchDetailedStatus = {
  printerId: 'p', printerName: 'Cedar', enabled: true, isReady: false, readyGateChecks: [],
  state: 'PendingReady', queueDepth: 1, nextJobKind: 'FilamentCalibration', nextJobId: 'j',
  nextJobPrinterConfigRevision: 7, nextJobETag: 'AQAAAAAAAAAB', dispatchStateETag: 'AQAAAAAAAAAE',
};
const requeued = { ...initial, nextJobETag: 'AQAAAAAAAAAD', dispatchStateETag: 'AQAAAAAAAAAF' };
const queued = {
  id: 'j', assignedPrinterId: 'p', jobKind: 'FilamentCalibration', status: 'Queued',
  hasPendingBedClear: false, rowVersion: requeued.nextJobETag, dispatchStateRowVersion: requeued.dispatchStateETag,
};
// Abort terminalizes external control ownership but leaves the historical outcome Accepted.
const terminal = {
  attemptId: 'e51536a0-f513-4b84-93e0-94a849254c83', attemptNumber: 1,
  outcome: 'Accepted' as const, requiresReconciliation: false, isRetryable: false,
  backendAcceptedAtUtc: '2026-12-16T21:00:00Z',
  jobRevision: queued.rowVersion, dispatchStateRevision: queued.dispatchStateRowVersion,
};
const afterAbort = { ...queued, dispatchResult: terminal };
const post = vi.mocked(acknowledgeBedClearAndStart);
const readJob = vi.mocked(apiClient.getQueueJob);
const ready = () => screen.queryByRole('button', { name: 'Mark Ready' });

// A refresh a test leaves unanswered must not satisfy the next test's first read.
beforeEach(() => __resetAutoDispatchGlobalStatusSingleFlightForTests());

async function observeActive(state: 'Printing' | 'Paused' = 'Printing') {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  let row = initial;
  vi.mocked(getAutoDispatchStatus).mockImplementation(async () => ({ globalEnabled: true, printers: [row] }));
  vi.mocked(getPrinterDispatchStatus).mockImplementation(async () => row);
  post.mockRejectedValue({ statusCode: 408 });
  readJob.mockResolvedValueOnce({ ...queued, status: state, rowVersion: 'AQAAAAAAAAAC', dispatchStateRowVersion: initial.dispatchStateETag })
    .mockResolvedValue(afterAbort);
  render(<QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>);
  const button = await screen.findByRole('button', { name: 'Mark Ready' });
  const heading = screen.getByRole('heading', { name: 'Cedar' });
  row = { ...initial, state, currentJobName: 'calibration.gcode', queueDepth: 0,
    nextJobId: null, nextJobKind: null, nextJobETag: null };
  fireEvent.click(button);
  expect(await screen.findByText('calibration.gcode')).toBeVisible();
  expect(readJob).toHaveBeenCalledExactlyOnceWith('j');
  expect(ready()).toBeNull();
  return async (next: AutoDispatchDetailedStatus) => {
    row = next;
    await act(async () => {
      await client.refetchQueries({ queryKey: ['auto-dispatch', 'global-status'] });
    });
    await waitFor(() => expect(screen.queryByText('calibration.gcode')).toBeNull());
    expect(heading).toBeInTheDocument();
  };
}

describe('mounted dashboard calibration after Abort', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    hasPermission.mockReturnValue(true);
  });

  it('rereads an unchanged requeue when Abort lands between the first job and printer responses', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    vi.mocked(getAutoDispatchStatus).mockResolvedValueOnce({ globalEnabled: true, printers: [initial] })
      .mockResolvedValue({ globalEnabled: true, printers: [requeued] });
    vi.mocked(getPrinterDispatchStatus).mockResolvedValue(requeued);
    post.mockRejectedValue({ statusCode: 408 });
    let finish!: (job: QueueJobRevisions) => void;
    readJob.mockResolvedValueOnce({ ...queued, status: 'Paused', rowVersion: 'AQAAAAAAAAAC', dispatchStateRowVersion: initial.dispatchStateETag })
      .mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    render(<QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>);
    fireEvent.click(await screen.findByRole('button', { name: 'Mark Ready' }));
    await screen.findByText('Checking Cedar…');
    await waitFor(() => expect(readJob).toHaveBeenCalledTimes(2));
    expect(ready()).toBeNull();
    await act(async () => finish(afterAbort));
    expect(await screen.findByRole('button', { name: 'Mark Ready' })).toBeEnabled();
    expect(getPrinterDispatchStatus).toHaveBeenCalledTimes(2);
    expect(post).toHaveBeenCalledTimes(1);
  });

  it('offers a read-only retry if the follow-up job still lags the displayed requeue', async () => {
    const show = await observeActive('Paused');
    readJob.mockResolvedValueOnce({ ...queued, status: 'Paused', rowVersion: 'AQAAAAAAAAAC', dispatchStateRowVersion: initial.dispatchStateETag });
    await show(requeued);
    const retry = await screen.findByRole('button', { name: 'Check again for Cedar' });
    expect(ready()).toBeNull();
    fireEvent.click(retry);
    expect(await screen.findByRole('button', { name: 'Mark Ready' })).toBeEnabled();
    expect(readJob.mock.calls).toEqual([['j'], ['j'], ['j']]);
    expect(post).toHaveBeenCalledTimes(1);
  });

  it.each(['Printing', 'Paused'] as const)('rechecks %s and sends fresh revisions only on explicit confirmation', async state => {
    const show = await observeActive(state);
    await show(requeued);
    const button = await screen.findByRole('button', { name: 'Mark Ready' });
    expect(button).toBeEnabled();
    expect(readJob.mock.calls).toEqual([['j'], ['j']]);
    expect(post).toHaveBeenCalledTimes(1);
    post.mockResolvedValueOnce({ kind: 'incompatible', httpStatus: 422, errorCode: 'calibration_job_incompatible' });
    fireEvent.click(button);
    await waitFor(() => expect(post).toHaveBeenCalledTimes(2));
    expect(post.mock.calls[1][0]).toMatchObject({
      jobId: 'j', printerId: 'p', jobETag: requeued.nextJobETag, dispatchStateETag: requeued.dispatchStateETag,
      expectedPrinterConfigRevision: 7,
    });
    expect(post.mock.calls[1][0].idempotencyKey).not.toBe(post.mock.calls[0][0].idempotencyKey);
  });

  it('does not release stale or unconfirmed rows, and Check again only reads', async () => {
    const show = await observeActive();
    await show({ ...requeued, nextJobETag: 'AQAAAAAAAAAC' });
    expect(ready()).toBeNull();
    expect(readJob).toHaveBeenCalledTimes(1);
    readJob.mockRejectedValueOnce({ statusCode: 403 }).mockResolvedValueOnce({ ...afterAbort, dispatchStateRowVersion: 'd1' });
    await show(requeued);
    const retry = () => screen.findByRole('button', { name: 'Check again for Cedar' });
    fireEvent.click(await retry());
    await waitFor(() => expect(readJob).toHaveBeenCalledTimes(3));
    expect(ready()).toBeNull();
    fireEvent.click(await retry());
    expect(await screen.findByRole('button', { name: 'Mark Ready' })).toBeEnabled();
    expect(post).toHaveBeenCalledTimes(1);
  });

  it.each([
    { assignedPrinterId: 'other' },
    { id: 'replacement' },
    { jobKind: 'Standard' },
    { rowVersion: 'j1' },
    { hasPendingBedClear: undefined },
    { status: 'Unknown' },
    { dispatchResult: { ...terminal, outcome: 'Unknown' as const, requiresReconciliation: true } },
    { dispatchResult: { ...terminal, outcome: 'InProgress' as const } },
    { dispatchResult: { ...terminal, requiresReconciliation: true } },
    { dispatchResult: { ...terminal, attemptId: null } },
    { dispatchResult: { ...terminal, jobRevision: null } },
    { dispatchResult: { ...terminal, dispatchStateRevision: undefined } },
    { dispatchResult: { ...terminal, jobRevision: 'old' } },
    { dispatchResult: { ...terminal, dispatchStateRevision: 'old' } },
  ])('keeps uncertain evidence read-only: %j', async change => {
    const show = await observeActive();
    readJob.mockResolvedValueOnce({ ...afterAbort, ...change });
    await show(requeued);
    expect(await screen.findByRole('button', { name: 'Check again for Cedar' })).toBeEnabled();
    expect(ready()).toBeNull();
    expect(post).toHaveBeenCalledTimes(1);
  });

  it.each(['Printing', 'Paused'] as const)('keeps missing and null attempt evidence read-only after %s until a verified retry', async state => {
    const show = await observeActive(state);
    readJob.mockResolvedValueOnce(queued).mockResolvedValueOnce({ ...queued, dispatchResult: null });
    await show(requeued);
    for (const count of [2, 3]) {
      await waitFor(() => expect(readJob).toHaveBeenCalledTimes(count));
      const retry = await screen.findByRole('button', { name: 'Check again for Cedar' });
      expect(ready()).toBeNull();
      fireEvent.click(retry);
    }
    expect(await screen.findByRole('button', { name: 'Mark Ready' })).toBeEnabled();
    expect(readJob).toHaveBeenCalledTimes(4);
    expect(post).toHaveBeenCalledOnce();
  });

  it.each([queued, { ...queued, dispatchResult: null }])('allows an ordinary queued check before any active observation: %j', async job => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    vi.mocked(getAutoDispatchStatus).mockResolvedValue({ globalEnabled: true, printers: [requeued] });
    vi.mocked(getPrinterDispatchStatus).mockResolvedValue(requeued);
    post.mockRejectedValueOnce({ statusCode: 408 });
    let finish!: (job: QueueJobRevisions) => void;
    readJob.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    render(<QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>);
    fireEvent.click(await screen.findByRole('button', { name: 'Mark Ready' }));
    await screen.findByText('Checking Cedar…');
    await act(async () => finish(job));
    expect(await screen.findByRole('button', { name: 'Mark Ready' })).toBeEnabled();
    expect(readJob).toHaveBeenCalledExactlyOnceWith('j');
    expect(post).toHaveBeenCalledOnce();
  });

  it('requires agreement from the printer even if the exact job is queued', async () => {
    const show = await observeActive();
    vi.mocked(getPrinterDispatchStatus).mockResolvedValueOnce({ ...requeued, nextJobId: 'replacement' });
    await show(requeued);
    expect(await screen.findByRole('button', { name: 'Check again for Cedar' })).toBeEnabled();
    expect(ready()).toBeNull();
    await show({ ...requeued, nextJobId: 'replacement' });
    expect(await screen.findByRole('button', { name: 'Mark Ready' })).toBeEnabled();
    expect(post).toHaveBeenCalledTimes(1);
  });

  it.each(['Starting', 'Paused'])('does not treat a fresh %s read as queued', async status => {
    const show = await observeActive();
    readJob.mockResolvedValueOnce({ ...afterAbort, status });
    await show(requeued);
    expect(await screen.findByText(status)).toBeVisible();
    expect(ready()).toBeNull();
    expect(post).toHaveBeenCalledTimes(1);
  });

  it('ignores a superseded queued read while the newer occurrence has pending clearance', async () => {
    const show = await observeActive();
    let finish!: (job: QueueJobRevisions) => void;
    readJob.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }))
      .mockResolvedValueOnce({ ...queued, rowVersion: 'j4', dispatchStateRowVersion: 'd4', hasPendingBedClear: true });
    await show(requeued);
    await waitFor(() => expect(readJob).toHaveBeenCalledTimes(2));
    expect(ready()).toBeNull();
    await show({ ...requeued, nextJobETag: 'j4', dispatchStateETag: 'd4' });
    expect(await screen.findByText('Waiting in queue')).toBeVisible();
    await act(async () => finish(afterAbort));
    expect(screen.getByText('Waiting in queue')).toBeVisible();
    expect(ready()).toBeNull();
    expect(post).toHaveBeenCalledTimes(1);
  });

  it.each(['acknowledge-bed-clear', 'start'])('does not restore confirmation without queue:%s', async missing => {
    const show = await observeActive();
    hasPermission.mockImplementation((_resource: string, action: string) => action !== missing);
    await show(requeued);
    expect(ready()).toBeNull();
    expect(readJob).toHaveBeenCalledTimes(1);
    expect(post).toHaveBeenCalledTimes(1);
  });

  it.each(['Printing', 'Paused'] as const)('drops the observed %s text when the requeue arrives with auto-dispatch off and verifies afresh once it is back on', async state => {
    const show = await observeActive(state);
    // A dispatch recovery can queue the same job again, with fresh revisions, while auto-dispatch is off.
    await show({ ...requeued, enabled: false });
    const actions = within(screen.getByRole('group', { name: 'Cedar actions' }));
    expect(actions.queryByRole('status')).toBeNull();
    expect(actions.queryByText(state)).toBeNull();
    expect(ready()).toBeDisabled();
    expect(readJob).toHaveBeenCalledTimes(1);
    await show(requeued);
    await waitFor(() => expect(ready()).toBeEnabled());
    expect(readJob).toHaveBeenCalledTimes(2);
    expect(post).toHaveBeenCalledTimes(1);
  });

  it('moves focus to Cedar actions when switching auto-dispatch off sets aside a focused Check again', async () => {
    const show = await observeActive();
    readJob.mockRejectedValueOnce(new Error('unavailable'));
    await show(requeued);
    const retry = await screen.findByRole('button', { name: 'Check again for Cedar' });
    act(() => retry.focus());
    await show({ ...requeued, enabled: false });
    await waitFor(() => expect(screen.getByRole('group', { name: 'Cedar actions' })).toHaveFocus());
    expect(screen.queryByRole('button', { name: 'Check again for Cedar' })).toBeNull();
    expect(ready()).toBeDisabled();
    expect(readJob).toHaveBeenCalledTimes(2);
    expect(post).toHaveBeenCalledTimes(1);
  });

  it('says why Mark Ready is unavailable once switching auto-dispatch off sets aside a held check', async () => {
    const held = 'Checking needs bed-clear acknowledgement and start permissions.';
    const show = await observeActive();
    hasPermission.mockImplementation((_resource: string, action: string) => action !== 'start');
    await show(requeued);
    const actions = () => within(screen.getByRole('group', { name: 'Cedar actions' }));
    expect(actions().getByText(held)).toBeVisible();
    await show({ ...requeued, enabled: false });
    await act(() => new Promise(resolve => setTimeout(resolve, 0)));
    expect(actions().queryByText(held)).toBeNull();
    expect(actions().getByText('Mark Ready needs bed-clear acknowledgement and start permissions.')).toBeVisible();
    expect(ready()).toBeNull();
    expect(readJob).toHaveBeenCalledTimes(1);
    expect(post).toHaveBeenCalledTimes(1);
  });

  it('discards a late read across permission loss even if the same revisions return', async () => {
    const show = await observeActive();
    let finish!: (job: QueueJobRevisions) => void;
    readJob.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }))
      .mockRejectedValueOnce(new Error('unavailable'));
    await show(requeued);
    await waitFor(() => expect(readJob).toHaveBeenCalledTimes(2));
    hasPermission.mockReturnValue(false);
    await show({ ...requeued, lastActivity: 'hidden' });
    await waitFor(() => expect(screen.queryByText('Checking Cedar…')).toBeNull());
    await act(async () => finish(afterAbort));
    hasPermission.mockReturnValue(true);
    await show(requeued);
    expect(await screen.findByRole('button', { name: 'Check again for Cedar' })).toBeEnabled();
    expect(ready()).toBeNull();
    expect(post).toHaveBeenCalledTimes(1);
  });

  it('does not reuse verification when the same ID returns after a replacement', async () => {
    const show = await observeActive();
    await show(requeued);
    expect(await screen.findByRole('button', { name: 'Mark Ready' })).toBeEnabled();
    await show({ ...requeued, nextJobId: 'replacement', printerName: 'Replacement' });
    await screen.findByRole('heading', { name: 'Replacement' });
    readJob.mockResolvedValueOnce({ ...queued, hasPendingBedClear: true });
    await show(requeued);
    expect(await screen.findByText('Waiting in queue')).toBeVisible();
    expect(ready()).toBeNull();
    expect(post).toHaveBeenCalledTimes(1);
  });

  it('keeps a later unknown command read-only instead of restoring a third confirmation', async () => {
    const show = await observeActive();
    await show(requeued);
    const button = await screen.findByRole('button', { name: 'Mark Ready' });
    readJob.mockResolvedValueOnce({
      ...queued, dispatchResult: { outcome: 'Unknown', requiresReconciliation: true, isRetryable: false },
    });
    fireEvent.click(button);
    expect(await screen.findByRole('button', { name: 'Check again for Cedar' })).toBeEnabled();
    expect(ready()).toBeNull();
    expect(post).toHaveBeenCalledTimes(2);
  });
});

describe('mounted dashboard standard filament challenge across permission changes', () => {
  const standard: AutoDispatchDetailedStatus = { ...initial, nextJobKind: 'Standard', nextJobPrinterConfigRevision: null };
  const challenge: AutoDispatchReadyResult = {
    status: standard,
    nextJob: { id: 'j', name: 'PETG part', jobKind: 'Standard', jobETag: standard.nextJobETag ?? '' },
    dispatchInitiated: false, requiresFilamentOverride: true, filamentOverrideApplied: false,
    filamentCheckETag: 'AQAAAAAAAAAJ',
    filamentCheck: {
      outcome: 'Incompatible', sufficient: false, materialMismatch: true,
      loadedMaterial: 'PLA', requiredMaterial: 'PETG', message: 'Material mismatch: loaded PLA, job requires PETG',
    },
  };
  const readyPost = vi.mocked(confirmAutoDispatchReady);
  const consent = () => screen.queryByRole('button', { name: 'Confirm and Dispatch Anyway' });

  async function mountStandard() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    vi.mocked(getAutoDispatchStatus).mockResolvedValue({ globalEnabled: true, printers: [standard] });
    vi.mocked(getPrinterDispatchStatus).mockResolvedValue(standard);
    const tree = () => <QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>;
    const mounted = render(tree());
    const setStart = (granted: boolean) => {
      hasPermission.mockImplementation((resource, action) => granted || !(resource === 'queue' && action === 'start'));
      mounted.rerender(tree());
    };
    return { button: await screen.findByRole('button', { name: 'Mark Ready' }), setStart, unmount: mounted.unmount };
  }

  beforeEach(() => {
    vi.resetAllMocks();
    hasPermission.mockImplementation(() => true);
  });

  it('drops a challenge answered after start permission was revoked and regranted', async () => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockImplementationOnce(() => new Promise((resolve) => { answer = resolve; }));
    const { button, setStart } = await mountStandard();
    fireEvent.click(button);
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    setStart(false);
    setStart(true);
    await act(async () => answer(challenge));
    expect(consent()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();

    readyPost.mockResolvedValueOnce(challenge);
    fireEvent.click(await screen.findByRole('button', { name: 'Mark Ready' }));
    expect(await screen.findByRole('button', { name: 'Confirm and Dispatch Anyway' })).toBeEnabled();
    expect(readyPost).toHaveBeenCalledTimes(2);
    expect(readyPost).toHaveBeenLastCalledWith('p', standard.dispatchStateETag);
  });

  it.each([false, true])('never opens consent for a Mark Ready sent while denied (answered after regrant: %s)', async (afterRegrant) => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockImplementationOnce(() => new Promise((resolve) => { answer = resolve; }));
    const { setStart } = await mountStandard();
    setStart(false);
    fireEvent.click(await screen.findByRole('button', { name: 'Mark Ready' }));
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    if (afterRegrant) setStart(true);
    await act(async () => answer(challenge));
    expect(consent()).toBeNull();
    expect(toast.warning).toHaveBeenCalledExactlyOnceWith(
      "Cedar needs a filament override, but this request was sent without both bed-clear acknowledgement and start permissions, so it can't be confirmed. With both permissions, use Mark Ready again to review it.",
      { duration: 10000 },
    );
    if (!afterRegrant) setStart(true);
    expect(consent()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();

    readyPost.mockResolvedValueOnce(challenge);
    fireEvent.click(await screen.findByRole('button', { name: 'Mark Ready' }));
    expect(await screen.findByRole('button', { name: 'Confirm and Dispatch Anyway' })).toBeEnabled();
    expect(readyPost).toHaveBeenCalledTimes(2);
    expect(toast.warning).toHaveBeenCalledOnce();
  });

  it('does not warn about a request sent while denied once the dashboard has closed, such as on sign-out', async () => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockImplementationOnce(() => new Promise((resolve) => { answer = resolve; }));
    const { setStart, unmount } = await mountStandard();
    setStart(false);
    fireEvent.click(await screen.findByRole('button', { name: 'Mark Ready' }));
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    unmount();
    await act(async () => answer(challenge));
    expect(toast.warning).not.toHaveBeenCalled();
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it('retires an open challenge on permission loss and does not reopen it on regrant', async () => {
    readyPost.mockResolvedValueOnce(challenge);
    const { button, setStart } = await mountStandard();
    fireEvent.click(button);
    expect(await screen.findByText('Material mismatch: loaded PLA, job requires PETG')).toBeVisible();
    setStart(false);
    await waitFor(() => expect(consent()).toBeNull());
    setStart(true);
    expect(await screen.findByRole('button', { name: 'Mark Ready' })).toBeEnabled();
    expect(consent()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it('retires an open challenge at commit, before a synchronous regrant can show or submit it', async () => {
    readyPost.mockResolvedValue(challenge);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    vi.mocked(getAutoDispatchStatus).mockResolvedValue({ globalEnabled: true, printers: [standard] });
    vi.mocked(getPrinterDispatchStatus).mockResolvedValue(standard);
    let refresh!: () => void;
    function Page() {
      const [, setTick] = useState(0);
      useEffect(() => { refresh = () => setTick(tick => tick + 1); }, []);
      return <QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>;
    }
    const setStart = (granted: boolean) => {
      hasPermission.mockImplementation((resource, action) => granted || !(resource === 'queue' && action === 'start'));
      flushSync(refresh);
    };
    render(<Page />);
    fireEvent.click(await screen.findByRole('button', { name: 'Mark Ready' }));
    expect(await screen.findByRole('button', { name: 'Confirm and Dispatch Anyway' })).toBeEnabled();

    let exposed: HTMLElement | null = null;
    act(() => {
      setStart(false);
      setStart(true);
      exposed = consent();
      if (exposed) fireEvent.click(exposed);
    });
    await act(async () => {});
    expect(exposed).toBeNull();
    expect(consent()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();

    fireEvent.click(await screen.findByRole('button', { name: 'Mark Ready' }));
    expect(await screen.findByRole('button', { name: 'Confirm and Dispatch Anyway' })).toBeEnabled();
    expect(readyPost).toHaveBeenCalledTimes(2);
    expect(readyPost).toHaveBeenLastCalledWith('p', standard.dispatchStateETag);
  });
});

describe('mounted dashboard first calibration read across permission changes', () => {
  // Answers a read sent before the revoke; it would release the reviewed occurrence if trusted.
  const released = { ...queued, rowVersion: 'AQAAAAAAAAAB', dispatchStateRowVersion: 'AQAAAAAAAAAE' };
  const paused = { ...queued, status: 'Paused', rowVersion: 'AQAAAAAAAAAC', dispatchStateRowVersion: 'AQAAAAAAAAAE' };
  // The printer snapshot only that earlier read sees; trusting it would write this name to the caches.
  const stale = { ...initial, printerName: 'Cedar (earlier read)' };

  async function mount() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    vi.mocked(getAutoDispatchStatus).mockResolvedValue({ globalEnabled: true, printers: [initial] });
    vi.mocked(getPrinterDispatchStatus).mockResolvedValue(initial);
    const tree = () => <QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>;
    const mounted = render(tree());
    const setStart = (granted: boolean) => {
      hasPermission.mockImplementation((resource, action) => granted || !(resource === 'queue' && action === 'start'));
      mounted.rerender(tree());
    };
    return { button: await screen.findByRole('button', { name: 'Mark Ready' }), setStart, client };
  }

  beforeEach(() => {
    vi.resetAllMocks();
    hasPermission.mockImplementation(() => true);
  });

  it.each([
    ['accepted', 'while denied'],
    ['accepted', 'last'],
    ['replayed', 'while denied'],
    ['replayed', 'last'],
    ['timed out', 'while denied'],
    ['timed out', 'last'],
  ])('requires a fresh authorized read after a regrant (%s acknowledgement, earlier read answering %s)', async (outcome, order) => {
    if (outcome === 'accepted') post.mockResolvedValueOnce({ kind: 'accepted', httpStatus: 202 });
    else if (outcome === 'replayed') post.mockResolvedValueOnce({ kind: 'replayed', httpStatus: 200 });
    else post.mockRejectedValueOnce({ statusCode: 408 });
    let finish!: (job: QueueJobRevisions) => void;
    readJob.mockReturnValueOnce(new Promise(resolve => { finish = resolve; })).mockResolvedValueOnce(paused);
    const { button, setStart, client } = await mount();
    vi.mocked(getPrinterDispatchStatus).mockResolvedValueOnce(stale);
    // A later refetch would overwrite a stale write, so log every cache update that carries it.
    const written: unknown[] = [];
    client.getQueryCache().subscribe(event => {
      if (event.type === 'updated' && JSON.stringify(event.query.state.data ?? null).includes(stale.printerName)) {
        written.push(event.query.queryKey);
      }
    });
    const unwritten = () => {
      expect(screen.queryByText(stale.printerName)).toBeNull();
      expect(written).toEqual([]);
      expect(client.getQueryData<AutoDispatchGlobalStatus>(['auto-dispatch', 'global-status'])?.printers
        .map(row => row.printerName)).toEqual(['Cedar']);
    };
    fireEvent.click(button);
    await waitFor(() => expect(readJob).toHaveBeenCalledOnce());
    expect(ready()).toBeNull();

    setStart(false);
    const actions = within(screen.getByRole('group', { name: 'Cedar actions' }));
    expect(actions.getByRole('status')).toHaveTextContent('Checking needs bed-clear acknowledgement and start permissions.');
    expect(actions.queryByRole('button', { name: /Check again|Mark Ready/ })).toBeNull();
    if (order === 'while denied') {
      await act(async () => finish(released));
      unwritten();
    }
    expect(actions.getByRole('status')).toHaveTextContent('Checking needs bed-clear acknowledgement and start permissions.');
    expect(readJob).toHaveBeenCalledOnce();
    setStart(true);
    expect(await screen.findByText('Paused')).toBeVisible();
    if (order === 'last') await act(async () => finish(released));
    expect(screen.getByText('Paused')).toBeVisible();
    expect(ready()).toBeNull();
    unwritten();
    expect(readJob.mock.calls).toEqual([['j'], ['j']]);
    expect(post).toHaveBeenCalledOnce();
  });
});

describe('dashboard calibration answers after the page unmounts', () => {
  // Signing out or switching account unmounts the page (App.tsx) but keeps the query client above it.
  const stale = { ...initial, printerName: 'Cedar (earlier read)' };
  const released = { ...queued, rowVersion: 'AQAAAAAAAAAB', dispatchStateRowVersion: 'AQAAAAAAAAAE' };
  const settle = () => act(() => new Promise(resolve => setTimeout(resolve, 0)));

  async function mount() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    vi.mocked(getAutoDispatchStatus).mockResolvedValue({ globalEnabled: true, printers: [initial] });
    vi.mocked(getPrinterDispatchStatus).mockResolvedValue(initial);
    const tree = () => <QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>;
    const { unmount, rerender } = render(tree());
    // Logs every cache update that carries the earlier read, including one a later refetch would overwrite.
    const written: unknown[] = [];
    client.getQueryCache().subscribe(event => {
      if (event.type === 'updated' && JSON.stringify(event.query.state.data ?? null).includes(stale.printerName)) {
        written.push(event.query.queryKey);
      }
    });
    const button = await screen.findByRole('button', { name: 'Mark Ready' });
    return { button, client, written, unmount, rerender: () => rerender(tree()), remount: () => render(tree()) };
  }

  beforeEach(() => {
    vi.resetAllMocks();
    hasPermission.mockReturnValue(true);
  });

  function answerLater(outcome: 'accepted' | 'replayed' | 'timed out') {
    let answer!: () => void;
    post.mockReturnValueOnce(new Promise((resolve, reject) => {
      answer = () => outcome === 'timed out' ? reject({ statusCode: 408 })
        : resolve(outcome === 'accepted' ? { kind: 'accepted', httpStatus: 202 } : { kind: 'replayed', httpStatus: 200 });
    }));
    return () => answer();
  }

  it.each(['accepted', 'replayed', 'timed out'] as const)(
    'starts no calibration read when a %s acknowledgement answers after the page unmounts', async outcome => {
      const answer = answerLater(outcome);
      const { button, unmount, remount } = await mount();
      fireEvent.click(button);
      await waitFor(() => expect(post).toHaveBeenCalledOnce());
      const printerReads = vi.mocked(getPrinterDispatchStatus).mock.calls.length;
      unmount();
      await act(async () => answer());
      await settle();
      // Nothing is mounted, so any printer or job read here would be the old page's calibration check.
      expect(getPrinterDispatchStatus).toHaveBeenCalledTimes(printerReads);
      expect(readJob).not.toHaveBeenCalled();

      // The next page's ordinary status refresh is allowed; it starts no check of its own.
      remount();
      expect(await screen.findByRole('button', { name: 'Mark Ready' })).toBeEnabled();
      await settle();
      expect(screen.queryByText('Checking Cedar…')).toBeNull();
      expect(readJob).not.toHaveBeenCalled();
      expect(post).toHaveBeenCalledOnce();
    });

  it.each(['accepted', 'replayed', 'timed out'] as const)(
    'records no held check when a %s acknowledgement sent before a revoke answers after the page unmounts', async outcome => {
      const answer = answerLater(outcome);
      const { button, unmount, rerender, remount } = await mount();
      fireEvent.click(button);
      await waitFor(() => expect(post).toHaveBeenCalledOnce());
      hasPermission.mockReturnValue(false);
      rerender();
      const printerReads = vi.mocked(getPrinterDispatchStatus).mock.calls.length;
      unmount();
      await act(async () => answer());
      await settle();
      expect(getPrinterDispatchStatus).toHaveBeenCalledTimes(printerReads);
      expect(readJob).not.toHaveBeenCalled();

      // After a regrant the next page starts clean: no held or pending check from the earlier answer.
      hasPermission.mockReturnValue(true);
      remount();
      expect(await screen.findByRole('button', { name: 'Mark Ready' })).toBeEnabled();
      await settle();
      expect(screen.queryByText(/^Checking/)).toBeNull();
      expect(readJob).not.toHaveBeenCalled();
      expect(post).toHaveBeenCalledOnce();
    });

  it.each(['before', 'after'] as const)(
    'writes nothing from a calibration read that answers after the page unmounts, %s it mounts again', async order => {
      post.mockResolvedValueOnce({ kind: 'accepted', httpStatus: 202 });
      let finish!: (job: QueueJobRevisions) => void;
      readJob.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
      const { button, client, written, unmount, remount } = await mount();
      vi.mocked(getPrinterDispatchStatus).mockResolvedValueOnce(stale);
      fireEvent.click(button);
      await waitFor(() => expect(readJob).toHaveBeenCalledOnce());
      unmount();
      const answer = async () => {
        await act(async () => finish(released));
        await settle();
        expect(written).toEqual([]);
      };
      if (order === 'before') await answer();
      // The next page shares the query client, as the next account's page does after a switch.
      remount();
      expect(await screen.findByRole('heading', { name: 'Cedar' })).toBeVisible();
      await settle();
      if (order === 'after') await answer();
      expect(screen.queryByText(stale.printerName)).toBeNull();
      expect(written).toEqual([]);
      expect(client.getQueryData<AutoDispatchGlobalStatus>(['auto-dispatch', 'global-status'])?.printers
        .map(row => row.printerName)).toEqual(['Cedar']);
      expect(readJob).toHaveBeenCalledOnce();
      expect(post).toHaveBeenCalledOnce();
    });

  it('reads nothing when a saved poll runs after the page unmounts', async () => {
    // StartCheckStatus repeats a check every 3 s while its job waits; keep each callback instead of scheduling it.
    const saved: (() => void)[] = [];
    const schedule = globalThis.setTimeout;
    const timers = vi.spyOn(globalThis, 'setTimeout').mockImplementation(((callback: () => void, delay?: number) => {
      if (delay !== 3000) return schedule(callback, delay);
      saved.push(callback);
      return 0;
    }) as unknown as typeof setTimeout);
    try {
      post.mockResolvedValueOnce({ kind: 'accepted', httpStatus: 202 });
      readJob.mockResolvedValue({ ...released, hasPendingBedClear: true });
      const { button, written, unmount, remount } = await mount();
      fireEvent.click(button);
      expect(await screen.findByText('Waiting in queue')).toBeVisible();
      expect(saved).not.toHaveLength(0);
      // While the page is mounted, the saved poll reads the printer and the job again.
      const printerReads = vi.mocked(getPrinterDispatchStatus).mock.calls.length;
      await act(async () => saved[0]());
      await waitFor(() => expect(readJob).toHaveBeenCalledTimes(2));
      expect(getPrinterDispatchStatus).toHaveBeenCalledTimes(printerReads + 1);
      await settle();

      unmount();
      vi.mocked(getPrinterDispatchStatus).mockResolvedValue(stale);
      for (const poll of saved) await act(async () => poll());
      await settle();
      expect(getPrinterDispatchStatus).toHaveBeenCalledTimes(printerReads + 1);
      expect(readJob).toHaveBeenCalledTimes(2);
      expect(written).toEqual([]);

      vi.mocked(getPrinterDispatchStatus).mockResolvedValue(initial);
      remount();
      expect(await screen.findByRole('heading', { name: 'Cedar' })).toBeVisible();
      await settle();
      expect(screen.queryByText('Waiting in queue')).toBeNull();
      expect(written).toEqual([]);
      expect(readJob).toHaveBeenCalledTimes(2);
      expect(post).toHaveBeenCalledOnce();
    } finally {
      timers.mockRestore();
    }
  });
});

describe('mounted dashboard says why calibration Mark Ready is hidden', () => {
  const reason = 'Mark Ready needs bed-clear acknowledgement and start permissions.';
  const card = () => within(screen.getByRole('group', { name: 'Cedar actions' }));

  beforeEach(() => {
    vi.resetAllMocks();
  });

  it.each([
    ['acknowledge-bed-clear', true],
    ['start', true],
    ['acknowledge-bed-clear', false],
    ['start', false],
  ] as const)('without queue:%s (queue cancel granted: %s) explains it in plain text and offers nothing to press', async (missing, cancel) => {
    const grant = (all: boolean) => hasPermission.mockImplementation((resource, action) =>
      all || resource !== 'queue' || (action !== missing && (cancel || action !== 'cancel')));
    grant(false);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    vi.mocked(getAutoDispatchStatus).mockResolvedValue({ globalEnabled: true, printers: [initial] });
    vi.mocked(getPrinterDispatchStatus).mockResolvedValue(initial);
    const tree = () => <QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>;
    const { rerender } = render(tree());
    await screen.findByRole('heading', { name: 'Cedar' });
    const note = card().getByText(reason);
    expect(note).toBeVisible();
    expect(note.closest('[role="status"],[role="alert"],[aria-live]')).toBeNull();
    expect(ready()).toBeNull();
    const skip = card().getByRole('button', { name: 'Skip' });
    if (cancel) {
      expect(skip).toBeEnabled();
      expect(skip).not.toHaveAttribute('aria-describedby');
    } else {
      expect(skip).toHaveAccessibleDescription('Skip needs queue cancel permission.');
      expect(card().getByText('Skip needs queue cancel permission.')).toBeVisible();
    }
    grant(true);
    rerender(tree());
    expect(await screen.findByRole('button', { name: 'Mark Ready' })).toBeEnabled();
    expect(screen.queryByText(reason)).toBeNull();
    expect(post).not.toHaveBeenCalled();
    expect(readJob).not.toHaveBeenCalled();
  });
});

describe('mounted dashboard Skip and Cancel need queue cancel permission', () => {
  const pending: AutoDispatchDetailedStatus = { ...initial, nextJobKind: 'Standard', nextJobPrinterConfigRevision: null };
  const printing: AutoDispatchDetailedStatus = {
    ...pending, printerId: 'q', printerName: 'Birch', state: 'None', currentJobName: 'bracket.gcode', queueDepth: 0,
    nextJobId: null, nextJobKind: null, nextJobETag: null, dispatchStateETag: 'AQAAAAAAAAAH',
  };
  // Both actions can show on one card while a PendingReady printer still reports a job name.
  const both: AutoDispatchDetailedStatus = {
    ...pending, printerId: 'r', printerName: 'Alder', currentJobName: 'clip.gcode', dispatchStateETag: 'AQAAAAAAAAAI',
  };
  const skipPost = vi.mocked(skipAutoDispatchJob);
  const cancelPost = vi.mocked(cancelAutoDispatch);
  const readyPost = vi.mocked(confirmAutoDispatchReady);
  const card = (name: string) => within(screen.getByRole('group', { name: `${name} actions` }));

  async function mount() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    vi.mocked(getAutoDispatchStatus).mockResolvedValue({ globalEnabled: true, printers: [pending, printing, both] });
    vi.mocked(getPrinterDispatchStatus).mockImplementation(async id => [pending, printing, both].find(row => row.printerId === id)!);
    const tree = () => <QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>;
    const mounted = render(tree());
    await screen.findByRole('heading', { name: 'Birch' });
    const setCancel = (granted: boolean) => {
      hasPermission.mockImplementation((resource, action) => granted || !(resource === 'queue' && action === 'cancel'));
      mounted.rerender(tree());
    };
    return { setCancel };
  }

  beforeEach(() => {
    vi.resetAllMocks();
    hasPermission.mockImplementation((resource, action) => !(resource === 'queue' && action === 'cancel'));
  });

  it('keeps denied actions focusable with a visible reason, sends nothing, and leaves Mark Ready independent', async () => {
    const user = userEvent.setup();
    const { setCancel } = await mount();
    const skip = card('Cedar').getByRole('button', { name: 'Skip' });
    const cancel = card('Birch').getByRole('button', { name: 'Cancel' });
    const shared = [card('Alder').getByRole('button', { name: 'Skip' }), card('Alder').getByRole('button', { name: 'Cancel' })];
    const denied = [
      [skip, 'Skip needs queue cancel permission.'],
      [cancel, 'Cancel needs queue cancel permission.'],
      ...shared.map(button => [button, 'Skip and Cancel need queue cancel permission.'] as const),
    ] as const;
    for (const [button, reason] of denied) {
      expect(button).toHaveAttribute('aria-disabled', 'true');
      expect(button).not.toBeDisabled();
      expect(button).toHaveAccessibleDescription(reason);
      await user.click(button);
      act(() => button.focus());
      expect(button).toHaveFocus();
      await user.keyboard('{Enter}');
      await user.keyboard(' ');
    }
    for (const reason of ['Skip needs queue cancel permission.', 'Cancel needs queue cancel permission.',
      'Skip and Cancel need queue cancel permission.']) expect(screen.getByText(reason)).toBeVisible();
    expect(new Set([skip, cancel, shared[0]].map(button => button.getAttribute('aria-describedby'))).size).toBe(3);
    expect(shared[0].getAttribute('aria-describedby')).toBe(shared[1].getAttribute('aria-describedby'));
    expect(skipPost).not.toHaveBeenCalled();
    expect(cancelPost).not.toHaveBeenCalled();

    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    const markReady = card('Cedar').getByRole('button', { name: 'Mark Ready' });
    expect(markReady).toBeEnabled();
    expect(markReady).not.toHaveAttribute('aria-describedby');
    await user.click(markReady);
    expect(readyPost).toHaveBeenCalledExactlyOnceWith('p', pending.dispatchStateETag);
    // Still unavailable for its own reason while another request is pending.
    expect(skip).toHaveAttribute('aria-disabled', 'true');
    expect(skip).toHaveAccessibleDescription('Skip needs queue cancel permission.');
    await act(async () => answer({ status: pending }));

    setCancel(true);
    await waitFor(() => expect(skip).toBeEnabled());
    for (const button of [skip, cancel, ...shared]) {
      expect(button).not.toHaveAttribute('aria-disabled');
      expect(button).not.toHaveAttribute('aria-describedby');
    }
    expect(screen.queryByText(/need(s)? queue cancel permission/)).toBeNull();
    let skipped!: () => void;
    skipPost.mockReturnValueOnce(new Promise(resolve => { skipped = () => resolve(); }));
    await user.click(skip);
    expect(skipPost).toHaveBeenCalledExactlyOnceWith('p', pending.dispatchStateETag, pending.nextJobETag);
    // Permitted but waiting stays natively disabled, without a reason.
    for (const button of [skip, cancel]) {
      expect(button).toBeDisabled();
      expect(button).not.toHaveAttribute('aria-disabled');
    }
    await act(async () => skipped());
    expect(cancelPost).not.toHaveBeenCalled();
  });
});

describe('mounted dashboard filament consent follows its printer row', () => {
  const cedar: AutoDispatchDetailedStatus = { ...initial, nextJobKind: 'Standard', nextJobPrinterConfigRevision: null };
  const birch: AutoDispatchDetailedStatus = {
    ...cedar, printerId: 'b', printerName: 'Birch', nextJobId: 'k', nextJobETag: 'AQAAAAAAAAAK', dispatchStateETag: 'AQAAAAAAAAAL',
  };
  const printing = (row: AutoDispatchDetailedStatus): AutoDispatchDetailedStatus =>
    ({ ...row, state: 'None', currentJobName: 'bracket.gcode', queueDepth: 0 });
  const challengeFor = (row: AutoDispatchDetailedStatus): AutoDispatchReadyResult => ({
    status: row,
    nextJob: { id: row.nextJobId ?? '', name: 'PETG part', jobKind: 'Standard', jobETag: row.nextJobETag ?? '' },
    dispatchInitiated: false, requiresFilamentOverride: true, filamentOverrideApplied: false,
    filamentCheckETag: 'AQAAAAAAAAAJ',
    filamentCheck: {
      outcome: 'Incompatible', sufficient: false, materialMismatch: true,
      loadedMaterial: 'PLA', requiredMaterial: 'PETG', message: `Material mismatch on ${row.printerName}`,
    },
  });
  const readyPost = vi.mocked(confirmAutoDispatchReady);
  const consent = () => screen.queryByRole('button', { name: 'Confirm and Dispatch Anyway' });
  const markReady = (name: string) =>
    within(screen.getByRole('group', { name: `${name} actions` })).getByRole('button', { name: 'Mark Ready' });

  // A failure makes the next status refresh reject while the last rows stay cached.
  type Refresh = readonly AutoDispatchDetailedStatus[] | { reject: unknown };
  let client!: QueryClient;
  async function mount(initial: readonly AutoDispatchDetailedStatus[] = [cedar, birch]) {
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    let rows: Refresh = initial;
    vi.mocked(getAutoDispatchStatus).mockImplementation(async () => {
      if ('reject' in rows) throw rows.reject;
      return { globalEnabled: true, printers: [...rows] };
    });
    vi.mocked(getPrinterDispatchStatus).mockImplementation(async id =>
      ('reject' in rows ? undefined : rows.find(row => row.printerId === id)) ?? cedar);
    render(<QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>);
    await screen.findByRole('heading', { name: initial[initial.length - 1].printerName });
    return async (next: Refresh) => {
      rows = next;
      await act(async () => { await client.refetchQueries({ queryKey: ['auto-dispatch', 'global-status'] }); });
      // Query observers hear about new data on a later task; render each step before the next one.
      await act(() => new Promise(resolve => setTimeout(resolve, 0)));
    };
  }

  beforeEach(() => {
    vi.resetAllMocks();
    hasPermission.mockImplementation(() => true);
  });

  // The shared HTTP client rejects with a plain ApiError, not an Error (httpClient.ts).
  const apiFailure: ApiError = {
    message: 'Auto-dispatch status is temporarily unavailable', statusCode: 503, isAxiosError: true,
    data: { message: 'Auto-dispatch status is temporarily unavailable' },
  };
  const unavailable = { reject: apiFailure };
  const leave: [string, Refresh][] = [
    ['starts printing', [printing(cedar), birch]],
    ['is switched off', [{ ...cedar, enabled: false }, birch]],
    ['becomes ready elsewhere', [{ ...cedar, isReady: true }, birch]],
    ['leaves the dashboard', [birch]],
    ['cannot be refreshed', unavailable],
  ];

  it.each(leave)('closes open consent when Cedar %s and does not reopen it on return', async (_, away) => {
    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    const show = await mount();
    fireEvent.click(markReady('Cedar'));
    expect(await screen.findByText('Material mismatch on Cedar')).toBeVisible();
    await show(away);
    await waitFor(() => expect(consent()).toBeNull());
    await show([cedar, birch]);
    expect(markReady('Cedar')).toBeEnabled();
    expect(consent()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();

    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    fireEvent.click(markReady('Cedar'));
    expect(await screen.findByText('Material mismatch on Cedar')).toBeVisible();
    expect(readyPost).toHaveBeenCalledTimes(2);
  });

  it.each(leave.flatMap(([name, away]) => [[name, false, away], [name, true, away]] as const))(
    'drops a late challenge when Cedar %s (returned before the answer: %s)', async (_, returned, away) => {
      let answer!: (result: AutoDispatchReadyResult) => void;
      readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
      const show = await mount();
      fireEvent.click(markReady('Cedar'));
      await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
      await show(away);
      if (returned) await show([cedar, birch]);
      await act(async () => answer(challengeFor(cedar)));
      expect(consent()).toBeNull();
      expect(toast.warning).not.toHaveBeenCalled();
      await show([cedar, birch]);
      expect(consent()).toBeNull();
      expect(readyPost).toHaveBeenCalledOnce();
    });

  it('keeps Cedar switched off when its late answer arrives while the refresh is held', async () => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    const show = await mount();
    fireEvent.click(markReady('Cedar'));
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    // Switching auto-dispatch off resets a printer awaiting a clear bed.
    await show([{ ...cedar, enabled: false, state: 'None' }, birch]);
    const zap = () => screen.getByRole('button', { name: 'Auto-dispatch On/Off for Cedar' });
    expect(zap()).toHaveAttribute('aria-pressed', 'false');
    // Logs every cache update that shows Cedar switched on, including one a later refetch would overwrite.
    const written: unknown[] = [];
    client.getQueryCache().subscribe(event => {
      if (event.type !== 'updated') return;
      const data = event.query.state.data as Partial<AutoDispatchGlobalStatus & AutoDispatchDetailedStatus> | undefined;
      const row = data?.printers?.find(status => status.printerId === cedar.printerId)
        ?? (data?.printerId === cedar.printerId ? data : undefined);
      if (row?.enabled) written.push(event.query.queryKey);
    });
    // The refresh the answer requests never completes, so only the answer itself could switch Cedar back on.
    const reads = vi.mocked(getAutoDispatchStatus).mock.calls.length;
    vi.mocked(getAutoDispatchStatus).mockReturnValue(new Promise(() => {}));
    await act(async () => answer(challengeFor(cedar)));
    await waitFor(() => expect(getAutoDispatchStatus).toHaveBeenCalledTimes(reads + 1));
    await act(() => new Promise(resolve => setTimeout(resolve, 0)));
    expect(written).toEqual([]);
    expect(zap()).toHaveAttribute('aria-pressed', 'false');
    expect(within(screen.getByRole('group', { name: 'Cedar actions' })).queryByRole('button', { name: 'Mark Ready' })).toBeNull();
    expect(consent()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it('drops a late challenge after a filter hides Cedar and shows it again', async () => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    await mount();
    fireEvent.click(markReady('Cedar'));
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    fireEvent.click(screen.getByRole('radio', { name: 'Printing' }));
    expect(screen.queryByRole('heading', { name: 'Cedar' })).toBeNull();
    fireEvent.click(screen.getByRole('radio', { name: 'All' }));
    await screen.findByRole('heading', { name: 'Cedar' });
    await act(async () => answer(challengeFor(cedar)));
    expect(consent()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it('keeps Birch consent open and confirmable while Cedar leaves', async () => {
    readyPost.mockResolvedValueOnce(challengeFor(birch))
      .mockResolvedValueOnce({ status: birch, dispatchInitiated: true, filamentOverrideApplied: true,
        nextJob: { id: 'k', name: 'PETG part', jobKind: 'Standard', jobETag: birch.nextJobETag ?? '' } });
    const show = await mount();
    fireEvent.click(markReady('Birch'));
    expect(await screen.findByText('Material mismatch on Birch')).toBeVisible();
    await show([printing(cedar), birch]);
    expect(screen.getByText('Material mismatch on Birch')).toBeVisible();
    fireEvent.click(consent()!);
    await waitFor(() => expect(readyPost).toHaveBeenCalledTimes(2));
    expect(readyPost).toHaveBeenLastCalledWith('b', birch.dispatchStateETag, true, birch.nextJobETag, 'AQAAAAAAAAAJ');
  });

  it('still opens consent for a Birch answer that arrives after Cedar leaves', async () => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    const show = await mount();
    fireEvent.click(markReady('Birch'));
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    await show([printing(cedar), birch]);
    await act(async () => answer(challengeFor(birch)));
    expect(await screen.findByText('Material mismatch on Birch')).toBeVisible();
    expect(consent()).toBeEnabled();
  });

  // Consent answers one queued job occurrence at one dispatch-state revision: a replacement (even at the same
  // revision), a new job revision, a requeue or another dispatch-state revision retires it open or late, so
  // its stale override is never sent.
  const jobChanges: [string, Partial<AutoDispatchDetailedStatus>][] = [
    ['a replacement job at the same revision', { nextJobId: 'replacement' }],
    ['a new job revision', { nextJobETag: 'AQAAAAAAAAAX' }],
    ['a requeue', { nextJobETag: 'AQAAAAAAAAAX', dispatchStateETag: 'AQAAAAAAAAAY', queueDepth: 2 }],
    ['a new dispatch-state revision for the same job', { dispatchStateETag: 'AQAAAAAAAAAY' }],
  ];

  it.each(jobChanges)('closes open consent when Cedar shows %s', async (_, fields) => {
    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    const show = await mount();
    fireEvent.click(markReady('Cedar'));
    expect(await screen.findByText('Material mismatch on Cedar')).toBeVisible();
    await show([{ ...cedar, ...fields }, birch]);
    await waitFor(() => expect(consent()).toBeNull());
    expect(markReady('Cedar')).toBeEnabled();
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it.each(jobChanges)('keeps a late challenge closed after Cedar shows %s', async (_, fields) => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    const show = await mount();
    fireEvent.click(markReady('Cedar'));
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    await show([{ ...cedar, ...fields }, birch]);
    await act(async () => answer(challengeFor(cedar)));
    await act(() => new Promise(resolve => setTimeout(resolve, 0)));
    expect(consent()).toBeNull();
    expect(toast.warning).not.toHaveBeenCalled();
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it.each([
    ['the sent revision', false, false],
    ['the challenge revision', true, false],
    ['the sent revision before the next render', false, true],
  ] as const)('rejects a held challenge after another dispatch revision returns to %s', async (_, own, batched) => {
    const challenged = { ...cedar, dispatchStateETag: 'AQAAAAAAAAAZ' };
    const withdrawn = { ...cedar, dispatchStateETag: 'AQAAAAAAAAAY' };
    const restored = own ? challenged : cedar;
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    const show = await mount();
    fireEvent.click(markReady('Cedar'));
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    if (batched) {
      for (const row of [withdrawn, restored]) {
        client.setQueryData(['auto-dispatch', 'global-status'], { globalEnabled: true, printers: [row, birch] });
      }
    } else {
      await show([withdrawn, birch]);
      await show([restored, birch]);
    }
    await act(async () => answer(challengeFor(challenged)));
    await act(() => new Promise(resolve => setTimeout(resolve, 0)));
    expect(consent()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();

    readyPost.mockResolvedValueOnce(challengeFor(restored));
    fireEvent.click(markReady('Cedar'));
    expect(await screen.findByText('Material mismatch on Cedar')).toBeVisible();
    expect(readyPost).toHaveBeenLastCalledWith('p', restored.dispatchStateETag);
  });

  it.each(['independent', 'own'])('tracks the %s revision between the Ready reply and the dialog commit', async source => {
    const challenged = { ...cedar, dispatchStateETag: 'AQAAAAAAAAAZ' };
    const interim = source === 'own' ? challenged : { ...cedar, dispatchStateETag: 'AQAAAAAAAAAY' };
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    await mount();
    fireEvent.click(markReady('Cedar'));
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    await act(async () => {
      // Drain the reply continuation while act holds the dialog's first render.
      answer(challengeFor(challenged));
      await new Promise(resolve => setTimeout(resolve, 0));
      expect(client.isMutating()).toBe(0);
      expect(consent()).toBeNull();
      for (const row of [interim, cedar]) {
        client.setQueryData(['auto-dispatch', 'global-status'], { globalEnabled: true, printers: [row, birch] });
      }
    });
    if (source === 'independent') {
      expect(consent()).toBeNull();
      expect(readyPost).toHaveBeenCalledOnce();
      readyPost.mockResolvedValueOnce(challengeFor(challenged));
      fireEvent.click(markReady('Cedar'));
    }
    readyPost.mockResolvedValueOnce({ status: printing(cedar), nextJob: challengeFor(cedar).nextJob, dispatchInitiated: true });
    fireEvent.click(await screen.findByRole('button', { name: 'Confirm and Dispatch Anyway' }));
    await waitFor(() => expect(readyPost).toHaveBeenLastCalledWith(
      'p', challenged.dispatchStateETag, true, cedar.nextJobETag, 'AQAAAAAAAAAJ',
    ));
    expect(readyPost).toHaveBeenCalledTimes(source === 'own' ? 2 : 3);
  });

  it('accepts a held challenge after its own revision and the sent revision alternate', async () => {
    const challenged = { ...cedar, dispatchStateETag: 'AQAAAAAAAAAZ' };
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }))
      .mockResolvedValueOnce({ status: challenged, nextJob: challengeFor(cedar).nextJob, dispatchInitiated: true });
    const show = await mount();
    fireEvent.click(markReady('Cedar'));
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    await show([challenged, { ...birch, dispatchStateETag: 'AQAAAAAAAAAY' }]);
    await show([{ ...cedar, queueDepth: 2 }, birch]);
    await act(async () => answer(challengeFor(challenged)));
    fireEvent.click(await screen.findByRole('button', { name: 'Confirm and Dispatch Anyway' }));
    await waitFor(() => expect(readyPost).toHaveBeenNthCalledWith(
      2, 'p', challenged.dispatchStateETag, true, cedar.nextJobETag, 'AQAAAAAAAAAJ',
    ));
  });

  it.each(['before click', 'after click'])('retires consent across a batched dispatch revision round trip %s', async when => {
    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    await mount();
    fireEvent.click(markReady('Cedar'));
    const button = await screen.findByRole('button', { name: 'Confirm and Dispatch Anyway' });
    await act(async () => {
      if (when === 'after click') fireEvent.click(button);
      for (const row of [{ ...cedar, dispatchStateETag: 'AQAAAAAAAAAY' }, cedar]) {
        client.setQueryData(['auto-dispatch', 'global-status'], { globalEnabled: true, printers: [row, birch] });
      }
      if (when === 'before click') fireEvent.click(button);
    });
    await act(() => new Promise(resolve => setTimeout(resolve, 0)));
    expect(readyPost).toHaveBeenCalledOnce();
    expect(consent()).toBeNull();
    expect(toast.error).not.toHaveBeenCalled();
  });

  // Query observers hear about a newer status a task after it is cached, so a click can still reach the
  // consent rendered for the older one.
  const clickBeforeRender = async (next: Refresh) => {
    const button = consent()!;
    if ('reject' in next) {
      vi.mocked(getAutoDispatchStatus).mockRejectedValueOnce(next.reject);
      await client.refetchQueries({ queryKey: ['auto-dispatch', 'global-status'] }).catch(() => undefined);
    } else {
      client.setQueryData<AutoDispatchGlobalStatus>(['auto-dispatch', 'global-status'], { globalEnabled: true, printers: [...next] });
    }
    expect(button).toBeInTheDocument();
    fireEvent.click(button);
  };

  it.each([
    ['a new revision before the observer commits', [{ ...cedar, dispatchStateETag: 'AQAAAAAAAAAY' }, birch], true],
    ['a new revision after the click', [{ ...cedar, dispatchStateETag: 'AQAAAAAAAAAY' }, birch], false],
    ['a replacement after the click', [{ ...cedar, nextJobId: 'replacement' }, birch], false],
    ['a removed row after the click', [birch], false],
    ['an already-ready row after the click', [{ ...cedar, isReady: true }, birch], false],
  ] as const)('checks the cached offer at override send: %s', async (_, rows, holdObserver) => {
    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    await mount();
    fireEvent.click(markReady('Cedar'));
    await screen.findByText('Material mismatch on Cedar');
    const button = consent()!;
    const update = () => client.setQueryData<AutoDispatchGlobalStatus>(
      ['auto-dispatch', 'global-status'], { globalEnabled: true, printers: [...rows] },
    );
    const notifications: (() => void)[] = [];
    if (holdObserver) notifyManager.setScheduler(callback => notifications.push(callback));
    try {
      if (holdObserver) update();
      expect(button).toBeInTheDocument();
      fireEvent.click(button);
      if (!holdObserver) update();
      await act(() => new Promise(resolve => setTimeout(resolve, 0)));
      expect(readyPost).toHaveBeenCalledOnce();
    } finally {
      if (holdObserver) {
        notifyManager.setScheduler(defaultScheduler);
        await act(async () => { notifications.forEach(notify => notify()); });
      }
    }
    await waitFor(() => expect(consent()).toBeNull());
    expect(readyPost).toHaveBeenCalledOnce();
    expect(toast.error).not.toHaveBeenCalled();
    expect(toast.success).not.toHaveBeenCalled();
  });

  it('rechecks membership of the active dashboard filter before dispatching an override', async () => {
    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    await mount();
    fireEvent.click(screen.getByRole('radio', { name: /Queued Jobs/ }));
    fireEvent.click(markReady('Cedar'));
    await screen.findByText('Material mismatch on Cedar');
    fireEvent.click(consent()!);
    client.setQueryData<AutoDispatchGlobalStatus>(['auto-dispatch', 'global-status'], {
      globalEnabled: true, printers: [{ ...cedar, queueDepth: 0 }, birch],
    });
    await waitFor(() => expect(consent()).toBeNull());
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it.each([
    ...jobChanges.map(([name, fields]): [string, Refresh] => [`shows ${name}`, [{ ...cedar, ...fields }, birch]]),
    ...leave,
  ])('sends no override for consent clicked as Cedar %s', async (_, next) => {
    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    await mount();
    fireEvent.click(markReady('Cedar'));
    expect(await screen.findByText('Material mismatch on Cedar')).toBeVisible();
    await clickBeforeRender(next);
    await act(() => new Promise(resolve => setTimeout(resolve, 0)));
    await act(() => new Promise(resolve => setTimeout(resolve, 0)));
    expect(readyPost).toHaveBeenCalledOnce();
    expect(consent()).toBeNull();
  });

  it.each([
    ['its unrelated updates', cedar, { queueDepth: 2, attentionMessage: 'Check the spool' }],
    ['the challenge revision', { ...cedar, dispatchStateETag: 'AQAAAAAAAAAZ' }, { dispatchStateETag: 'AQAAAAAAAAAZ' }],
  ] as const)('sends the override for consent clicked as Cedar shows %s', async (_, offered, fields) => {
    readyPost.mockResolvedValueOnce(challengeFor(offered))
      .mockResolvedValueOnce({ status: offered, dispatchInitiated: true, filamentOverrideApplied: true,
        nextJob: challengeFor(offered).nextJob });
    await mount();
    fireEvent.click(markReady('Cedar'));
    expect(await screen.findByText('Material mismatch on Cedar')).toBeVisible();
    await clickBeforeRender([{ ...cedar, ...fields }, { ...birch, nextJobId: 'k2' }]);
    await waitFor(() => expect(readyPost).toHaveBeenCalledTimes(2));
    expect(readyPost).toHaveBeenLastCalledWith('p', offered.dispatchStateETag, true, cedar.nextJobETag, 'AQAAAAAAAAAJ');
  });

  it('keeps Cedar consent through its unrelated updates and a new job on Birch', async () => {
    readyPost.mockResolvedValueOnce(challengeFor(cedar))
      .mockResolvedValueOnce({ status: cedar, dispatchInitiated: true, filamentOverrideApplied: true,
        nextJob: challengeFor(cedar).nextJob });
    const show = await mount();
    fireEvent.click(markReady('Cedar'));
    expect(await screen.findByText('Material mismatch on Cedar')).toBeVisible();
    await show([{ ...cedar, queueDepth: 2, attentionMessage: 'Check the spool' }, { ...birch, nextJobId: 'k2' }]);
    expect(screen.getByText('Material mismatch on Cedar')).toBeVisible();
    fireEvent.click(consent()!);
    await waitFor(() => expect(readyPost).toHaveBeenCalledTimes(2));
    expect(readyPost).toHaveBeenLastCalledWith('p', cedar.dispatchStateETag, true, cedar.nextJobETag, 'AQAAAAAAAAAJ');
  });

  // The dashboard's own request is held to the same printer snapshot as the cards: a newer live job
  // report keeps its answer out of both dispatch caches, not only out of optimistic feedback.
  it.each(['unchanged', 'live job', 'removed', 'removed before send'])('applies a held dispatch answer only to a current Cedar row: %s', async change => {
    const idle: PrinterStatusUpdate = { id: 'p', isOnline: true, state: 'Idle' };
    const report = (next: PrinterStatusUpdate) => {
      recordPrinterJobFrame(next, lastStatus('p'));
      lastStatus.mockReturnValue(next);
    };
    report(idle);
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    const show = await mount();
    // Layout's useAllAutoDispatchStatuses seeds individual entries but does not evict removed rows.
    client.setQueryData(['auto-dispatch', 'status', 'p'], cedar);
    fireEvent.click(markReady('Cedar'));
    if (change === 'removed before send') {
      client.setQueryData(['auto-dispatch', 'global-status'], { globalEnabled: true, printers: [birch] });
    }
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    const answered = { ...printing(cedar), dispatchStateETag: 'AQAAAAAAAAAM' };
    // Logs every cache update carrying the answer, including one the post-request refresh would overwrite.
    const written: unknown[] = [];
    client.getQueryCache().subscribe(event => {
      if (event.type !== 'updated') return;
      const data = event.query.state.data as Partial<AutoDispatchGlobalStatus & AutoDispatchDetailedStatus> | undefined;
      const row = data?.printers?.find(status => status.printerId === 'p') ?? (data?.printerId === 'p' ? data : undefined);
      if (row?.dispatchStateETag === answered.dispatchStateETag) written.push(event.query.queryKey);
    });
    if (change === 'live job') report({ ...idle, state: 'Printing', jobName: 'other.gcode', progress: 12 });
    if (change === 'removed') await show([birch]);
    vi.mocked(getAutoDispatchStatus).mockReturnValue(new Promise(() => {}));
    vi.mocked(getPrinterDispatchStatus).mockReturnValue(new Promise(() => {}));
    await act(async () => answer({ status: answered, nextJob: challengeFor(cedar).nextJob, dispatchInitiated: true }));
    await act(() => new Promise(resolve => setTimeout(resolve, 0)));
    if (change !== 'unchanged') {
      expect(written).toEqual([]);
      if (change !== 'live job') {
        expect(screen.queryByRole('heading', { name: 'Cedar' })).toBeNull();
        expect(client.getQueryData(['auto-dispatch', 'status', 'p'])).toEqual(cedar);
      }
      expect(toast.info).toHaveBeenCalledWith('Dispatch was requested for "PETG part". Cedar has a newer status.');
      expect(toast.success).not.toHaveBeenCalled();
    } else {
      expect(written).toEqual(expect.arrayContaining([['auto-dispatch', 'status', 'p'], ['auto-dispatch', 'global-status']]));
      expect(toast.success).toHaveBeenCalledWith('Dispatching "PETG part" to Cedar');
    }
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it('moves keyboard focus to Cedar actions when its consent closes because printing started', async () => {
    const user = userEvent.setup();
    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    const show = await mount();
    act(() => markReady('Cedar').focus());
    await user.keyboard('{Enter}');
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog).toContainElement(document.activeElement as HTMLElement));
    await show([printing(cedar), birch]);
    await waitFor(() => expect(screen.getByRole('group', { name: 'Cedar actions' })).toHaveFocus());
    expect(consent()).toBeNull();
  });

  it.each([
    // Switching auto-dispatch off resets a printer awaiting a clear bed...
    ['resets Cedar', { ...cedar, enabled: false, state: 'None' as const }],
    // ...though a dispatch recovery or model defaults can leave it awaiting one.
    ['leaves Cedar awaiting a clear bed', { ...cedar, enabled: false }],
  ])('moves keyboard focus to Cedar actions when switching auto-dispatch off %s and closes its consent', async (_, off) => {
    const user = userEvent.setup();
    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    const show = await mount();
    act(() => markReady('Cedar').focus());
    await user.keyboard('{Enter}');
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog).toContainElement(document.activeElement as HTMLElement));
    await show([off, birch]);
    await waitFor(() => expect(screen.getByRole('group', { name: 'Cedar actions' })).toHaveFocus());
    expect(consent()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it.each([
    ['a filter hides Cedar while Birch still matches', /^Attention/, [printing(cedar), birch], [cedar, birch]],
    ['a filter leaves no printer to show', /^Attention/, [printing(cedar), printing(birch)], [cedar, birch]],
    ['Cedar leaves the dashboard', null, [birch], [cedar, birch]],
    ['the last printer leaves the dashboard', null, [], [cedar]],
  ] as const)('moves keyboard focus to the printers region when its consent closes because %s', async (_, filter, away, initial) => {
    const user = userEvent.setup();
    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    const show = await mount(initial);
    if (filter) fireEvent.click(screen.getByRole('radio', { name: filter }));
    act(() => markReady('Cedar').focus());
    await user.keyboard('{Enter}');
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog).toContainElement(document.activeElement as HTMLElement));
    await show([...away]);
    expect(screen.queryByRole('heading', { name: 'Cedar' })).toBeNull();
    await waitFor(() => expect(screen.getByRole('region', { name: 'Printers' })).toHaveFocus());
    expect(consent()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it('moves keyboard focus to the status error when a failed refresh closes Cedar consent', async () => {
    const user = userEvent.setup();
    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    const show = await mount();
    act(() => markReady('Cedar').focus());
    await user.keyboard('{Enter}');
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog).toContainElement(document.activeElement as HTMLElement));
    await show(unavailable);
    const failure = screen.getByText('Failed to load auto-dispatch status: Auto-dispatch status is temporarily unavailable');
    await waitFor(() => expect(failure).toHaveFocus());
    expect(consent()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it('leaves focus alone when a failed refresh replaces the dashboard without open consent', async () => {
    const show = await mount();
    act(() => markReady('Cedar').focus());
    await show({ reject: new Error('Network Error') });
    const failure = screen.getByText('Failed to load auto-dispatch status: Network Error');
    await act(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
    expect(failure).not.toHaveFocus();
    expect(document.body).toHaveFocus();
    expect(readyPost).not.toHaveBeenCalled();
  });

  it('reports a refused override when Cedar was switched off before the dashboard saw it', async () => {
    const detail =
      'Auto-dispatch is off for Cedar, so no job was started. Start the next job manually, or turn auto-dispatch on for this printer.';
    const refusal: ApiError = {
      message: detail, statusCode: 400, details: 'auto_dispatch_disabled', isAxiosError: true,
      data: { error: 'auto_dispatch_disabled', detail },
    };
    readyPost.mockResolvedValueOnce(challengeFor(cedar)).mockRejectedValueOnce(refusal);
    await mount();
    fireEvent.click(markReady('Cedar'));
    expect(await screen.findByText('Material mismatch on Cedar')).toBeVisible();
    fireEvent.click(consent()!);
    await waitFor(() => expect(toast.error).toHaveBeenCalledExactlyOnceWith(detail));
    await waitFor(() => expect(consent()).toBeNull());
    expect(readyPost).toHaveBeenCalledTimes(2);
    expect(readyPost).toHaveBeenLastCalledWith('p', cedar.dispatchStateETag, true, cedar.nextJobETag, 'AQAAAAAAAAAJ');
    expect(markPrinterBedClear).not.toHaveBeenCalled();
    expect(toast.success).not.toHaveBeenCalled();
  });

  it.each([
    'prompt disable', 'later disable', 'later error',
  ])('limits focus recovery after a refusal and an intervening enabled read: %s', async outcome => {
    const user = userEvent.setup();
    const detail =
      'Auto-dispatch is off for Cedar, so no job was started. Start the next job manually, or turn auto-dispatch on for this printer.';
    const refusal: ApiError = {
      message: detail, statusCode: 400, details: 'auto_dispatch_disabled', isAxiosError: true,
      data: { error: 'auto_dispatch_disabled', detail },
    };
    let rows = [cedar, birch];
    const releaseStatus: ((status: AutoDispatchGlobalStatus) => void)[] = [];
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    vi.mocked(getAutoDispatchStatus).mockImplementation(async () => ({ globalEnabled: true, printers: [...rows] }));
    vi.mocked(getPrinterDispatchStatus).mockImplementation(async id => rows.find(row => row.printerId === id) ?? cedar);
    readyPost.mockResolvedValueOnce(challengeFor(cedar)).mockRejectedValueOnce(refusal);
    render(<QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>);
    await screen.findByRole('heading', { name: 'Birch' });

    act(() => markReady('Cedar').focus());
    await user.keyboard('{Enter}');
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog).toContainElement(document.activeElement as HTMLElement));
    await screen.findByText('Material mismatch on Cedar');
    await waitFor(() => expect(getAutoDispatchStatus).toHaveBeenCalled());

    const readsBeforeRefusal = vi.mocked(getAutoDispatchStatus).mock.calls.length;
    vi.mocked(getAutoDispatchStatus).mockImplementation(() => new Promise(resolve => { releaseStatus.push(resolve); }));
    await user.click(screen.getByRole('button', { name: 'Confirm and Dispatch Anyway' }));
    await waitFor(() => expect(toast.error).toHaveBeenCalledExactlyOnceWith(detail));
    await waitFor(() => expect(dialog).not.toBeInTheDocument());
    await waitFor(() => expect(getAutoDispatchStatus).toHaveBeenCalledTimes(readsBeforeRefusal + 1));
    expect(readyPost).toHaveBeenCalledTimes(2);
    expect(markPrinterBedClear).not.toHaveBeenCalled();

    await act(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
    await act(async () => releaseStatus[0]({ globalEnabled: true, printers: rows }));
    await settle();
    expect(markReady('Cedar')).toBeEnabled();

    if (outcome !== 'prompt disable') {
      // The operator leaves focus on the page without a focusin elsewhere. The next regular
      // poll, a full polling interval after the enabled answer, is not part of this refusal.
      act(() => (document.activeElement as HTMLElement).blur());
      expect(document.body).toHaveFocus();
      const later = vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 10_000);
      try {
        if (outcome === 'later error') vi.mocked(getAutoDispatchStatus).mockRejectedValueOnce(apiFailure);
        else serve([{ ...cedar, enabled: false }, birch]);
        await act(async () => { await client.refetchQueries({ queryKey: ['auto-dispatch', 'global-status'] }); });
        await settle();
        if (outcome === 'later error') expect(screen.getByText(/Failed to load auto-dispatch status/)).toBeVisible();
        else expect(markReady('Cedar')).toBeDisabled();
        expect(document.body).toHaveFocus();
        expect(readyPost).toHaveBeenCalledTimes(2);
        expect(markPrinterBedClear).not.toHaveBeenCalled();
      } finally {
        later.mockRestore();
      }
      return;
    }

    // Chromium restores focus to Mark Ready for one frame, then native disabled-state
    // fixup blurs it when the authoritative read marks auto-dispatch off.
    act(() => markReady('Cedar').focus());
    expect(markReady('Cedar')).toHaveFocus();
    act(() => {
      document.body.tabIndex = -1;
      document.body.focus();
      document.body.removeAttribute('tabindex');
    });
    expect(document.body).toHaveFocus();
    rows = [{ ...cedar, enabled: false }, birch];
    const readsBeforeDisable = vi.mocked(getAutoDispatchStatus).mock.calls.length;
    vi.mocked(getAutoDispatchStatus).mockImplementation(() => new Promise(resolve => { releaseStatus.push(resolve); }));
    act(() => { void client.refetchQueries({ queryKey: ['auto-dispatch', 'global-status'] }); });
    await waitFor(() => expect(getAutoDispatchStatus).toHaveBeenCalledTimes(readsBeforeDisable + 1));
    await act(async () => releaseStatus[1]({ globalEnabled: true, printers: rows }));
    await waitFor(() => expect(markReady('Cedar')).toBeDisabled());
    await waitFor(() => expect(screen.getByRole('group', { name: 'Cedar actions' })).toHaveFocus());
    expect(readyPost).toHaveBeenCalledTimes(2);
  });

  it('does not redirect focus when the operator moves to Birch while Cedar refusal refresh is held', async () => {
    const user = userEvent.setup();
    const detail =
      'Auto-dispatch is off for Cedar, so no job was started. Start the next job manually, or turn auto-dispatch on for this printer.';
    const refusal: ApiError = {
      message: detail, statusCode: 400, details: 'auto_dispatch_disabled', isAxiosError: true,
      data: { error: 'auto_dispatch_disabled', detail },
    };
    let rows = [cedar, birch];
    let releaseStatus!: (status: AutoDispatchGlobalStatus) => void;
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    vi.mocked(getAutoDispatchStatus).mockImplementation(async () => ({ globalEnabled: true, printers: [...rows] }));
    vi.mocked(getPrinterDispatchStatus).mockImplementation(async id => rows.find(row => row.printerId === id) ?? cedar);
    readyPost.mockResolvedValueOnce(challengeFor(cedar)).mockRejectedValueOnce(refusal);
    render(<QueryClientProvider client={client}><MemoryRouter><AutoDispatchDashboardPage /></MemoryRouter></QueryClientProvider>);
    await screen.findByRole('heading', { name: 'Birch' });

    act(() => markReady('Cedar').focus());
    await user.keyboard('{Enter}');
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog).toContainElement(document.activeElement as HTMLElement));
    await screen.findByText('Material mismatch on Cedar');
    await waitFor(() => expect(getAutoDispatchStatus).toHaveBeenCalled());

    const readsBeforeRefusal = vi.mocked(getAutoDispatchStatus).mock.calls.length;
    vi.mocked(getAutoDispatchStatus).mockImplementation(() => new Promise(resolve => { releaseStatus = resolve; }));
    await user.click(screen.getByRole('button', { name: 'Confirm and Dispatch Anyway' }));
    await waitFor(() => expect(toast.error).toHaveBeenCalledExactlyOnceWith(detail));
    await waitFor(() => expect(dialog).not.toBeInTheDocument());
    await waitFor(() => expect(getAutoDispatchStatus).toHaveBeenCalledTimes(readsBeforeRefusal + 1));

    const birchToggle = screen.getByRole('button', { name: 'Auto-dispatch On/Off for Birch' });
    act(() => birchToggle.focus());
    rows = [{ ...cedar, enabled: false }, birch];
    await act(async () => releaseStatus({ globalEnabled: true, printers: rows }));
    await waitFor(() => expect(markReady('Cedar')).toBeDisabled());
    expect(birchToggle).toHaveFocus();
    expect(readyPost).toHaveBeenCalledTimes(2);
  });

  it('moves keyboard focus to the status error when the read after a refused override fails', async () => {
    const user = userEvent.setup();
    const detail =
      'Auto-dispatch is off for Cedar, so no job was started. Start the next job manually, or turn auto-dispatch on for this printer.';
    const refusal: ApiError = {
      message: detail, statusCode: 400, details: 'auto_dispatch_disabled', isAxiosError: true,
      data: { error: 'auto_dispatch_disabled', detail },
    };
    readyPost.mockResolvedValueOnce(challengeFor(cedar)).mockRejectedValueOnce(refusal);
    await mount();
    act(() => markReady('Cedar').focus());
    await user.keyboard('{Enter}');
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog).toContainElement(document.activeElement as HTMLElement));
    await screen.findByText('Material mismatch on Cedar');

    // The fresh read the refusal requests fails after the close frame, once Cedar's Mark Ready has focus again;
    // the error then replaces it.
    const readsBeforeRefusal = vi.mocked(getAutoDispatchStatus).mock.calls.length;
    let failStatus!: (reason: unknown) => void;
    vi.mocked(getAutoDispatchStatus).mockImplementation(() => new Promise((_, reject) => { failStatus = reject; }));
    await user.click(screen.getByRole('button', { name: 'Confirm and Dispatch Anyway' }));
    await waitFor(() => expect(toast.error).toHaveBeenCalledExactlyOnceWith(detail));
    await waitFor(() => expect(dialog).not.toBeInTheDocument());
    await waitFor(() => expect(getAutoDispatchStatus).toHaveBeenCalledTimes(readsBeforeRefusal + 1));
    await act(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
    act(() => markReady('Cedar').focus());
    expect(markReady('Cedar')).toHaveFocus();
    // The refusal's own read can take longer than the polling interval.
    const later = vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 10_000);
    try {
      await act(async () => failStatus(apiFailure));
      const failure = await screen.findByText('Failed to load auto-dispatch status: Auto-dispatch status is temporarily unavailable');
      await waitFor(() => expect(failure).toHaveFocus());
    } finally {
      later.mockRestore();
    }
    expect(getAutoDispatchStatus).toHaveBeenCalledTimes(readsBeforeRefusal + 1);
    expect(readyPost).toHaveBeenCalledTimes(2);
    expect(readyPost).toHaveBeenLastCalledWith('p', cedar.dispatchStateETag, true, cedar.nextJobETag, 'AQAAAAAAAAAJ');
    expect(markPrinterBedClear).not.toHaveBeenCalled();
  });

  it.each([
    ['focus fell to the page', false],
    ['the operator moved to Birch', true],
  ])('keeps the printers-region fallback when another update commits before the close frame (%s)', async (_, moved) => {
    const user = userEvent.setup();
    readyPost.mockResolvedValueOnce(challengeFor(cedar));
    const show = await mount();
    fireEvent.click(screen.getByRole('radio', { name: /^Attention/ }));
    act(() => markReady('Cedar').focus());
    await user.keyboard('{Enter}');
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog).toContainElement(document.activeElement as HTMLElement));

    // Hold animation frames so a second status snapshot commits before the close frame runs.
    const frames = new Map<number, FrameRequestCallback>();
    let nextFrame = 0;
    const raf = vi.spyOn(window, 'requestAnimationFrame').mockImplementation(callback => {
      frames.set(++nextFrame, callback);
      return nextFrame;
    });
    const caf = vi.spyOn(window, 'cancelAnimationFrame').mockImplementation(id => { frames.delete(id); });
    let birchToggle: HTMLElement | undefined;
    try {
      await show([printing(cedar), birch]);
      expect(consent()).toBeNull();
      expect(screen.queryByRole('heading', { name: 'Cedar' })).toBeNull();
      await show([printing(cedar), { ...birch, queueDepth: 2 }]);
      if (moved) {
        birchToggle = screen.getByRole('button', { name: 'Auto-dispatch On/Off for Birch' });
        act(() => birchToggle!.focus());
      }
      act(() => {
        const queued = [...frames.values()];
        frames.clear();
        queued.forEach(callback => callback(performance.now()));
      });
    } finally {
      raf.mockRestore();
      caf.mockRestore();
    }
    if (birchToggle) {
      expect(birchToggle).toHaveFocus();
    } else {
      await waitFor(() => expect(screen.getByRole('region', { name: 'Printers' })).toHaveFocus());
    }
    expect(readyPost).toHaveBeenCalledOnce();
  });

  const dispatched = (row: AutoDispatchDetailedStatus): AutoDispatchReadyResult => ({
    status: printing(row), dispatchInitiated: true, filamentOverrideApplied: true,
    nextJob: { id: row.nextJobId ?? '', name: 'PETG part', jobKind: 'Standard', jobETag: row.nextJobETag ?? '' },
  });
  // Serves later status reads from these rows and settles each read before the next step.
  const serve = (rows: readonly AutoDispatchDetailedStatus[]) =>
    vi.mocked(getAutoDispatchStatus).mockImplementation(async () => ({ globalEnabled: true, printers: [...rows] }));
  const settle = () => act(() => new Promise(resolve => setTimeout(resolve, 0)));
  const push = (rows: readonly AutoDispatchDetailedStatus[]) => act(() => {
    client.setQueryData<AutoDispatchGlobalStatus>(['auto-dispatch', 'global-status'], { globalEnabled: true, printers: [...rows] });
  });

  it.each([
    ['the override starts Cedar printing', true],
    ['Cedar starts printing elsewhere', false],
  ])('keeps keyboard focus on Cedar actions when updates commit before the close frame after %s', async (_, override) => {
    const user = userEvent.setup();
    readyPost.mockResolvedValueOnce(challengeFor(cedar)).mockResolvedValueOnce(dispatched(cedar));
    const show = await mount();
    act(() => markReady('Cedar').focus());
    await user.keyboard('{Enter}');
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog).toContainElement(document.activeElement as HTMLElement));

    const frames = new Map<number, FrameRequestCallback>();
    let nextFrame = 0;
    const raf = vi.spyOn(window, 'requestAnimationFrame').mockImplementation(callback => {
      frames.set(++nextFrame, callback);
      return nextFrame;
    });
    const caf = vi.spyOn(window, 'cancelAnimationFrame').mockImplementation(id => { frames.delete(id); });
    try {
      if (override) {
        serve([printing(cedar), birch]);
        const reads = vi.mocked(getAutoDispatchStatus).mock.calls.length;
        await user.click(screen.getByRole('button', { name: 'Confirm and Dispatch Anyway' }));
        await waitFor(() => expect(consent()).toBeNull());
        // The refresh the dispatch requests lands before the close frame.
        await waitFor(() => expect(getAutoDispatchStatus).toHaveBeenCalledTimes(reads + 1));
        await settle();
      } else {
        await show([printing(cedar), birch]);
        expect(consent()).toBeNull();
      }
      // A server push for the same dispatch commits before the frame too.
      push([printing(cedar), { ...birch, queueDepth: 2 }]);
      await settle();
      expect(document.body).toHaveFocus();
      act(() => {
        const queued = [...frames.values()];
        frames.clear();
        queued.forEach(callback => callback(performance.now()));
      });
    } finally {
      raf.mockRestore();
      caf.mockRestore();
    }
    await waitFor(() => expect(screen.getByRole('group', { name: 'Cedar actions' })).toHaveFocus());
    expect(readyPost).toHaveBeenCalledTimes(override ? 2 : 1);
    if (override) {
      expect(readyPost).toHaveBeenLastCalledWith('p', cedar.dispatchStateETag, true, cedar.nextJobETag, 'AQAAAAAAAAAJ');
    }
    expect(markPrinterBedClear).not.toHaveBeenCalled();
  });

  it.each([
    ['is cancelled', false],
    ['dispatches Cedar', true],
  ])('does not move focus to Cedar actions later once consent that %s has closed', async (_, override) => {
    const user = userEvent.setup();
    readyPost.mockResolvedValueOnce(challengeFor(cedar)).mockResolvedValueOnce(dispatched(cedar));
    await mount();
    act(() => markReady('Cedar').focus());
    await user.keyboard('{Enter}');
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog).toContainElement(document.activeElement as HTMLElement));
    const cedarNow = override ? printing(cedar) : cedar;
    serve([cedarNow, birch]);
    if (override) {
      await user.click(screen.getByRole('button', { name: 'Confirm and Dispatch Anyway' }));
      await waitFor(() => expect(screen.getByRole('group', { name: 'Cedar actions' })).toHaveFocus());
    } else {
      await user.keyboard('{Escape}');
      await waitFor(() => expect(markReady('Cedar')).toHaveFocus());
    }
    expect(consent()).toBeNull();

    // A click on the page background leaves focus on the page without a focusin.
    act(() => (document.activeElement as HTMLElement).blur());
    expect(document.body).toHaveFocus();
    // Much later, someone else switches Cedar off.
    push([{ ...cedarNow, enabled: false }, birch]);
    await settle();
    await act(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
    expect(document.body).toHaveFocus();
    expect(readyPost).toHaveBeenCalledTimes(override ? 2 : 1);
    expect(markPrinterBedClear).not.toHaveBeenCalled();
  });
});
