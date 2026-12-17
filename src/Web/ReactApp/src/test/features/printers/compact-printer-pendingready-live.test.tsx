import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router';
import type { ReactNode } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { CompactPrinterCard } from '@/features/printers/components/CompactPrinterCard';
import { dispatchReconciliationQueryKey } from '@/features/queue/hooks/useDispatchReconciliation';
import { apiClient } from '@/services/api';
import { confirmAutoDispatchReady, getAutoDispatchStatus, markPrinterBedClear, setAutoDispatchEnabled } from '@/services/api/autoDispatchApi';
import type { AutoDispatchDetailedStatus, AutoDispatchStatus, DispatchReconciliationSnapshot, Printer } from '@/types/api';

const mocks = vi.hoisted(() => ({
  hasPermission: vi.fn<(resource: string, action: string) => boolean>(),
  connect: vi.fn().mockResolvedValue(undefined),
  listeners: new Set<(status: AutoDispatchStatus) => void>(),
  subscribe: vi.fn((cb: (status: AutoDispatchStatus) => void) => {
    mocks.listeners.add(cb);
    return () => mocks.listeners.delete(cb);
  }),
}));
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission: mocks.hasPermission }) }));
vi.mock('@/services/printer-signalr', () => ({ printerSignalRService: {
  connect: mocks.connect, onAutoDispatchStateChanged: mocks.subscribe,
} }));
vi.mock('@/features/printers/hooks/useFailureDetectionAlert', () => ({ useFailureDetectionAlert: () => ({ recentEvents: [] }) }));
vi.mock('@/features/printers/hooks/usePrinterFailureDetectionStatus', () => ({ usePrinterFailureDetectionStatus: () => ({}) }));
vi.mock('@/features/printers/hooks/usePrinterTagsFleet', () => ({ usePrinterTagsFromFleet: () => ({ data: [] }) }));
vi.mock('@/features/printers/hooks/useQueueSummariesFleet', () => ({
  useQueueSummaryFromFleet: () => ({}), queueSummariesFleetQueryKey: ['printer-queue-summaries'],
}));
vi.mock('@/common/hooks/useApi', () => ({
  queryKeys: { printers: ['printers'], printer: (id: string) => ['printers', id] },
  useFailureDetectionHistory: () => ({ data: [] }),
}));
vi.mock('@/services/api', () => ({ apiClient: { getDispatchReconciliation: vi.fn(), recoverDispatchClaim: vi.fn() } }));
vi.mock('@/services/api/autoDispatchApi', () => ({
  getAutoDispatchStatus: vi.fn(), confirmAutoDispatchReady: vi.fn(),
  setAutoDispatchEnabled: vi.fn().mockResolvedValue(undefined), markPrinterBedClear: vi.fn().mockResolvedValue({}),
}));
vi.mock('@/features/printers/components/PrinterHistoryModal', () => ({ PrinterHistoryModal: () => null }));
vi.mock('@/features/printers/components/PrinterFilesModal', () => ({ PrinterFilesModal: () => null }));
vi.mock('@/components/TaggingModal', () => ({ TaggingModal: () => null }));

const p = { id: 'printer-1', name: 'Test Printer', isOnline: true, isEnabled: true, state: 'Idle' } as Printer;
function status(overrides: Partial<AutoDispatchDetailedStatus> = {}): AutoDispatchDetailedStatus {
  return {
    printerId: p.id, printerName: p.name, enabled: true, isReady: false, state: 'PendingReady',
    queueDepth: 2, readyGateChecks: [], dispatchStateETag: 'dispatch-1', printerETag: 'printer-1', ...overrides,
  };
}
const redGate = (message: string) => [{ name: 'Bed Clear Confirmed', passed: false, message, checkedAt: '2026-03-25T00:00:00Z' }];
function bulk(...printers: AutoDispatchDetailedStatus[]) {
  vi.mocked(getAutoDispatchStatus).mockResolvedValue({ globalEnabled: true, printers });
}
function emit(update: AutoDispatchStatus) {
  act(() => mocks.listeners.forEach(cb => cb(update)));
}
function renderCard(printer = p, onToggleEnabled?: (printer: Printer) => Promise<void>) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
  const wrapper = ({ children }: { children: ReactNode }) => (
    <MemoryRouter><QueryClientProvider client={client}>{children}</QueryClientProvider></MemoryRouter>
  );
  return { client, ...render(<CompactPrinterCard printer={printer} onToggleEnabled={onToggleEnabled} />, { wrapper }) };
}
const bedAction = () => screen.getByRole('button', { name: 'Mark bed clear' });
const toggle = () => screen.getByRole('button', { name: /toggle auto-dispatch/i });
const header = (label: string) => screen.getByRole('link', { name: `${p.name}, ${label}. Open printer` });

