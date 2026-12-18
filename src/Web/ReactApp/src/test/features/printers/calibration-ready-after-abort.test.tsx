import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { DetailedPrinterCard } from '@/features/printers/components/DetailedPrinterCard';
import { PrinterFocusView } from '@/features/printers/components/PrinterFocusView';
import { __resetAutoDispatchGlobalStatusSingleFlightForTests } from '@/features/printers/hooks/useAutoDispatch';
import { apiClient, type QueueJobRevisions } from '@/services/api';
import {
  acknowledgeBedClearAndStart, confirmAutoDispatchReady, getAutoDispatchStatus, getPrinterDispatchStatus, markPrinterBedClear,
} from '@/services/api/autoDispatchApi';
import {
  PrinterBackend, type AutoDispatchDetailedStatus, type AutoDispatchGlobalStatus, type AutoDispatchReadyResult,
  type AutoDispatchStatus,
} from '@/types/api';
import type { PrinterDisplay } from '@/common/hooks/usePrinterDisplay';

const hasPermission = vi.hoisted(() => vi.fn<(resource: string, action: string) => boolean>());
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission }) }));
vi.mock('@/services/api', () => ({ apiClient: { getQueueJob: vi.fn(), get: vi.fn().mockResolvedValue({ data: {} }) } }));
vi.mock('@/services/api/autoDispatchApi', () => ({
  acknowledgeBedClearAndStart: vi.fn(), confirmAutoDispatchReady: vi.fn(), getAutoDispatchStatus: vi.fn(),
  getPrinterDispatchStatus: vi.fn(), markPrinterBedClear: vi.fn(),
}));
vi.mock('@/services/printer-signalr', () => ({
  printerSignalRService: { connect: vi.fn(), onAutoDispatchStateChanged: () => () => {}, getLastStatus: () => undefined },
}));
vi.mock('@/features/printers/hooks/usePrinterMenuActions', () => ({ usePrinterMenuActions: () => ({ items: [] }) }));
vi.mock('@/features/printers/hooks/useFailureDetectionAlert', () => ({ useFailureDetectionAlert: () => ({ recentEvents: [] }) }));
vi.mock('@/features/printers/hooks/usePrinterFailureDetectionStatus', () => ({ usePrinterFailureDetectionStatus: () => ({}) }));
vi.mock('@/features/printers/hooks/useQueueSummariesFleet', () => ({
  useQueueSummaryFromFleet: () => ({}), queueSummariesFleetQueryKey: ['printer-queue-summaries'],
}));
vi.mock('@/features/queue/hooks/useDispatchReconciliation', () => ({ useStuckDispatchClaim: () => undefined }));
vi.mock('@/common/hooks/useSpoolmanConfigured', () => ({ useSpoolmanConfigured: () => ({ ready: false }) }));
vi.mock('@/features/printers/components/PrinterHistoryModal', () => ({ PrinterHistoryModal: () => null }));
vi.mock('@/features/printers/components/PrinterFilesModal', () => ({ PrinterFilesModal: () => null }));
vi.mock('@/features/printers/components/SpoolPickerModal', () => ({ SpoolPickerModal: () => null }));

const printer: PrinterDisplay = {
  id: 'p', name: 'Cedar', modelName: 'MK4', ipAddress: '192.0.2.1', backend: PrinterBackend.Moonraker,
  backendUrl: 'test', state: 'Idle', isOnline: true, isEnabled: true, isRealtimeStatus: true, signalRStatus: undefined,
};
const initial: AutoDispatchDetailedStatus = {
  printerId: printer.id, printerName: printer.name, enabled: true, isReady: false, readyGateChecks: [],
  state: 'PendingReady', queueDepth: 1, nextJobKind: 'FilamentCalibration', nextJobId: 'j',
  nextJobPrinterConfigRevision: 7, nextJobETag: 'j1', dispatchStateETag: 'd1',
};
const requeued = { ...initial, nextJobETag: 'j3', dispatchStateETag: 'd3' };
const queued = { id: 'j', assignedPrinterId: printer.id, jobKind: 'FilamentCalibration', status: 'Queued',
  hasPendingBedClear: false, rowVersion: 'j3', dispatchStateRowVersion: 'd3' };
