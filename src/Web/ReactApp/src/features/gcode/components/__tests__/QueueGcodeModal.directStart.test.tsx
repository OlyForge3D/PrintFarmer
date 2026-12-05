import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { QueueGcodeModal } from '@/features/gcode/components/QueueGcodeModal';
import type { GcodeFile } from '@/types/api';

const { api, enqueue } = vi.hoisted(() => ({
  api: {
    getQueueOverview: vi.fn(),
    getFilaments: vi.fn(),
    dispatchPrintQueueJob: vi.fn(),
    getPrinter: vi.fn(),
  },
  enqueue: vi.fn(),
}));

vi.mock('@/services/api', () => ({ apiClient: api }));
vi.mock('@/services/printJobQueueService', () => ({ printJobQueueService: { enqueue } }));
vi.mock('@/common/hooks/useApi', () => ({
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
    expect(enqueue).toHaveBeenCalledWith(expect.objectContaining({ assignedPrinterId: 'printer-1' }));
    expect(api.getPrinter).not.toHaveBeenCalled();
    expect(screen.queryByText(/No Spool Loaded|Material Mismatch/i)).not.toBeInTheDocument();
    expect(await screen.findByText('Print job dispatched to printer')).toBeInTheDocument();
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
