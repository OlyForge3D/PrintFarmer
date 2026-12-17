import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { toast } from 'sonner';
import { PrintQueueDashboardPage } from '@/features/queue/pages/PrintQueueDashboardPage';
import type { HistoryRerunIdentity } from '@/types/api';

const { getAnalyticsQueueHistory, rerunFromHistory, dispatchPrintQueueJob, queuedJobs } = vi.hoisted(() => ({
  getAnalyticsQueueHistory: vi.fn(),
  rerunFromHistory: vi.fn(),
  dispatchPrintQueueJob: vi.fn(),
  queuedJobs: [] as unknown[],
}));
let reportMoveError: (message: string | null) => void;

vi.mock('sonner', () => ({ toast: { success: vi.fn(), error: vi.fn(), warning: vi.fn(), info: vi.fn(), dismiss: vi.fn() } }));
vi.mock('@tanstack/react-query', () => ({
  useQuery: ({ queryKey }: { queryKey: readonly unknown[] }) => ({
    data: queryKey[0] === 'queue-jobs' ? queuedJobs : undefined,
    isLoading: false,
    isFetching: false,
    error: null,
  }),
  useQueryClient: () => ({ invalidateQueries: vi.fn().mockResolvedValue(undefined) }),
}));
vi.mock('@/common/components/PageTemplate', () => ({
  PageTemplate: ({ children }: { children?: import('react').ReactNode }) => children ?? null,
}));
vi.mock('@/common/components/ui/Alert', () => ({
  Alert: ({ children }: { children?: import('react').ReactNode }) => <div role="alert">{children}</div>,
}));
vi.mock('@/common/components/modals/ConfirmationModal', () => ({
  ConfirmationModal: ({ isOpen, title, confirmButtonText, cancelButtonText, onConfirm, onCancel }: {
    isOpen: boolean;
    title: string;
    confirmButtonText?: string;
    cancelButtonText?: string;
    onConfirm: () => void;
    onCancel: () => void;
  }) =>
    isOpen ? (
      <div role="dialog" aria-label={title}>
        <button type="button" onClick={onCancel}>{cancelButtonText}</button>
        <button type="button" onClick={onConfirm}>{confirmButtonText}</button>
      </div>
    ) : null,
}));
vi.mock('@/common/components/HelpButton', () => ({ HelpButton: () => null }));
vi.mock('@/common/hooks/useKeyboardNavigation', () => ({ useKeyboardNavigation: () => ({ selectedIndex: -1 }) }));
vi.mock('@/common/hooks/useKeyboardShortcuts', () => ({ useKeyboardShortcuts: () => undefined }));
vi.mock('@/common/hooks/usePageTour', () => ({ usePageTour: () => ({ startTour: () => undefined }) }));
vi.mock('@/features/auth/hooks/useAuth', () => ({
  useAuth: () => ({ hasPermission: () => true, user: { id: 'operator' } }),
}));
vi.mock('@/services/api/history-rerun-intent', () => ({
  submitHistoryRerun: (
    _actorId: string, _jobId: string, reviewed: HistoryRerunIdentity,
    send: (reviewed: HistoryRerunIdentity) => Promise<unknown>,
  ) => send(reviewed),
}));
vi.mock('@/features/harvest/components/HarvestJobAction', () => ({ HarvestJobAction: () => null }));
vi.mock('@/features/queue/components/QueueFiltersBar', () => ({ TableFiltersBar: () => null }));
vi.mock('@/features/queue/components/QueueJobsTable', () => ({
  QueueJobsTable: ({ onDispatch }: { onDispatch: (jobId: string) => void }) => (
    <button type="button" onClick={() => onDispatch('job-2')}>Start Gear</button>
  ),
}));
vi.mock('@/features/queue/components/QueueJobsCollectionViews', () => ({
  QueueJobsCardView: () => null,
  QueueJobsListView: () => null,
}));
vi.mock('@/features/queue/components/QueueViewModeSelector', () => ({ QueueViewModeSelector: () => null }));
vi.mock('@/features/queue/components/DispatchRecoveryDialog', () => ({ DispatchRecoveryDialog: () => null }));
vi.mock('@/features/queue/components/JobDetailsModal', () => ({ default: () => null }));
vi.mock('@/features/queue/components/DispatchLogTab', () => ({ default: () => null }));
vi.mock('@/features/queue/components/QueueTimelineTab', () => ({ default: () => null }));
vi.mock('@/features/queue/components/AutoDispatchGlobalToggle', () => ({ AutoDispatchGlobalToggle: () => null }));
vi.mock('@/features/scheduling/components/ScheduleModal', () => ({ ScheduleModal: () => null }));
vi.mock('@/services/api', () => ({ apiClient: { getAnalyticsQueueHistory, rerunFromHistory, dispatchPrintQueueJob } }));
vi.mock('@/services/api/autoDispatchApi', () => ({ acknowledgeBedClearAndStart: vi.fn() }));
vi.mock('@/services/printer-signalr', () => ({
  printerSignalRService: {
    connect: () => undefined,
    onDispatchUploadProgress: () => () => undefined,
    getLastStatuses: () => new Map(),
    onPrinterStatusUpdate: () => () => undefined,
  },
}));
vi.mock('@/features/printers/hooks/useQueueSummariesFleet', () => ({
  queueSummariesFleetQueryKey: ['queue-summaries-fleet'],
}));
vi.mock('@/features/queue/hooks/useQueueReordering', () => ({
  useQueueReordering: ({ jobs, onError }: { jobs: unknown[]; onError: typeof reportMoveError }) => {
    reportMoveError = onError;
    return {
      jobs,
      announcement: '',
      isMoving: false,
      draggedJobId: null,
      moveJob: () => undefined,
      startDraggingJob: () => undefined,
      stopDraggingJob: () => undefined,
      canDropOnJob: () => false,
      reorderNeighbors: undefined,
    };
  },
}));