const afterAbort = { ...queued, dispatchResult: { attemptId: 'a', outcome: 'Accepted' as const,
  isRetryable: false, requiresReconciliation: false, jobRevision: 'j3', dispatchStateRevision: 'd3' } };
const readJob = vi.mocked(apiClient.getQueueJob);
const post = vi.mocked(acknowledgeBedClearAndStart);
const readyPost = vi.mocked(confirmAutoDispatchReady);
const bedClearPost = vi.mocked(markPrinterBedClear);
const confirm = { name: 'Confirm bed clear for Cedar' };
const bannerName = { name: 'Bed clear confirmation required' };
// Query observers hear about new data on a later task.
const settle = () => act(() => new Promise(resolve => setTimeout(resolve, 0)));

// A refresh a test leaves unanswered must not satisfy the next test's first read.
beforeEach(() => __resetAutoDispatchGlobalStatusSingleFlightForTests());

describe.each(['detailed', 'focus'])('%s calibration banner', view => {
  beforeEach(() => {
    vi.clearAllMocks();
    hasPermission.mockReturnValue(true);
    post.mockRejectedValue({ statusCode: 408 });
    readJob.mockReset().mockResolvedValue(afterAbort);
  });

  async function mount() {
    let row = initial;
    vi.mocked(getAutoDispatchStatus).mockImplementation(async () => ({ globalEnabled: true, printers: [row] }));
    vi.mocked(getPrinterDispatchStatus).mockImplementation(async () => row);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    // The cards are memoized; a new printer object stands in for the auth context re-render.
    const tree = (shown: PrinterDisplay) => <QueryClientProvider client={client}><MemoryRouter>
      {view === 'focus' ? <PrinterFocusView printer={shown} onBack={vi.fn()} history={{}} />
        : <DetailedPrinterCard printer={shown} />}
    </MemoryRouter></QueryClientProvider>;
    const mounted = render(tree(printer));
    const rerender = () => mounted.rerender(tree({ ...printer }));
    const button = await screen.findByRole('button', confirm);
    const show = async (next: AutoDispatchDetailedStatus) => {
      row = next;
      await act(async () => { await client.refetchQueries({ queryKey: ['auto-dispatch', 'global-status'] }); });
    };
    const occupy = async (observed: 'Printing' | 'Paused' = 'Printing') => {
      row = { ...initial, state: 'Printing', currentJobName: 'calibration.gcode', queueDepth: 0,
        nextJobId: null, nextJobKind: null, nextJobETag: null };
      readJob.mockResolvedValueOnce({ ...queued, status: observed, rowVersion: 'j2', dispatchStateRowVersion: 'd2' });
      fireEvent.click(button);
      await waitFor(() => expect(screen.queryByRole('group', { name: 'Bed clear confirmation required' })).toBeNull());
      expect(readJob).toHaveBeenCalledExactlyOnceWith('j');
    };
    return { button, show, occupy, rerender };
  }

  it.each(['start', 'acknowledge-bed-clear'])('explains and blocks confirmation without queue:%s', async missing => {
    hasPermission.mockImplementation((resource, action) => resource !== 'queue' || action !== missing);
    const { button, rerender } = await mount();
    const reason = 'Confirming needs bed-clear acknowledgement and start permissions.';
    expect(button).toHaveAttribute('aria-disabled', 'true');
    expect(button).toHaveAccessibleDescription(reason);
    expect(screen.getByText(reason)).toBeVisible();
    button.focus();
    expect(button).toHaveFocus();
    fireEvent.click(button);
    hasPermission.mockImplementation(() => true);
    rerender();
    const regranted = screen.getByRole('button', confirm);
    expect(regranted).toBeEnabled();
    expect(regranted).not.toHaveAttribute('aria-disabled');
    expect(regranted).toHaveAccessibleDescription('Confirm bed is clear');
    expect(screen.queryByText(reason)).toBeNull();
    expect(post).not.toHaveBeenCalled();
  });

  it('keeps stale and failed reads guarded across occupancy until a fresh read verifies the requeue', async () => {
    const { occupy, show } = await mount();
    await occupy();
    await show(initial);
    const banner = await screen.findByRole('group', { name: 'Bed clear confirmation required' });
    expect(banner).toHaveTextContent('Printing');
    expect(screen.queryByRole('button', confirm)).toBeNull();
    readJob.mockRejectedValueOnce(new Error('unavailable'));
    await show(requeued);
    const retry = await screen.findByRole('button', { name: 'Check again for Cedar' });
    expect(screen.queryByRole('button', confirm)).toBeNull();
    fireEvent.click(retry);
    expect(await screen.findByRole('button', confirm)).toBeEnabled();
    expect(readJob.mock.calls).toEqual([['j'], ['j'], ['j']]);
    expect(post).toHaveBeenCalledTimes(1);
  });

  it('discards an in-flight requeue read across permission loss', async () => {
    const { occupy, show } = await mount();
    await occupy();
    let finish!: (job: QueueJobRevisions) => void;
    readJob.mockReturnValueOnce(new Promise(resolve => { finish = resolve; })).mockRejectedValueOnce(new Error('offline'));
    await show(requeued);
    await screen.findByText('Checking Cedar…');
    hasPermission.mockReturnValue(false);
    await show({ ...requeued, lastActivity: 'revoked' });
    await waitFor(() => expect(screen.queryByText('Checking Cedar…')).toBeNull());
    await act(async () => finish(afterAbort));
    hasPermission.mockReturnValue(true);
    await show(requeued);
    expect(await screen.findByRole('button', { name: 'Check again for Cedar' })).toBeEnabled();
    expect(screen.queryByRole('button', confirm)).toBeNull();
    expect(post).toHaveBeenCalledTimes(1);
  });

  describe('first verification read across permission changes', () => {
    const held = 'Checking needs bed-clear acknowledgement and start permissions.';
    // Matches the reviewed occurrence, so it would release confirmation if trusted.
    const released = { ...queued, rowVersion: 'j1', dispatchStateRowVersion: 'd1' };
    const banner = () => screen.getByRole('group', { name: 'Bed clear confirmation required' });

    it.each([
      ['accepted', 'while denied'],
      ['accepted', 'last'],
      ['replayed', 'while denied'],
      ['replayed', 'last'],
      ['timed out', 'while denied'],
      ['timed out', 'last'],
    ])('holds read-only and reads afresh after a regrant (%s acknowledgement, earlier read answering %s)', async (outcome, order) => {
      if (outcome === 'accepted') post.mockResolvedValueOnce({ kind: 'accepted', httpStatus: 202 });
      if (outcome === 'replayed') post.mockResolvedValueOnce({ kind: 'replayed', httpStatus: 200 });
      let finish!: (job: QueueJobRevisions) => void;
      readJob.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }))
        .mockResolvedValueOnce({ ...queued, status: 'Paused', rowVersion: 'j2', dispatchStateRowVersion: 'd1' });
      const { button, rerender } = await mount();
      fireEvent.click(button);
      await waitFor(() => expect(readJob).toHaveBeenCalledOnce());
      hasPermission.mockImplementation((resource, action) => resource !== 'queue' || action !== 'start');
      rerender();
      expect(within(banner()).getByRole('status')).toHaveTextContent(held);
      expect(within(banner()).queryByRole('button', { name: /Check again|Confirm bed clear/ })).toBeNull();
      if (order === 'while denied') await act(async () => finish(released));
      expect(within(banner()).getByRole('status')).toHaveTextContent(held);
      expect(readJob).toHaveBeenCalledOnce();
      hasPermission.mockReturnValue(true);
      rerender();
      await waitFor(() => expect(within(banner()).getByRole('status')).toHaveTextContent('Paused'));
      if (order === 'last') await act(async () => finish(released));
      expect(within(banner()).getByRole('status')).toHaveTextContent('Paused');
      expect(screen.queryByRole('button', confirm)).toBeNull();
      expect(readJob.mock.calls).toEqual([['j'], ['j']]);
      expect(post).toHaveBeenCalledOnce();
    });

    it('keeps the first read when occupancy alone hides the banner, then verifies the requeue', async () => {
      let finish!: (job: QueueJobRevisions) => void;
      readJob.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
      const { button, show } = await mount();
      fireEvent.click(button);
      await waitFor(() => expect(readJob).toHaveBeenCalledOnce());
      await show({ ...initial, state: 'Printing', currentJobName: 'calibration.gcode', queueDepth: 0,
        nextJobId: null, nextJobKind: null, nextJobETag: null });
      await waitFor(() => expect(screen.queryByRole('group', { name: 'Bed clear confirmation required' })).toBeNull());
      await act(async () => finish({ ...queued, status: 'Printing', rowVersion: 'j2', dispatchStateRowVersion: 'd2' }));
      await show(requeued);
      expect(await screen.findByRole('button', confirm)).toBeEnabled();
      expect(readJob.mock.calls).toEqual([['j'], ['j']]);
      expect(post).toHaveBeenCalledOnce();
    });
  });

  describe('when the observed calibration returns with auto-dispatch off', () => {
    // A dispatch recovery can queue the same job again, with fresh revisions, while auto-dispatch is off.
    const off = { ...requeued, enabled: false };

    it.each(['Printing', 'Paused'] as const)('offers only the bed-clear record after %s and keeps that record’s own check', async observed => {
      const { occupy, show } = await mount();
      await occupy(observed);
      bedClearPost.mockResolvedValueOnce({ printerId: printer.id, confirmed: true, dispatchInitiated: false });
      await show(off);
      const banner = await screen.findByRole('group', bannerName);
      expect(banner).not.toHaveTextContent(observed);
      expect(within(banner).queryByRole('button', { name: /skip|cancel/i })).toBeNull();
      fireEvent.click(within(banner).getByRole('button', confirm));
      await waitFor(() => expect(bedClearPost).toHaveBeenCalledExactlyOnceWith(printer.id));
      expect(await within(banner).findByText('Bed marked clear')).toBeVisible();
      expect(readyPost).not.toHaveBeenCalled();
      expect(post).toHaveBeenCalledOnce();
      expect(readJob).toHaveBeenCalledOnce();
    });

    it('keeps the observed print and verifies the requeue afresh once auto-dispatch is back on', async () => {
      const { occupy, show } = await mount();
      await occupy();
      await show(off);
      expect(await screen.findByRole('button', confirm)).toBeEnabled();
      let finish!: (job: QueueJobRevisions) => void;
      readJob.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
      await show(requeued);
      expect(await screen.findByText('Checking Cedar…')).toBeVisible();
      expect(screen.queryByRole('button', confirm)).toBeNull();
      await act(async () => finish(afterAbort));
      expect(await screen.findByRole('button', confirm)).toBeEnabled();
      expect(readJob.mock.calls).toEqual([['j'], ['j']]);
      expect(post).toHaveBeenCalledOnce();
      expect(bedClearPost).not.toHaveBeenCalled();
    });

    it('moves focus to the banner when switching auto-dispatch off sets aside a focused Check again', async () => {
      const { occupy, show } = await mount();
      await occupy();
      readJob.mockRejectedValueOnce(new Error('unavailable'));
      await show(requeued);
      const retry = await screen.findByRole('button', { name: 'Check again for Cedar' });
      act(() => retry.focus());
      await show(off);
      await waitFor(() => expect(screen.getByRole('group', bannerName)).toHaveFocus());
      expect(screen.queryByRole('button', { name: 'Check again for Cedar' })).toBeNull();
      expect(screen.getByRole('button', confirm)).toBeEnabled();
      expect(readJob).toHaveBeenCalledTimes(2);
      expect(post).toHaveBeenCalledOnce();
      expect(bedClearPost).not.toHaveBeenCalled();
    });

    it('shows a denied operator the unavailable Confirm and its reason once the held check is set aside', async () => {
      const held = 'Checking needs bed-clear acknowledgement and start permissions.';
      const reason = 'Confirming needs bed-clear acknowledgement and start permissions.';
      const { occupy, show, rerender } = await mount();
      await occupy();
      await show(initial);
      const banner = () => screen.getByRole('group', bannerName);
      expect(await screen.findByRole('group', bannerName)).toHaveTextContent('Printing');
      hasPermission.mockImplementation((resource, action) => resource !== 'queue' || action !== 'start');
      rerender();
      expect(within(banner()).getByRole('status')).toHaveTextContent(held);
      await show(off);
      await settle();
      expect(within(banner()).queryByText(held)).toBeNull();
      const button = within(banner()).getByRole('button', confirm);
      expect(button).toHaveAttribute('aria-disabled', 'true');
      expect(button).toHaveAccessibleDescription(reason);
      expect(within(banner()).getByText(reason)).toBeVisible();
      fireEvent.click(button);
      expect(bedClearPost).not.toHaveBeenCalled();
      expect(readyPost).not.toHaveBeenCalled();
      expect(post).toHaveBeenCalledOnce();
      expect(readJob).toHaveBeenCalledOnce();
    });
  });
});

