import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { CameraCard } from '@/features/printers/components/CameraCard';
import type { Printer } from '@/types/api';

const { camerasMock, apiMock } = vi.hoisted(() => ({
  camerasMock: { usePrinterCameras: vi.fn() },
  apiMock: { getPrinterSnapshot: vi.fn(), getSnapshotPreview: vi.fn() },
}));

vi.mock('@/services/api', () => ({ apiClient: apiMock }));
vi.mock('@/features/cameras/hooks/usePrinterCameras', () => ({
  usePrinterCameras: camerasMock.usePrinterCameras,
}));

const printer = {
  id: 'printer-card-stream-snapshot',
  name: 'Stream Snapshot Printer',
  isOnline: true,
  state: 'Idle',
  cameraStreamUrl: 'http://printer.local/stream',
  cameraSnapshotUrl: 'http://printer.local/snapshot.jpg',
} as Printer;

describe('CameraCard preview fallback', () => {
  beforeEach(() => {
    localStorage.clear();
    localStorage.setItem(`printfarmer-camera-mode:printer:${printer.id}`, 'snapshot');
    camerasMock.usePrinterCameras.mockReset().mockReturnValue({
      data: [{ healthStatus: 'Healthy' }],
    });
    apiMock.getPrinterSnapshot.mockReset();
    apiMock.getSnapshotPreview.mockReset();
  });

  it('keeps a stream-only camera in stream mode without fetching or falling back to snapshots after failure', () => {
    render(<CameraCard printer={{ ...printer, cameraSnapshotUrl: undefined }} />);

    fireEvent.error(screen.getByAltText('Stream Snapshot Printer live camera feed'));

    expect(screen.getByRole('status', { name: 'Stream Snapshot Printer: Live stream unavailable' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Snapshot mode' })).not.toBeInTheDocument();
    expect(screen.queryByAltText('Stream Snapshot Printer camera preview')).not.toBeInTheDocument();
    expect(screen.queryByText(/showing snapshot/)).not.toBeInTheDocument();
    expect(screen.queryByTitle('Live stream active')).not.toBeInTheDocument();
    expect(apiMock.getPrinterSnapshot).not.toHaveBeenCalled();
    expect(apiMock.getSnapshotPreview).not.toHaveBeenCalled();
  });

  it('selects the displayed snapshot and reports stream failure separately from probe health', async () => {
    render(<CameraCard printer={printer} />);

    fireEvent.click(screen.getByRole('button', { name: 'Stream mode' }));
    fireEvent.error(screen.getByAltText('Stream Snapshot Printer live camera feed'));

    const snapshot = await screen.findByAltText('Stream Snapshot Printer camera preview');
    expect(snapshot.getAttribute('src')).toMatch(/^http:\/\/printer\.local\/snapshot\.jpg(?:\?_=\d+)?$/);
    expect(screen.getByRole('button', { name: 'Snapshot mode' })).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByRole('button', { name: 'Stream mode' })).toHaveAttribute('aria-pressed', 'false');
    expect(screen.getByText('Live stream unavailable · showing snapshot')).toHaveClass('sr-only');
    expect(screen.getByRole('group', { name: 'Stream Snapshot Printer preview mode' })).toHaveAttribute('title', 'Live stream unavailable · showing snapshot');
    expect(screen.getByText('Preview failed')).toHaveClass('sr-only');
    expect(screen.getByRole('status', { name: 'Preview failed · probe healthy' })).toBeInTheDocument();
    expect(screen.queryByTitle('Live stream active')).not.toBeInTheDocument();
  });

  it('uses compact accessible icons without routine probe or capability chips', () => {
    render(<CameraCard printer={{ ...printer, modelName: 'Test model', state: 'Printing' }} />);

    expect(screen.getByRole('button', { name: 'Snapshot mode' }).textContent).toBe('');
    expect(screen.getByRole('button', { name: 'Stream mode' }).textContent).toBe('');
    expect(screen.getByText('Probe healthy')).toHaveClass('sr-only');
    expect(screen.queryByText('Online')).not.toBeInTheDocument();
    expect(screen.queryByText('Printing')).not.toBeInTheDocument();
    expect(screen.queryByText('Test model')).not.toBeInTheDocument();
    expect(screen.getByText(printer.name)).toHaveAttribute('title', expect.stringContaining('Test model · Online · Printing'));
  });

  describe('reconnect status copy', () => {
    const observers: IntersectionObserverCallback[] = [];
    const protectedPrinter = {
      ...printer,
      id: 'printer-card-reconnect',
      cameraStreamUrl: '/api/printers/printer-card-reconnect/camera/stream',
      cameraSnapshotUrl: undefined,
    } as Printer;
    const setIntersecting = (isIntersecting: boolean) => act(() => {
      for (const callback of observers) callback([{ isIntersecting } as IntersectionObserverEntry], {} as IntersectionObserver);
    });
    const setDocumentVisibility = (state: DocumentVisibilityState) => {
      Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => state });
      act(() => { document.dispatchEvent(new Event('visibilitychange')); });
    };
    const previewStatus = (text: string) => screen.getByText(text).closest('[role="status"]');

    beforeEach(() => {
      observers.length = 0;
      localStorage.removeItem(`printfarmer-camera-mode:printer:${printer.id}`);
      vi.stubGlobal('IntersectionObserver', vi.fn(function (callback: IntersectionObserverCallback) {
        observers.push(callback);
        return { observe: vi.fn(), unobserve: vi.fn(), disconnect: vi.fn(), takeRecords: vi.fn(() => []) };
      }));
    });

    afterEach(() => {
      Reflect.deleteProperty(document, 'visibilityState');
      vi.unstubAllGlobals();
    });

    it('reports paused offscreen or hidden and connecting while a visible stream awaits its first frame', async () => {
      const fetchMock = vi.fn(() => new Promise<Response>(() => {}));
      vi.stubGlobal('fetch', fetchMock);
      render(<CameraCard printer={protectedPrinter} />);

      expect(previewStatus('Camera preview paused')).toHaveAttribute('aria-live', 'polite');
      expect(fetchMock).not.toHaveBeenCalled();

      setIntersecting(true);
      await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
      expect(previewStatus('Connecting to camera')).toHaveAttribute('aria-live', 'polite');
      expect(screen.queryByText('Camera unavailable')).toBeNull();

      setDocumentVisibility('hidden');
      expect(previewStatus('Camera preview paused')).toBeInTheDocument();

      setDocumentVisibility('visible');
      expect(previewStatus('Connecting to camera')).toBeInTheDocument();
    });

    it('keeps the failure copy when a visible stream genuinely fails', async () => {
      vi.stubGlobal('fetch', vi.fn(async () => { throw new Error('offline'); }));
      render(<CameraCard printer={protectedPrinter} />);

      setIntersecting(true);

      expect(await screen.findByText('Live stream unavailable; reconnecting')).toBeInTheDocument();
      expect(screen.queryByText('Connecting to camera')).toBeNull();

      setDocumentVisibility('hidden');
      expect(screen.getByText('Live stream unavailable; reconnecting')).toBeInTheDocument();
      expect(screen.queryByText('Camera preview paused')).toBeNull();

      setIntersecting(false);
      setDocumentVisibility('visible');
      expect(screen.getByText('Live stream unavailable; reconnecting')).toBeInTheDocument();
      setIntersecting(true);
      expect(screen.getByText('Live stream unavailable; reconnecting')).toBeInTheDocument();
      expect(screen.queryByText('Connecting to camera')).toBeNull();
    });

    it('drops a remembered stream failure once snapshot mode is selected', async () => {
      vi.stubGlobal('fetch', vi.fn(async () => { throw new Error('offline'); }));
      render(<CameraCard printer={{ ...protectedPrinter, cameraSnapshotUrl: 'http://printer.local/snapshot.jpg' }} />);
      setIntersecting(true);
      expect(await screen.findByRole('status', { name: /^Preview failed/ })).toBeInTheDocument();

      fireEvent.click(screen.getByRole('button', { name: 'Snapshot mode' }));

      expect(screen.getByRole('button', { name: 'Snapshot mode' })).toHaveAttribute('aria-pressed', 'true');
      expect(screen.queryByRole('status', { name: /^Preview failed/ })).toBeNull();
      expect(screen.queryByText('Live stream unavailable; reconnecting')).toBeNull();
    });

    it('keeps "Camera unavailable" when a displayed frame fails to load', () => {
      render(<CameraCard printer={{ ...printer, cameraSnapshotUrl: undefined }} />);
      setIntersecting(true);

      fireEvent.error(screen.getByAltText('Stream Snapshot Printer live camera feed'));

      expect(screen.getByText('Camera unavailable')).toBeInTheDocument();
      expect(screen.queryByText('Connecting to camera')).toBeNull();
    });
  });
});
