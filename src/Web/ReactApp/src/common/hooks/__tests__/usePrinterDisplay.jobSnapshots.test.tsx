import { renderHook } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { usePrinterDisplay } from '../usePrinterDisplay';
import { useCurrentJobThumbnail } from '@/features/printers/hooks/useCurrentJobThumbnail';
import { PrinterBackend, type Printer, type PrinterStatusUpdate } from '@/types/api';

const mocks = vi.hoisted(() => ({
  statuses: new Map<string, PrinterStatusUpdate>(),
  thumbnail: vi.fn(() => new Promise<Blob>(() => {})),
}));
vi.mock('@/common/hooks/useSignalR', () => ({ usePrinterStatusUpdates: () => ({ printerStatuses: mocks.statuses }) }));
vi.mock('@/services/api', () => ({ apiClient: { getPrinterCurrentJobThumbnail: mocks.thumbnail } }));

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

  it('retains the matching list estimate when the identified job advances', () => {
    mocks.statuses.set('p', { id: 'p', isOnline: true, state: 'Printing', fileName: 'A.gcode', progress: 50 });
    const { result } = renderHook(() => usePrinterDisplay(listed));
    expect(result.current).toMatchObject({ progress: 50, currentJobThumbnailUrl: listed.currentJobThumbnailUrl,
      estimatedCompletionTimeUtc: listed.estimatedCompletionTimeUtc });
  });
});