describe.each(['detailed', 'focus'])('%s filament consent when auto-dispatch is switched off', view => {
  const standard: AutoDispatchDetailedStatus = { ...initial, nextJobKind: 'Standard', nextJobPrinterConfigRevision: null };
  const challenge: AutoDispatchReadyResult = {
    status: standard, nextJob: { id: 'j', name: 'PETG part', jobKind: 'Standard', jobETag: 'j1' },
    dispatchInitiated: false, requiresFilamentOverride: true, filamentOverrideApplied: false, filamentCheckETag: 'f1',
    filamentCheck: {
      outcome: 'Incompatible', sufficient: false, materialMismatch: true, loadedMaterial: 'PLA', requiredMaterial: 'PETG',
    },
  };
  const dialog = () => screen.queryByRole('dialog', { name: 'Filament Mismatch' });

  beforeEach(() => {
    vi.clearAllMocks();
    hasPermission.mockReturnValue(true);
  });

  async function mount() {
    let row = standard;
    vi.mocked(getAutoDispatchStatus).mockImplementation(async () => ({ globalEnabled: true, printers: [row] }));
    vi.mocked(getPrinterDispatchStatus).mockImplementation(async () => row);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(<QueryClientProvider client={client}><MemoryRouter>
      {view === 'focus' ? <PrinterFocusView printer={printer} onBack={vi.fn()} history={{}} />
        : <DetailedPrinterCard printer={printer} />}
    </MemoryRouter></QueryClientProvider>);
    const button = await screen.findByRole('button', confirm);
    return {
      button,
      client,
      show: async (next: AutoDispatchDetailedStatus) => {
        row = next;
        await act(async () => { await client.refetchQueries({ queryKey: ['auto-dispatch', 'global-status'] }); });
        // Render each step before the next one.
        await settle();
      },
    };
  }

  // Logs every cache update that shows Cedar switched on, including one a later refetch would overwrite.
  function switchedOn(client: QueryClient) {
    const written: unknown[] = [];
    client.getQueryCache().subscribe(event => {
      if (event.type !== 'updated') return;
      const data = event.query.state.data as Partial<AutoDispatchGlobalStatus & AutoDispatchStatus> | undefined;
      const row = data?.printers?.find(status => status.printerId === printer.id)
        ?? (data?.printerId === printer.id ? data : undefined);
      if (row?.enabled) written.push(event.query.queryKey);
    });
    return written;
  }

  // A dispatch recovery or model defaults can leave a printer awaiting a clear bed with auto-dispatch off.
  const awaiting = { ...standard, enabled: false, dispatchStateETag: 'd5' };

  it('closes open consent, and Confirm then records only a clear bed', async () => {
    readyPost.mockResolvedValueOnce(challenge);
    bedClearPost.mockResolvedValueOnce({ printerId: printer.id, confirmed: false, dispatchInitiated: false });
    const { button, show } = await mount();
    fireEvent.click(button);
    expect(await screen.findByRole('dialog', { name: 'Filament Mismatch' })).toBeVisible();
    await show(awaiting);
    await waitFor(() => expect(dialog()).toBeNull());
    fireEvent.click(screen.getByRole('button', confirm));
    await waitFor(() => expect(bedClearPost).toHaveBeenCalledExactlyOnceWith(printer.id));
    expect(dialog()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();
  });

  // Browsers move focus to the page when a focused control becomes disabled (the HTML focus fixup rule).
  // jsdom neither does that nor blurs a disabled element, so focus the body as the browser would.
  function fixUpFocus() {
    const active = document.activeElement;
    if (!(active instanceof HTMLElement) || !active.matches(':disabled')) return;
    document.body.tabIndex = -1;
    act(() => document.body.focus());
    document.body.removeAttribute('tabindex');
  }

  it('returns keyboard focus to Confirm when switching auto-dispatch off closes consent', async () => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    const { button, show } = await mount();
    act(() => button.focus());
    fireEvent.click(button);
    // Confirm keeps focus while its request is pending, so the consent it opens can return focus to it.
    await waitFor(() => expect(button).toHaveTextContent('Loading...'));
    fixUpFocus();
    expect(button).not.toBeDisabled();
    expect(button).toHaveAttribute('aria-disabled', 'true');
    expect(button).toHaveFocus();
    expect(screen.queryByText(/needs bed-clear acknowledgement/)).toBeNull();
    fireEvent.click(button);
    expect(readyPost).toHaveBeenCalledOnce();
    await act(async () => answer(challenge));
    const open = await screen.findByRole('dialog', { name: 'Filament Mismatch' });
    await waitFor(() => expect(open).toContainElement(document.activeElement as HTMLElement));
    await show(awaiting);
    await waitFor(() => expect(dialog()).toBeNull());
    await waitFor(() => expect(screen.getByRole('button', confirm)).toHaveFocus());
    expect(readyPost).toHaveBeenCalledOnce();
    expect(bedClearPost).not.toHaveBeenCalled();
  });

  it.each([false, true])('drops a late challenge (switched back on before the answer: %s)', async returned => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    const { button, show } = await mount();
    fireEvent.click(button);
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    await show(awaiting);
    // Skip and Cancel act on auto-dispatch, so the banner drops them while it is off.
    expect(screen.queryByRole('button', { name: 'Skip next queued job' })).toBeNull();
    if (returned) {
      await show(standard);
      expect(screen.getByRole('button', { name: 'Skip next queued job' })).toBeInTheDocument();
    }
    await act(async () => answer(challenge));
    await settle();
    expect(dialog()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();
  });

  it('keeps the reset printer off when a late answer arrives while the refresh is held', async () => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    readyPost.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    const { button, client, show } = await mount();
    fireEvent.click(button);
    await waitFor(() => expect(readyPost).toHaveBeenCalledOnce());
    // Switching auto-dispatch off resets a printer awaiting a clear bed.
    await show({ ...standard, enabled: false, state: 'None' });
    await waitFor(() => expect(screen.queryByRole('group', bannerName)).toBeNull());
    const written = switchedOn(client);
    // The refresh the answer requests never completes, so only the answer itself could switch Cedar back on.
    const reads = vi.mocked(getAutoDispatchStatus).mock.calls.length;
    vi.mocked(getAutoDispatchStatus).mockReturnValue(new Promise(() => {}));
    await act(async () => answer(challenge));
    await waitFor(() => expect(getAutoDispatchStatus).toHaveBeenCalledTimes(reads + 1));
    await settle();
    expect(written).toEqual([]);
    expect(screen.queryByRole('group', bannerName)).toBeNull();
    expect(dialog()).toBeNull();
    expect(readyPost).toHaveBeenCalledOnce();
  });
});
