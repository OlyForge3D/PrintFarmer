import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { PrintQueueDashboardPage } from '@/features/queue/pages/PrintQueueDashboardPage';

const {
  abortPrint,
  acknowledgeBedClearAndStart,
  dispatchPrintQueueJob,
  getPrinter,
  getPrinterStatus,
  getQueueJob,
  queuedJobs,
} = vi.hoisted(() => ({
  abortPrint: vi.fn(),
  acknowledgeBedClearAndStart: vi.fn(),
  dispatchPrintQueueJob: vi.fn(),
  getPrinter: vi.fn(),
  getPrinterStatus: vi.fn(),
  getQueueJob: vi.fn(),
  queuedJobs: [] as unknown[],
}));

vi.mock('@tanstack/react-query', () => ({
  useQuery: ({ queryKey }: { queryKey: readonly unknown[] }) => ({
    data: queryKey[0] === 'queue-jobs' ? queuedJobs : queryKey[0] === 'queue-stats'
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
    onDispatch,
    onAbortPrint,
  }: {
    jobs: Array<{ job: { id: string } }>;
    onDispatch?: (jobId: string) => void;
    onAbortPrint?: (jobId: string) => void;
  }) => (
    <div>
      {jobs.map((entry) => (
        <div key={entry.job.id}>
          <button type="button" onClick={() => onDispatch?.(entry.job.id)}>
            Start {entry.job.id}
          </button>
          <button type="button" onClick={() => onAbortPrint?.(entry.job.id)}>
            Abort {entry.job.id}
          </button>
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
  apiClient: { abortPrint, dispatchPrintQueueJob, getPrinter, getPrinterStatus, getQueueJob },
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

function renderDashboard(preference?: string) {
  localStorage.clear();
  if (preference) localStorage.setItem('printfarmer-queue-view-mode', preference);
  return render(
    <MemoryRouter initialEntries={['/printQueue/print-queue']}>
      <Routes>
        <Route path="/printQueue/:tabId" element={<PrintQueueDashboardPage />} />
      </Routes>
    </MemoryRouter>,
  );
}

afterEach(() => vi.unstubAllGlobals());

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
      job: { id: 'job-1', name: 'Benchy', rowVersion: 'rv-1', assignedPrinterId: printerId },
      assignedPrinter: { id: printerId, name: 'Voron 2.4' },
    });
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

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'Could not confirm whether the print started.'
    );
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
    expect(abortPrint).toHaveBeenCalledWith('job-1', 'rv-1');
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
