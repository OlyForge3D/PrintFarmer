import type { ComponentProps, ReactElement } from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { mdiArrowCollapse, mdiArrowExpand } from '@mdi/js';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Modal } from '@/common/components/modals/Modal';
import { PrinterCameraPreview } from '@/features/printers/components/PrinterCameraPreview';
import { CommandPalette } from '@/features/settings/components/CommandPalette';
import type { SettingsCommandItem } from '@/features/settings/settings-navigation';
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

const STREAM_URL = 'http://printer.local/webcam/?action=stream';
const SNAPSHOT_URL = 'http://printer.local/webcam/?action=snapshot';
const BODY_MODAL_CLASS = 'pf-modal-open';

class MockIntersectionObserver {
  readonly root = null;
  readonly rootMargin = '';
  readonly thresholds: number[] = [];
  readonly callback: IntersectionObserverCallback;
  observe = vi.fn();
  unobserve = vi.fn();
  disconnect = vi.fn();
  takeRecords = vi.fn(() => []);

  constructor(callback: IntersectionObserverCallback) {
    this.callback = callback;
    mockIntersectionObservers.push(this);
  }
}

const mockIntersectionObservers: MockIntersectionObserver[] = [];

function setPreviewIntersecting(isIntersecting: boolean) {
  const mock = mockIntersectionObservers[0];
  if (!mock) {
    throw new Error('No mocked IntersectionObserver was registered.');
  }

  act(() => {
    mock.callback(
      [{ isIntersecting } as IntersectionObserverEntry],
      mock as unknown as IntersectionObserver
    );
  });
}

function renderPreview(props: Partial<ComponentProps<typeof PrinterCameraPreview>> = {}) {
  return render(
    <PrinterCameraPreview
      printerId="printer-1"
      printerName="Printer One"
      cameraStreamUrl={STREAM_URL}
      cameraSnapshotUrl={SNAPSHOT_URL}
      {...props}
    />
  );
}

const maximizeButton = () => screen.getByRole('button', { name: 'Maximize camera' });
const restoreButton = () => screen.getByRole('button', { name: 'Restore camera' });
const overlayDialog = () => screen.queryByRole('dialog', { name: 'Printer One camera' });
const maximize = () => fireEvent.click(maximizeButton());
const restore = () => fireEvent.click(restoreButton());

