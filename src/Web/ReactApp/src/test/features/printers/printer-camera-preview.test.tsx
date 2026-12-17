import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { PrinterCameraPreview } from '@/features/printers/components/PrinterCameraPreview';
import { apiClient } from '@/services/api';
import {
  CameraAccessMode,
  CameraSnapshotStrategy,
  CameraStreamFormat,
} from '@/types/api';

vi.mock('@/services/api', () => ({
  apiClient: {
    getPrinterSnapshot: vi.fn(),
    getSnapshotPreview: vi.fn(),
  },
}));

interface MockIntersectionObserverRecord {
  callback: IntersectionObserverCallback;
  observer: IntersectionObserver;
}

let mockIntersectionObservers: MockIntersectionObserverRecord[] = [];

function setPreviewIntersecting(isIntersecting: boolean, observerIndex = 0) {
  const mock = mockIntersectionObservers[observerIndex];
  if (!mock) {
    throw new Error('No mocked IntersectionObserver was registered.');
  }

  act(() => {
    mock.callback(
      [{ isIntersecting } as IntersectionObserverEntry],
      mock.observer
    );
  });
}

describe('PrinterCameraPreview', () => {
  const getPrinterSnapshotMock = vi.mocked(apiClient.getPrinterSnapshot);

  beforeEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    mockIntersectionObservers = [];
    localStorage.clear();
    vi.clearAllMocks();
    const MockIntersectionObserver = vi.fn(function (
      this: IntersectionObserver,
      callback: IntersectionObserverCallback
    ) {
      const observer = this as IntersectionObserver & {
        observe: ReturnType<typeof vi.fn<IntersectionObserver['observe']>>;
        unobserve: ReturnType<typeof vi.fn<IntersectionObserver['unobserve']>>;
        disconnect: ReturnType<typeof vi.fn<IntersectionObserver['disconnect']>>;
        takeRecords: ReturnType<typeof vi.fn<IntersectionObserver['takeRecords']>>;
        root: null;
        rootMargin: string;
        thresholds: number[];
      };
      observer.observe = vi.fn<IntersectionObserver['observe']>();
      observer.unobserve = vi.fn<IntersectionObserver['unobserve']>();
      observer.disconnect = vi.fn(() => undefined);
      observer.takeRecords = vi.fn(() => []);
      observer.root = null;
      observer.rootMargin = '';
      observer.thresholds = [];
      mockIntersectionObservers.push({ callback, observer });
    });
    vi.stubGlobal('IntersectionObserver', MockIntersectionObserver);
    Object.defineProperty(URL, 'createObjectURL', {
      configurable: true,
      value: vi.fn(() => 'blob:printer-snapshot'),
    });
    Object.defineProperty(URL, 'revokeObjectURL', {
      configurable: true,
      value: vi.fn(),
    });
  });

  it('embeds live streams as an image first when a stream URL is available', () => {
    render(
      <PrinterCameraPreview
        printerId="printer-1"
        printerName="Printer One"
        cameraStreamUrl="http://printer.local/webcam/?action=stream"
        cameraSnapshotUrl="http://printer.local/webcam/?action=snapshot"
      />
    );

    const stream = screen.getByAltText('Printer One live camera feed');
    expect(stream.tagName).toBe('IMG');
    expect(screen.getByRole('button', { name: 'Snapshot mode' }).textContent).toBe('');
    expect(screen.getByRole('button', { name: 'Stream mode' }).textContent).toBe('');
  });

  it('uses the MJPEG stream without polling snapshots when the contract supports streaming', () => {
    render(
      <PrinterCameraPreview
        printerId="printer-mjpeg"
        printerName="Printer MJPEG"
        cameraStreamUrl="http://printer.local/webcam/?action=stream"
        cameraSnapshotUrl="http://printer.local/webcam/?action=snapshot"
        cameraAccessMode={CameraAccessMode.StreamAndSnapshot}
        cameraStreamFormat={CameraStreamFormat.Mjpeg}
        cameraSnapshotStrategy={CameraSnapshotStrategy.DirectUrl}
      />
    );

    const stream = screen.getByAltText('Printer MJPEG live camera feed');
    expect(stream).toHaveAttribute('src', 'http://printer.local/webcam/?action=stream');
    expect(getPrinterSnapshotMock).not.toHaveBeenCalled();
  });
  it('shows an accessible fallback when the live image stream cannot be embedded', () => {
    localStorage.setItem('printfarmer-camera-mode:printer:printer-iframe', 'snapshot');
    render(
      <PrinterCameraPreview
        printerId="printer-iframe"
        printerName="Printer Fallback"
        cameraStreamUrl="http://printer.local/webcam/?action=stream"
      />
    );

    expect(screen.getByText('Live stream only')).toHaveClass('sr-only');
    fireEvent.error(screen.getByAltText('Printer Fallback live camera feed'));

    expect(screen.queryByTitle('Printer Fallback live camera feed')).toBeNull();
    expect(screen.getAllByText('Live stream unavailable').length).toBeGreaterThan(0);
    expect(screen.queryByRole('button', { name: 'Snapshot mode' })).not.toBeInTheDocument();
    expect(screen.queryByAltText('Printer Fallback camera preview')).not.toBeInTheDocument();
    expect(screen.queryByText(/showing snapshot/)).not.toBeInTheDocument();
    expect(screen.queryByTitle('Live stream active')).not.toBeInTheDocument();
    expect(getPrinterSnapshotMock).not.toHaveBeenCalled();
  });

  it('polls the printer snapshot endpoint for snapshot-only cameras without using the stream URL', async () => {
    getPrinterSnapshotMock.mockResolvedValue(new Blob(['jpeg'], { type: 'image/jpeg' }));

    render(
      <PrinterCameraPreview
        printerId="printer-u1"
        printerName="Snapmaker U1"
        cameraStreamUrl="http://printer.local/broken-stream"
        cameraSnapshotUrl={null}
        cameraAccessMode={CameraAccessMode.SnapshotOnly}
        cameraStreamFormat={CameraStreamFormat.Unsupported}
        cameraSnapshotStrategy={CameraSnapshotStrategy.SnapmakerU1MonitorJpeg}
        isPrinting
      />
    );

    setPreviewIntersecting(true);

    await waitFor(() => expect(getPrinterSnapshotMock).toHaveBeenCalledTimes(1));
    expect(getPrinterSnapshotMock).toHaveBeenCalledWith('printer-u1', expect.any(AbortSignal));
    expect(screen.queryByAltText('Snapmaker U1 live camera feed')).toBeNull();

    const snapshot = await screen.findByAltText('Snapmaker U1 camera preview');
    expect(snapshot).toHaveAttribute('src', 'blob:printer-snapshot');
    expect(screen.queryByRole('img', { name: 'Snapmaker U1 live camera feed' })).toBeNull();
  });

  it('pauses snapshot polling when the preview leaves the viewport', async () => {
    vi.useFakeTimers();
    getPrinterSnapshotMock.mockResolvedValue(new Blob(['jpeg'], { type: 'image/jpeg' }));

    render(
      <PrinterCameraPreview
        printerId="printer-offscreen"
        printerName="Offscreen U1"
        cameraStreamUrl={null}
        cameraSnapshotUrl={null}
        cameraAccessMode={CameraAccessMode.SnapshotOnly}
        cameraSnapshotStrategy={CameraSnapshotStrategy.SnapmakerU1MonitorJpeg}
        isPrinting
      />
    );

    setPreviewIntersecting(true);
    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });
    expect(getPrinterSnapshotMock).toHaveBeenCalledTimes(1);

    setPreviewIntersecting(false);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(20_000);
    });

    expect(getPrinterSnapshotMock).toHaveBeenCalledTimes(1);
    vi.useRealTimers();
  });

  it('pauses a protected stream offscreen, reconnects once when visible, and stops snapshot demand while it is healthy', async () => {
    const getSnapshotPreviewMock = vi.mocked(apiClient.getSnapshotPreview);
    getSnapshotPreviewMock.mockReturnValue(new Promise(() => {}));
    const frame = new Uint8Array([
      ...new TextEncoder().encode('--frame\r\nContent-Type: image/jpeg\r\nContent-Length: 4\r\n\r\n'),
      0xff, 0xd8, 0xff, 0xd9,
      ...new TextEncoder().encode('\r\n--frame\r\n'),
    ]);
    const signals: AbortSignal[] = [];
    const fetchMock = vi.fn(async (_url: string, options: RequestInit) => {
      signals.push(options.signal as AbortSignal);
      const body = new ReadableStream<Uint8Array>({ start(controller) { controller.enqueue(frame); } });
      return new Response(body, { status: 200, headers: { 'Content-Type': 'multipart/x-mixed-replace; boundary=frame' } });
    });
    vi.stubGlobal('fetch', fetchMock);

    render(
      <PrinterCameraPreview
        printerId="printer-protected"
        printerName="Protected Cam"
        cameraStreamUrl="/api/cameras/camera-1/stream"
        cameraSnapshotUrl="/api/cameras/camera-1/snapshot"
        cameraAccessMode={CameraAccessMode.StreamAndSnapshot}
        cameraStreamFormat={CameraStreamFormat.Mjpeg}
        cameraSnapshotStrategy={CameraSnapshotStrategy.DirectUrl}
      />
    );
    await act(async () => {});
    expect(fetchMock).not.toHaveBeenCalled();
    expect(getSnapshotPreviewMock).not.toHaveBeenCalled();

    setPreviewIntersecting(true);
    await screen.findByAltText('Protected Cam live camera feed');
    expect(fetchMock).toHaveBeenCalledTimes(1);
    // The live image can commit before the snapshot effect cleans up its request.
    await waitFor(() => {
      expect(getSnapshotPreviewMock.mock.calls.length).toBeLessThanOrEqual(1);
      for (const [, signal] of getSnapshotPreviewMock.mock.calls) expect(signal?.aborted).toBe(true);
    });

    setPreviewIntersecting(false);
    expect(signals[0].aborted).toBe(true);
    await act(async () => {});
    expect(fetchMock).toHaveBeenCalledTimes(1);

    setPreviewIntersecting(true);
    await screen.findByAltText('Protected Cam live camera feed');
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  describe('reconnect status copy', () => {
    const previewStatus = (text: string) => screen.getByText(text).closest('[role="status"]');
    const setDocumentVisibility = (state: DocumentVisibilityState) => {
      Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => state });
      act(() => { document.dispatchEvent(new Event('visibilitychange')); });
    };

    afterEach(() => {
      Reflect.deleteProperty(document, 'visibilityState');
    });

    it('reports paused offscreen or hidden and connecting while a visible stream awaits its first frame', async () => {
      const fetchMock = vi.fn(() => new Promise<Response>(() => {}));
      vi.stubGlobal('fetch', fetchMock);
      render(
        <PrinterCameraPreview
          printerId="printer-reconnect"
          printerName="Reconnect Cam"
          cameraStreamUrl="/api/cameras/camera-1/stream"
          cameraAccessMode={CameraAccessMode.StreamOnly}
          cameraStreamFormat={CameraStreamFormat.Mjpeg}
        />
      );

      expect(previewStatus('Camera preview paused')).toHaveAttribute('aria-live', 'polite');
      expect(fetchMock).not.toHaveBeenCalled();

      setPreviewIntersecting(true);
      await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
      expect(previewStatus('Connecting to camera')).toHaveAttribute('aria-live', 'polite');
      expect(screen.queryByText('Live stream unavailable')).toBeNull();
      expect(screen.queryByText(/polling is paused/)).toBeNull();

      setDocumentVisibility('hidden');
      expect(previewStatus('Camera preview paused')).toBeInTheDocument();
      expect(screen.queryByText('Connecting to camera')).toBeNull();

      setDocumentVisibility('visible');
      expect(previewStatus('Connecting to camera')).toBeInTheDocument();
    });

    it('keeps the failure copy when a visible stream genuinely fails', async () => {
      vi.stubGlobal('fetch', vi.fn(async () => { throw new Error('offline'); }));
      render(
        <PrinterCameraPreview
          printerId="printer-reconnect-failed"
          printerName="Failed Cam"
          cameraStreamUrl="/api/cameras/camera-1/stream"
          cameraAccessMode={CameraAccessMode.StreamOnly}
          cameraStreamFormat={CameraStreamFormat.Mjpeg}
        />
      );

      setPreviewIntersecting(true);

      expect(await screen.findByText('Live stream unavailable', { selector: '[role="status"] > p' })).toBeInTheDocument();
      expect(screen.getByText('Live stream unavailable; no snapshot is configured.')).toHaveClass('sr-only');
      expect(screen.queryByText('Connecting to camera')).toBeNull();

      setDocumentVisibility('hidden');
      expect(screen.getByText('Live stream unavailable', { selector: '[role="status"] > p' })).toBeInTheDocument();
      expect(screen.queryByText('Camera preview paused')).toBeNull();

      setDocumentVisibility('visible');
      expect(screen.getByText('Live stream unavailable', { selector: '[role="status"] > p' })).toBeInTheDocument();
      expect(screen.queryByText('Connecting to camera')).toBeNull();
    });

    it('reports connecting for a pending snapshot and keeps the failure copy when polling fails', async () => {
      let rejectSnapshot: (error: Error) => void = () => {};
      getPrinterSnapshotMock.mockReturnValue(new Promise<Blob>((_resolve, reject) => { rejectSnapshot = reject; }));
      render(
        <PrinterCameraPreview
          printerId="printer-reconnect-snapshot"
          printerName="Snapshot Cam"
          cameraAccessMode={CameraAccessMode.SnapshotOnly}
          cameraSnapshotStrategy={CameraSnapshotStrategy.SnapmakerU1MonitorJpeg}
        />
      );

      setPreviewIntersecting(true);
      await waitFor(() => expect(getPrinterSnapshotMock).toHaveBeenCalledTimes(1));
      expect(previewStatus('Connecting to camera')).toBeInTheDocument();

      await act(async () => rejectSnapshot(new Error('offline')));

      expect(screen.getByText('Camera preview unavailable')).toBeInTheDocument();
      expect(screen.getByText('Snapshot polling is temporarily unavailable; the preview will retry automatically.')).toHaveClass('sr-only');
      expect(screen.queryByText('Connecting to camera')).toBeNull();
    });
  });

  it('renders SnapshotOnly DirectUrl snapshots directly without polling the backend proxy', async () => {
    render(
      <PrinterCameraPreview
        printerId="printer-direct"
        printerName="Direct Snapshot"
        cameraStreamUrl={null}
        cameraSnapshotUrl="http://printer.local/snapshot.jpg"
        cameraAccessMode={CameraAccessMode.SnapshotOnly}
        cameraSnapshotStrategy={CameraSnapshotStrategy.DirectUrl}
      />
    );

    setPreviewIntersecting(true);

    const snapshot = await screen.findByAltText('Direct Snapshot camera preview');
    expect(snapshot.getAttribute('src')).toMatch(/^http:\/\/printer\.local\/snapshot\.jpg(?:\?_=\d+)?$/);
    expect(getPrinterSnapshotMock).not.toHaveBeenCalled();
  });

  it('falls back from a failed MJPEG stream image to the snapshot when available', async () => {
    localStorage.setItem('printfarmer-camera-mode:printer:printer-stream-snapshot', 'snapshot');
    render(
      <PrinterCameraPreview
        printerId="printer-stream-snapshot"
        printerName="Stream Snapshot"
        cameraStreamUrl="http://printer.local/stream"
        cameraSnapshotUrl="http://printer.local/snapshot.jpg"
        cameraAccessMode={CameraAccessMode.StreamAndSnapshot}
        cameraStreamFormat={CameraStreamFormat.Mjpeg}
        cameraSnapshotStrategy={CameraSnapshotStrategy.DirectUrl}
      />
    );

    setPreviewIntersecting(true);
    fireEvent.click(screen.getByRole('button', { name: 'Stream mode' }));
    fireEvent.error(screen.getByAltText('Stream Snapshot live camera feed'));

    const snapshot = await screen.findByAltText('Stream Snapshot camera preview');
    expect(snapshot.getAttribute('src')).toMatch(/^http:\/\/printer\.local\/snapshot\.jpg(?:\?_=\d+)?$/);
    expect(screen.queryByTitle('Stream Snapshot live camera feed')).toBeNull();
    expect(screen.getByRole('button', { name: 'Snapshot mode' })).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByRole('button', { name: 'Stream mode' })).toHaveAttribute('aria-pressed', 'false');
    expect(screen.getByRole('status', { name: 'Live stream unavailable · showing snapshot' })).toBeInTheDocument();
  });

  it('defensively renders a snapshot for UnsupportedStream when a snapshot URL is present', async () => {
    render(
      <PrinterCameraPreview
        printerId="printer-unsupported-snapshot"
        printerName="Unsupported Snapshot"
        cameraStreamUrl="rtsp://printer.local/live"
        cameraSnapshotUrl="http://printer.local/snapshot.jpg"
        cameraAccessMode={CameraAccessMode.UnsupportedStream}
        cameraStreamFormat={CameraStreamFormat.Unsupported}
        cameraSnapshotStrategy={CameraSnapshotStrategy.DirectUrl}
      />
    );

    setPreviewIntersecting(true);

    const snapshot = await screen.findByAltText('Unsupported Snapshot camera preview');
    expect(snapshot.getAttribute('src')).toMatch(/^http:\/\/printer\.local\/snapshot\.jpg(?:\?_=\d+)?$/);
    expect(screen.queryByText('No live preview available')).toBeNull();
    expect(getPrinterSnapshotMock).not.toHaveBeenCalled();
  });

  it('shows a placeholder for unsupported live streams instead of rendering a broken image', () => {
    render(
      <PrinterCameraPreview
        printerId="printer-unsupported"
        printerName="Printer Unsupported"
        cameraStreamUrl="rtsp://printer.local/live"
        cameraSnapshotUrl={null}
        cameraAccessMode={CameraAccessMode.UnsupportedStream}
        cameraStreamFormat={CameraStreamFormat.Unsupported}
        cameraSnapshotStrategy={CameraSnapshotStrategy.None}
      />
    );

    expect(screen.getByText('No live preview available')).toBeTruthy();
    expect(screen.queryByAltText('Printer Unsupported live camera feed')).toBeNull();
    expect(getPrinterSnapshotMock).not.toHaveBeenCalled();
  });

  it('remembers camera rotation changes for the same printer preview', () => {
    const { unmount } = render(
      <PrinterCameraPreview
        printerId="printer-rotate"
        printerName="Printer Rotate"
        cameraStreamUrl="http://printer.local/stream"
        cameraSnapshotUrl="http://printer.local/snapshot"
      />
    );

    fireEvent.click(screen.getByLabelText('Rotate camera clockwise'));
    const stream = screen.getByAltText('Printer Rotate live camera feed');
    expect(stream.className).toContain('rotate-90');
    expect(stream.className).toContain('scale-[0.5625]');

    unmount();

    render(
      <PrinterCameraPreview
        printerId="printer-rotate"
        printerName="Printer Rotate"
        cameraStreamUrl="http://printer.local/stream"
        cameraSnapshotUrl="http://printer.local/snapshot"
      />
    );

    const rerenderedStream = screen.getByAltText('Printer Rotate live camera feed');
    expect(rerenderedStream.className).toContain('rotate-90');
    expect(rerenderedStream.className).toContain('scale-[0.5625]');
  });
});
