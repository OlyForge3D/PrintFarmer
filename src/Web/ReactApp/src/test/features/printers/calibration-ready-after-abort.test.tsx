import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { DetailedPrinterCard } from '@/features/printers/components/DetailedPrinterCard';
import { PrinterFocusView } from '@/features/printers/components/PrinterFocusView';
import { apiClient, type QueueJobRevisions } from '@/services/api';
import { acknowledgeBedClearAndStart, getAutoDispatchStatus, getPrinterDispatchStatus } from '@/services/api/autoDispatchApi';
import { PrinterBackend, type AutoDispatchDetailedStatus } from '@/types/api';
import type { PrinterDisplay } from '@/common/hooks/usePrinterDisplay';

const hasPermission = vi.hoisted(() => vi.fn<(resource: string, action: string) => boolean>());
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission }) }));
vi.mock('@/services/api', () => ({ apiClient: { getQueueJob: vi.fn(), get: vi.fn().mockResolvedValue({ data: {} }) } }));
vi.mock('@/services/api/autoDispatchApi', () => ({
  acknowledgeBedClearAndStart: vi.fn(), getAutoDispatchStatus: vi.fn(), getPrinterDispatchStatus: vi.fn(),
}));
vi.mock('@/services/printer-signalr', () => ({
  printerSignalRService: { connect: vi.fn(), onAutoDispatchStateChanged: () => () => {} },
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
const readJob = vi.mocked(apiClient.getQueueJob);
const post = vi.mocked(acknowledgeBedClearAndStart);
const confirm = { name: 'Confirm bed clear for Cedar' };

describe.each(['detailed', 'focus'])('%s calibration banner', view => {
  beforeEach(() => {
    vi.clearAllMocks();
    hasPermission.mockReturnValue(true);
    post.mockRejectedValue({ statusCode: 408 });
    readJob.mockReset().mockResolvedValue(queued);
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
    const occupy = async () => {
      row = { ...initial, state: 'Printing', currentJobName: 'calibration.gcode', queueDepth: 0,
        nextJobId: null, nextJobKind: null, nextJobETag: null };
      readJob.mockResolvedValueOnce({ ...queued, status: 'Printing', rowVersion: 'j2', dispatchStateRowVersion: 'd2' });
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
    await act(async () => finish(queued));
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
});
