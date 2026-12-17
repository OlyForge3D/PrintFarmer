import { describe, it, expect, vi, beforeEach } from 'vitest';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { PrintJobPriority, type QueuedPrintJobWithFileMetaDto } from '@/types/api';
import { ActiveJobsWidget } from '../ActiveJobsWidget';

// Regression test for issue #2101: the dashboard widget summed all active jobs
// (Queued + Assigned + Printing + Paused) but labeled the total "in queue", even
// though /printQueue's own stats correctly separate queued/printing/paused.

vi.mock('@/common/hooks/useApi', () => ({
  useJobQueue: vi.fn(),
}));

import { useJobQueue } from '@/common/hooks/useApi';

describe('ActiveJobsWidget', () => {
  let queryClient: QueryClient;

  beforeEach(() => {
    queryClient = new QueryClient({
      defaultOptions: {
        queries: { retry: false },
      },
    });
    vi.clearAllMocks();
  });

  const renderWidget = (props = {}) => {
    return render(
      <MemoryRouter>
        <QueryClientProvider client={queryClient}>
          <ActiveJobsWidget {...props} />
        </QueryClientProvider>
      </MemoryRouter>
    );
  };

  it('chooses the first nonblank queue label and uses it for the thumbnail preview', () => {
    const data: QueuedPrintJobWithFileMetaDto[] = [
      { status: 'Printing', displayName: '', fileName: 'benchy.gcode', jobName: 'External print', thumbnailUrl: '/fixtures/benchy.png' },
      { status: 'Paused', displayName: ' ', fileName: 'bracket.gcode', jobName: 'bracket.gcode' },
      { status: 'Queued', displayName: 'Enclosure panel', fileName: 'storage-key.gcode', jobName: 'Queued print' },
      { status: 'Assigned', displayName: '', fileName: ' ', jobName: 'Assigned panel' },
    ].map(({ status, displayName, fileName, jobName, thumbnailUrl }) => {
      const timestamp = '2026-12-07T17:00:00Z';
      return {
        job: {
          id: status,
          name: jobName,
          status,
          priority: PrintJobPriority.Normal,
          queuePosition: 0,
          copies: 1,
          completedCopies: 0,
          remainingCopies: 1,
          createdAtUtc: timestamp,
          updatedAtUtc: timestamp,
          queuedAtUtc: timestamp,
        },
        gcodeFile: { id: '', name: displayName, fileName, fileSizeBytes: 0, createdAtUtc: timestamp, thumbnailUrl },
      };
    });
    vi.mocked(useJobQueue).mockReturnValue({ data } as ReturnType<typeof useJobQueue>);

    renderWidget();

    expect(screen.getByText('benchy.gcode')).toBeVisible();
    expect(screen.getByText('bracket.gcode')).toBeVisible();
    expect(screen.getByText('Enclosure panel')).toBeVisible();
    expect(screen.getByText('Assigned panel')).toBeVisible();

    fireEvent.click(screen.getByRole('button', { name: 'Preview thumbnail for benchy.gcode' }));
    const preview = screen.getByRole('dialog', { name: 'benchy.gcode' });
    expect(within(preview).getByRole('img', { name: 'benchy.gcode' })).toBeVisible();
  });

  it('labels a mix of Printing and Paused jobs (0 Queued) as active jobs, not queued', () => {
    // Matches the reported repro: /printQueue shows 0 queued, 1 printing, 1 paused,
    // yet the dashboard previously said "2 jobs in queue".
    vi.mocked(useJobQueue).mockReturnValue({
      data: [
        {
          job: { id: '1', status: 'Printing', queuePosition: 0 },
          gcodeFile: null,
          assignedPrinter: null,
        },
        {
          job: { id: '2', status: 'Paused', queuePosition: 0 },
          gcodeFile: null,
          assignedPrinter: null,
        },
      ],
    } as unknown as ReturnType<typeof useJobQueue>);

    renderWidget();

    expect(screen.getByText('2 active jobs')).toBeInTheDocument();
    expect(screen.queryByText(/in queue/i)).not.toBeInTheDocument();
  });

  it('singularizes the label for a single active job', () => {
    vi.mocked(useJobQueue).mockReturnValue({
      data: [
        {
          job: { id: '1', status: 'Printing', queuePosition: 0 },
          gcodeFile: null,
          assignedPrinter: null,
        },
      ],
    } as unknown as ReturnType<typeof useJobQueue>);

    renderWidget();

    expect(screen.getByText('1 active job')).toBeInTheDocument();
    expect(screen.getByText('Unknown Job')).toBeVisible();
  });

  it('shows "No Active Jobs" empty state when the queue is empty', () => {
    vi.mocked(useJobQueue).mockReturnValue({
      data: [],
    } as unknown as ReturnType<typeof useJobQueue>);

    renderWidget();

    expect(screen.getByText('No active jobs')).toBeInTheDocument();
    expect(screen.getByText('No Active Jobs')).toBeInTheDocument();
    expect(screen.queryByText(/in queue/i)).not.toBeInTheDocument();
  });
});
