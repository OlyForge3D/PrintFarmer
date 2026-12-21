import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { PrintQueueDashboardPage } from '@/features/queue/pages/PrintQueueDashboardPage';
import type { IsJobControlPending } from '@/features/queue/components/QueueJobActionButton';
import type { RenderStartCheck } from '@/features/queue/components/ManualStartCheck';
import type { QueuedPrintJobWithFileMetaDto } from '@/types/api';
import { toast } from 'sonner';

const {
  abortPrint,
  cancelActiveJob,
  cancelPrintQueueJob,
  pauseJob,
  resumeJob,
  acknowledgeBedClearAndStart,
  dispatchPrintQueueJob,
  getPrinter,
  getPrinterStatus,
  getQueueJob,
  queuedJobs,
} = vi.hoisted(() => ({
  abortPrint: vi.fn(),
  cancelActiveJob: vi.fn(),
  cancelPrintQueueJob: vi.fn(),
  pauseJob: vi.fn(),
  resumeJob: vi.fn(),
  acknowledgeBedClearAndStart: vi.fn(),
  dispatchPrintQueueJob: vi.fn(),
  getPrinter: vi.fn(),
  getPrinterStatus: vi.fn(),
  getQueueJob: vi.fn(),
  queuedJobs: [] as unknown[],
}));

vi.mock('sonner', () => ({ toast: { success: vi.fn(), error: vi.fn(), warning: vi.fn(), dismiss: vi.fn() } }));

vi.mock('@tanstack/react-query', () => ({
  useQuery: ({ queryKey }: { queryKey: readonly unknown[] }) => ({
    data: queryKey[0] === 'queue-jobs' ? [...queuedJobs] : queryKey[0] === 'queue-stats'
      ? { totalQueued: 3, totalPrinting: 2, totalPaused: 1, averageWaitTimeMinutes: 24 } : undefined,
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
  ConfirmationModal: ({
    isOpen,
    title,
    message,
    confirmButtonText,
    cancelButtonText,
    onConfirm,
    onCancel,
    children,
  }: {
    isOpen: boolean;
    title: string;
    message: string;
    confirmButtonText?: string;
    cancelButtonText?: string;
    onConfirm: () => void;
    onCancel: () => void;
    children?: React.ReactNode;
  }) =>
    isOpen ? (
      <div role="dialog" aria-label={title}>
        <p>{message}</p>
        {children}
        <button type="button" onClick={onCancel}>{cancelButtonText}</button>
        <button type="button" onClick={onConfirm}>{confirmButtonText}</button>
      </div>
    ) : null,
}));
vi.mock('@/common/components/HelpButton', () => ({ HelpButton: () => null }));
vi.mock('@/common/hooks/useKeyboardNavigation', () => ({
  useKeyboardNavigation: () => ({ selectedIndex: -1 }),
}));
vi.mock('@/common/hooks/useKeyboardShortcuts', () => ({ useKeyboardShortcuts: () => undefined }));
vi.mock('@/common/hooks/usePageTour', () => ({ usePageTour: () => ({ startTour: () => undefined }) }));
vi.mock('@/features/auth/hooks/useAuth', () => ({
  useAuth: () => ({ hasPermission: () => false }),
}));
vi.mock('@/features/queue/components/QueueFiltersBar', () => ({ TableFiltersBar: () => null }));
vi.mock('@/features/queue/components/QueueJobsTable', () => ({
  QueueJobsTable: ({
    jobs,
    renderStartCheck,
    onDispatch,
    onAbortPrint,
    onCancel,
    onPause,
    onResume,
    isJobControlPending,
  }: {
    jobs: QueuedPrintJobWithFileMetaDto[];
    renderStartCheck: RenderStartCheck;
    onDispatch?: (jobId: string) => void;
    onAbortPrint?: (jobId: string) => void;
    onCancel: (jobId: string) => void;
    onPause: (jobId: string) => void;
    onResume: (jobId: string) => void;
    isJobControlPending: IsJobControlPending;
  }) => (
    <div>
      {jobs.map((entry) => (
        <div key={entry.job.id} data-job-status={entry.job.status} data-start-check-focus tabIndex={-1}>
          {renderStartCheck(entry)}
          <button type="button" onClick={() => onDispatch?.(entry.job.id)}>
            Start {entry.job.id}
          </button>
          <button type="button" disabled={isJobControlPending(entry.job.id, 'abort')} onClick={() => onAbortPrint?.(entry.job.id)}>
            Abort {entry.job.id}
          </button>
          <button type="button" disabled={isJobControlPending(entry.job.id, 'pause')} onClick={() => onPause(entry.job.id)}>Pause {entry.job.id}</button>
          <button type="button" disabled={isJobControlPending(entry.job.id, 'resume')} onClick={() => onResume(entry.job.id)}>Resume {entry.job.id}</button>
          <button type="button" disabled={isJobControlPending(entry.job.id, 'cancel')} onClick={() => onCancel(entry.job.id)}>Cancel {entry.job.id}</button>
        </div>
      ))}
    </div>
  ),
}));
vi.mock('@/features/queue/components/DispatchRecoveryDialog', () => ({
  DispatchRecoveryDialog: ({
    isOpen,
    printerId,
    printerName,
    jobId,
  }: {
    isOpen: boolean;
    printerId: string;
    printerName?: string | null;
    jobId?: string | null;
  }) =>
    isOpen ? (
      <div role="dialog" aria-label="Dispatch recovery" data-printer-id={printerId} data-job-id={jobId}>
        {printerName}
      </div>
    ) : null,
}));
vi.mock('@/features/queue/components/QueueJobsCollectionViews', () => ({
  QueueJobsCardView: () => <div aria-label="Queue cards" />,
  QueueJobsListView: () => <div aria-label="Queue list" />,
}));
vi.mock('@/features/queue/components/QueueViewModeSelector', () => ({
  QueueViewModeSelector: () => null,
}));
vi.mock('@/features/queue/components/JobDetailsModal', () => ({ default: () => null }));
vi.mock('@/features/queue/components/QueueHistoryTab', () => ({ default: () => null }));
vi.mock('@/features/queue/components/DispatchLogTab', () => ({ default: () => null }));
vi.mock('@/features/queue/components/QueueTimelineTab', () => ({ default: () => null }));
vi.mock('@/features/queue/components/AutoDispatchGlobalToggle', () => ({
  AutoDispatchGlobalToggle: () => null,
}));
vi.mock('@/features/scheduling/components/ScheduleModal', () => ({ ScheduleModal: () => null }));
vi.mock('@/services/api', () => ({
  apiClient: { abortPrint, cancelActiveJob, cancelPrintQueueJob, pauseJob, resumeJob, dispatchPrintQueueJob, getPrinter, getPrinterStatus, getQueueJob },
}));
vi.mock('@/services/api/autoDispatchApi', () => ({ acknowledgeBedClearAndStart }));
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
  useQueueReordering: ({ jobs }: { jobs: unknown[] }) => ({
    jobs,
    announcement: '',
    isMoving: false,
    draggedJobId: null,
    moveJob: () => undefined,
    startDraggingJob: () => undefined,
    stopDraggingJob: () => undefined,
    canDropOnJob: () => false,
    reorderNeighbors: undefined,
  }),
}));

