import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router';
import type { ReactNode } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { CompactPrinterCard } from '@/features/printers/components/CompactPrinterCard';
import { __resetAutoDispatchGlobalStatusSingleFlightForTests } from '@/features/printers/hooks/useAutoDispatch';
import { dispatchReconciliationQueryKey } from '@/features/queue/hooks/useDispatchReconciliation';
import { apiClient } from '@/services/api';
import { recordPrinterJobFrame } from '@/services/printerJobSnapshots';
import {
  acknowledgeBedClearAndStart, confirmAutoDispatchReady, getAutoDispatchStatus, getPrinterDispatchStatus, markPrinterBedClear,
  setAutoDispatchEnabled,
} from '@/services/api/autoDispatchApi';
import type {
  AutoDispatchDetailedStatus, AutoDispatchGlobalStatus, AutoDispatchReadyResult, AutoDispatchStatus,
  DispatchReconciliationSnapshot, FailureDetectionEvent, Printer, PrinterStatusUpdate,
} from '@/types/api';
import { toast } from 'sonner';

const mocks = vi.hoisted(() => ({
  hasPermission: vi.fn<(resource: string, action: string) => boolean>(),
  connect: vi.fn().mockResolvedValue(undefined),
  listeners: new Set<(status: AutoDispatchStatus) => void>(),
  subscribe: vi.fn((cb: (status: AutoDispatchStatus) => void) => {
    mocks.listeners.add(cb);
    return () => mocks.listeners.delete(cb);
  }),
  lastStatus: vi.fn<(printerId: string) => PrinterStatusUpdate | undefined>(),
  onFailureDetected: vi.fn<(cb: (event: FailureDetectionEvent) => void) => () => void>().mockReturnValue(() => {}),
}));
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission: mocks.hasPermission }) }));
vi.mock('@/services/printer-signalr', () => ({ printerSignalRService: {
  connect: mocks.connect, onAutoDispatchStateChanged: mocks.subscribe, getLastStatus: mocks.lastStatus,
  onFailureDetected: mocks.onFailureDetected,
} }));
vi.mock('@/features/printers/hooks/usePrinterTagsFleet', () => ({ usePrinterTagsFromFleet: () => ({ data: [] }) }));
vi.mock('@/features/printers/hooks/useQueueSummariesFleet', () => ({
  useQueueSummaryFromFleet: () => ({}), queueSummariesFleetQueryKey: ['printer-queue-summaries'],
}));
vi.mock('@/common/hooks/useApi', () => ({
  queryKeys: { printers: ['printers'], printer: (id: string) => ['printers', id] },
  useFailureDetectionHistory: () => ({ data: [] }),
}));
vi.mock('@/services/api', () => ({ apiClient: { getDispatchReconciliation: vi.fn(), recoverDispatchClaim: vi.fn(), getQueueJob: vi.fn() } }));
vi.mock('@/services/api/autoDispatchApi', () => ({
  getAutoDispatchStatus: vi.fn(), confirmAutoDispatchReady: vi.fn(),
  setAutoDispatchEnabled: vi.fn().mockResolvedValue(undefined), markPrinterBedClear: vi.fn().mockResolvedValue({}),
  acknowledgeBedClearAndStart: vi.fn(), getPrinterDispatchStatus: vi.fn(),
}));
vi.mock('@/features/printers/components/PrinterHistoryModal', () => ({ PrinterHistoryModal: () => null }));
vi.mock('@/features/printers/components/PrinterFilesModal', () => ({ PrinterFilesModal: () => null }));
vi.mock('@/components/TaggingModal', () => ({ TaggingModal: () => null }));
vi.mock('sonner', () => ({ toast: { success: vi.fn(), info: vi.fn(), error: vi.fn(), warning: vi.fn() } }));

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
// Query observers hear about new data on a later task.
const settle = () => act(() => new Promise(resolve => setTimeout(resolve, 0)));
// Logs every cache update whose row for the printer matches, including one a later refetch would overwrite.
function writes(client: QueryClient, printerId: string, matches: (row: Partial<AutoDispatchStatus>) => boolean) {
  const written: unknown[] = [];
  client.getQueryCache().subscribe(event => {
    if (event.type !== 'updated') return;
    const data = event.query.state.data as Partial<AutoDispatchGlobalStatus & AutoDispatchStatus> | undefined;
    const row = data?.printers?.find(status => status.printerId === printerId) ?? (data?.printerId === printerId ? data : undefined);
    if (row && matches(row)) written.push(event.query.queryKey);
  });
  return written;
}
const switchedOn = (client: QueryClient, printerId: string) => writes(client, printerId, row => !!row.enabled);

