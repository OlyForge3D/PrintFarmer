import { fireEvent, render, screen, within } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { SkipObjectDialog, type SkipObjectDialogProps } from '../skip-object/SkipObjectDialog';

const objects = [
  { name: 'hull', center: { x: 30, y: 40 }, isCurrent: true, isExcluded: false },
  { name: 'cabin', center: { x: 75, y: 40 }, isCurrent: false, isExcluded: false },
  { name: 'stack', center: { x: 30, y: 85 }, isCurrent: false, isExcluded: true },
];

function mount(options: Partial<SkipObjectDialogProps> = {}) {
  const props = {
    printerId: 'p', printerName: 'North', fileName: 'boat.gcode', objects, live: true,
    onClose: vi.fn(), onConfirm: vi.fn(), ...options,
  };
  const view = render(<SkipObjectDialog {...props} />);
  const dialog = within(screen.getByRole('dialog', { name: 'Skip object' }));
  return {
    ...props,
    update: (changes: Partial<SkipObjectDialogProps>) => view.rerender(<SkipObjectDialog {...props} {...changes} />),
    rows: dialog.getAllByRole('option'),
    confirm: dialog.getByRole('button', { name: 'Skip object' }),
  };
}

describe('SkipObjectDialog', () => {
  it('keeps selection independent of keyboard focus, including skipped rows', () => {
    const { rows, confirm, onConfirm, onClose } = mount();
    expect(confirm).toHaveAttribute('aria-disabled', 'true');
    fireEvent.keyDown(rows[0], { key: 'End' });
    expect(rows[2]).toHaveFocus();
    expect(rows[2]).toHaveAttribute('aria-disabled', 'true');
    fireEvent.keyDown(rows[2], { key: 'Enter' });
    expect(screen.getByText('Select the object to skip.')).toBeVisible();
    fireEvent.keyDown(rows[2], { key: 'ArrowUp' });
    expect(rows[1]).toHaveFocus();
    fireEvent.keyDown(rows[1], { key: ' ' });
    fireEvent.keyDown(rows[1], { key: 'Home' });
    expect(rows[0]).toHaveFocus();
    expect(rows[1]).toHaveAttribute('aria-selected', 'true');
    expect(screen.getByTestId('skip-object-confirmation')).toHaveTextContent('Skip “cabin”?');
    expect(screen.getByText(/The remaining object keeps printing/)).toHaveTextContent('This cannot be undone from PrintFarmer.');
    expect(onConfirm).not.toHaveBeenCalled();
    fireEvent.click(confirm);
    expect(onConfirm).toHaveBeenCalledExactlyOnceWith('cabin');
    fireEvent.keyDown(document, { key: 'Escape' });
    expect(onClose).toHaveBeenCalledOnce();
  });

  it('follows the head without moving the choice and announces only changes affecting that choice', () => {
    const { rows, update, onConfirm } = mount();
    fireEvent.click(rows[1]);
    const announcer = screen.getByRole('status');
    expect(announcer).toHaveTextContent('Selected “cabin”. Skip object available.');
    const original = announcer.firstChild;
    update({ objects: objects.map(o => ({ ...o, isCurrent: false })) });
    expect(announcer.firstChild).toBe(original);
    expect(announcer).toHaveTextContent('Selected “cabin”. Skip object available.');
    update({ objects: objects.map(o => ({ ...o, isCurrent: o.name === 'cabin' })) });
    expect(screen.getByTestId('skip-object-confirmation')).toHaveTextContent(/It is printing now\./);
    expect(screen.getByText('Just changed')).toBeVisible();
    expect(announcer).toHaveTextContent('cabin is now printing.');
    update({ objects });
    expect(announcer).toHaveTextContent('cabin is no longer printing.');
    expect(screen.queryByText('Just changed')).toBeNull();
    expect(rows[1]).toHaveAttribute('aria-selected', 'true');
    expect(onConfirm).not.toHaveBeenCalled();
  });

  it('distinguishes a paused print from a disconnected feed and a pending refresh', () => {
    const { rows, update, confirm, onConfirm } = mount({ paused: true });
    fireEvent.click(rows[0]);
    expect(screen.getByTestId('skip-object-pill')).toHaveTextContent('Paused here');
    expect(confirm).toHaveAccessibleDescription(/Skip “hull”\? Printing is paused here.*1 other object remains unskipped/);
    expect(screen.getByRole('status')).toHaveTextContent(/Selected “hull”. Printing is paused here/);
    update({ live: false, paused: false });
    expect(screen.getByText('Reconnecting…')).toBeVisible();
    expect(screen.getByTestId('skip-object-pill')).toHaveTextContent('Last known');
    expect(rows[0]).toHaveAccessibleName('1, hull, last known');
    expect(confirm).toHaveAccessibleDescription(/Live updates are paused/);
    expect(screen.getByRole('status')).toHaveTextContent(/Live updates are paused/);
    expect(screen.queryByText(/It is printing now/)).toBeNull();
    update({ confirmationBlocked: 'Checking the current print objects…' });
    expect(screen.getByRole('alert')).toHaveTextContent(/Checking/);
    fireEvent.click(confirm);
    expect(onConfirm).not.toHaveBeenCalled();
  });

  it('clears an externally skipped selection without confirming or silently picking a replacement', () => {
    const { rows, update, confirm, onConfirm } = mount();
    fireEvent.click(rows[1]);
    update({ objects: objects.map(o => o.name === 'cabin' ? { ...o, isExcluded: true } : o) });
    expect(screen.getByText('“cabin” was already skipped.')).toBeVisible();
    expect(screen.getByText('Nothing was sent. Choose another object.')).toBeVisible();
    expect(rows[1]).toHaveAttribute('aria-selected', 'false');
    fireEvent.click(confirm);
    expect(onConfirm).not.toHaveBeenCalled();
    fireEvent.click(rows[0]);
    expect(screen.queryByText(/already skipped\.$/)).toBeNull();
    expect(screen.getByTestId('skip-object-confirmation')).not.toHaveTextContent(/remaining|other objects|undone/i);
    expect(confirm).toHaveAccessibleDescription(/Skip “hull”\?.*It is printing now/);
  });

  it('zooms a known plate, fits dots without a known plate, and never invents missing positions', () => {
    const { update } = mount();
    expect(screen.getByText('Fitted to objects')).toBeVisible();
    expect(screen.getByTestId('skip-object-scale-bar')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Zoom to objects' })).toBeNull();
    update({ printableArea: [{ x: 0, y: 0 }, { x: 300, y: 0 }, { x: 0, y: 300 }] });
    const zoom = screen.getByRole('button', { name: 'Zoom to objects' });
    expect(zoom).toHaveAttribute('aria-pressed', 'false');
    expect(screen.queryByTestId('skip-object-scale-bar')).toBeNull();
    fireEvent.click(zoom);
    expect(zoom).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByTestId('skip-object-scale-bar')).toBeInTheDocument();
    update({ objects: objects.map(o => ({ ...o, center: null })) });
    expect(screen.getByText('No positions in this file')).toBeVisible();
    expect(screen.queryByTestId('skip-object-plate')).toBeNull();
    expect(screen.getAllByRole('option')).toHaveLength(3);
  });
});