function dashboard() {
  return (
    <MemoryRouter initialEntries={['/printQueue/print-queue']}>
      <Routes>
        <Route path="/printQueue/:tabId" element={<PrintQueueDashboardPage />} />
      </Routes>
    </MemoryRouter>
  );
}

function renderDashboard(preference?: string) {
  localStorage.clear();
  if (preference) localStorage.setItem('printfarmer-queue-view-mode', preference);
  return render(dashboard());
}

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('PrintQueueDashboardPage tab-local layout', () => {
  it('only shows the live metrics inside Print Queue', () => {
    renderDashboard();
    expect(screen.getByText('Queued Jobs')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('tab', { name: 'Timeline' }));
    expect(screen.queryByText('Queued Jobs')).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('tab', { name: 'History' }));
    expect(screen.queryByText('Currently Printing')).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('tab', { name: 'Dispatch Log' }));
    expect(screen.queryByText('Paused Jobs')).not.toBeInTheDocument();
  });

  it('defaults phones to List but preserves an explicit saved Cards preference', () => {
    vi.stubGlobal('matchMedia', vi.fn(() => ({ matches: true } as MediaQueryList)));
    queuedJobs.length = 0;
    queuedJobs.push({ job: { id: 'phone-job', name: 'Bracket', status: 'Queued', priority: 'Normal' } });
    const { unmount } = renderDashboard();
    expect(screen.getByLabelText('Queue list')).toBeInTheDocument();
    expect(localStorage.getItem('printfarmer-queue-view-mode')).toBeNull();
    unmount();
    renderDashboard('cards');
    expect(screen.getByLabelText('Queue cards')).toBeInTheDocument();
  });
});

describe('PrintQueueDashboardPage start print (issue #3947)', () => {
  beforeEach(() => {
    dispatchPrintQueueJob.mockReset().mockResolvedValue({ kind: 'started', dispatch: {} });
    getPrinter.mockReset();
    queuedJobs.length = 0;
  });

  it.each([
    ['no spool loaded', undefined, { hasActiveSpool: false }],
    ['mismatched material', 'PETG', { hasActiveSpool: true, material: 'PLA' }],
  ])('starts directly with %s and shows no spool dialog', async (_label, requiredMaterialType, spoolInfo) => {
    getPrinter.mockResolvedValue({ id: 'printer-1', rowVersion: 'printer-rv', spoolInfo });
    queuedJobs.push({
      job: { id: 'job-1', name: 'Benchy', rowVersion: 'rv-1', requiredMaterialType },
      gcodeFile: { name: 'benchy.gcode', materialType: requiredMaterialType },
      assignedPrinter: { id: 'printer-1', name: 'Printer 1' },
    });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));

    await waitFor(() => expect(dispatchPrintQueueJob).toHaveBeenCalledWith('job-1', 'rv-1'));
    expect(getPrinter).not.toHaveBeenCalled();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(screen.queryByText(/No Spool Loaded|Material Mismatch/i)).not.toBeInTheDocument();
  });
});

