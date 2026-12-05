import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { PrintQueueDashboardPage } from '@/features/queue/pages/PrintQueueDashboardPage';

const { dispatchPrintQueueJob, getPrinter, queuedJobs } = vi.hoisted(() => ({
  dispatchPrintQueueJob: vi.fn(),
  getPrinter: vi.fn(),
  queuedJobs: [] as unknown[],
}));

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
vi.mock('@/common/components/ui/Alert', () => ({ Alert: () => null }));
vi.mock('@/common/components/modals/ConfirmationModal', () => ({ ConfirmationModal: () => null }));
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
  }: {
    jobs: Array<{ job: { id: string } }>;
    onDispatch?: (jobId: string) => void;
  }) => (
    <div>
      {jobs.map((entry) => (
        <button key={entry.job.id} type="button" onClick={() => onDispatch?.(entry.job.id)}>
          Start {entry.job.id}
        </button>
      ))}
    </div>
  ),
}));
vi.mock('@/features/queue/components/QueueJobsCollectionViews', () => ({
  QueueJobsCardView: () => null,
  QueueJobsListView: () => null,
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
  apiClient: { dispatchPrintQueueJob, getPrinter },
}));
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

function renderDashboard() {
  localStorage.clear();
  render(
    <MemoryRouter initialEntries={['/printQueue/print-queue']}>
      <Routes>
        <Route path="/printQueue/:tabId" element={<PrintQueueDashboardPage />} />
      </Routes>
    </MemoryRouter>,
  );
}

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