beforeEach(() => {
  vi.clearAllMocks();
  vi.mocked(confirmAutoDispatchReady).mockReset();
  // A refresh a test leaves unanswered must not satisfy the next test's first read.
  __resetAutoDispatchGlobalStatusSingleFlightForTests();
  mocks.hasPermission.mockReturnValue(true);
  mocks.lastStatus.mockReturnValue(undefined);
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

  // The server pushes the answer's own status before replying, and live reports replace each other
  // with every temperature reading. Neither is newer than the request; another job, revision or run is,
  // even one sharing the answer's revision tags or a run that has already returned to idle. A newer printer
  // row or job report keeps the answer out of both dispatch caches too, not just the card's feedback.
  it.each(['own push', 'temperature', 'live job', 'live run ended', 'list row', 'detail row', 'removed', 'other job push', 'later push'] as const)('judges a held reply against same-printer updates: %s', async change => {
    const reviewed = status();
    const nextJob = { id: 'job-1', name: 'gear.gcode', jobKind: 'Standard' as const };
    const answered = status({ state: 'Printing', queueDepth: 1, dispatchStateETag: 'dispatch-2', currentJobName: 'gear.gcode' });
    const otherJob = { ...answered, nextJobId: 'job-2', nextJobName: 'other.gcode', queueDepth: 2 };
    const later = { ...answered, enabled: false, dispatchStateETag: 'dispatch-3' };
    const idle: PrinterStatusUpdate = { id: p.id, isOnline: true, state: 'Idle', hotendTemp: 24 };
    const newer = { ...p, state: 'Printing', jobName: 'newer.gcode', progress: 43 };
    const report = (next: PrinterStatusUpdate) => {
      recordPrinterJobFrame(next, mocks.lastStatus(p.id));
      mocks.lastStatus.mockReturnValue(next);
    };
    bulk(reviewed);
    report(idle);
    let finish!: (result: AutoDispatchReadyResult) => void;
    vi.mocked(confirmAutoDispatchReady).mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    const { client } = renderCard();
    client.setQueryData(['printers'], [p]);
    client.setQueryData(['printers', p.id], p);
    await userEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    await waitFor(() => expect(confirmAutoDispatchReady).toHaveBeenCalledOnce());
    const printerChanged = ['live job', 'live run ended', 'list row', 'detail row', 'removed'].includes(change);
    const answerWrites = writes(client, p.id, row => row.dispatchStateETag === 'dispatch-2');
    if (change === 'removed') {
      client.setQueryData(['auto-dispatch', 'status', p.id], reviewed);
      bulk();
      await client.refetchQueries({ queryKey: ['auto-dispatch', 'global-status'] });
    }
    if (change === 'own push' || change === 'later push') { bulk(answered); emit(answered); }
    if (change === 'later push') { bulk(later); emit(later); }
    if (change === 'other job push') { bulk(otherJob); emit(otherJob); }
    if (change === 'temperature') report({ ...idle, hotendTemp: 60 });
    if (change === 'live job') report({ ...idle, state: 'Printing', jobName: 'newer.gcode', progress: 43 });
    if (change === 'live run ended') {
      report({ ...idle, state: 'Printing', jobName: 'newer.gcode', progress: 43 });
      report({ ...idle });
    }
    if (change === 'list row') client.setQueryData(['printers'], [newer]);
    if (change === 'detail row') client.setQueryData(['printers', p.id], newer);
    await act(async () => finish({ status: answered, nextJob, dispatchInitiated: true }));
    if (change === 'own push' || change === 'temperature') {
      expect(toast.success).toHaveBeenCalledWith('Dispatching "gear.gcode" to Test Printer');
      expect(client.getQueryData(['printers', p.id])).toMatchObject({ state: 'Starting...', jobName: 'gear.gcode', progress: 0 });
      expect(client.getQueryData(['printers'])).toEqual([expect.objectContaining({ state: 'Starting...', progress: 0 })]);
      expect(answerWrites).toEqual(expect.arrayContaining([['auto-dispatch', 'status', p.id], ['auto-dispatch', 'global-status']]));
    } else {
      expect(toast.info).toHaveBeenCalledWith('Dispatch was requested for "gear.gcode". Test Printer has a newer status.');
      expect(toast.success).not.toHaveBeenCalled();
      expect(client.getQueryData(['printers', p.id])).toEqual(change === 'detail row' ? newer : p);
      expect(client.getQueryData(['printers'])).toEqual([change === 'list row' ? newer : p]);
    }
    if (printerChanged) expect(answerWrites).toEqual([]);
    const shared = () => client.getQueryData<AutoDispatchGlobalStatus>(['auto-dispatch', 'global-status'])?.printers[0];
    if (change === 'later push') expect(shared()).toMatchObject({ enabled: false, dispatchStateETag: 'dispatch-3' });
    if (change === 'other job push') expect(shared()).toMatchObject({ nextJobId: 'job-2', queueDepth: 2 });
    expect(confirmAutoDispatchReady).toHaveBeenCalledOnce();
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

describe('compact late Mark Ready answers after auto-dispatch is switched off', () => {
  const reviewed = status();
  const lateAnswer: AutoDispatchReadyResult = {
    status: reviewed, nextJob: { id: 'job-1', name: 'gear.gcode', jobKind: 'Standard', jobETag: 'job-revision' },
    dispatchInitiated: false, filamentCheck: {
      outcome: 'Incompatible', sufficient: true, materialMismatch: true, loadedMaterial: 'PLA', requiredMaterial: 'PETG',
    },
  };

  beforeEach(() => bulk(reviewed));

  it.each([
    // Switching auto-dispatch off resets a printer awaiting a clear bed...
    ['resets the printer', status({ enabled: false, state: 'None' }), false],
    // ...though a dispatch recovery or model defaults can leave one awaiting it.
    ['leaves the printer awaiting a clear bed', status({ enabled: false }), true],
  ] as const)('keeps auto-dispatch off when a late answer arrives after switching it off %s', async (_, off, awaiting) => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    vi.mocked(confirmAutoDispatchReady).mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    const { client } = renderCard();
    // No hover or focus dwell, which would keep the card showing its earlier action.
    fireEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    await waitFor(() => expect(confirmAutoDispatchReady).toHaveBeenCalledOnce());
    emit(off);
    await waitFor(() => expect(toggle()).toHaveAttribute('aria-pressed', 'false'));
    const written = switchedOn(client, p.id);
    // The refresh the answer requests never completes, so only the answer itself could switch the card back on.
    const reads = vi.mocked(getAutoDispatchStatus).mock.calls.length;
    vi.mocked(getAutoDispatchStatus).mockReturnValue(new Promise(() => {}));
    await act(async () => answer(lateAnswer));
    await waitFor(() => expect(getAutoDispatchStatus).toHaveBeenCalledTimes(reads + 1));
    await settle();
    expect(written).toEqual([]);
    expect(toggle()).toHaveAttribute('aria-pressed', 'false');
    if (awaiting) {
      await userEvent.click(bedAction());
      await waitFor(() => expect(markPrinterBedClear).toHaveBeenCalledExactlyOnceWith(p.id));
    } else {
      expect(screen.queryByRole('button', { name: 'Mark bed clear' })).toBeNull();
    }
    expect(confirmAutoDispatchReady).toHaveBeenCalledOnce();
  });
});

describe('compact calibration check while start permissions are lost', () => {
  it('wraps the read-only explanation in the card instead of truncating it behind hover', async () => {
    const reviewed = status({
      queueDepth: 1, nextJobKind: 'FilamentCalibration', nextJobId: 'j', nextJobETag: 'j1', nextJobPrinterConfigRevision: 7,
    });
    bulk(reviewed);
    vi.mocked(getPrinterDispatchStatus).mockResolvedValue(reviewed);
    vi.mocked(acknowledgeBedClearAndStart).mockResolvedValueOnce({ kind: 'accepted', httpStatus: 202 });
    vi.mocked(apiClient.getQueueJob).mockReturnValueOnce(new Promise(() => {}));
    const { rerender } = renderCard();
    fireEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    await waitFor(() => expect(apiClient.getQueueJob).toHaveBeenCalledExactlyOnceWith('j'));
    const slot = screen.getByRole('group', { name: `${p.name} next action` });
    expect(within(slot).getByText(`Checking ${p.name}…`)).toHaveClass('truncate');

    mocks.hasPermission.mockImplementation((resource, action) => resource !== 'queue' || action !== 'start');
    rerender(<CompactPrinterCard printer={{ ...p, isReachable: true }} />);
    const explanation = within(slot).getByText('Checking needs bed-clear acknowledgement and start permissions.');
    expect(explanation.closest('[role="status"]')).not.toBeNull();
    expect(explanation).not.toHaveClass('truncate');
    expect(explanation).toHaveClass('[overflow-wrap:anywhere]');
    expect(within(slot).queryByRole('button')).toBeNull();
    expect(acknowledgeBedClearAndStart).toHaveBeenCalledOnce();
  });
});

describe('compact calibration check after auto-dispatch is switched off', () => {
  const reviewed = status({
    queueDepth: 1, nextJobKind: 'FilamentCalibration', nextJobId: 'j', nextJobETag: 'j1', nextJobPrinterConfigRevision: 7,
  });
  const occupied = status({ ...reviewed, state: 'Printing', currentJobName: 'calibration.gcode', queueDepth: 0,
    nextJobId: null, nextJobKind: null, nextJobETag: null });

  it.each(['Printing', 'Paused'] as const)('offers only the bed-clear record once a %s calibration returns with auto-dispatch off', async observed => {
    bulk(reviewed);
    vi.mocked(getPrinterDispatchStatus).mockResolvedValue(occupied);
    vi.mocked(acknowledgeBedClearAndStart).mockRejectedValueOnce({ statusCode: 408 });
    const job = { id: 'j', assignedPrinterId: p.id, jobKind: 'FilamentCalibration', status: observed,
      hasPendingBedClear: false, rowVersion: 'j2', dispatchStateRowVersion: 'dispatch-2' };
    vi.mocked(apiClient.getQueueJob).mockResolvedValueOnce(job);
    const { client } = renderCard();
    fireEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    await waitFor(() => expect(apiClient.getQueueJob).toHaveBeenCalledExactlyOnceWith('j'));
    const slot = () => screen.getByRole('group', { name: `${p.name} next action` });
    // The card shows the observed print in place of its action.
    expect(await within(slot()).findByText(observed)).toBeVisible();
    // A dispatch recovery or model defaults queue the same job again, with fresh revisions, while auto-dispatch is off.
    bulk({ ...reviewed, enabled: false, nextJobETag: 'j3', dispatchStateETag: 'dispatch-3' });
    await act(async () => { await client.refetchQueries({ queryKey: ['auto-dispatch', 'global-status'] }); });
    await settle();
    expect(slot()).not.toHaveTextContent(observed);
    await userEvent.click(within(slot()).getByRole('button', { name: 'Mark bed clear' }));
    await waitFor(() => expect(markPrinterBedClear).toHaveBeenCalledExactlyOnceWith(p.id));
    expect(confirmAutoDispatchReady).not.toHaveBeenCalled();
    expect(acknowledgeBedClearAndStart).toHaveBeenCalledOnce();
    expect(apiClient.getQueueJob).toHaveBeenCalledOnce();
  });

  it('moves focus to the next-action group when switching auto-dispatch off sets aside a focused Check again', async () => {
    bulk(reviewed);
    vi.mocked(getPrinterDispatchStatus).mockResolvedValue(reviewed);
    vi.mocked(acknowledgeBedClearAndStart).mockRejectedValueOnce({ statusCode: 408 });
    vi.mocked(apiClient.getQueueJob).mockRejectedValueOnce(new Error('unavailable'));
    const { client } = renderCard();
    fireEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    const retry = await screen.findByRole('button', { name: `Check again for ${p.name}` });
    act(() => retry.focus());
    bulk({ ...reviewed, enabled: false });
    await act(async () => { await client.refetchQueries({ queryKey: ['auto-dispatch', 'global-status'] }); });
    await waitFor(() => expect(screen.getByRole('group', { name: `${p.name} next action` })).toHaveFocus());
    expect(screen.queryByRole('button', { name: `Check again for ${p.name}` })).toBeNull();
    expect(bedAction()).toBeEnabled();
    expect(acknowledgeBedClearAndStart).toHaveBeenCalledOnce();
    expect(apiClient.getQueueJob).toHaveBeenCalledOnce();
    expect(markPrinterBedClear).not.toHaveBeenCalled();
  });

  it('shows a denied operator the unavailable bed action and its reason once switching auto-dispatch off sets aside the held check', async () => {
    const held = 'Checking needs bed-clear acknowledgement and start permissions.';
    bulk(reviewed);
    vi.mocked(getPrinterDispatchStatus).mockResolvedValue(reviewed);
    vi.mocked(acknowledgeBedClearAndStart).mockRejectedValueOnce({ statusCode: 408 });
    vi.mocked(apiClient.getQueueJob).mockReturnValueOnce(new Promise(() => {}));
    const { client, rerender } = renderCard();
    fireEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    await waitFor(() => expect(apiClient.getQueueJob).toHaveBeenCalledExactlyOnceWith('j'));
    mocks.hasPermission.mockImplementation((resource, action) => resource !== 'queue' || action !== 'start');
    rerender(<CompactPrinterCard printer={{ ...p, isReachable: true }} />);
    const slot = () => screen.getByRole('group', { name: `${p.name} next action` });
    expect(within(slot()).getByText(held)).toBeVisible();
    bulk({ ...reviewed, enabled: false });
    await act(async () => { await client.refetchQueries({ queryKey: ['auto-dispatch', 'global-status'] }); });
    await settle();
    expect(within(slot()).queryByText(held)).toBeNull();
    const bed = within(slot()).getByRole('button', { name: 'Mark bed clear' });
    expect(bed).toHaveAttribute('aria-disabled', 'true');
    expect(bed).toHaveAccessibleDescription('Bed-clear acknowledgement and start permissions required');
    fireEvent.click(bed);
    expect(markPrinterBedClear).not.toHaveBeenCalled();
    expect(acknowledgeBedClearAndStart).toHaveBeenCalledOnce();
    expect(apiClient.getQueueJob).toHaveBeenCalledOnce();
  });
});
