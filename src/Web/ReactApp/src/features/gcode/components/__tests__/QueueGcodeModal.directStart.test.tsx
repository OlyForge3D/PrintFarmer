import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { QueueGcodeModal } from '@/features/gcode/components/QueueGcodeModal';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { GcodeFile } from '@/types/api';

const { api, enqueue } = vi.hoisted(() => ({
  api: {
    getQueueOverview: vi.fn(),
    getQueueJob: vi.fn(),
    getQueueJobByRequestId: vi.fn(),
    getFilaments: vi.fn(),
    dispatchPrintQueueJob: vi.fn(),
    getPrinter: vi.fn(),
    getDispatchReconciliation: vi.fn(),
    recoverDispatchClaim: vi.fn(),
    confirmDispatchStarted: vi.fn(),
  },
  enqueue: vi.fn(),
}));

vi.mock('@/services/api', () => ({ apiClient: api }));
vi.mock('@/services/printJobQueueService', () => ({ printJobQueueService: { enqueue } }));
vi.mock('@/common/hooks/useApi', () => ({
  queryKeys: { printers: ['printers'] },
  usePrinterDetails: () => ({ data: undefined, isLoading: false, refetch: vi.fn() }),
}));
vi.mock('@/features/printers/components/ToolheadSpoolPicker', () => ({
  ToolheadSpoolPicker: () => null,
}));

const file = {
  id: 'file-1',
  name: 'benchy.gcode',
  extractedPrinterModel: 'MK4',
  extractedMaterial: 'PETG',
} as unknown as GcodeFile;

