import { useState } from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { Printer } from '@/types/api';
import {
  PRINTER_GRID_VIRTUALIZATION_THRESHOLD,
  PrinterCardGrid,
} from '@/features/printers/components/PrinterCardGrid';
import { PrinterCameraPreview } from '@/features/printers/components/PrinterCameraPreview';

vi.mock('@/services/api', () => ({
  apiClient: {
    getPrinterSnapshot: vi.fn(),
    getSnapshotPreview: vi.fn(),
  },
}));

const scrollToIndex = vi.fn();
interface MockVirtualizerOptions {
  count: number;
  overscan: number;
  scrollMargin: number;
  rangeExtractor: (range: { startIndex: number; endIndex: number }) => number[];
}

const virtualizerOptions: MockVirtualizerOptions[] = [];

vi.mock('@tanstack/react-virtual', () => ({
  defaultRangeExtractor: ({ startIndex, endIndex }: { startIndex: number; endIndex: number }) =>
    Array.from({ length: endIndex - startIndex + 1 }, (_, index) => startIndex + index),
  useVirtualizer: (options: MockVirtualizerOptions) => {
    virtualizerOptions.push(options);
    return {
      getVirtualItems: () => options
        .rangeExtractor({ startIndex: 0, endIndex: Math.min(options.count - 1, 3) })
        .map((index) => ({
          index,
          key: `row-${index}`,
          start: index * 360,
        })),
      getTotalSize: () => options.count * 360,
      measureElement: vi.fn(),
      scrollToIndex,
    };
  },
}));

const observedResizes: Array<() => void> = [];
let containerWidth = 1000;
let gridOffset = 0;
let multiColumnViewport = true;

function createPrinters(count: number): Printer[] {
  return Array.from({ length: count }, (_, index) => ({
    id: `printer-${index}`,
    name: `Printer ${index}`,
    backend: 'Moonraker',
    isOnline: true,
    isEnabled: true,
    state: 'Idle',
  })) as Printer[];
}

function renderCard(printer: Printer) {
  return <button type="button">Open {printer.name}</button>;
}

function StatefulCard({ printer }: { printer: Printer }) {
  const [note, setNote] = useState('');
  return (
    <input
      aria-label={`Note for ${printer.name}`}
      value={note}
      onChange={(event) => setNote(event.target.value)}
    />
  );
}