describe('PrinterCameraPreview maximize and restore', () => {
  const getPrinterSnapshotMock = vi.mocked(apiClient.getPrinterSnapshot);

  beforeEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    mockIntersectionObservers.length = 0;
    localStorage.clear();
    vi.clearAllMocks();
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

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('adds one toggle at the right end of the toolbar that flips between Maximize and Restore', () => {
    renderPreview();

    const toggle = maximizeButton();
    expect(toggle).toHaveAttribute('title', 'Maximize camera');
    expect(toggle.querySelector('path')).toHaveAttribute('d', mdiArrowExpand);
    // After rotate, the mode control and the open-in-new-tab link.
    expect(toggle.parentElement?.lastElementChild).toBe(toggle);
    expect(screen.getAllByRole('button', { name: /^(maximize|restore) camera$/i })).toHaveLength(1);
    expect(screen.queryByRole('dialog')).toBeNull();

    fireEvent.click(toggle);

    expect(restoreButton()).toBe(toggle);
    expect(toggle).toHaveAttribute('title', 'Restore camera');
    expect(toggle.querySelector('path')).toHaveAttribute('d', mdiArrowCollapse);
    expect(screen.getAllByRole('button', { name: /^(maximize|restore) camera$/i })).toHaveLength(1);

    fireEvent.click(toggle);

    expect(maximizeButton()).toBe(toggle);
    expect(toggle.querySelector('path')).toHaveAttribute('d', mdiArrowExpand);
  });

  it.each([
    ['no camera is linked', { cameraStreamUrl: null, cameraSnapshotUrl: null }],
    [
      'the stream cannot be embedded and there is no snapshot',
      {
        cameraStreamUrl: 'rtsp://printer.local/live',
        cameraSnapshotUrl: null,
        cameraAccessMode: CameraAccessMode.UnsupportedStream,
        cameraStreamFormat: CameraStreamFormat.Unsupported,
      },
    ],
  ])('does not offer Maximize camera when %s', (_label, props) => {
    renderPreview(props);

    expect(screen.queryByRole('button', { name: 'Maximize camera' })).toBeNull();
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('moves the same frame into a full-tab dialog and back without recreating its media', () => {
    const { container } = renderPreview({ overlay: <span>Printing 42%</span> });
    const feed = screen.getByAltText('Printer One live camera feed');
    const badge = screen.getByText('Printing 42%');
    expect(container).toContainElement(feed);

    maximize();

    const dialog = overlayDialog();
    expect(dialog).toHaveAttribute('aria-modal', 'true');
    expect(dialog?.parentElement).toBe(document.body);
    expect(dialog).toContainElement(feed);
    expect(container).not.toContainElement(feed);
    expect(screen.getByAltText('Printer One live camera feed')).toBe(feed);
    expect(feed).toHaveAttribute('src', STREAM_URL);
    expect(within(dialog as HTMLElement).getByText('Printing 42%')).toBe(badge);
    expect(within(dialog as HTMLElement).getByText('Printer One')).toBeInTheDocument();
    expect(document.body).toHaveClass(BODY_MODAL_CLASS);

    restore();

    expect(overlayDialog()).toBeNull();
    expect(screen.queryByText('Printer One')).toBeNull();
    expect(container).toContainElement(feed);
    expect(screen.getByAltText('Printer One live camera feed')).toBe(feed);
    expect(feed).toHaveAttribute('src', STREAM_URL);
    expect(document.body).not.toHaveClass(BODY_MODAL_CLASS);
    // One visibility observer, never disconnected: nothing was remounted.
    expect(mockIntersectionObservers).toHaveLength(1);
    expect(mockIntersectionObservers[0].disconnect).not.toHaveBeenCalled();
  });

  it('keeps the card slot in place and reserves its height while the frame is maximized', () => {
    vi.spyOn(HTMLElement.prototype, 'offsetHeight', 'get').mockReturnValue(180);
    const { container } = renderPreview({ className: 'camera-slot' });
    const slot = container.querySelector<HTMLElement>('.camera-slot');
    expect(slot).not.toBeNull();
    expect(slot?.style.minHeight).toBe('');

    maximize();

    expect(slot).toBeEmptyDOMElement();
    expect(slot?.style.minHeight).toBe('180px');

    restore();

    expect(slot).not.toBeEmptyDOMElement();
    expect(slot?.style.minHeight).toBe('');
  });

  it('keeps a very long printer name from pushing the toolbar controls out of the dialog', () => {
    const longName = `Printer-${'X'.repeat(120)}`;
    renderPreview({ printerName: longName });

    maximize();

    const dialog = screen.getByRole('dialog', { name: `${longName} camera` });
    const label = within(dialog).getByText(longName);
    // Without layout in jsdom, assert the classes that do the work (the browser run measures the result): the
    // label can shrink below its unbroken text, wraps inside its box and stops at two lines, the full name is
    // in a tooltip, and the controls beside it never shrink.
    expect(label).toHaveClass('min-w-0', 'wrap-break-word', 'line-clamp-2');
    expect(label).toHaveAttribute('title', longName);
    const controls = within(dialog).getByRole('button', { name: 'Restore camera' }).parentElement;
    expect(controls).toHaveClass('shrink-0');
    expect(label.parentElement).toContainElement(controls);
  });

  it('restores on Escape, returns focus to the toggle and never leaks the key to page handlers', () => {
    const pageKeyDown = vi.fn();
    document.addEventListener('keydown', pageKeyDown);
    try {
      renderPreview();

      fireEvent.keyDown(document.body, { key: 'Escape' });
      expect(pageKeyDown).toHaveBeenCalledTimes(1);

      maximize();
      expect(restoreButton()).toHaveFocus();

      const handled = fireEvent.keyDown(screen.getByRole('button', { name: 'Rotate camera clockwise' }), {
        key: 'Escape',
      });

      expect(handled).toBe(false);
      expect(overlayDialog()).toBeNull();
      expect(maximizeButton()).toHaveFocus();
      expect(pageKeyDown).toHaveBeenCalledTimes(1);

      fireEvent.keyDown(document.body, { key: 'Escape' });
      expect(pageKeyDown).toHaveBeenCalledTimes(2);
    } finally {
      document.removeEventListener('keydown', pageKeyDown);
    }
  });

  it('is operable from the keyboard and keeps Tab inside the maximized camera', async () => {
    const user = userEvent.setup();
    render(
      <>
        <button type="button">Before camera</button>
        <PrinterCameraPreview
          printerId="printer-1"
          printerName="Printer One"
          cameraStreamUrl={STREAM_URL}
          cameraSnapshotUrl={SNAPSHOT_URL}
        />
        <button type="button">After camera</button>
      </>
    );

    maximizeButton().focus();
    await user.keyboard('{Enter}');

    const dialog = overlayDialog() as HTMLElement;
    expect(dialog).toBeInTheDocument();
    expect(restoreButton()).toHaveFocus();

    // Past the last control the page order would continue to the first button outside the dialog.
    await user.tab();
    expect(screen.getByRole('button', { name: 'Rotate camera clockwise' })).toHaveFocus();

    await user.tab({ shift: true });
    expect(restoreButton()).toHaveFocus();
    expect(dialog).toContainElement(document.activeElement as HTMLElement);

    await user.keyboard('[Space]');
    expect(overlayDialog()).toBeNull();
    expect(maximizeButton()).toHaveFocus();

    await user.keyboard('{Enter}');
    expect(overlayDialog()).toBeInTheDocument();
    await user.keyboard('{Escape}');
    expect(overlayDialog()).toBeNull();
    expect(maximizeButton()).toHaveFocus();
  });

  it('leaves Escape to a modal opened above the maximized camera', () => {
    renderPreview();
    maximize();
    const laterModal = document.createElement('div');
    laterModal.setAttribute('role', 'dialog');
    laterModal.setAttribute('aria-modal', 'true');
    document.body.appendChild(laterModal);

    try {
      expect(fireEvent.keyDown(laterModal, { key: 'Escape' })).toBe(true);
      expect(overlayDialog()).toBeInTheDocument();
    } finally {
      laterModal.remove();
    }

    fireEvent.keyDown(document.body, { key: 'Escape' });
    expect(overlayDialog()).toBeNull();
  });

  it('makes the page behind the maximized camera inert and locks scrolling until it is restored', () => {
    const { container } = renderPreview();
    expect(container).not.toHaveAttribute('inert');
    expect(document.body.style.overflow).toBe('');

    maximize();

    // aria-modal only holds if everything else is hidden from assistive technology and cannot take focus.
    expect(container).toHaveAttribute('inert');
    expect(container).toHaveAttribute('aria-hidden', 'true');
    expect(overlayDialog()).not.toHaveAttribute('inert');
    expect(overlayDialog()).not.toHaveAttribute('aria-hidden');
    expect(document.body.style.overflow).toBe('hidden');

    restore();

    expect(container).not.toHaveAttribute('inert');
    expect(container).not.toHaveAttribute('aria-hidden');
    expect(document.body.style.overflow).toBe('');
    expect(maximizeButton()).toHaveFocus();
  });

  it('shares the modal stack: a modal opened above the maximized camera takes the page over and hands it back', () => {
    const onModalClose = vi.fn();
    const page = (isModalOpen: boolean) => (
      <>
        <PrinterCameraPreview
          printerId="printer-1"
          printerName="Printer One"
          cameraStreamUrl={STREAM_URL}
          cameraSnapshotUrl={SNAPSHOT_URL}
        />
        <Modal isOpen={isModalOpen} onClose={onModalClose} title="Session expiring">
          <p>Sign in again</p>
        </Modal>
      </>
    );
    const { rerender } = render(page(false));
    maximize();
    const camera = document.querySelector<HTMLElement>('[data-pf-camera-overlay]') as HTMLElement;
    expect(camera).not.toHaveAttribute('inert');

    rerender(page(true));

    expect(camera).toHaveAttribute('inert');
    expect(camera).toHaveAttribute('aria-hidden', 'true');
    expect(screen.getByRole('dialog', { name: 'Session expiring' })).not.toHaveAttribute('inert');
    expect(document.body.style.overflow).toBe('hidden');

    // Escape belongs to the topmost dialog only.
    fireEvent.keyDown(document.body, { key: 'Escape' });
    expect(onModalClose).toHaveBeenCalledTimes(1);
    expect(camera).toBeInTheDocument();

    rerender(page(false));

    expect(screen.queryByRole('dialog', { name: 'Session expiring' })).toBeNull();
    expect(camera).not.toHaveAttribute('inert');
    expect(camera).not.toHaveAttribute('aria-hidden');
    expect(document.body.style.overflow).toBe('hidden');

    fireEvent.keyDown(document.body, { key: 'Escape' });

    expect(overlayDialog()).toBeNull();
    expect(document.body.style.overflow).toBe('');
  });

  it('wraps Shift+Tab from the dialog itself to the last control instead of leaving the dialog', async () => {
    const user = userEvent.setup();
    renderPreview();
    maximize();
    const dialog = overlayDialog() as HTMLElement;

    // Clicking the dialog's background focuses the dialog itself.
    act(() => dialog.focus());
    expect(dialog).toHaveFocus();

    await user.tab({ shift: true });

    expect(restoreButton()).toHaveFocus();
    expect(dialog).toContainElement(document.activeElement as HTMLElement);
  });

  it('removes the dialog, body class and key handling when unmounted while maximized', () => {
    const pageKeyDown = vi.fn();
    const { container, unmount } = renderPreview();
    maximize();
    expect(document.body).toHaveClass(BODY_MODAL_CLASS);

    unmount();

    expect(document.querySelector('[data-pf-camera-overlay]')).toBeNull();
    expect(document.body).not.toHaveClass(BODY_MODAL_CLASS);
    expect(document.body.style.overflow).toBe('');
    expect(container).not.toHaveAttribute('inert');
    expect(container).not.toHaveAttribute('aria-hidden');
    document.addEventListener('keydown', pageKeyDown);
    try {
      fireEvent.keyDown(document.body, { key: 'Escape' });
      expect(pageKeyDown).toHaveBeenCalledTimes(1);
    } finally {
      document.removeEventListener('keydown', pageKeyDown);
    }
  });

  it('restores automatically when the camera loses its media', () => {
    const { rerender } = renderPreview();
    maximize();
    expect(overlayDialog()).toBeInTheDocument();

    rerender(
      <PrinterCameraPreview
        printerId="printer-1"
        printerName="Printer One"
        cameraStreamUrl={null}
        cameraSnapshotUrl={null}
      />
    );

    expect(overlayDialog()).toBeNull();
    expect(screen.getByText('No linked camera configured')).toBeInTheDocument();
    expect(document.body).not.toHaveClass(BODY_MODAL_CLASS);
    expect(document.body.style.overflow).toBe('');
  });

  describe('when the camera loses its media', () => {
    const withoutMedia = (
      <PrinterCameraPreview
        printerId="printer-1"
        printerName="Printer One"
        cameraStreamUrl={null}
        cameraSnapshotUrl={null}
      />
    );
    const noCameraMessage = () =>
      screen.getByText('No linked camera configured').closest<HTMLElement>('[role="status"]') as HTMLElement;
    const waitForFocusInside = (dialogName: string) =>
      waitFor(() => {
        const dialog = screen.getByRole('dialog', { name: dialogName });
        expect(dialog).toContainElement(document.activeElement as HTMLElement);
      });

    it('moves focus from the removed dialog to the message that replaces the camera', () => {
      const { rerender } = renderPreview();
      maximize();
      expect(restoreButton()).toHaveFocus();

      rerender(withoutMedia);

      // The toggle went with the media, so without this focus would fall back to the document.
      const message = screen.getByText('No linked camera configured').closest<HTMLElement>('[role="status"]');
      expect(message).not.toBeNull();
      expect(message).toHaveFocus();
      expect(message).toHaveAttribute('tabindex', '-1');
    });

    it('leaves focus where it is when it is already somewhere other than the document', () => {
      const toaster = document.createElement('div');
      toaster.setAttribute('data-sonner-toaster', '');
      const toastAction = document.createElement('button');
      toaster.append(toastAction);
      document.body.append(toaster);
      try {
        const { rerender } = renderPreview();
        maximize();
        act(() => toastAction.focus());

        rerender(withoutMedia);

        expect(overlayDialog()).toBeNull();
        expect(toastAction).toHaveFocus();
      } finally {
        toaster.remove();
      }
    });

    it('never takes focus on a camera that was not maximized, such as every card mounted without one', () => {
      const { rerender } = renderPreview({ cameraStreamUrl: null, cameraSnapshotUrl: null });

      expect(screen.getByText('No linked camera configured')).toBeInTheDocument();
      expect(document.body).toHaveFocus();

      rerender(
        <PrinterCameraPreview
          printerId="printer-1"
          printerName="Printer One"
          cameraStreamUrl={STREAM_URL}
          cameraSnapshotUrl={SNAPSHOT_URL}
        />
      );
      rerender(withoutMedia);

      expect(screen.getByText('No linked camera configured')).toBeInTheDocument();
      expect(document.body).toHaveFocus();
    });

    describe('while a modal is open above the dialog', () => {
      const pageWithModals = (openModal: 'first' | 'second' | null, hasMedia: boolean) => (
        <>
          <PrinterCameraPreview
            printerId="printer-1"
            printerName="Printer One"
            cameraStreamUrl={hasMedia ? STREAM_URL : null}
            cameraSnapshotUrl={hasMedia ? SNAPSHOT_URL : null}
          />
          <Modal isOpen={openModal === 'first'} onClose={vi.fn()} title="First dialog">
            <p>First</p>
          </Modal>
          <Modal isOpen={openModal === 'second'} onClose={vi.fn()} title="Second dialog">
            <p>Second</p>
          </Modal>
        </>
      );

      it('leaves focus in the modal, then moves it to the replacement message once the modal closes', async () => {
        const { rerender } = render(pageWithModals(null, true));
        maximize();
        rerender(pageWithModals('first', true));
        await waitForFocusInside('First dialog');

        rerender(pageWithModals('first', false));

        const message = noCameraMessage();
        expect(overlayDialog()).toBeNull();
        expect(message).not.toHaveFocus();
        expect(screen.getByRole('dialog', { name: 'First dialog' })).toContainElement(
          document.activeElement as HTMLElement
        );
        expect(document.body.style.overflow).toBe('hidden');

        // Modal hands focus back to the toggle it was opened from, which went with the media.
        const focusMessage = vi.spyOn(message, 'focus');
        rerender(pageWithModals(null, false));

        await waitFor(() => expect(message).toHaveFocus());
        expect(focusMessage).toHaveBeenCalledWith({ preventScroll: true });
        expect(document.body.style.overflow).toBe('');
      });

      it('waits for the last modal when one modal replaces another', async () => {
        const { rerender } = render(pageWithModals(null, true));
        maximize();
        rerender(pageWithModals('first', true));
        await waitForFocusInside('First dialog');
        rerender(pageWithModals('first', false));
        const message = noCameraMessage();

        rerender(pageWithModals('second', false));
        await waitForFocusInside('Second dialog');
        expect(message).not.toHaveFocus();

        rerender(pageWithModals(null, false));

        await waitFor(() => expect(message).toHaveFocus());
      });

      it('gives focus to the toggle instead when the media is back before the modal closes', async () => {
        const { rerender } = render(pageWithModals(null, true));
        maximize();
        rerender(pageWithModals('first', true));
        await waitForFocusInside('First dialog');
        rerender(pageWithModals('first', false));
        rerender(pageWithModals('first', true));
        expect(screen.queryByText('No linked camera configured')).toBeNull();

        rerender(pageWithModals(null, true));

        await waitFor(() => expect(maximizeButton()).toHaveFocus());
      });

      it('gives focus to whatever stands in for the media when it comes and goes while the modal is open', async () => {
        const { rerender } = render(pageWithModals(null, true));
        maximize();
        rerender(pageWithModals('first', true));
        await waitForFocusInside('First dialog');
        rerender(pageWithModals('first', false));
        rerender(pageWithModals('first', true));
        rerender(pageWithModals('first', false));

        rerender(pageWithModals(null, false));

        await waitFor(() => expect(noCameraMessage()).toHaveFocus());
      });

      it('does not wait for a modal that holds the camera itself', async () => {
        const insideModal = (hasMedia: boolean) => (
          <Modal isOpen onClose={vi.fn()} title="Camera host">
            <PrinterCameraPreview
              printerId="printer-1"
              printerName="Printer One"
              cameraStreamUrl={hasMedia ? STREAM_URL : null}
              cameraSnapshotUrl={hasMedia ? SNAPSHOT_URL : null}
            />
          </Modal>
        );
        const { rerender } = render(insideModal(true));
        await waitForFocusInside('Camera host');
        maximize();
        expect(restoreButton()).toHaveFocus();

        rerender(insideModal(false));

        // The modal stays open, but the replacement is inside it, so nothing is in the way.
        expect(noCameraMessage()).toHaveFocus();
      });
    });

    describe('while the command palette is open above the dialog', () => {
      const paletteItems: SettingsCommandItem[] = [
        {
          id: 'system.hardware.cameras',
          scopeId: 'system',
          categoryId: 'hardware',
          subPageId: 'cameras',
          label: 'Cameras',
          description: 'Manage printer cameras.',
          breadcrumb: 'Settings / System Settings / Hardware / Cameras',
          keywords: ['camera'],
        },
      ];
      const pageWithPalette = (paletteOpen: boolean, hasMedia: boolean) => (
        <>
          <PrinterCameraPreview
            printerId="printer-1"
            printerName="Printer One"
            cameraStreamUrl={hasMedia ? STREAM_URL : null}
            cameraSnapshotUrl={hasMedia ? SNAPSHOT_URL : null}
          />
          <CommandPalette isOpen={paletteOpen} items={paletteItems} onClose={vi.fn()} onSelect={vi.fn()} />
        </>
      );
      const openPalette = async (rerender: (ui: ReactElement) => void, hasMedia: boolean) => {
        rerender(pageWithPalette(true, hasMedia));
        const input = await screen.findByRole('combobox', { name: 'Search settings command palette' });
        await waitFor(() => expect(input).toHaveFocus());
        return input;
      };
      const cameraOverlay = () => document.querySelector('[data-pf-camera-overlay]');

      it('keeps the page inert and focus in the palette, then gives focus to the replacement as it closes', async () => {
        const { container, rerender } = render(pageWithPalette(false, true));
        maximize();
        const input = await openPalette(rerender, true);
        expect(cameraOverlay()).toHaveAttribute('inert');

        rerender(pageWithPalette(true, false));

        expect(cameraOverlay()).toBeNull();
        expect(input).toHaveFocus();
        expect(container).toHaveAttribute('inert');
        expect(document.body.style.overflow).toBe('hidden');

        // The palette stays on screen, still holding focus, while it fades out. It gives the page back as the
        // fade starts, which is when the replacement can take focus.
        const message = noCameraMessage();
        rerender(pageWithPalette(false, false));
        expect(input).toBeInTheDocument();
        expect(container).not.toHaveAttribute('inert');
        await waitFor(() => expect(message).toHaveFocus());

        await waitFor(() => expect(input).not.toBeInTheDocument());
        expect(message).toHaveFocus();
        expect(document.body.style.overflow).toBe('');
      });

      it('hands the page back to the maximized camera when it closes without the media going', async () => {
        const { container, rerender } = render(pageWithPalette(false, true));
        maximize();
        const input = await openPalette(rerender, true);

        rerender(pageWithPalette(false, true));

        expect(cameraOverlay()).not.toHaveAttribute('inert');
        expect(cameraOverlay()).not.toHaveAttribute('aria-hidden');
        expect(container).toHaveAttribute('inert');
        expect(restoreButton()).toHaveFocus();
        await waitFor(() => expect(input).not.toBeInTheDocument());
        expect(document.body.style.overflow).toBe('hidden');
      });
    });
  });

  it('fits rotated frames to the whole tab while maximized and rescales them in the card', () => {
    localStorage.setItem('printfarmer-camera-rotation:printer:printer-1', '90');
    renderPreview();
    const feed = screen.getByAltText('Printer One live camera feed');

    expect(feed).toHaveClass('rotate-90', 'scale-[0.5625]');
    expect(feed).not.toHaveClass('h-[100cqw]');
    expect(feed.parentElement).not.toHaveClass('[container-type:size]');

    maximize();

    // The fitted box is measured in container units, which need a size container.
    expect(feed).toHaveClass('h-[100cqw]', 'w-[100cqh]', 'rotate-90');
    expect(feed).not.toHaveClass('scale-[0.5625]');
    expect(feed.parentElement).toHaveClass('[container-type:size]');

    fireEvent.click(screen.getByRole('button', { name: 'Rotate camera clockwise' }));

    expect(feed).toHaveClass('h-full', 'w-full', 'rotate-180');
    expect(localStorage.getItem('printfarmer-camera-rotation:printer:printer-1')).toBe('180');

    restore();

    expect(feed).toHaveClass('rotate-180');
    expect(feed).not.toHaveClass('h-[100cqw]');
    expect(feed.parentElement).not.toHaveClass('[container-type:size]');
  });

  it('keeps the selected camera mode and its controls while maximized and after restoring', () => {
    renderPreview();
    fireEvent.click(screen.getByRole('button', { name: 'Snapshot mode' }));
    const snapshot = screen.getByAltText('Printer One camera preview');

    maximize();

    expect(screen.getByAltText('Printer One camera preview')).toBe(snapshot);
    expect(screen.queryByAltText('Printer One live camera feed')).toBeNull();
    expect(screen.getByRole('button', { name: 'Snapshot mode' })).toHaveAttribute('aria-pressed', 'true');

    fireEvent.click(screen.getByRole('button', { name: 'Stream mode' }));
    expect(screen.getByAltText('Printer One live camera feed')).toHaveAttribute('src', STREAM_URL);

    restore();

    expect(screen.getByRole('button', { name: 'Stream mode' })).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByAltText('Printer One live camera feed')).toBeInTheDocument();
  });

  it('keeps one authenticated stream connection across maximize and restore', async () => {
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
    vi.mocked(apiClient.getSnapshotPreview).mockReturnValue(new Promise(() => {}));

    renderPreview({
      printerId: 'printer-protected',
      printerName: 'Protected Cam',
      cameraStreamUrl: '/api/cameras/camera-1/stream',
      cameraSnapshotUrl: '/api/cameras/camera-1/snapshot',
      cameraAccessMode: CameraAccessMode.StreamAndSnapshot,
      cameraStreamFormat: CameraStreamFormat.Mjpeg,
      cameraSnapshotStrategy: CameraSnapshotStrategy.DirectUrl,
    });
    setPreviewIntersecting(true);
    const feed = await screen.findByAltText('Protected Cam live camera feed');
    expect(fetchMock).toHaveBeenCalledTimes(1);

    fireEvent.click(screen.getByRole('button', { name: 'Maximize camera' }));
    await act(async () => {});
    expect(screen.getByAltText('Protected Cam live camera feed')).toBe(feed);

    fireEvent.click(screen.getByRole('button', { name: 'Restore camera' }));
    await act(async () => {});
    expect(screen.getByAltText('Protected Cam live camera feed')).toBe(feed);

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(signals[0].aborted).toBe(false);
  });

  it('keeps snapshot polling on the same cadence, and still pauses when hidden, while maximized', async () => {
    vi.useFakeTimers();
    getPrinterSnapshotMock.mockResolvedValue(new Blob(['jpeg'], { type: 'image/jpeg' }));
    renderPreview({
      printerId: 'printer-u1',
      printerName: 'Snapmaker U1',
      cameraStreamUrl: null,
      cameraSnapshotUrl: null,
      cameraAccessMode: CameraAccessMode.SnapshotOnly,
      cameraSnapshotStrategy: CameraSnapshotStrategy.SnapmakerU1MonitorJpeg,
      isPrinting: true,
    });
    const flush = () => act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });
    const advance = (ms: number) => act(async () => {
      await vi.advanceTimersByTimeAsync(ms);
    });

    setPreviewIntersecting(true);
    await flush();
    expect(getPrinterSnapshotMock).toHaveBeenCalledTimes(1);
    const snapshot = screen.getByAltText('Snapmaker U1 camera preview');

    maximize();
    await flush();
    // A remount would fetch immediately instead of waiting for the next interval.
    expect(getPrinterSnapshotMock).toHaveBeenCalledTimes(1);
    expect(screen.getByAltText('Snapmaker U1 camera preview')).toBe(snapshot);

    await advance(4_000);
    expect(getPrinterSnapshotMock).toHaveBeenCalledTimes(2);

    setPreviewIntersecting(false);
    await advance(20_000);
    expect(getPrinterSnapshotMock).toHaveBeenCalledTimes(2);

    setPreviewIntersecting(true);
    await flush();
    expect(getPrinterSnapshotMock).toHaveBeenCalledTimes(3);

    restore();
    await flush();
    expect(getPrinterSnapshotMock).toHaveBeenCalledTimes(3);
    expect(screen.getByAltText('Snapmaker U1 camera preview')).toBe(snapshot);
    expect(mockIntersectionObservers).toHaveLength(1);
  });
});
