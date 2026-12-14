import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { AxiosAdapter } from 'axios';
import { CompactPrinterCard } from '@/features/printers/components/CompactPrinterCard';
import { client } from '@/services/api/httpClient';
import type { Printer } from '@/types/api';

vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission: () => false }) }));
vi.mock('@/features/printers/hooks/usePrinterMenuActions', () => ({ usePrinterMenuActions: () => ({ items: [] }) }));
vi.mock('@/features/printers/hooks/useAutoDispatch', () => ({
  useAutoDispatchStatus: () => ({}), useSetAutoDispatchEnabled: () => ({}),
  useAutoDispatchReadyFlow: () => ({ confirmation: {}, markBedClear: {} }),
}));
vi.mock('@/features/printers/hooks/useQueueSummariesFleet', () => ({ useQueueSummaryFromFleet: () => ({}) }));
vi.mock('@/features/printers/hooks/useFailureDetectionAlert', () => ({ useFailureDetectionAlert: () => ({ recentEvents: [] }) }));
vi.mock('@/features/printers/hooks/usePrinterFailureDetectionStatus', () => ({ usePrinterFailureDetectionStatus: () => ({}) }));
vi.mock('@tanstack/react-query', () => ({ useQuery: () => ({}), useQueryClient: () => ({}) }));
vi.mock('@/services/assetService', () => ({ assetService: {
  getCoverImageUrl: (manufacturer: string, model: string) => `/covers/${manufacturer}/${model}.png`,
  getFallbackImageUrl: () => '/assets/printers/generic-corexy.svg',
} }));

const p = {
  id: '00000000-0000-4000-8000-000000000001', name: 'Test Printer', isEnabled: true, isOnline: true,
  state: 'Idle', manufacturerName: 'Prusa', modelName: 'MK4',
} as Printer;
const blob = new Blob(['synthetic preview'], { type: 'image/png' });
const createObjectURL = vi.fn<(image: Blob) => string>();
const revokeObjectURL = vi.fn<(src: string) => void>();
const previousAdapter = client.defaults.adapter;
const adapter = vi.fn<AxiosAdapter>();
const thumb = (revision: number) => `/api/printers/${p.id}/current-job/thumbnail?v=${String(revision).padStart(16, '0')}`;
const printing = { ...p, state: 'Printing', fileName: 'gear.gcode', currentJobThumbnailUrl: thumb(1) };
const renderCard = (printer: Printer) => render(<CompactPrinterCard printer={printer} />, { wrapper: MemoryRouter });

beforeEach(() => {
  adapter.mockReset().mockImplementation(async config => ({ config, status: 200, statusText: 'OK', headers: {}, data: blob }));
  client.defaults.adapter = adapter;
  createObjectURL.mockReset().mockReturnValue('blob:job-preview');
  revokeObjectURL.mockReset();
  vi.stubGlobal('URL', class extends URL {
    static createObjectURL = createObjectURL;
    static revokeObjectURL = revokeObjectURL;
  });
});
afterEach(() => {
  client.defaults.adapter = previousAdapter;
  vi.unstubAllGlobals();
});