const benchy = { fileVersion: 'benchy', printerVersion: 'voron' };
const gear = { fileVersion: 'gear', printerVersion: 'voron' };
const reassigned = { ...benchy, printerVersion: 'another-printer' };
const unavailable = 'Original G-code unavailable or changed. Choose a file in the G-code library to queue a new print.';

function historyPage(rerunIdentity: HistoryRerunIdentity | null | undefined, extraEntries: object[] = []) {
  return {
    entries: [{
      id: 'job-1',
      jobName: 'Benchy',
      printerName: 'Voron',
      status: 'Completed',
      completionPercentage: 100,
      startedAtUtc: '2026-12-01T10:00:00Z',
      completedAtUtc: '2026-12-01T11:00:00Z',
      actualPrintTimeSeconds: 3600,
      ...(rerunIdentity === undefined ? {} : { rerunIdentity }),
    }, ...extraEntries],
    totalCount: 1 + extraEntries.length,
    stats: null,
  };
}

function renderHistory(viewMode: 'table' | 'cards') {
  localStorage.clear();
  localStorage.setItem('printfarmer-queue-history-viewmode', viewMode);
  return render(
    <MemoryRouter initialEntries={['/printQueue/history']}>
      <Routes>
        <Route path="/printQueue/:tabId" element={<PrintQueueDashboardPage />} />
      </Routes>
    </MemoryRouter>
  );
}

const rerunButton = (viewMode: 'table' | 'cards') =>
  screen.findByRole('button', { name: viewMode === 'table' ? 'Rerun Benchy' : 'Rerun' });

async function confirmRerun(viewMode: 'table' | 'cards') {
  fireEvent.click(await rerunButton(viewMode));
  await act(async () => {
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
  });
}

