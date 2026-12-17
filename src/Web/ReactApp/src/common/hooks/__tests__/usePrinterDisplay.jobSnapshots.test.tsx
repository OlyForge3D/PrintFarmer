import { act, render, renderHook, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { PropsWithChildren } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { usePrinterDisplay, usePrinterDisplays } from '../usePrinterDisplay';
import { usePrinters } from '@/common/hooks/useApi';
import { recordPrinterJobFrame } from '@/services/printerJobSnapshots';
import { useCurrentJobThumbnail } from '@/features/printers/hooks/useCurrentJobThumbnail';
import { FocusJob } from '@/features/printers/components/FocusTelemetry';
import { PrinterJobThumbnail } from '@/features/printers/components/PrinterJobThumbnail';
import { getPrinterCardState } from '@/features/printers/utils/printerCardState';
import { PrinterBackend, type Printer, type PrinterStatusUpdate } from '@/types/api';

const mocks = vi.hoisted(() => ({
  statuses: new Map<string, PrinterStatusUpdate>(),
  thumbnail: vi.fn(() => new Promise<Blob>(() => {})),
  getPrinters: vi.fn<() => Promise<Printer[]>>(),
}));
vi.mock('@/common/hooks/useSignalR', () => ({ usePrinterStatusUpdates: () => ({ printerStatuses: mocks.statuses }) }));
vi.mock('@/services/api', () => ({ apiClient: { getPrinterCurrentJobThumbnail: mocks.thumbnail, getPrinters: mocks.getPrinters } }));

const listed: Printer = {
  id: 'p', name: 'Printer', backend: PrinterBackend.Moonraker, isOnline: true, state: 'Printing',
  jobName: 'batch/A.gcode', fileName: 'A.gcode', currentJobThumbnailUrl: '/api/printers/p/current-job/thumbnail?v=aaaaaaaaaaaaaaaa',
  progress: 44, currentLayer: 101, totalLayers: 234, printTimeLeftSeconds: 3600, estimatedCompletionTimeUtc: '2026-10-30T15:00:00Z',
};

describe('current job snapshot coherence', () => {
  beforeEach(() => { mocks.statuses.clear(); mocks.thumbnail.mockClear(); });

  it.each([
    { jobName: 'batch/B.gcode' },
    { fileName: 'B.gcode' },
    { fileName: 'A.gcode', jobName: 'other/A.gcode' },
    { fileName: 'A.gcode', progress: 0 },
  ])('does not fetch an old preview or restore old layers/ETA for %j', job => {
    mocks.statuses.set('p', { id: 'p', isOnline: true, state: 'Printing', ...job });
    const { result } = renderHook(() => {
      const printer = usePrinterDisplay(listed);
      return { printer, preview: useCurrentJobThumbnail(printer.currentJobThumbnailUrl) };
    });
    expect(result.current.printer).toMatchObject({
      ...job, currentJobThumbnailUrl: undefined, currentLayer: undefined, totalLayers: undefined,
      printTimeLeftSeconds: undefined, estimatedCompletionTimeUtc: undefined,
    });
    expect(result.current.preview.thumbnailSrc).toBeNull();
    expect(mocks.thumbnail).not.toHaveBeenCalled();
  });

  it.each([['Complete', 'Printing'], ['Cancelled', 'Starting'], ['Paused', 'Starting']])(
    'does not show the previous %s run when the same file is %s without progress', (prior, next) => {
      const previous = { ...listed, state: prior, progress: 100 };
      const now = Date.parse('2026-10-30T14:00:00Z');
      mocks.statuses.set('p', { id: 'p', isOnline: true, state: next, fileName: listed.fileName });
      function Job() {
        const printer = usePrinterDisplay(previous);
        const state = getPrinterCardState({ state: printer.state, isOnline: printer.isOnline, isEnabled: printer.isEnabled });
        return <><FocusJob printer={printer} state={state} now={now} /><PrinterJobThumbnail printer={printer} /></>;
      }
      render(<Job />);
      expect(screen.getByText('A.gcode')).toBeVisible();
      expect(screen.getByText('Progress not reported')).toBeVisible();
      expect(screen.queryByRole('progressbar')).not.toBeInTheDocument();
      expect(screen.queryByText(/100%|Layer|ETA|left/)).not.toBeInTheDocument();
      expect(screen.getByRole('img', { name: 'No model preview' })).toBeVisible();
      expect(mocks.thumbnail).not.toHaveBeenCalled();
    });

  it.each(['Printing', 'Paused'])('retains the matching estimate while the same job continues in %s', state => {
    mocks.statuses.set('p', { id: 'p', isOnline: true, state, fileName: 'A.gcode', progress: 50 });
    const { result } = renderHook(() => usePrinterDisplay(listed));
    expect(result.current).toMatchObject({ progress: 50, currentJobThumbnailUrl: listed.currentJobThumbnailUrl,
      estimatedCompletionTimeUtc: listed.estimatedCompletionTimeUtc });
  });

  it('rejects a late list response for the old run but accepts a read begun after the restart', async () => {
    let finishOldRead!: (printers: Printer[]) => void;
    mocks.getPrinters.mockReturnValueOnce(new Promise(resolve => { finishOldRead = resolve; }));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const { result } = renderHook(() => {
      const { data = [], refetch } = usePrinters();
      return { display: usePrinterDisplays(data)[0], refetch };
    }, { wrapper: ({ children }: PropsWithChildren) => <QueryClientProvider client={client}>{children}</QueryClientProvider> });
    await waitFor(() => expect(mocks.getPrinters).toHaveBeenCalledOnce());
    for (const state of ['Complete', 'Starting', 'Printing']) {
      const frame = { id: listed.id, isOnline: true, state, fileName: listed.fileName };
      recordPrinterJobFrame(frame, mocks.statuses.get(frame.id));
      mocks.statuses.set(frame.id, frame);
    }
    finishOldRead([listed]);
    await waitFor(() => expect(result.current.display).toMatchObject({
      fileName: listed.fileName, progress: undefined, currentLayer: undefined, totalLayers: undefined,
      printTimeLeftSeconds: undefined, estimatedCompletionTimeUtc: undefined, currentJobThumbnailUrl: undefined,
    }));
    const newRun = { ...listed, progress: 3, currentLayer: 7, printTimeLeftSeconds: 7000 };
    mocks.getPrinters.mockResolvedValueOnce([newRun]);
    await act(async () => { await result.current.refetch(); });
    await waitFor(() => expect(result.current.display).toMatchObject({
      progress: 3, currentLayer: 7, printTimeLeftSeconds: 7000, currentJobThumbnailUrl: newRun.currentJobThumbnailUrl,
    }));
  });
});