describe('CompactPrinterCard images', () => {
  it('uses the decorative catalog model at rest; a failed cover falls back and a new model retries', () => {
    const { rerender } = renderCard(p);
    const tile = within(screen.getByTestId('compact-printer-image'));
    const cover = tile.getByAltText('');
    expect(cover).toHaveAttribute('src', '/covers/Prusa/MK4.png');
    expect(screen.getByRole('link', { name: /Test Printer, Idle/ })).toBeInTheDocument();
    fireEvent.error(cover);
    expect(tile.getByAltText('')).toHaveAttribute('src', '/assets/printers/generic-corexy.svg');
    rerender(<CompactPrinterCard printer={{ ...p, manufacturerName: 'Bambu', modelName: 'P1S' }} />);
    expect(tile.getByAltText('')).toHaveAttribute('src', '/covers/Bambu/P1S.png');
    rerender(<CompactPrinterCard printer={{ ...p, manufacturerName: undefined, modelName: undefined }} />);
    expect(tile.getByAltText('')).toHaveAttribute('src', '/assets/printers/generic-corexy.svg');
    expect(adapter).not.toHaveBeenCalled();
  });

  it('fetches the versioned proxy with the shared bearer interceptor, never with img src, then revokes on change and unmount', async () => {
    localStorage.setItem('auth-token', 'synthetic-test-session');
    createObjectURL.mockReturnValueOnce('blob:first-preview').mockReturnValueOnce('blob:second-preview');
    const { rerender, unmount } = renderCard(printing);
    const first = await screen.findByRole('img', { name: 'Model preview for gear.gcode' });
    expect(first).toHaveAttribute('src', 'blob:first-preview');
    expect(createObjectURL).toHaveBeenCalledExactlyOnceWith(blob);
    const [request] = adapter.mock.calls[0];
    expect(request.url).toBe(thumb(1).slice('/api'.length));
    expect(request.responseType).toBe('blob');
    expect(request.headers.Authorization).toBe('Bearer synthetic-test-session');
    expect(request.signal?.aborted).toBe(false);
    rerender(<CompactPrinterCard printer={{ ...printing, currentJobThumbnailUrl: thumb(2), fileName: 'second.gcode' }} />);
    expect(screen.queryByRole('img', { name: /preview for gear/ })).not.toBeInTheDocument();
    expect(request.signal?.aborted).toBe(true);
    expect(revokeObjectURL).toHaveBeenCalledWith('blob:first-preview');
    expect(await screen.findByRole('img', { name: 'Model preview for second.gcode' })).toHaveAttribute('src', 'blob:second-preview');
    expect(adapter.mock.calls[1][0].url).toBe(thumb(2).slice('/api'.length));
    unmount();
    expect(adapter.mock.calls[1][0].signal?.aborted).toBe(true);
    expect(revokeObjectURL.mock.calls).toEqual([['blob:first-preview'], ['blob:second-preview']]);
  });

  it('discards a late thumbnail response when the printer goes offline', async () => {
    let finish!: () => void;
    adapter.mockImplementationOnce(config => new Promise(resolve => {
      finish = () => resolve({ config, status: 200, statusText: 'OK', headers: {}, data: blob });
    }));
    const { rerender } = renderCard(printing);
    await waitFor(() => expect(adapter).toHaveBeenCalledTimes(1));
    rerender(<CompactPrinterCard printer={{ ...printing, isOnline: false }} />);
    expect(adapter.mock.calls[0][0].signal?.aborted).toBe(true);
    await act(async () => { finish(); });
    expect(createObjectURL).not.toHaveBeenCalled();
    expect(within(screen.getByTestId('compact-printer-image')).getByAltText('')).toHaveAttribute('src', '/covers/Prusa/MK4.png');
  });

  it('distinguishes no model preview from a failed fetch and never sends auth to an external thumbnail URL', async () => {
    const { rerender } = renderCard({ ...printing, currentJobThumbnailUrl: undefined });
    expect(screen.getByRole('img', { name: 'No model preview' })).toBeInTheDocument();
    expect(adapter).not.toHaveBeenCalled();
    rerender(<CompactPrinterCard printer={{ ...printing, currentJobThumbnailUrl: 'https://other.invalid/file.png' }} />);
    expect(await screen.findByRole('img', { name: 'Model preview unavailable' })).toBeInTheDocument();
    expect(adapter).not.toHaveBeenCalled();
    adapter.mockRejectedValueOnce(new Error('Thumbnail unavailable'));
    rerender(<CompactPrinterCard printer={printing} />);
    expect(await screen.findByRole('img', { name: 'Model preview unavailable' })).toBeInTheDocument();
    expect(adapter).toHaveBeenCalledTimes(1);
    expect(createObjectURL).not.toHaveBeenCalled();
  });
});