describe('PrintQueueDashboardPage History rerun (issue #4120)', () => {
  let confirmSpy: ReturnType<typeof vi.spyOn>;

  beforeEach(() => {
    queuedJobs.length = 0;
    dispatchPrintQueueJob.mockReset();
    getAnalyticsQueueHistory.mockReset().mockResolvedValue(historyPage(benchy));
    rerunFromHistory.mockReset().mockResolvedValue({ id: 'new-job' });
    confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(true);
  });

  afterEach(() => confirmSpy.mockRestore());

  it.each(['table', 'cards'] as const)(
    'reruns a %s History job missing from the active list with its reviewed file and printer',
    async (viewMode) => {
      renderHistory(viewMode);

      await confirmRerun(viewMode);

      expect(rerunFromHistory).toHaveBeenCalledExactlyOnceWith('job-1', benchy);
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
      expect(screen.queryByRole('alert')).not.toBeInTheDocument();
      await waitFor(() => expect(getAnalyticsQueueHistory).toHaveBeenCalledTimes(2));
    }
  );

  it('says when a confirmation only recovered a copy an earlier attempt queued', async () => {
    vi.mocked(toast.info).mockClear();
    rerunFromHistory.mockResolvedValueOnce({ id: 'earlier-copy', replayedExistingCopy: true });
    renderHistory('table');

    await confirmRerun('table');

    expect(toast.info).toHaveBeenCalledExactlyOnceWith(
      'This rerun was already queued by an earlier attempt. No new copy was added.');
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    vi.mocked(toast.info).mockClear();
    await confirmRerun('table');
    expect(toast.info).not.toHaveBeenCalled();
  });

  it('uses the selection, not the active list or a printer changed behind the dialog', async () => {
    queuedJobs.push({ job: { id: 'job-1', rowVersion: 'active-rv' } });
    renderHistory('table');
    fireEvent.click(await rerunButton('table'));
    getAnalyticsQueueHistory.mockResolvedValue(historyPage(reassigned));
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Refresh' }));
    });
    await waitFor(() => expect(getAnalyticsQueueHistory).toHaveBeenCalledTimes(2));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    });

    expect(rerunFromHistory).toHaveBeenCalledExactlyOnceWith('job-1', benchy);
  });

  it('submits a confirmation only once while the rerun is in flight', async () => {
    let finish!: () => void;
    rerunFromHistory.mockReturnValue(new Promise<void>((resolve) => { finish = resolve; }));
    renderHistory('table');
    fireEvent.click(await rerunButton('table'));

    fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    await act(async () => finish());

    expect(rerunFromHistory).toHaveBeenCalledExactlyOnceWith('job-1', benchy);
  });

  it('keeps suppressing a pending rerun of the same job after History remounts', async () => {
    let finishA!: () => void;
    rerunFromHistory.mockReturnValueOnce(new Promise<void>((resolve) => { finishA = resolve; }));
    renderHistory('table');
    fireEvent.click(await rerunButton('table'));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));

    fireEvent.click(screen.getByRole('tab', { name: 'Print Queue' }));
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Rerun Benchy' })).not.toBeInTheDocument());
    fireEvent.click(screen.getByRole('tab', { name: 'History' }));
    fireEvent.click(await rerunButton('table'));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));

    expect(rerunFromHistory).toHaveBeenCalledExactlyOnceWith('job-1', benchy);
    expect(screen.getByRole('dialog', { name: 'Rerun Print Job' })).toBeInTheDocument();

    await act(async () => finishA());
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    });

    expect(rerunFromHistory.mock.calls).toEqual([['job-1', benchy], ['job-1', benchy]]);
  });

  it('submits a different job on its first confirmation while an earlier rerun is in flight', async () => {
    getAnalyticsQueueHistory.mockResolvedValue(historyPage(benchy, [{
      id: 'job-2', rerunIdentity: gear, jobName: 'Gear', printerName: 'Voron', status: 'Completed',
      completionPercentage: 100, startedAtUtc: '2026-12-01T12:00:00Z', completedAtUtc: '2026-12-01T13:00:00Z',
      actualPrintTimeSeconds: 3600,
    }]));
    let rejectA!: (reason: unknown) => void;
    let finishB!: () => void;
    rerunFromHistory
      .mockReturnValueOnce(new Promise<void>((_resolve, reject) => { rejectA = reject; }))
      .mockReturnValueOnce(new Promise<void>((resolve) => { finishB = resolve; }));
    renderHistory('table');

    fireEvent.click(await screen.findByRole('button', { name: 'Rerun Benchy' }));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Gear' }));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));

    expect(rerunFromHistory.mock.calls).toEqual([['job-1', benchy], ['job-2', gear]]);

    await act(async () => rejectA({ statusCode: 412, message: 'Precondition failed' }));

    expect(screen.getByRole('alert')).toHaveTextContent('This item changed after you reviewed it.');
    expect(screen.getByRole('dialog', { name: 'Rerun Print Job' })).toBeInTheDocument();

    await act(async () => finishB());

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(screen.getByRole('alert')).toHaveTextContent('This item changed after you reviewed it.');
    expect(rerunFromHistory).toHaveBeenCalledTimes(2);
    expect(confirmSpy).not.toHaveBeenCalled();
  });

  it('keeps a later job failure visible when an earlier in-flight rerun then succeeds', async () => {
    getAnalyticsQueueHistory.mockResolvedValue(historyPage(benchy, [{
      id: 'job-2', rerunIdentity: gear, jobName: 'Gear', printerName: 'Voron', status: 'Completed',
      completionPercentage: 100, startedAtUtc: '2026-12-01T12:00:00Z', completedAtUtc: '2026-12-01T13:00:00Z',
      actualPrintTimeSeconds: 3600,
    }]));
    let finishA!: () => void;
    rerunFromHistory
      .mockReturnValueOnce(new Promise<void>((resolve) => { finishA = resolve; }))
      .mockRejectedValueOnce({ statusCode: 400, message: 'Calibration jobs cannot be rerun.' });
    renderHistory('table');

    fireEvent.click(await screen.findByRole('button', { name: 'Rerun Benchy' }));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Gear' }));
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    });

    expect(screen.getByRole('alert')).toHaveTextContent('Calibration jobs cannot be rerun.');

    await act(async () => finishA());

    expect(rerunFromHistory.mock.calls).toEqual([['job-1', benchy], ['job-2', gear]]);
    expect(screen.getByRole('alert')).toHaveTextContent('Calibration jobs cannot be rerun.');
  });

  it('clears an earlier, finished job failure when a later rerun succeeds', async () => {
    getAnalyticsQueueHistory.mockResolvedValue(historyPage(benchy, [{
      id: 'job-2', rerunIdentity: gear, jobName: 'Gear', printerName: 'Voron', status: 'Completed',
      completionPercentage: 100, startedAtUtc: '2026-12-01T12:00:00Z', completedAtUtc: '2026-12-01T13:00:00Z',
      actualPrintTimeSeconds: 3600,
    }]));
    rerunFromHistory.mockRejectedValueOnce({ statusCode: 400, message: 'Calibration jobs cannot be rerun.' });
    renderHistory('table');

    fireEvent.click(await screen.findByRole('button', { name: 'Rerun Gear' }));
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    });
    expect(screen.getByRole('alert')).toHaveTextContent('Calibration jobs cannot be rerun.');

    fireEvent.click(screen.getByRole('button', { name: 'Rerun Benchy' }));
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    });

    expect(rerunFromHistory.mock.calls).toEqual([['job-2', gear], ['job-1', benchy]]);
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('keeps a failure that arrived while another rerun dialog was open', async () => {
    getAnalyticsQueueHistory.mockResolvedValue(historyPage(benchy, [{
      id: 'job-2', rerunIdentity: gear, jobName: 'Gear', printerName: 'Voron', status: 'Completed',
      completionPercentage: 100, startedAtUtc: '2026-12-01T12:00:00Z', completedAtUtc: '2026-12-01T13:00:00Z',
      actualPrintTimeSeconds: 3600,
    }]));
    let rejectA!: (reason: unknown) => void;
    rerunFromHistory.mockReturnValueOnce(new Promise<void>((_resolve, reject) => { rejectA = reject; }));
    renderHistory('table');

    fireEvent.click(await screen.findByRole('button', { name: 'Rerun Benchy' }));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Gear' }));
    await act(async () => rejectA({ statusCode: 400, message: 'Calibration jobs cannot be rerun.' }));
    expect(screen.getByRole('dialog', { name: 'Rerun Print Job' })).toBeInTheDocument();

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    });

    expect(rerunFromHistory.mock.calls).toEqual([['job-1', benchy], ['job-2', gear]]);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(screen.getByRole('alert')).toHaveTextContent('Calibration jobs cannot be rerun.');
  });

  it('keeps a dispatch warning raised on the Print Queue tab while a rerun is pending', async () => {
    queuedJobs.push({ job: { id: 'job-2', name: 'Gear', rowVersion: 'queue-rv-2' } });
    dispatchPrintQueueJob.mockResolvedValue({ kind: 'reconciliation', dispatch: {} });
    let finish!: () => void;
    rerunFromHistory.mockReturnValueOnce(new Promise<void>((resolve) => { finish = resolve; }));
    renderHistory('table');
    fireEvent.click(await rerunButton('table'));
    fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    fireEvent.click(screen.getByRole('tab', { name: 'Print Queue' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Start Gear' }));
    const warning = 'Check the printer and queue while reconciliation runs.';
    expect(await screen.findByRole('alert')).toHaveTextContent(warning);

    await act(async () => finish());

    expect(rerunFromHistory).toHaveBeenCalledExactlyOnceWith('job-1', benchy);
    expect(dispatchPrintQueueJob).toHaveBeenCalledExactlyOnceWith('job-2', 'queue-rv-2');
    expect(screen.getByRole('alert')).toHaveTextContent(warning);
  });

  it('keeps a queue error reported again with identical text behind the rerun dialog', async () => {
    renderHistory('table');
    const warning = 'Could not move job.';
    act(() => reportMoveError(warning));
    expect(screen.getByRole('alert')).toHaveTextContent(warning);
    fireEvent.click(await rerunButton('table'));
    act(() => reportMoveError(warning));

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Rerun Job' }));
    });

    expect(rerunFromHistory).toHaveBeenCalledExactlyOnceWith('job-1', benchy);
    expect(screen.getByRole('alert')).toHaveTextContent(warning);
  });

  it('clears a queue error already visible when the rerun dialog opened', async () => {
    renderHistory('table');
    act(() => reportMoveError('Could not move job.'));
    expect(screen.getByRole('alert')).toHaveTextContent('Could not move job.');

    await confirmRerun('table');

    expect(rerunFromHistory).toHaveBeenCalledExactlyOnceWith('job-1', benchy);
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('enqueues nothing without a reviewed file and printer even if an active revision exists', async () => {
    queuedJobs.push({ job: { id: 'job-1', rowVersion: 'active-rv' } });
    getAnalyticsQueueHistory.mockResolvedValue(historyPage(undefined));
    renderHistory('cards');

    await confirmRerun('cards');

    expect(rerunFromHistory).not.toHaveBeenCalled();
    expect(screen.getByRole('alert')).toHaveTextContent(unavailable);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    await waitFor(() => expect(getAnalyticsQueueHistory).toHaveBeenCalledTimes(2));
  });

  it('shows the original G-code alert without retrying a refused copy', async () => {
    rerunFromHistory.mockRejectedValueOnce({ statusCode: 400, message: unavailable });
    renderHistory('cards');
    await confirmRerun('cards');
    expect(screen.getByRole('alert')).toHaveTextContent(unavailable);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(rerunFromHistory).toHaveBeenCalledExactlyOnceWith('job-1', benchy);
    expect(confirmSpy).not.toHaveBeenCalled();
  });

  it.each([
    'Original printer unavailable. Choose a file in the G-code library to queue a new print.',
    'Voron is out of service. Return it to service or queue a new print from the G-code library.',
  ])('shows “%s” without requiring another stale confirmation on a later attempt', async (message) => {
    rerunFromHistory.mockRejectedValue({ statusCode: 400, message });
    renderHistory('table');

    await confirmRerun('table');
    expect(rerunFromHistory).toHaveBeenCalledExactlyOnceWith('job-1', benchy);
    expect(screen.getByRole('alert')).toHaveTextContent(message);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();

    await confirmRerun('table');
    expect(rerunFromHistory).toHaveBeenCalledTimes(2);
    expect(screen.getByRole('alert')).toHaveTextContent(message);
    expect(confirmSpy).not.toHaveBeenCalled();
  });

  it('does not requeue a changed printer and confirms again with the refreshed History row', async () => {
    rerunFromHistory.mockRejectedValueOnce({ statusCode: 412, message: 'Precondition failed' });
    renderHistory('table');

    getAnalyticsQueueHistory.mockResolvedValue(historyPage(reassigned));
    await confirmRerun('table');

    expect(rerunFromHistory).toHaveBeenCalledExactlyOnceWith('job-1', benchy);
    expect(screen.getByRole('alert')).toHaveTextContent('This item changed after you reviewed it.');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    await waitFor(() => expect(getAnalyticsQueueHistory).toHaveBeenCalledTimes(2));
    expect(confirmSpy).not.toHaveBeenCalled();

    await confirmRerun('table');

    expect(confirmSpy).toHaveBeenCalledOnce();
    expect(rerunFromHistory).toHaveBeenCalledTimes(2);
    expect(rerunFromHistory).toHaveBeenLastCalledWith('job-1', reassigned);
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('keeps a rejected rerun visible as a failure', async () => {
    rerunFromHistory.mockRejectedValueOnce({ statusCode: 400, message: 'Calibration jobs cannot be rerun.' });
    renderHistory('table');

    await confirmRerun('table');

    expect(rerunFromHistory).toHaveBeenCalledExactlyOnceWith('job-1', benchy);
    expect(screen.getByRole('alert')).toHaveTextContent('Calibration jobs cannot be rerun.');
  });
});