describe('QueueGcodeModal start print (issue #3947)', () => {
  beforeEach(() => {
    api.getQueueOverview.mockReset().mockResolvedValue([
      {
        printerId: 'printer-1',
        printerName: 'Printer 1',
        printerModel: 'MK4',
        isAvailable: true,
        supportedMaterials: ['PLA'],
      },
    ]);
    api.getFilaments.mockReset().mockResolvedValue([]);
    api.dispatchPrintQueueJob.mockReset().mockResolvedValue({ kind: 'accepted' });
    api.getPrinter.mockReset();
    api.getQueueJobByRequestId.mockReset().mockResolvedValue(null);
    enqueue.mockReset().mockResolvedValue({
      id: 'job-1',
      rowVersion: 'rv-1',
      assignedPrinterId: 'printer-1',
      assignedPrinterName: 'Printer 1',
    });
  });

  it.each([
    ['no spool loaded', { hasActiveSpool: false }],
    ['mismatched material', { hasActiveSpool: true, material: 'PLA' }],
  ])('queues and starts directly with %s and shows no spool dialog', async (_label, spoolInfo) => {
    api.getPrinter.mockResolvedValue({ id: 'printer-1', rowVersion: 'printer-rv', spoolInfo });

    await act(async () => {
      render(<QueueGcodeModal file={file} isOpen onClose={vi.fn()} />);
    });
    expect(api.getQueueOverview).toHaveBeenCalled();

    fireEvent.click(screen.getByLabelText('Auto-assign best available printer (recommended)'));
    fireEvent.change(screen.getByLabelText('Select printer for benchy.gcode'), {
      target: { value: 'printer-1' },
    });
    fireEvent.click(screen.getByRole('button', { name: 'Queue & Start Now' }));

    await waitFor(() => expect(api.dispatchPrintQueueJob).toHaveBeenCalledWith('job-1', 'rv-1'));
    expect(enqueue).toHaveBeenCalledWith(
      expect.objectContaining({ assignedPrinterId: 'printer-1' }),
      { allowAuthReplay: false, requestId: expect.any(String) },
    );
    expect(api.getPrinter).not.toHaveBeenCalled();
    expect(screen.queryByText(/No Spool Loaded|Material Mismatch/i)).not.toBeInTheDocument();
    expect(await screen.findByText('Print job dispatched to printer')).toBeInTheDocument();
  });

  it.each(['deadline', 'cancel', 'unmount'])('never chains Start from an enqueue after %s', async exit => {
    let complete!: (value: unknown) => void;
    enqueue.mockReturnValueOnce(new Promise(resolve => { complete = resolve; }));
    const { unmount } = await act(async () => render(<QueueGcodeModal file={file} isOpen onClose={vi.fn()} />));
    vi.useFakeTimers();
    try {
      fireEvent.click(screen.getByText('Queue & Start Now'));
      expect(screen.getByLabelText('Auto-assign best available printer (recommended)')).toBeDisabled();
      if (exit === 'cancel') fireEvent.click(screen.getByText('Cancel'));
      if (exit === 'unmount') unmount();
      if (exit === 'deadline') {
        await act(() => vi.advanceTimersByTimeAsync(10_000));
        await act(async () => {});
        expect(screen.getByRole('alert')).toHaveTextContent(
          'Can’t confirm whether benchy.gcode was queued. Check the queue before queueing it again.');
        expect(screen.getByRole('button', { name: 'Queue & Start Now' })).toBeDisabled();
        expect(screen.getByRole('button', { name: 'Queue for Later' })).toBeDisabled();
        expect(screen.getByRole('button', { name: 'Cancel' })).toBeEnabled();
      }
      await act(async () => complete({ id: 'late', rowVersion: 'rv-1' }));
      expect(api.dispatchPrintQueueJob).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it('reads back only its own request after a lost enqueue reply and starts only when asked', async () => {
    let complete!: (value: unknown) => void;
    enqueue.mockReturnValueOnce(new Promise(resolve => { complete = resolve; }));
    await act(async () => { render(<QueueGcodeModal file={file} isOpen onClose={vi.fn()} />); });
    fireEvent.click(screen.getByLabelText('Auto-assign best available printer (recommended)'));
    fireEvent.change(screen.getByLabelText('Select printer for benchy.gcode'), { target: { value: 'printer-1' } });
    vi.useFakeTimers();
    try {
      fireEvent.click(screen.getByRole('button', { name: 'Queue & Start Now' }));
      const requestId = enqueue.mock.calls[0][1].requestId as string;
      expect(requestId).toMatch(/^[0-9a-f-]{36}$/);
      await act(() => vi.advanceTimersByTimeAsync(10_000));
      await act(async () => {});
      expect(screen.getByRole('alert')).toHaveTextContent(
        'Can’t confirm whether benchy.gcode was queued. Check the queue before queueing it again.');
      expect(screen.getByRole('button', { name: 'Queue & Start Now' })).toBeDisabled();
      expect(screen.getByRole('button', { name: 'Queue for Later' })).toBeDisabled();

      api.getQueueJobByRequestId.mockResolvedValueOnce({
        id: 'job-7', status: 'Queued', rowVersion: 'rv-7', hasPendingBedClear: false,
        assignedPrinterId: 'printer-1', assignedPrinterName: 'Printer 1',
      });
      await act(async () => fireEvent.click(screen.getByLabelText('Check again whether benchy.gcode was queued')));
      await act(async () => complete({ id: 'job-7', rowVersion: 'rv-7', assignedPrinterName: 'Printer 1' }));
      expect(screen.getByText('Job Queued Successfully!')).toBeInTheDocument();
      // Focus lands on the summary, never on Start Print Now, so a repeated Enter can't start it.
      expect(document.activeElement).toHaveTextContent('benchy.gcode');
      expect(document.activeElement).not.toHaveRole('button');
      expect(api.getQueueJobByRequestId.mock.calls).toEqual([[requestId], [requestId]]);
      expect(api.getQueueJob).not.toHaveBeenCalled();
      expect(api.dispatchPrintQueueJob).not.toHaveBeenCalled();
      expect(enqueue).toHaveBeenCalledTimes(1);

      await act(async () => fireEvent.click(screen.getByRole('button', { name: /Start Print Now/ })));
      expect(api.dispatchPrintQueueJob).toHaveBeenCalledExactlyOnceWith('job-7', 'rv-7');
    } finally {
      vi.useRealTimers();
    }
  });

  it('shows a found job that changed after it was queued as one to review, not a success', async () => {
    enqueue.mockReturnValueOnce(new Promise(() => {}));
    let read!: (value: unknown) => void;
    api.getQueueJobByRequestId.mockReturnValueOnce(new Promise(resolve => { read = resolve; }));
    await act(async () => { render(<QueueGcodeModal file={file} isOpen onClose={vi.fn()} />); });
    vi.useFakeTimers();
    try {
      fireEvent.click(screen.getByRole('button', { name: 'Queue & Start Now' }));
      await act(() => vi.advanceTimersByTimeAsync(10_000));
      expect(screen.getByText('Checking whether benchy.gcode was queued…')).toBeInTheDocument();
      await act(async () => read({
        id: 'job-7', status: 'Cancelled', rowVersion: 'rv-8', hasPendingBedClear: false,
        assignedPrinterId: 'printer-1', assignedPrinterName: 'Printer 1',
      }));
      expect(screen.getByRole('dialog', { name: 'Review This Job' })).toBeInTheDocument();
      expect(screen.queryByText('Job Queued Successfully!')).toBeNull();
      expect(screen.getByRole('alert')).toHaveTextContent('Review this job in the queue.');
      expect(screen.queryByRole('button', { name: /Start Print Now/ })).toBeNull();
      expect(api.dispatchPrintQueueJob).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it('checks only the queued job after a lost response and ignores late success', async () => {
    let finish!: (value: unknown) => void;
    api.dispatchPrintQueueJob.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    api.getQueueJob.mockRejectedValueOnce(new Error('offline')).mockResolvedValueOnce({
      id: 'job-1', assignedPrinterId: 'printer-1', status: 'Printing', rowVersion: 'rv-2',
      dispatchResult: { attemptId: 'first', outcome: 'Accepted' },
    });
    await act(async () => { render(<QueryClientProvider client={new QueryClient()}><QueueGcodeModal file={file} isOpen onClose={vi.fn()} /></QueryClientProvider>); });
    vi.useFakeTimers();
    try {
      fireEvent.click(screen.getByRole('button', { name: 'Queue & Start Now' }));
      await act(() => vi.advanceTimersByTimeAsync(10_000));
      await act(async () => finish({ kind: 'accepted' }));
      expect(screen.queryByText('Print job dispatched to printer')).toBeNull();
      expect(screen.queryByRole('button', { name: /Start Print Now/ })).toBeNull();
      const retry = screen.getByLabelText('Check again for Printer 1');
      retry.focus();
      await act(async () => fireEvent.click(retry));
      expect(screen.getByText('Print job dispatched to printer')).toBeInTheDocument();
      // The settled check returns focus to the job summary, not the page or a start control.
      expect(document.activeElement).not.toBe(document.body);
      expect(document.activeElement).toHaveTextContent('benchy.gcode');
      expect(document.activeElement?.tagName).not.toBe('BUTTON');
      expect(api.getQueueJob.mock.calls).toEqual([['job-1'], ['job-1']]);
      expect(enqueue).toHaveBeenCalledTimes(1);
      expect(api.dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it('confirms an unconfirmed start in place, then settles as started', async () => {
    api.dispatchPrintQueueJob.mockReturnValueOnce(new Promise(() => {}));
    api.getQueueJob.mockResolvedValueOnce({
      id: 'job-1', assignedPrinterId: 'printer-1', status: 'Starting', rowVersion: 'rv-2',
      dispatchResult: { attemptId: 'first', outcome: 'Unknown', requiresReconciliation: true },
    }).mockResolvedValueOnce({
      id: 'job-1', assignedPrinterId: 'printer-1', status: 'Printing', rowVersion: 'rv-3',
      dispatchResult: { attemptId: 'first', outcome: 'Accepted' },
    });
    api.getDispatchReconciliation.mockResolvedValue({ etag: '"state-7"', reconciliation: {
      printerId: 'printer-1', printerName: 'Printer 1', hasIndeterminateClaim: true, jobId: 'job-1',
      dispatchAttemptId: 'first', claimRevision: 4, recoveryPermission: true, printingMatchFileName: 'benchy.gcode',
    } });
    api.confirmDispatchStarted.mockResolvedValue(undefined);
    await act(async () => { render(<QueryClientProvider client={new QueryClient()}><QueueGcodeModal file={file} isOpen onClose={vi.fn()} /></QueryClientProvider>); });
    vi.useFakeTimers();
    try {
      fireEvent.click(screen.getByRole('button', { name: 'Queue & Start Now' }));
      await act(() => vi.advanceTimersByTimeAsync(10_000));
      await act(() => vi.advanceTimersByTimeAsync(0));

      const confirm = screen.getByRole('button', { name: 'It’s this print: confirm Printer 1 is printing this queued job' });
      expect(screen.getByText('Printer 1 is printing this file.')).toBeInTheDocument();
      await act(async () => fireEvent.click(confirm));
      await act(() => vi.advanceTimersByTimeAsync(0));

      expect(screen.getByText('Print job dispatched to printer')).toBeInTheDocument();
      expect(api.confirmDispatchStarted).toHaveBeenCalledExactlyOnceWith('printer-1', '"state-7"', expect.any(String),
        { dispatchAttemptId: 'first', claimRevision: 4 });
      expect(api.dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it('settles as started when an unconfirmed start is resolved elsewhere', async () => {
    api.dispatchPrintQueueJob.mockReturnValueOnce(new Promise(() => {}));
    api.getQueueJob.mockResolvedValueOnce({
      id: 'job-1', assignedPrinterId: 'printer-1', status: 'Starting', rowVersion: 'rv-2',
      dispatchResult: { attemptId: 'first', outcome: 'Unknown', requiresReconciliation: true },
    }).mockResolvedValue({
      id: 'job-1', assignedPrinterId: 'printer-1', status: 'Printing', rowVersion: 'rv-3',
      dispatchResult: { attemptId: 'first', outcome: 'Accepted' },
    });
    api.getDispatchReconciliation.mockResolvedValue({ etag: '"state-7"', reconciliation: {
      printerId: 'printer-1', printerName: 'Printer 1', hasIndeterminateClaim: true, jobId: 'job-1',
      dispatchAttemptId: 'first', claimRevision: 4, recoveryPermission: true, printingMatchFileName: null,
    } });
    await act(async () => { render(<QueryClientProvider client={new QueryClient()}><QueueGcodeModal file={file} isOpen onClose={vi.fn()} /></QueryClientProvider>); });
    vi.useFakeTimers();
    try {
      fireEvent.click(screen.getByRole('button', { name: 'Queue & Start Now' }));
      await act(() => vi.advanceTimersByTimeAsync(10_000));
      await act(() => vi.advanceTimersByTimeAsync(0));
      expect(screen.getByRole('button', { name: 'Resolve Printer 1' })).toBeInTheDocument();

      // Automatic reconciliation accepts the attempt; the saved job, not the claim snapshot, decides.
      await act(() => vi.advanceTimersByTimeAsync(3_000));
      await act(() => vi.advanceTimersByTimeAsync(0));

      expect(screen.getByText('Print job dispatched to printer')).toBeInTheDocument();
      expect(api.confirmDispatchStarted).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it('keeps Resolve disabled while a confirmation is in flight even if the offer lapses', async () => {
    api.dispatchPrintQueueJob.mockReturnValueOnce(new Promise(() => {}));
    api.getQueueJob.mockResolvedValue({
      id: 'job-1', assignedPrinterId: 'printer-1', status: 'Starting', rowVersion: 'rv-2',
      dispatchResult: { attemptId: 'first', outcome: 'Unknown', requiresReconciliation: true },
    });
    const offer = (printingMatchFileName: string | null) => ({ etag: '"state-7"', reconciliation: {
      printerId: 'printer-1', printerName: 'Printer 1', hasIndeterminateClaim: true, jobId: 'job-1',
      dispatchAttemptId: 'first', claimRevision: 4, recoveryPermission: true, printingMatchFileName,
    } });
    api.getDispatchReconciliation.mockResolvedValueOnce(offer('benchy.gcode')).mockResolvedValueOnce(offer('benchy.gcode'))
      .mockResolvedValue(offer(null));
    api.confirmDispatchStarted.mockReturnValue(new Promise(() => {}));
    await act(async () => { render(<QueryClientProvider client={new QueryClient()}><QueueGcodeModal file={file} isOpen onClose={vi.fn()} /></QueryClientProvider>); });
    vi.useFakeTimers();
    try {
      fireEvent.click(screen.getByRole('button', { name: 'Queue & Start Now' }));
      await act(() => vi.advanceTimersByTimeAsync(10_000));
      await act(() => vi.advanceTimersByTimeAsync(0));
      // Click partway through the poll interval so the next poll lands while the request is pending.
      await act(() => vi.advanceTimersByTimeAsync(5_000));
      await act(async () => fireEvent.click(screen.getByRole('button', { name: 'It’s this print: confirm Printer 1 is printing this queued job' })));
      await act(() => vi.advanceTimersByTimeAsync(0));

      // The reconciliation poll now reports no match while the request is still pending.
      await act(() => vi.advanceTimersByTimeAsync(6_000));
      expect(api.getDispatchReconciliation.mock.calls.length).toBeGreaterThanOrEqual(3);

      expect(screen.getByRole('button', { name: 'Confirming…' })).toBeDisabled();
      expect(screen.getByRole('button', { name: 'Resolve Printer 1' })).toBeDisabled();
    } finally {
      vi.useRealTimers();
    }
  });

  it('shows a backend rejection sentence as is, without the error code', async () => {
      const sentence = 'Upload to Printer 1 failed: the printer reports no writable storage. ' +
        'Check that its USB drive is inserted and writable, then start the job again.';
      api.dispatchPrintQueueJob.mockResolvedValue({
        kind: 'conflict', httpStatus: 409, errorCode: 'backend_rejected', detail: sentence,
      });
      await act(async () => {
        render(<QueryClientProvider client={new QueryClient()}><QueueGcodeModal file={file} isOpen onClose={vi.fn()} /></QueryClientProvider>);
      });
      fireEvent.click(screen.getByLabelText('Auto-assign best available printer (recommended)'));
      fireEvent.change(screen.getByLabelText('Select printer for benchy.gcode'), { target: { value: 'printer-1' } });
      fireEvent.click(screen.getByRole('button', { name: 'Queue & Start Now' }));
      expect(await screen.findByText(sentence)).toBeInTheDocument();
      expect(screen.queryByText(/backend_rejected/)).not.toBeInTheDocument();
  });

  it('recovers the blocking copy without enqueueing or dispatching the new print again', async () => {
      const owner = { printerId: 'printer-1', printerName: 'Printer 1', jobId: 'old-job', dispatchAttemptId: 'old-attempt' };
      api.dispatchPrintQueueJob.mockResolvedValue({ kind: 'conflict', recovery: owner });
      api.getDispatchReconciliation.mockResolvedValue({ reconciliation: { ...owner, jobName: 'Previous plate',
        hasIndeterminateClaim: true, senderSettled: true, recoveryPermission: true, canMarkFinished: true, claimRevision: 7 }, etag: '"7"' });
      await act(async () => {
        render(<QueryClientProvider client={new QueryClient()}><QueueGcodeModal file={file} isOpen onClose={vi.fn()} /></QueryClientProvider>);
      });
      fireEvent.click(screen.getByLabelText('Auto-assign best available printer (recommended)'));
      fireEvent.change(screen.getByLabelText('Select printer for benchy.gcode'), { target: { value: 'printer-1' } });
      fireEvent.click(screen.getByRole('button', { name: 'Queue & Start Now' }));
      expect(await screen.findByText('Previous plate')).toBeInTheDocument();
      expect(screen.getByRole('dialog')).toHaveTextContent('benchy.gcode was not started');
      fireEvent.click(screen.getByLabelText('I checked Printer 1 and it is idle'));
      fireEvent.click(screen.getByRole('button', { name: 'Mark finished' }));
      expect(await screen.findByRole('button', { name: /Start Print Now/ })).toBeEnabled();
      expect(api.recoverDispatchClaim).toHaveBeenCalledWith('printer-1', '"7"', expect.any(String),
        expect.objectContaining({ dispatchAttemptId: 'old-attempt', completedPrintConfirmed: true }));
      expect(enqueue).toHaveBeenCalledTimes(1);
      expect(api.dispatchPrintQueueJob).toHaveBeenCalledTimes(1);
    });

  it('shows the start failure and re-enables Start Print Now when dispatch is rejected after queueing', async () => {
    api.dispatchPrintQueueJob.mockResolvedValue({
      kind: 'conflict',
      errorCode: 'printer_busy',
      detail: 'Printer is busy.',
    });

    await act(async () => {
      render(<QueueGcodeModal file={file} isOpen onClose={vi.fn()} />);
    });

    fireEvent.click(screen.getByLabelText('Auto-assign best available printer (recommended)'));
    fireEvent.change(screen.getByLabelText('Select printer for benchy.gcode'), {
      target: { value: 'printer-1' },
    });
    fireEvent.click(screen.getByRole('button', { name: 'Queue & Start Now' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('printer_busy: Printer is busy.');
    expect(screen.getByRole('button', { name: /Start Print Now/ })).toBeEnabled();
    expect(screen.queryByText('Print job dispatched to printer')).not.toBeInTheDocument();
  });
});