beforeEach(() => {
  vi.clearAllMocks();
  mocks.hasPermission.mockReturnValue(true);
  bulk();
});

describe('CompactPrinterCard live ready state', () => {
  it('fetches bulk state once and subscribes to dispatch changes; unregisters when the card leaves', async () => {
    const { unmount } = renderCard();
    expect(header('Idle')).toBeInTheDocument();
    await waitFor(() => expect(mocks.subscribe).toHaveBeenCalledTimes(1));
    expect(getAutoDispatchStatus).toHaveBeenCalledTimes(1);
    expect(mocks.connect).toHaveBeenCalled();
    expect(mocks.listeners.size).toBe(1);
    unmount();
    expect(mocks.listeners.size).toBe(0);
  });

  it.each(['Waiting for operator to confirm bed is clear', ''])('uses a failed bed gate and queue depth even with stale None state (%s)', async message => {
    bulk(status({ state: 'None', readyGateChecks: redGate(message) }));
    renderCard({ ...p, fileName: 'gear.gcode' });
    await screen.findByRole('button', { name: 'Mark bed clear' });
    expect(header('Pending ready')).toBeInTheDocument();
    expect(screen.getByText('Bed not cleared · 2 queued')).toBeInTheDocument();
    expect(screen.getByText('gear.gcode')).toBeInTheDocument();
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument();
    expect(screen.getByRole('article')).not.toHaveTextContent(/print complete|100%/i);
    expect(confirmAutoDispatchReady).not.toHaveBeenCalled();
  });

  it.each([
    ['Cancelled', 37, 37],
    ['Unknown', 0, 0],
    ['Cancelled', undefined, null],
    ['Unknown', undefined, null],
    ['Complete', undefined, 100],
    ['Completed', undefined, 100],
    ['Completed', 94, 94],
  ] as const)('uses the print outcome, not the bed gate, for %s progress=%s in both body and camera', async (state, progress, expected) => {
    bulk(status());
    renderCard({ ...p, state, progress, fileName: 'gear.gcode', cameraStreamUrl: 'http://camera.invalid/stream' });
    await screen.findByRole('button', { name: 'Mark bed clear' });
    const card = screen.getByRole('article');
    expect(header('Pending ready')).toBeInTheDocument();
    expect(card).toHaveTextContent(/bed not cleared/i);
    if (expected === null) {
      expect(within(card).queryByRole('progressbar')).not.toBeInTheDocument();
      expect(card).not.toHaveTextContent(/\d+%/);
    } else {
      expect(within(card).getByRole('progressbar')).toHaveAttribute('aria-valuenow', String(expected));
      expect(within(card).getByText(new RegExp(`\\b${expected}%`))).toBeVisible();
    }
    if (state === 'Cancelled' || state === 'Unknown') expect(card).not.toHaveTextContent(/print complete/i);
    fireEvent.click(screen.getByRole('button', { name: 'Show camera preview' }));
    expect(within(card).getByRole('img', { name: /live camera feed/i })).toBeVisible();
    if (expected === null) expect(card).not.toHaveTextContent(/\d+%/);
    else expect(within(card).getByText(new RegExp(`\\b${expected}%`))).toBeVisible();
    if (state === 'Cancelled' || state === 'Unknown') expect(card).not.toHaveTextContent(/print complete|100%/i);
  });

  it.each(['Starting', 'Printing', 'Paused'])('shows live %s and does not offer a stale bed-clear action', async state => {
    bulk(status());
    renderCard({ ...p, state });
    // Both ETags come from the snapshot; wait until it has actually rendered.
    await waitFor(() => expect(toggle()).toHaveAttribute('aria-pressed', 'true'));
    expect(header(state)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Mark bed clear' })).not.toBeInTheDocument();
    expect(screen.queryByText(/bed not cleared/i)).not.toBeInTheDocument();
  });

  it('preserves pending-ready detail through partial live updates, and clears it on a definitive None', async () => {
    bulk(status({ state: 'None', queueDepth: 0 }));
    renderCard();
    await waitFor(() => expect(toggle()).toHaveAttribute('aria-pressed', 'true'));
    expect(header('Idle')).toBeInTheDocument();
    emit(status({ state: 'None', readyGateChecks: redGate('Waiting for operator to confirm bed is clear') }));
    await screen.findByRole('button', { name: 'Mark bed clear' });
    emit({ printerId: p.id, state: 'None', queueDepth: 3, enabled: true });
    await screen.findByText('Bed not cleared · 3 queued');
    expect(header('Pending ready')).toBeInTheDocument();
    expect(bedAction()).toBeInTheDocument();
    emit(status({ state: 'None', readyGateChecks: redGate('No confirmation needed yet'), queueDepth: 0 }));
    await waitFor(() => expect(header('Idle')).toBeInTheDocument());
    expect(screen.queryByRole('button', { name: 'Mark bed clear' })).not.toBeInTheDocument();
  });

  it.each(['pointer', 'focus'] as const)('freezes the held action even when %s leaves first and releases after both leave', async first => {
    bulk(status());
    const service = vi.fn().mockResolvedValue(undefined);
    const { rerender } = renderCard(p, service);
    const bed = await screen.findByRole('button', { name: 'Mark bed clear' });
    fireEvent.pointerEnter(bed);
    act(() => bed.focus());
    rerender(<CompactPrinterCard printer={{ ...p, isEnabled: false }} onToggleEnabled={service} />);
    expect(header('Out of service')).toBeInTheDocument();
    const leavePointer = () => fireEvent.pointerLeave(bed);
    const leaveFocus = () => act(() => header('Out of service').focus());
    if (first === 'pointer') leavePointer(); else leaveFocus();
    expect(bedAction()).toBe(bed);
    expect(bed).toHaveAttribute('aria-disabled', 'true');
    expect(bed).toHaveAccessibleDescription(/status changed/i);
    fireEvent.click(bed);
    expect(confirmAutoDispatchReady).not.toHaveBeenCalled();
    expect(service).not.toHaveBeenCalled();
    if (first === 'pointer') leaveFocus(); else leavePointer();
    expect(screen.queryByRole('button', { name: 'Mark bed clear' })).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Return to service' }));
    expect(service).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ id: p.id, isEnabled: false }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });
});