describe('PrintQueueDashboardPage bed-clear confirmation on start', () => {
  const printerId = '3f2a1c9e-1111-4222-8333-444455556666';
  const busyConflict = (state: string) => ({
    kind: 'conflict',
    httpStatus: 409,
    errorCode: 'printer_busy_telemetry',
    detail: `Printer ${printerId} is not in an explicitly idle state per telemetry (observed '${state}').`,
  });

  beforeEach(() => {
    dispatchPrintQueueJob.mockReset();
    getPrinter.mockReset().mockResolvedValue({ id: printerId, configurationRevision: 7 });
    getPrinterStatus.mockReset();
    // Shape of the backend JobQueuePrintJobDto (assignedPrinterId, not printerId).
    getQueueJob.mockReset().mockResolvedValue({
      id: 'job-1',
      assignedPrinterId: printerId,
      rowVersion: 'fresh-job-rv',
      dispatchStateRowVersion: 'fresh-dispatch-rv',
    });
    acknowledgeBedClearAndStart.mockReset().mockResolvedValue({ kind: 'accepted', httpStatus: 202 });
    queuedJobs.length = 0;
    queuedJobs.push({
      job: { id: 'job-1', name: 'Benchy', status: 'Queued', rowVersion: 'rv-1', assignedPrinterId: printerId },
      assignedPrinter: { id: printerId, name: 'Voron 2.4' },
    });
  });

  it('bounds Start, fences late replies and checks only the saved job after an unreadable status', async () => {
    vi.useFakeTimers();
    let answer!: (value: unknown) => void;
    dispatchPrintQueueJob.mockReturnValue(new Promise(resolve => { answer = resolve; }));
    getQueueJob.mockReturnValueOnce(new Promise(() => {})).mockResolvedValueOnce({
      id: 'job-1', assignedPrinterId: printerId, status: 'Starting', rowVersion: 'rv-2',
      dispatchResult: { attemptId: 'first', outcome: 'Unknown', requiresReconciliation: true },
    });
    renderDashboard();
    const start = screen.getByRole('button', { name: 'Start job-1' });
    fireEvent.click(start);
    fireEvent.click(start);
    await act(() => vi.advanceTimersByTimeAsync(9999));
    expect(getQueueJob).not.toHaveBeenCalled();
    await act(() => vi.advanceTimersByTimeAsync(1));
    expect(screen.getByText('Checking Voron 2.4…')).toBeInTheDocument();
    await act(async () => answer(busyConflict('Complete')));
    expect(getPrinterStatus).not.toHaveBeenCalled();
    await act(() => vi.advanceTimersByTimeAsync(10_000));
    expect(screen.getByRole('alert')).toHaveTextContent('Can’t confirm Voron 2.4.');
    fireEvent.click(start);
    await act(async () => fireEvent.click(screen.getByRole('button', { name: /Check again/ })));
    fireEvent.click(screen.getByRole('button', { name: 'Resolve Voron 2.4' }));
    expect(screen.getByRole('dialog')).toHaveAttribute('data-job-id', 'job-1');
    expect(getQueueJob.mock.calls).toEqual([['job-1'], ['job-1']]);
    expect(dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
    expect(acknowledgeBedClearAndStart).not.toHaveBeenCalled();
  });

  it('checks an untyped 503 and keeps keyboard focus on retry, failure and Resolve', async () => {
    dispatchPrintQueueJob.mockResolvedValue({ kind: 'unavailable', httpStatus: 503, errorCode: 'dispatch_request_failed' });
    let fail!: () => void;
    getQueueJob.mockRejectedValueOnce(new Error('offline'))
      .mockReturnValueOnce(new Promise((_, reject) => { fail = reject; }))
      .mockResolvedValueOnce({
        id: 'job-1', assignedPrinterId: printerId, status: 'Starting', rowVersion: 'rv-2',
        dispatchResult: { attemptId: 'first', outcome: 'Unknown', requiresReconciliation: true },
      });
    renderDashboard();
    fireEvent.click(screen.getByText('Start job-1'));
    const retry = await screen.findByLabelText('Check again for Voron 2.4');
    retry.focus();
    fireEvent.click(retry);
    expect(screen.getByText('Checking Voron 2.4…').closest('[tabindex="-1"]')).toHaveFocus();
    await act(async () => fail());
    const second = screen.getByLabelText('Check again for Voron 2.4');
    expect(second).toHaveFocus();
    fireEvent.click(second);
    expect(await screen.findByLabelText('Resolve Voron 2.4')).toHaveFocus();
    expect(dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
  });

  it('uses active controls from the exact read while the queue collection is stale', async () => {
    vi.useFakeTimers();
    dispatchPrintQueueJob.mockRejectedValueOnce(new DOMException('timeout', 'TimeoutError'));
    const starting = {
      id: 'job-1', assignedPrinterId: printerId, status: 'Starting', rowVersion: 'rv-2',
      dispatchResult: { attemptId: 'first', outcome: 'InProgress' },
    };
    const later = (value: unknown) => new Promise(resolve => { setTimeout(() => resolve(value), 1000); });
    getQueueJob.mockResolvedValueOnce(starting)
      .mockImplementationOnce(() => later(starting))
      .mockImplementationOnce(() => later({
        id: 'job-1', assignedPrinterId: printerId, status: 'Cancelled', rowVersion: 'rv-3',
        dispatchResult: { attemptId: 'first', outcome: 'OperatorRecovered' },
      }));
    abortPrint.mockReset().mockResolvedValue({ success: true });
    renderDashboard();
    await act(async () => fireEvent.click(screen.getByText('Start job-1')));
    expect(screen.getByText('Starting')).toBeInTheDocument();
    expect(screen.queryByText(/Checking/)).toBeNull();
    await act(async () => fireEvent.click(screen.getByText('Abort job-1')));
    expect(abortPrint).toHaveBeenCalledTimes(1);
    // Background polls keep the confirmed text steady instead of flickering to Checking.
    for (let poll = 2; poll <= 3; poll++) {
      await act(() => vi.advanceTimersByTimeAsync(3000));
      expect(getQueueJob).toHaveBeenCalledTimes(poll);
      expect(screen.getByText('Starting')).toBeInTheDocument();
      expect(screen.queryByText(/Checking/)).toBeNull();
      await act(() => vi.advanceTimersByTimeAsync(1000));
    }
    expect(screen.queryByText('Starting')).toBeNull();
    expect(screen.getByText('Abort job-1').parentElement).toHaveAttribute('data-job-status', 'Cancelled');
    await act(async () => fireEvent.click(screen.getByText('Abort job-1')));
    expect(abortPrint).toHaveBeenCalledTimes(1);
    expect(getQueueJob).toHaveBeenCalledTimes(3);
  });

  it('returns focus to the row when a check holding focus settles', async () => {
    dispatchPrintQueueJob.mockResolvedValue({ kind: 'unavailable', httpStatus: 503, errorCode: 'dispatch_request_failed' });
    let finish!: (value: unknown) => void;
    getQueueJob.mockRejectedValueOnce(new Error('offline'))
      .mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    renderDashboard();
    fireEvent.click(screen.getByText('Start job-1'));
    const retry = await screen.findByLabelText('Check again for Voron 2.4');
    retry.focus();
    fireEvent.click(retry);
    await act(async () => finish({
      id: 'job-1', assignedPrinterId: printerId, status: 'Printing', rowVersion: 'rv-2',
      dispatchResult: { attemptId: 'first', outcome: 'Accepted' },
    }));
    expect(screen.queryByText(/Checking|Can’t confirm/)).toBeNull();
    await waitFor(() => expect(screen.getByText('Start job-1').parentElement).toHaveFocus());
    expect(dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
  });

  it('keeps the listed row when it has no printer for the exact read to match', async () => {
    queuedJobs[0] = {
      job: { id: 'job-1', name: 'Benchy', status: 'Queued', rowVersion: 'rv-1' },
    };
    dispatchPrintQueueJob.mockRejectedValueOnce(new DOMException('timeout', 'TimeoutError'));
    getQueueJob.mockResolvedValueOnce({
      id: 'job-1', assignedPrinterId: printerId, status: 'Starting', rowVersion: 'rv-2',
      dispatchResult: { attemptId: 'first', outcome: 'InProgress' },
    }).mockReturnValue(new Promise(() => {}));
    renderDashboard();
    await act(async () => fireEvent.click(screen.getByText('Start job-1')));
    expect(getQueueJob).toHaveBeenCalledWith('job-1');
    expect(screen.getByText('Abort job-1').parentElement).toHaveAttribute('data-job-status', 'Queued');
  });

  it('retains an exact negative for the same stale acknowledgement hint until its revision changes', async () => {
    const entry = { job: { id: 'job-1', assignedPrinterId: printerId, status: 'Queued', rowVersion: 'rv-1' },
      hasPendingBedClear: true, dispatchStateRowVersion: 'ds-1' };
    queuedJobs[0] = entry;
    getQueueJob.mockResolvedValue({ ...entry.job, hasPendingBedClear: false, dispatchStateRowVersion: 'ds-1' });
    const { rerender } = renderDashboard();
    await waitFor(() => expect(screen.queryByText(/Checking/)).toBeNull());
    queuedJobs[0] = { ...entry };
    rerender(dashboard());
    await act(async () => {});
    expect(getQueueJob).toHaveBeenCalledTimes(1);
    queuedJobs[0] = { ...entry, dispatchStateRowVersion: 'ds-2' };
    getQueueJob.mockReturnValueOnce(new Promise(() => {}));
    rerender(dashboard());
    await waitFor(() => expect(getQueueJob).toHaveBeenCalledTimes(2));
  });

  it('does not release a stale acknowledgement or keep checking indefinitely across dispatch revisions', async () => {
    const job = { id: 'job-1', assignedPrinterId: printerId, status: 'Queued', rowVersion: 'rv-1' };
    queuedJobs[0] = { job, assignedPrinter: { id: printerId, name: 'Voron 2.4' },
      hasPendingBedClear: true, dispatchStateRowVersion: 'ds-1' };
    getQueueJob.mockResolvedValue({ ...job, hasPendingBedClear: false, dispatchStateRowVersion: 'ds-2' });
    renderDashboard();
    const retry = await screen.findByLabelText('Check again for Voron 2.4');
    fireEvent.click(screen.getByText('Start job-1'));
    expect(getQueueJob).toHaveBeenCalledTimes(1);
    await act(async () => fireEvent.click(retry));
    expect(getQueueJob).toHaveBeenCalledTimes(2);
    expect(dispatchPrintQueueJob).not.toHaveBeenCalled();
    expect(acknowledgeBedClearAndStart).not.toHaveBeenCalled();
  });

  it('returns to the saved untouched row without replaying a request lost before admission', async () => {
    vi.useFakeTimers();
    dispatchPrintQueueJob.mockReturnValueOnce(new Promise(() => {}));
    getQueueJob.mockResolvedValueOnce({
      id: 'job-1', assignedPrinterId: printerId, status: 'Queued', rowVersion: 'rv-1', hasPendingBedClear: false,
    });
    renderDashboard();
    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));
    await act(() => vi.advanceTimersByTimeAsync(10_000));
    expect(getQueueJob).toHaveBeenCalledExactlyOnceWith('job-1');
    expect(screen.queryByText(/Checking|Can’t confirm/)).toBeNull();
    expect(dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
    await act(async () => fireEvent.click(screen.getByRole('button', { name: 'Start job-1' })));
    expect(dispatchPrintQueueJob).toHaveBeenNthCalledWith(2, 'job-1', 'rv-1');
  });

  it('restores Resolve only for a saved unknown claim and ignores the replaced attempt’s read', async () => {
    let finish!: (value: unknown) => void;
    getQueueJob.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    const row = (attemptId: string, outcome: string) => ({
      job: { id: 'job-1', assignedPrinterId: printerId, status: 'Starting', rowVersion: attemptId,
        dispatchResult: { attemptId, outcome, requiresReconciliation: outcome === 'Unknown' } },
      assignedPrinter: { id: printerId, name: 'Voron 2.4' },
    });
    queuedJobs[0] = row('first', 'InProgress');
    const { rerender, unmount } = renderDashboard();
    expect(screen.getByText('Checking Voron 2.4…')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Abort job-1' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Cancel job-1' })).toBeEnabled();
    await act(async () => {});
    queuedJobs[0] = row('second', 'InProgress');
    getQueueJob.mockReturnValueOnce(new Promise(() => {}));
    rerender(dashboard());
    await act(async () => finish(row('first', 'Unknown').job));
    expect(screen.queryByRole('button', { name: /Resolve/ })).toBeNull();
    unmount();
    queuedJobs[0] = row('second', 'Unknown');
    renderDashboard();
    expect(screen.getByRole('alert')).toHaveTextContent("can't confirm whether Voron 2.4 started");
    fireEvent.click(screen.getByRole('button', { name: 'Resolve Voron 2.4' }));
    expect(screen.getByRole('dialog')).toHaveAttribute('data-job-id', 'job-1');
    expect(dispatchPrintQueueJob).not.toHaveBeenCalled();
  });

  it('asks to confirm a clear bed when the printer reports Complete', async () => {
    dispatchPrintQueueJob.mockResolvedValue(busyConflict('Complete'));
    getPrinterStatus.mockResolvedValue({ id: printerId, isOnline: true, state: 'Complete' });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));

    const dialog = await screen.findByRole('dialog', { name: 'Confirm bed is clear' });
    const message = within(dialog).getByText('Remove the finished print from Voron 2.4 before starting:');
    const jobName = within(dialog).getByText('Benchy');
    expect(jobName).not.toBe(message);
    expect(jobName.tagName).toBe('P');
    expect(jobName).toHaveClass('font-mono');
    expect(jobName).toHaveTextContent(/^Benchy$/);
    expect(getQueueJob).toHaveBeenCalledWith('job-1');
    expect(acknowledgeBedClearAndStart).not.toHaveBeenCalled();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('shows a backend rejection sentence as is, without the error code', async () => {
    const sentence = "Upload to Voron 2.4 failed: its server did not accept the printer's API token. " +
      "Update the API token in the printer's settings, then start the job again.";
    dispatchPrintQueueJob.mockResolvedValue({
      kind: 'conflict', httpStatus: 409, errorCode: 'backend_rejected', detail: sentence,
    });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));

    expect(await screen.findByText(sentence)).toBeInTheDocument();
    expect(screen.queryByText(/backend_rejected/)).not.toBeInTheDocument();
  });

  it('asks to confirm a clear bed from the production HTTP 400 denial without re-reading status', async () => {
    dispatchPrintQueueJob.mockResolvedValue({
      ...busyConflict('Complete'),
      httpStatus: 400,
      observedPrinterState: 'Complete',
    });

    // A racy status read must not override what the dispatch gate observed.
    getPrinterStatus.mockResolvedValue({ id: printerId, isOnline: true, state: 'Printing' });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));

    expect(await screen.findByRole('dialog', { name: 'Confirm bed is clear' })).toBeInTheDocument();
    expect(getPrinterStatus).not.toHaveBeenCalled();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('opens recovery for the old owner, not the newly queued job', async () => {
    dispatchPrintQueueJob.mockResolvedValue({
      kind: 'conflict', httpStatus: 409, errorCode: 'dispatch_reconciliation_required',
      recovery: { jobId: 'old-job', printerId, printerName: 'Prusa', dispatchAttemptId: 'old-attempt' },
    });
    renderDashboard();
    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));
    const dialog = await screen.findByRole('dialog', { name: 'Dispatch recovery' });
    expect(dialog).toHaveAttribute('data-job-id', 'old-job');
    expect(dialog).toHaveTextContent('Prusa');
    expect(dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
    expect(acknowledgeBedClearAndStart).not.toHaveBeenCalled();
  });

  it('does not prompt when the dispatch gate observed a non-Complete state', async () => {
    dispatchPrintQueueJob.mockResolvedValue({
      ...busyConflict('Printing'),
      httpStatus: 400,
      observedPrinterState: 'Printing',
    });
    getPrinterStatus.mockResolvedValue({ id: printerId, isOnline: true, state: 'Complete' });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('printer_busy_telemetry');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(getPrinterStatus).not.toHaveBeenCalled();
  });

  it('acknowledges and starts exactly the reviewed job with fresh revisions on confirm', async () => {
    dispatchPrintQueueJob.mockResolvedValue(busyConflict('Complete'));
    getPrinterStatus.mockResolvedValue({ id: printerId, isOnline: true, state: 'complete' });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Bed is clear – Start' }));

    await waitFor(() => expect(acknowledgeBedClearAndStart).toHaveBeenCalledTimes(1));
    expect(acknowledgeBedClearAndStart).toHaveBeenCalledWith({
      jobId: 'job-1',
      printerId,
      jobETag: 'fresh-job-rv',
      dispatchStateETag: 'fresh-dispatch-rv',
      expectedPrinterConfigRevision: 7,
      idempotencyKey: expect.any(String),
    });
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
  });

  it('does nothing when the operator cancels', async () => {
    dispatchPrintQueueJob.mockResolvedValue(busyConflict('Complete'));
    getPrinterStatus.mockResolvedValue({ id: printerId, isOnline: true, state: 'Complete' });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Cancel' }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(acknowledgeBedClearAndStart).not.toHaveBeenCalled();
    expect(dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
  });

  it('shows the busy error with the printer name, not its id, for other states', async () => {
    dispatchPrintQueueJob.mockResolvedValue(busyConflict('Printing'));
    getPrinterStatus.mockResolvedValue({ id: printerId, isOnline: true, state: 'Printing' });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent(
      "printer_busy_telemetry: Printer Voron 2.4 is not in an explicitly idle state per telemetry (observed 'Printing')."
    );
    expect(alert).not.toHaveTextContent(printerId);
    expect(alert).toHaveTextContent('Check that the printer is idle, then refresh the queue');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(getQueueJob).not.toHaveBeenCalled();
  });

  it('requires a fresh review when the acknowledgement is stale', async () => {
    dispatchPrintQueueJob.mockResolvedValue(busyConflict('Complete'));
    getPrinterStatus.mockResolvedValue({ id: printerId, isOnline: true, state: 'Complete' });
    acknowledgeBedClearAndStart.mockResolvedValue({
      kind: 'stale',
      httpStatus: 412,
      errorCode: 'precondition_failed',
    });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Bed is clear – Start' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'This job or printer changed after you reviewed it.'
    );
    expect(acknowledgeBedClearAndStart).toHaveBeenCalledTimes(1);
  });

  it('gives bed-clear a separate deadline without repeating Start or acknowledgement', async () => {
    vi.useFakeTimers();
    dispatchPrintQueueJob.mockImplementation(() => new Promise(resolve => setTimeout(() =>
      resolve({ ...busyConflict('Complete'), observedPrinterState: 'Complete' }), 8000)));
    getQueueJob.mockResolvedValue({ id: 'job-1', rowVersion: 'rv-1', assignedPrinterId: printerId,
      dispatchStateRowVersion: 's1', status: 'Queued', hasPendingBedClear: false });
    acknowledgeBedClearAndStart.mockReturnValue(new Promise(() => {}));
    renderDashboard();
    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));
    await act(() => vi.advanceTimersByTimeAsync(8000));
    getQueueJob.mockReturnValueOnce(new Promise(() => {}));
    fireEvent.click(screen.getByRole('button', { name: 'Bed is clear – Start' }));
    await act(() => vi.advanceTimersByTimeAsync(9999));
    expect(screen.getByRole('dialog')).toBeInTheDocument();
    await act(() => vi.advanceTimersByTimeAsync(1));
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.getByText('Checking Voron 2.4…')).toBeInTheDocument();
    expect(acknowledgeBedClearAndStart).toHaveBeenCalledTimes(1);
    expect(dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
  });

  it('does not retry when the acknowledgement outcome is unknown', async () => {
    dispatchPrintQueueJob.mockResolvedValue(busyConflict('Complete'));
    getPrinterStatus.mockResolvedValue({ id: printerId, isOnline: true, state: 'Complete' });
    acknowledgeBedClearAndStart.mockRejectedValue({
      message: 'Network Error',
      statusCode: 500,
      isAxiosError: true,
    });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Bed is clear – Start' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Can’t confirm Voron 2.4.');
    expect(acknowledgeBedClearAndStart).toHaveBeenCalledTimes(1);
    expect(dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('shows the server rejection instead of an uncertain outcome', async () => {
    dispatchPrintQueueJob.mockResolvedValue(busyConflict('Complete'));
    getPrinterStatus.mockResolvedValue({ id: printerId, isOnline: true, state: 'Complete' });
    // Shape produced by the shared http client interceptor (ApiError).
    acknowledgeBedClearAndStart.mockRejectedValue({
      message: 'Operator role required.',
      statusCode: 403,
      data: { detail: 'Operator role required.' },
    });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Bed is clear – Start' }));

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Voron 2.4: Operator role required. Review the printer and queue');
    expect(alert).not.toHaveTextContent('Could not confirm whether the print started.');
    expect(acknowledgeBedClearAndStart).toHaveBeenCalledTimes(1);
  });

  it('does not prompt when the printer configuration revision is unavailable', async () => {
    dispatchPrintQueueJob.mockResolvedValue(busyConflict('Complete'));
    getPrinterStatus.mockResolvedValue({ id: printerId, isOnline: true, state: 'Complete' });
    getPrinter.mockResolvedValue({ id: printerId });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Start job-1' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(
      "Could not load the job's current state to confirm the bed is clear."
    );
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });
});

