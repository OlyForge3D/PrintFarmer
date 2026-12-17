import '@testing-library/jest-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { useEffect, useState } from 'react';
import { flushSync } from 'react-dom';
import { MemoryRouter } from 'react-router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { AutoDispatchDashboardPage } from '@/features/auto-dispatch/pages/AutoDispatchDashboardPage';
import { apiClient, type QueueJobRevisions } from '@/services/api';
import {
  acknowledgeBedClearAndStart, confirmAutoDispatchReady, getAutoDispatchStatus, getPrinterDispatchStatus,
} from '@/services/api/autoDispatchApi';
import type { AutoDispatchDetailedStatus, AutoDispatchReadyResult } from '@/types/api';
import { toast } from 'sonner';

vi.mock('@/services/api', () => ({ apiClient: { getQueueJob: vi.fn() } }));
vi.mock('@/services/api/autoDispatchApi', () => ({
  acknowledgeBedClearAndStart: vi.fn(),
  confirmAutoDispatchReady: vi.fn(),
  getAutoDispatchStatus: vi.fn(),
  getPrinterDispatchStatus: vi.fn(),
}));
vi.mock('sonner', () => ({ toast: { success: vi.fn(), info: vi.fn(), error: vi.fn(), warning: vi.fn() } }));
vi.mock('@/services/printer-signalr', () => ({
  printerSignalRService: { connect: vi.fn(), onAutoDispatchStateChanged: () => () => {} },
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
const post = vi.mocked(acknowledgeBedClearAndStart);
const readJob = vi.mocked(apiClient.getQueueJob);
const ready = () => screen.queryByRole('button', { name: 'Mark Ready' });

async function observeActive(state: 'Printing' | 'Paused' = 'Printing') {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  let row = initial;
  vi.mocked(getAutoDispatchStatus).mockImplementation(async () => ({ globalEnabled: true, printers: [row] }));
  vi.mocked(getPrinterDispatchStatus).mockImplementation(async () => row);
  post.mockRejectedValue({ statusCode: 408 });
  readJob.mockResolvedValueOnce({ ...queued, status: state, rowVersion: 'AQAAAAAAAAAC', dispatchStateRowVersion: initial.dispatchStateETag })
    .mockResolvedValue({
      ...queued,
      // ExternalControlOwnership is terminal after Abort but retains its Accepted outcome.
      dispatchResult: {
        attemptId: 'e51536a0-f513-4b84-93e0-94a849254c83', attemptNumber: 1,
        outcome: 'Accepted', requiresReconciliation: false, isRetryable: false,
        backendAcceptedAtUtc: '2026-12-16T21:00:00Z',
        jobRevision: queued.rowVersion, dispatchStateRevision: queued.dispatchStateRowVersion,
      },
    });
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
    await act(async () => finish(queued));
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
    readJob.mockRejectedValueOnce({ statusCode: 403 }).mockResolvedValueOnce({ ...queued, dispatchStateRowVersion: 'd1' });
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
    { dispatchResult: { outcome: 'Unknown' as const, requiresReconciliation: true, isRetryable: false } },
  ])('keeps uncertain evidence read-only: %j', async change => {
    const show = await observeActive();
    readJob.mockResolvedValueOnce({ ...queued, ...change });
    await show(requeued);
    expect(await screen.findByRole('button', { name: 'Check again for Cedar' })).toBeEnabled();
    expect(ready()).toBeNull();
    expect(post).toHaveBeenCalledTimes(1);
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
    readJob.mockResolvedValueOnce({ ...queued, status });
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
    await act(async () => finish(queued));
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
    await act(async () => finish(queued));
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