describe('compact dispatch safety', () => {
  it.each([
    [{ isOnline: false }, true, /offline/i],
    [{ isEnabled: false }, true, /out of service/i],
    [{ isEnabled: false }, false, /out of service/i],
  ] as const)('preserves the saved preference but prevents dispatch changes when %j', async (unavailable, saved, reason) => {
    bulk(status({ enabled: saved, state: 'None', queueDepth: 0 }));
    const { rerender } = renderCard();
    await waitFor(() => expect(toggle()).not.toHaveAttribute('aria-disabled', 'true'));
    const control = toggle();
    expect(control).toHaveAttribute('aria-pressed', String(saved));
    rerender(<CompactPrinterCard printer={{ ...p, ...unavailable }} />);
    expect(toggle()).toBe(control);
    expect(control).toHaveAttribute('aria-pressed', String(saved));
    expect(control.matches(':disabled,[aria-disabled="true"]')).toBe(true);
    expect(control).toHaveAccessibleDescription(reason);
    await userEvent.click(control);
    expect(setAutoDispatchEnabled).not.toHaveBeenCalled();
    rerender(<CompactPrinterCard printer={p} />);
    await userEvent.click(toggle());
    expect(setAutoDispatchEnabled).toHaveBeenCalledExactlyOnceWith(p.id, !saved, 'dispatch-1', 'printer-1');
  });

  it.each(['dispatchStateETag', 'printerETag'] as const)('does not toggle without %s; sends both reviewed revisions once status is ready', async missing => {
    bulk(status({ [missing]: undefined }));
    renderCard();
    await screen.findByRole('button', { name: 'Mark bed clear' });
    expect(toggle()).toHaveAttribute('aria-disabled', 'true');
    fireEvent.click(toggle());
    expect(setAutoDispatchEnabled).not.toHaveBeenCalled();
    emit(status({ dispatchStateETag: 'dispatch-2', printerETag: 'printer-2' }));
    await waitFor(() => expect(toggle()).not.toHaveAttribute('aria-disabled', 'true'));
    await userEvent.click(toggle());
    expect(setAutoDispatchEnabled).toHaveBeenCalledExactlyOnceWith(p.id, false, 'dispatch-2', 'printer-2');
  });

  it.each(['start', 'acknowledge-bed-clear'])('does not acknowledge or dispatch when the operator lacks queue:%s', async missing => {
    mocks.hasPermission.mockImplementation((resource, action) => !(resource === 'queue' && action === missing));
    bulk(status());
    renderCard();
    await waitFor(() => expect(header('Pending ready')).toBeInTheDocument());
    const action = screen.queryByRole('button', { name: 'Mark bed clear' });
    if (action) {
      expect(action.matches(':disabled,[aria-disabled="true"]')).toBe(true);
      fireEvent.click(action);
    }
    expect(markPrinterBedClear).not.toHaveBeenCalled();
    expect(confirmAutoDispatchReady).not.toHaveBeenCalled();
  });

  it('does not submit auto-dispatch settings without dispatch-settings:manage, even with both revisions', async () => {
    mocks.hasPermission.mockImplementation((resource, action) => !(resource === 'dispatch-settings' && action === 'manage'));
    bulk(status());
    renderCard();
    await screen.findByRole('button', { name: 'Mark bed clear' });
    const action = screen.queryByRole('button', { name: /toggle auto-dispatch/i });
    if (action) {
      expect(action.matches(':disabled,[aria-disabled="true"]')).toBe(true);
      fireEvent.click(action);
    }
    expect(setAutoDispatchEnabled).not.toHaveBeenCalled();
  });

  it('only records a clear bed when auto-dispatch is disabled', async () => {
    bulk(status({ enabled: false }));
    renderCard();
    await userEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    expect(markPrinterBedClear).toHaveBeenCalledExactlyOnceWith(p.id);
    expect(confirmAutoDispatchReady).not.toHaveBeenCalled();
  });

  it('requires explicit consent to a versioned filament override before reporting a start', async () => {
    const reviewed = status();
    const nextJob = { id: 'job-1', name: 'gear.gcode', jobKind: 'Standard' as const, jobETag: 'job-revision' };
    const challenge = {
      status: { ...reviewed, dispatchStateETag: 'challenge-revision' }, nextJob, requiresFilamentOverride: true,
      filamentCheckETag: 'material-revision', filamentCheck: {
        outcome: 'Incompatible' as const, sufficient: true, materialMismatch: true, loadedMaterial: 'PLA', requiredMaterial: 'PETG',
      },
    };
    bulk(reviewed);
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(challenge)
      .mockResolvedValueOnce({ status: reviewed, nextJob, dispatchInitiated: true, filamentOverrideApplied: true });
    const { client } = renderCard();
    client.setQueryData(['printers'], [p]);
    client.setQueryData(['printers', p.id], p);
    await userEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    const dialog = await screen.findByRole('dialog', { name: 'Filament Mismatch' });
    expect(within(dialog).getByText('PETG')).toBeInTheDocument();
    expect(confirmAutoDispatchReady).toHaveBeenCalledExactlyOnceWith(p.id, 'dispatch-1');
    expect(client.getQueryData<Printer>(['printers', p.id])?.state).toBe('Idle');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Confirm and Dispatch Anyway' }));
    expect(confirmAutoDispatchReady).toHaveBeenNthCalledWith(2, p.id, 'challenge-revision', true, 'job-revision', 'material-revision');
    await waitFor(() => expect(client.getQueryData(['printers', p.id])).toMatchObject({ state: 'Starting...', jobName: 'gear.gcode' }));
    expect(client.getQueryData(['printers'])).toEqual([expect.objectContaining({ id: p.id, state: 'Starting...' })]);
  });

  it('retires a filament challenge when confirm permission is lost and does not reopen it on regrant', async () => {
    const reviewed = status();
    bulk(reviewed);
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce({
      status: reviewed, nextJob: { id: 'job-1', name: 'gear.gcode', jobKind: 'Standard' }, requiresFilamentOverride: true,
      filamentCheckETag: 'material-revision', filamentCheck: {
        outcome: 'Incompatible', sufficient: true, materialMismatch: true, loadedMaterial: 'PLA', requiredMaterial: 'PETG',
      },
    });
    const { rerender } = renderCard();
    await userEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    await screen.findByRole('dialog', { name: 'Filament Mismatch' });
    mocks.hasPermission.mockImplementation((resource, action) => resource !== 'queue' || action !== 'start');
    // The card is memoized by printer fields; toggling the client-only reachability alias stands in
    // for the auth context re-render without changing what the card shows.
    rerender(<CompactPrinterCard printer={{ ...p, isReachable: true }} />);
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Filament Mismatch' })).toBeNull());
    expect(screen.getByRole('button', { name: 'Mark bed clear' })).toHaveAttribute('aria-disabled', 'true');
    mocks.hasPermission.mockImplementation(() => true);
    rerender(<CompactPrinterCard printer={p} />);
    expect(screen.getByRole('button', { name: 'Mark bed clear' })).not.toHaveAttribute('aria-disabled');
    expect(screen.queryByRole('dialog', { name: 'Filament Mismatch' })).toBeNull();
    expect(confirmAutoDispatchReady).toHaveBeenCalledTimes(1);
  });

  it('does not optimistically claim a job started while the backend is reconciling it', async () => {
    const reviewed = status();
    bulk(reviewed);
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce({
      status: reviewed, nextJob: { id: 'job-1', name: 'gear.gcode', jobKind: 'Standard' },
      dispatchInitiated: true, dispatchReconciliationPending: true,
    });
    const { client } = renderCard();
    client.setQueryData(['printers'], [p]);
    client.setQueryData(['printers', p.id], p);
    await userEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    expect(confirmAutoDispatchReady).toHaveBeenCalledExactlyOnceWith(p.id, 'dispatch-1');
    expect(client.getQueryData(['printers', p.id])).toEqual(p);
    expect(client.getQueryData(['printers'])).toEqual([p]);
  });

  it('keeps recovery bound to the reviewed claim when fleet updates replace it while the dialog is open', async () => {
    bulk(status({ state: 'Starting' }));
    const snapshot: DispatchReconciliationSnapshot = {
      reconciliation: { printerId: p.id, printerName: p.name, hasIndeterminateClaim: true, recoveryPermission: true,
        dispatchAttemptId: 'original', claimRevision: 1, senderSettled: true }, etag: 'original-etag',
    };
    vi.mocked(apiClient.getDispatchReconciliation).mockResolvedValue(snapshot);
    const { client } = renderCard();
    await userEvent.click(await screen.findByRole('button', { name: /Resolve Test Printer/ }));
    const dialog = await screen.findByRole('dialog', { name: /can.t confirm whether Test Printer started this print/i });
    const release = await within(dialog).findByRole('button', { name: 'Release printer' });
    expect(release).toBeDisabled();
    await userEvent.click(within(dialog).getByRole('checkbox', { name: /I checked Test Printer/ }));
    expect(release).toBeEnabled();
    vi.mocked(apiClient.getDispatchReconciliation).mockResolvedValue({
      etag: 'replacement-etag', reconciliation: { ...snapshot.reconciliation, dispatchAttemptId: 'replacement', claimRevision: 2 },
    });
    await act(() => client.invalidateQueries({ queryKey: dispatchReconciliationQueryKey(p.id) }));
    expect(await within(dialog).findByText(/is no longer waiting on this print/i)).toBeInTheDocument();
    expect(within(dialog).queryByRole('button', { name: 'Release printer' })).not.toBeInTheDocument();
    expect(apiClient.recoverDispatchClaim).not.toHaveBeenCalled();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Keep waiting' }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });
});