describe('PrintQueueDashboardPage direct controls without queue permissions', () => {
  const accepted = { success: true, message: 'Accepted', status: 'accepted', code: 'accepted', jobId: 'job-1' };
  function seed(status: string, rowVersion?: string) {
    queuedJobs.length = 0;
    queuedJobs.push({
      job: { id: 'job-1', name: 'Sample', status, assignedPrinterId: 'p1', rowVersion },
      assignedPrinter: { id: 'p1', name: 'Workshop' },
    });
    return renderDashboard('table');
  }
  const click = (name: string) => fireEvent.click(screen.getByRole('button', { name }));

  beforeEach(() => {
    vi.clearAllMocks();
    for (const command of [abortPrint, pauseJob, resumeJob, cancelActiveJob, cancelPrintQueueJob]) command.mockReset();
  });

  it('sends one confirmed cancellation during Pause and names the responding printer after reassignment', async () => {
    let finish!: () => void;
    pauseJob.mockReturnValueOnce(new Promise<void>(resolve => { finish = resolve; }).then(() => accepted));
    cancelActiveJob.mockRejectedValue({ statusCode: 503, data: { success: false, printerName: 'North' }, message: 'printer p1 timeout' });
    seed('Printing');
    const pause = screen.getByRole('button', { name: 'Pause job-1' });
    act(() => { pause.click(); pause.click(); });
    expect(pauseJob).toHaveBeenCalledExactlyOnceWith('job-1');
    expect(pause).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Abort job-1' })).toBeEnabled();
    click('Cancel job-1');
    expect(cancelActiveJob).not.toHaveBeenCalled();
    click('Keep Job');
    expect(cancelActiveJob).not.toHaveBeenCalled();
    click('Cancel job-1');
    click('Cancel Job');
    await waitFor(() => expect(toast.error).toHaveBeenCalledWith('Couldn’t confirm cancellation on North. Check the printer before retrying.'));
    expect(toast.warning).not.toHaveBeenCalled();
    expect(screen.getByRole('button', { name: 'Cancel job-1' })).toBeEnabled();
    expect(pause).toBeDisabled();
    expect(toast.success).not.toHaveBeenCalled();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    await act(async () => finish());
    expect(pause).toBeEnabled();
    expect(toast.success).not.toHaveBeenCalled();
    expect(cancelActiveJob).toHaveBeenCalledExactlyOnceWith('job-1');
    expect(cancelPrintQueueJob).not.toHaveBeenCalled();
  });

  it('resets concurrent Resume and Abort independently on rejection and acceptance', async () => {
    let finishResume!: () => void;
    let rejectAbort!: (error: unknown) => void;
    resumeJob.mockReturnValueOnce(new Promise<void>(resolve => { finishResume = resolve; }).then(() => accepted));
    abortPrint.mockReturnValueOnce(new Promise((_, reject) => { rejectAbort = reject; }));
    seed('Paused');
    const resume = screen.getByRole('button', { name: 'Resume job-1' });
    const abort = screen.getByRole('button', { name: 'Abort job-1' });
    fireEvent.click(resume);
    expect(resume).toBeDisabled();
    expect(abort).toBeEnabled();
    fireEvent.click(abort);
    expect(abort).toBeDisabled();
    expect(resume).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Cancel job-1' })).toBeEnabled();
    await act(async () => rejectAbort({ statusCode: 502 }));
    expect(abort).toBeEnabled();
    expect(resume).toBeDisabled();
    await act(async () => finishResume());
    expect(resume).toBeEnabled();
    expect(abortPrint).toHaveBeenCalledExactlyOnceWith('job-1');
    expect(resumeJob).toHaveBeenCalledExactlyOnceWith('job-1');
    expect(toast.success).not.toHaveBeenCalled();
  });

  it.each([['Queued', 'p1'], ['Printing', 'p2']])('drops consent if the target changes to %s on %s', (status, assignedPrinterId) => {
    const { rerender } = seed('Printing');
    click('Cancel job-1');
    expect(screen.getByRole('dialog')).toBeVisible();
    queuedJobs[0] = { job: { id: 'job-1', status, assignedPrinterId, rowVersion: 'rv-2' } };
    rerender(dashboard());
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(cancelActiveJob).not.toHaveBeenCalled();
    expect(cancelPrintQueueJob).not.toHaveBeenCalled();
  });

  it.each([
    ['Printing', 'Pause', pauseJob],
    ['Paused', 'Resume', resumeJob],
    ['Starting', 'Abort', abortPrint],
  ] as const)('reports %s job %s rejection without backend IDs or automatic replay', async (status, action, command) => {
    command.mockRejectedValue({ statusCode: 502, data: { success: false, printerName: ' North ' }, message: 'p1 refused job-1' });
    seed(status);
    click(`${action} job-1`);
    await waitFor(() => expect(toast.error).toHaveBeenCalledWith(`${action} request rejected for North. Check the printer before retrying.`));
    expect(command).toHaveBeenCalledExactlyOnceWith('job-1');
    expect(toast.success).not.toHaveBeenCalled();
    expect(toast.warning).not.toHaveBeenCalled();
  });

  it.each([
    [new Error('Workshop timeout'), 'Couldn’t confirm abort on the printer. Check the printer before retrying.'],
    [{ statusCode: 503, data: { printerName: '  ' } }, 'Couldn’t confirm abort on the printer. Check the printer before retrying.'],
    [{ statusCode: 502, data: { printerName: '3f2a1c9e-1111-4222-8333-444455556666' } }, 'Abort request rejected for the printer. Check the printer before retrying.'],
    [{ statusCode: 404, data: { printerName: 'Hidden' } }, 'Abort unavailable for the printer. Refresh and check the printer before retrying.'],
  ] as const)('does not guess or disclose a target for an unusable Abort response %j', async (error, expected) => {
    abortPrint.mockRejectedValueOnce(error);
    seed('Printing');
    await act(async () => { click('Abort job-1'); });
    expect(toast.error).toHaveBeenCalledExactlyOnceWith(expected);
    expect(abortPrint).toHaveBeenCalledExactlyOnceWith('job-1');
  });

  it.each([
    ['Cancel', cancelActiveJob],
    ['Abort', abortPrint],
  ] as const)('keeps the accepted %s warning when an earlier Pause settles', async (action, command) => {
    const message = `North accepted ${action}, but a print may still start. Check the printer.`;
    let finishPause!: () => void;
    pauseJob.mockReturnValueOnce(new Promise<void>(resolve => { finishPause = resolve; }).then(() => accepted));
    command.mockResolvedValueOnce({ ...accepted, warningCode: 'start_in_progress', printerName: 'North', message: 'Workshop accepted Pause' });
    seed('Printing');
    click('Pause job-1');
    click(`${action} job-1`);
    if (action === 'Cancel') {
      expect(command).not.toHaveBeenCalled();
      expect(toast.warning).not.toHaveBeenCalled();
      click('Cancel Job');
    }
    await waitFor(() => expect(toast.warning).toHaveBeenCalledExactlyOnceWith(message));
    expect(screen.getByRole('button', { name: `${action} job-1` })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Pause job-1' })).toBeDisabled();
    await act(async () => finishPause());
    expect(screen.getByRole('button', { name: 'Pause job-1' })).toBeEnabled();
    expect(command).toHaveBeenCalledExactlyOnceWith('job-1');
    expect(cancelPrintQueueJob).not.toHaveBeenCalled();
    expect(toast.warning).toHaveBeenCalledTimes(1);
    expect(toast.dismiss).not.toHaveBeenCalled();
    expect(toast.success).not.toHaveBeenCalled();
    expect(toast.error).not.toHaveBeenCalled();
  });

  it('never infers an accepted Abort target from free text or the cached job', async () => {
    abortPrint.mockResolvedValueOnce({ ...accepted, warningCode: 'start_in_progress', message: 'Workshop accepted Cancel' });
    seed('Starting');
    await act(async () => { click('Abort job-1'); });
    expect(toast.warning).toHaveBeenCalledExactlyOnceWith('The printer accepted Abort, but a print may still start. Check the printer.');
    expect(abortPrint).toHaveBeenCalledExactlyOnceWith('job-1');
  });

  it('does not promote a warning-like message, unknown code or rejected response to an accepted warning', async () => {
    const message = 'Workshop accepted Abort, but a print may still start. Check the printer.';
    abortPrint.mockResolvedValueOnce({ ...accepted, message })
      .mockResolvedValueOnce({ ...accepted, message, warningCode: 'other' })
      .mockResolvedValueOnce({ success: false, message, warningCode: 'start_in_progress' });
    seed('Starting');
    for (let i = 0; i < 3; i++) await act(async () => { click('Abort job-1'); });
    expect(abortPrint).toHaveBeenCalledTimes(3);
    expect(toast.error).toHaveBeenCalledExactlyOnceWith('Abort request rejected for the printer. Check the printer before retrying.');
    expect(toast.warning).not.toHaveBeenCalled();
    expect(toast.success).not.toHaveBeenCalled();
  });

  it('does not add a success toast for accepted active Cancel and Abort', async () => {
    abortPrint.mockResolvedValue(accepted);
    cancelActiveJob.mockResolvedValue(accepted);
    seed('Paused');
    await act(async () => { click('Abort job-1'); });
    expect(abortPrint).toHaveBeenCalledExactlyOnceWith('job-1');
    click('Cancel job-1');
    await act(async () => { click('Cancel Job'); });
    expect(cancelActiveJob).toHaveBeenCalledExactlyOnceWith('job-1');
    expect(toast.success).not.toHaveBeenCalled();
    expect(toast.error).not.toHaveBeenCalled();
    expect(toast.warning).not.toHaveBeenCalled();
  });

  it('keeps another cancellation available and leaves its confirmation open when the first settles', async () => {
    let finish!: () => void;
    cancelActiveJob.mockReturnValueOnce(new Promise<void>(resolve => { finish = resolve; })
      .then(() => ({ ...accepted, jobId: 'job-Workshop' })))
      .mockResolvedValueOnce({ ...accepted, jobId: 'job-North' });
    queuedJobs.length = 0;
    for (const name of ['Workshop', 'North']) {
      queuedJobs.push({
        job: { id: `job-${name}`, status: 'Printing', rowVersion: `rv-${name}` },
        assignedPrinter: { name },
      });
    }
    renderDashboard('table');
    click('Cancel job-Workshop');
    click('Cancel Job');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Cancel job-Workshop' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Abort job-Workshop' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Pause job-Workshop' })).toBeEnabled();
    click('Cancel job-North');
    expect(screen.getByRole('dialog')).toBeVisible();
    await act(async () => finish());
    expect(screen.getByRole('button', { name: 'Cancel job-Workshop' })).toBeEnabled();
    expect(screen.getByRole('dialog')).toBeVisible();
    await act(async () => { click('Cancel Job'); });
    expect(cancelActiveJob).toHaveBeenLastCalledWith('job-North');
    expect(toast.success).not.toHaveBeenCalled();
  });

  it('keeps inactive cancellation a reviewed queue edit', async () => {
    cancelPrintQueueJob.mockRejectedValue({ statusCode: 400, message: 'Queue edit failed' });
    seed('Assigned', 'rv-1');
    click('Cancel job-1');
    click('Cancel Job');
    expect(await screen.findByRole('alert')).toHaveTextContent('Queue edit failed');
    expect(cancelPrintQueueJob).toHaveBeenCalledExactlyOnceWith('job-1', 'rv-1');
    expect(cancelActiveJob).not.toHaveBeenCalled();
    expect(toast.error).not.toHaveBeenCalled();
    expect(toast.success).not.toHaveBeenCalled();
  });

  it('does not send a waiting cancellation without a reviewed revision', () => {
    seed('Queued');
    click('Cancel job-1');
    expect(screen.getByRole('alert')).toHaveTextContent('This job has no reviewed revision');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(cancelPrintQueueJob).not.toHaveBeenCalled();
    expect(cancelActiveJob).not.toHaveBeenCalled();
  });
});

describe('PrintQueueDashboardPage unconfirmed start recovery', () => {
  const printerId = '3f2a1c9e-1111-4222-8333-444455556666';

  beforeEach(() => {
    abortPrint.mockReset();
    queuedJobs.length = 0;
    queuedJobs.push({
      job: { id: 'job-1', name: 'Benchy', rowVersion: 'rv-1', assignedPrinterId: printerId, status: 'Starting' },
      assignedPrinter: { id: printerId, name: 'Voron 2.4' },
    });
  });

  it('opens the recovery dialog instead of an error when abort needs reconciliation', async () => {
    abortPrint.mockRejectedValue({
      statusCode: 409,
      data: {
        error: 'dispatch_reconciliation_required',
        printerId,
        printerName: 'Voron 2.4',
        jobId: 'job-1',
      },
    });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Abort job-1' }));

    const dialog = await screen.findByRole('dialog', { name: 'Dispatch recovery' });
    expect(dialog).toHaveTextContent('Voron 2.4');
    expect(dialog).toHaveAttribute('data-printer-id', printerId);
    expect(dialog).toHaveAttribute('data-job-id', 'job-1');
    expect(abortPrint).toHaveBeenCalledExactlyOnceWith('job-1');
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('keeps the normal error for other abort conflicts', async () => {
    abortPrint.mockRejectedValue({ statusCode: 409, message: 'Job changed', data: { error: 'concurrency_conflict' } });
    renderDashboard();

    fireEvent.click(screen.getByRole('button', { name: 'Abort job-1' }));

    await waitFor(() => expect(abortPrint).toHaveBeenCalled());
    expect(screen.queryByRole('dialog', { name: 'Dispatch recovery' })).not.toBeInTheDocument();
  });
});