describe('PrinterCardGrid', () => {
  beforeEach(() => {
    scrollToIndex.mockClear();
    virtualizerOptions.length = 0;
    observedResizes.length = 0;
    containerWidth = 1000;
    gridOffset = 0;
    multiColumnViewport = true;
    document.documentElement.style.fontSize = '16px';

    vi.spyOn(window, 'matchMedia').mockImplementation((query) => ({
      matches: multiColumnViewport,
      media: query,
      onchange: null,
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      addListener: vi.fn(),
      removeListener: vi.fn(),
      dispatchEvent: vi.fn(),
    }));
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockImplementation(() => containerWidth);
    vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
      const top = this.hasAttribute('data-main-content') ? 0 : gridOffset;
      return {
      x: 0,
      y: top,
      top,
      right: containerWidth,
      bottom: top,
      left: 0,
      width: containerWidth,
      height: 0,
      toJSON: () => ({}),
      };
    });
    vi.stubGlobal('ResizeObserver', class ResizeObserver {
      constructor(callback: ResizeObserverCallback) {
        observedResizes.push(() => callback([], this));
      }
      observe() {}
      unobserve() {}
      disconnect() {}
    });
  });

  it('retains the existing DOM and mounts every card below the threshold', () => {
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD - 1);

    const { container } = render(
      <PrinterCardGrid printers={printers} mode="compact" renderPrinter={renderCard} />,
    );

    expect(screen.getAllByRole('button')).toHaveLength(printers.length);
    expect(screen.queryByTestId('virtualized-printer-grid')).not.toBeInTheDocument();
    expect(container.querySelectorAll('[data-tour="printers-card"]')).toHaveLength(1);
    expect(virtualizerOptions).toHaveLength(0);
  });

  it('mounts bounded rows with overscan for a 60-printer compact grid', async () => {
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD);

    const { container } = render(
      <PrinterCardGrid printers={printers} mode="compact" renderPrinter={renderCard} />,
    );

    await waitFor(() => expect(virtualizerOptions.at(-1)?.count).toBe(20));
    expect(screen.getAllByRole('button')).toHaveLength(12);
    expect(virtualizerOptions.at(-1)?.overscan).toBe(2);
    expect(screen.getByRole('list', { name: 'Printers' })).toBeInTheDocument();
    expect(screen.getAllByRole('listitem')[0]).toHaveAttribute('aria-setsize', '60');
    expect(screen.getAllByRole('listitem')[0]).toHaveAttribute('aria-posinset', '1');
    expect(container.querySelectorAll('[data-tour="printers-card"]')).toHaveLength(1);
  });

  it('recalculates responsive rows when the grid width changes', async () => {
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD);
    render(<PrinterCardGrid printers={printers} mode="detailed" renderPrinter={renderCard} />);

    await waitFor(() => expect(virtualizerOptions.at(-1)?.count).toBe(30));
    expect(screen.getAllByRole('button')).toHaveLength(8);

    containerWidth = 600;
    act(() => observedResizes.forEach((notify) => notify()));

    await waitFor(() => expect(virtualizerOptions.at(-1)?.count).toBe(60));
    expect(screen.getAllByRole('button')).toHaveLength(4);
  });

  it('mounts the returning header outside overscan and restores keyboard focus without centering its row', async () => {
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD);
    const restored = vi.fn();
    render(<main data-main-content><PrinterCardGrid printers={printers} mode="compact"
      returnPoint={{ printerId: 'printer-58', scrollTop: 4370 }} onRestored={restored}
      renderPrinter={p => <a href={`/printers/${p.id}/focus`} data-focus-link-for={p.id}>{p.name}</a>} /></main>);
    await waitFor(() => expect(screen.getByRole('link', { name: 'Printer 58' })).toHaveFocus());
    expect(screen.getByRole('main').scrollTop).toBe(4370);
    expect(restored).toHaveBeenCalled();
    expect(scrollToIndex).not.toHaveBeenCalled();
  });

  it('preserves the compact single-column layout below the 640px breakpoint', async () => {
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD);
    containerWidth = 600;
    multiColumnViewport = false;
    render(<PrinterCardGrid printers={printers} mode="compact" renderPrinter={renderCard} />);

    await waitFor(() => expect(virtualizerOptions.at(-1)?.count).toBe(60));

    multiColumnViewport = true;
    containerWidth = 656;
    act(() => observedResizes.forEach((notify) => notify()));
    await waitFor(() => expect(virtualizerOptions.at(-1)?.count).toBe(30));
  });

  it('derives rem card widths and gaps from the custom root font size', async () => {
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD);
    render(<PrinterCardGrid printers={printers} mode="compact" renderPrinter={renderCard} />);

    await waitFor(() => expect(virtualizerOptions.at(-1)?.count).toBe(20));
    act(() => {
      document.documentElement.style.fontSize = '20px';
    });

    await waitFor(() => expect(virtualizerOptions.at(-1)?.count).toBe(30));
    expect(screen.getAllByRole('listitem')[0]).toHaveStyle({ width: '490px' });
  });

  it.each([
    ['detailed', 1183, 2],
    ['detailed', 1184, 3],
    ['compact', 1663, 4],
    ['compact', 1664, 5],
    ['compact', 655, 1],
    ['compact', 656, 2],
  ] as const)('fits %s columns at the %ipx density boundary', async (mode, width, columns) => {
    containerWidth = width;
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD);
    render(<PrinterCardGrid printers={printers} mode={mode} renderPrinter={renderCard} />);

    await waitFor(() => expect(virtualizerOptions.at(-1)?.count).toBe(Math.ceil(printers.length / columns)));
    const cards = screen.getAllByRole('listitem');
    const expectedWidth = (width - (columns - 1) * 16) / columns;
    if (columns === 1) {
      expect(cards[0]).toHaveStyle({ width: '100%' });
      expect(cards[1].style.transform).toBe('translate(0px, 360px)');
    } else {
      expect(Number.parseFloat(cards[0].style.width)).toBeCloseTo(expectedWidth);
      expect(cards[1].style.transform).toBe(`translate(${expectedWidth + 16}px, 0px)`);
    }
    expect(expectedWidth * columns + (columns - 1) * 16).toBeCloseTo(width);
  });

  it('preserves a focused stateful card when sorting and responsive columns move it between rows', async () => {
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD);
    const renderStatefulCard = (printer: Printer) => <StatefulCard printer={printer} />;
    const { rerender } = render(
      <PrinterCardGrid printers={printers} mode="compact" renderPrinter={renderStatefulCard} />,
    );

    const focusedCard = await screen.findByRole('textbox', { name: 'Note for Printer 4' });
    fireEvent.change(focusedCard, { target: { value: 'kept state' } });
    act(() => focusedCard.focus());

    await waitFor(() => {
      expect(virtualizerOptions.at(-1)?.rangeExtractor({ startIndex: 10, endIndex: 12 }))
        .toEqual([0, 1, 10, 11, 12]);
    });

    containerWidth = 500;
    act(() => observedResizes.forEach((notify) => notify()));
    await waitFor(() => expect(virtualizerOptions.at(-1)?.count).toBe(60));

    const reorderedPrinters = [printers[4], ...printers.filter((printer) => printer.id !== 'printer-4')];
    rerender(
      <PrinterCardGrid
        printers={reorderedPrinters}
        mode="compact"
        renderPrinter={renderStatefulCard}
      />,
    );

    const movedCard = screen.getByRole('textbox', { name: 'Note for Printer 4' });
    expect(movedCard).toBe(focusedCard);
    expect(movedCard).toHaveValue('kept state');
    expect(movedCard).toHaveFocus();
  });

  it('keeps a card pinned while focus moves inside its maximized camera overlay', () => {
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD);
    // The focus changes below are synthetic events in a window that has focus.
    const hasFocus = vi.spyOn(document, 'hasFocus').mockReturnValue(true);
    try {
      render(
        <>
          <button type="button">Outside the grid</button>
          {/* Carries a printer id like the camera overlay does, but is not one. */}
          <div data-printer-id="printer-4"><button type="button">Unrelated panel</button></div>
          <PrinterCardGrid
            printers={printers}
            mode="compact"
            renderPrinter={(printer) => (
              <PrinterCameraPreview
                printerId={printer.id}
                printerName={printer.name}
                cameraStreamUrl="http://printer.local/webcam/?action=stream"
              />
            )}
          />
        </>,
      );
      // The page behind a maximized camera is hidden from assistive technology, so look these up first.
      const outside = screen.getByRole('button', { name: 'Outside the grid' });
      const unrelated = screen.getByRole('button', { name: 'Unrelated panel' });
      // Rows rendered when the viewport sits far below the printer's row (row 1 at three columns).
      const renderedRows = () => virtualizerOptions.at(-1)?.rangeExtractor({ startIndex: 10, endIndex: 12 });
      const pinned = [0, 1, 10, 11, 12];
      const unpinned = [0, 10, 11, 12];
      // A real focus change dispatches focusout before focusin, and React flushes between the two.
      const moveFocus = (from: HTMLElement, to: HTMLElement, rowsBetween: number[]) => {
        fireEvent.focusOut(from, { relatedTarget: to });
        expect(renderedRows()).toEqual(rowsBetween);
        fireEvent.focusIn(to, { relatedTarget: from });
      };
      const toggleButton = within(screen.getAllByRole('listitem')[4])
        .getByRole('button', { name: 'Maximize camera' });

      act(() => toggleButton.focus());
      fireEvent.click(toggleButton);
      // The same button now reads Restore and lives in the overlay.
      const overlay = screen.getByRole('dialog', { name: 'Printer 4 camera' });
      const rotateButton = within(overlay).getByRole('button', { name: 'Rotate camera clockwise' });
      expect(renderedRows()).toEqual(pinned);

      // The overlay is portaled to <body>, outside the grid's DOM, so moving focus within it must not unpin the card.
      moveFocus(toggleButton, rotateButton, pinned);
      expect(renderedRows()).toEqual(pinned);
      moveFocus(rotateButton, overlay, pinned);
      expect(renderedRows()).toEqual(pinned);

      // Only the overlay itself counts as the printer: another element with a printer id does not keep the pin.
      moveFocus(overlay, unrelated, unpinned);
      expect(renderedRows()).toEqual(unpinned);
      moveFocus(unrelated, overlay, unpinned);
      expect(renderedRows()).toEqual(pinned);

      moveFocus(overlay, outside, unpinned);
      expect(renderedRows()).toEqual(unpinned);
    } finally {
      hasFocus.mockRestore();
    }
  });

  it('keeps a focused card pinned while the window loses focus', () => {
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD);
    render(<PrinterCardGrid printers={printers} mode="compact" renderPrinter={renderCard} />);
    const renderedRows = () => virtualizerOptions.at(-1)?.rangeExtractor({ startIndex: 10, endIndex: 12 });
    const cardButton = screen.getByRole('button', { name: 'Open Printer 4' });

    act(() => cardButton.focus());
    expect(renderedRows()).toEqual([0, 1, 10, 11, 12]);

    // Alt-tabbing away blurs the element with no related target, but focus has not moved anywhere.
    const hasFocus = vi.spyOn(document, 'hasFocus').mockReturnValue(false);
    try {
      fireEvent.focusOut(cardButton);
      expect(renderedRows()).toEqual([0, 1, 10, 11, 12]);

      hasFocus.mockReturnValue(true);
      fireEvent.focusOut(cardButton);
      expect(renderedRows()).toEqual([0, 10, 11, 12]);
    } finally {
      hasFocus.mockRestore();
    }
  });

  it('refreshes scroll margin when a preceding layout sibling shifts the grid', async () => {
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD);
    render(
      <main data-main-content>
        <PrinterCardGrid printers={printers} mode="compact" renderPrinter={renderCard} />
      </main>,
    );

    await waitFor(() => expect(virtualizerOptions.at(-1)?.scrollMargin).toBe(0));
    gridOffset = 100;
    const grid = screen.getByTestId('virtualized-printer-grid');
    grid.parentElement?.prepend(document.createElement('aside'));
    await waitFor(() => expect(virtualizerOptions.at(-1)?.scrollMargin).toBe(100));

    gridOffset = 240;
    act(() => observedResizes.forEach((notify) => notify()));
    await waitFor(() => expect(virtualizerOptions.at(-1)?.scrollMargin).toBe(240));
  });

  it('rescrolls the active printer when sorting moves it to another row', async () => {
    const printers = createPrinters(PRINTER_GRID_VIRTUALIZATION_THRESHOLD);
    const { rerender } = render(
      <main data-main-content>
        <PrinterCardGrid
          printers={printers}
          mode="compact"
          activePrinterId="printer-55"
          renderPrinter={renderCard}
        />
      </main>,
    );

    await waitFor(() => expect(scrollToIndex).toHaveBeenCalledWith(18, { align: 'center' }));
    scrollToIndex.mockClear();
    const reorderedPrinters = [printers[55], ...printers.filter((printer) => printer.id !== 'printer-55')];
    rerender(
      <main data-main-content>
        <PrinterCardGrid
          printers={reorderedPrinters}
          mode="compact"
          activePrinterId="printer-55"
          renderPrinter={renderCard}
        />
      </main>,
    );

    await waitFor(() => expect(scrollToIndex).toHaveBeenCalledWith(0, { align: 'center' }));
    scrollToIndex.mockClear();
    rerender(
      <main data-main-content>
        <PrinterCardGrid
          printers={reorderedPrinters}
          mode="compact"
          renderPrinter={renderCard}
        />
      </main>,
    );
    rerender(
      <main data-main-content>
        <PrinterCardGrid
          printers={reorderedPrinters}
          mode="compact"
          activePrinterId="printer-55"
          renderPrinter={renderCard}
        />
      </main>,
    );

    await waitFor(() => expect(scrollToIndex).toHaveBeenCalledWith(0, { align: 'center' }));
  });
});
