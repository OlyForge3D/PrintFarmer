vi.mock('@/features/printers/hooks/use-printer-controls-mode', () => ({ usePrinterControlsMode: () => ({ mode: 'guided' }) }));
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission: () => true }) }));
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { MovementControlSection } from '@/features/printers/components/MovementControlSection';
import type { ComponentProps } from 'react';

function props(): ComponentProps<typeof MovementControlSection> {
  return {
    moveX: 100, moveY: 110, moveZ: 10, homedAxes: 'xyz', step: 5, extrudeStep: 5, extrudeSpeed: 5,
    movementActionPending: false, canMove: true, canDisableMotors: true, canSetStep: true, canManualMove: true, canExtrude: true,
    onMoveXChange: vi.fn(), onMoveYChange: vi.fn(), onMoveZChange: vi.fn(), onStepChange: vi.fn(),
    onExtrudeStepChange: vi.fn(), onExtrudeSpeedChange: vi.fn(), onMove: vi.fn(), onHome: vi.fn(),
    onDisableMotors: vi.fn(), onExtrude: vi.fn(),
  };
}
describe('detailed-card movement entry points', () => {
  it('allows only homed coordinates and has no GO', () => {
    render(<MovementControlSection {...props()} homedAxes="xy" onMoveTo={vi.fn()} />);
    expect(screen.queryByText('GO')).not.toBeInTheDocument();
    expect(screen.getByLabelText('X absolute target')).toBeEnabled();
    expect(screen.getByLabelText('Z absolute target')).toBeDisabled();
  });
  it('defaults to relative-only entry if no absolute API handler exists', () => {
    render(<MovementControlSection {...props()} />);
    expect(screen.getByRole('button', { name: 'Absolute' })).toBeDisabled();
    expect(screen.getByLabelText('X movement amount')).toBeEnabled();
  });
  it('preserves home and jog callbacks', async () => {
    const callbacks = props();
    render(<MovementControlSection {...callbacks} />);
    fireEvent.click(screen.getByTitle('Home X/Y'));
    expect(callbacks.onHome).toHaveBeenCalledExactlyOnceWith('xy');
    await waitFor(() => expect(screen.getByTitle('Home X/Y')).toBeEnabled());
    fireEvent.click(screen.getByRole('button', { name: 'Jog Y positive' }));
    expect(callbacks.onMove).toHaveBeenCalledExactlyOnceWith('Y', 5);
    await waitFor(() => expect(screen.getByRole('button', { name: 'Jog Y positive' })).toBeEnabled());
  });
  it.each([{ movementActionPending: true }, { canManualMove: false }])('locks coordinate entry when %j', gates => {
    render(<MovementControlSection {...props()} {...gates} onMoveTo={vi.fn()} />);
    for (const field of screen.getAllByRole('spinbutton', { name: /absolute target/ })) expect(field).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Relative' })).toBeDisabled();
  });
});

describe('unconfirmed homing jog hint', () => {
  const hint = 'Home again to enable jog';
  const jogNames = ['Jog X negative', 'Jog X positive', 'Jog Y positive', 'Jog Y negative', 'Jog Z positive', 'Jog Z negative'];
  const jogButtons = () => jogNames.map(name => screen.getByRole('button', { name }));

  it('explains every disabled jog button while PCL homing is unconfirmed and clears after homing', () => {
    const base = { ...props(), homingConfirmationRequired: true };
    const { rerender } = render(<MovementControlSection {...base} homedAxes={undefined} />);
    for (const button of jogButtons()) {
      expect(button).toHaveAttribute('aria-disabled', 'true');
      expect(button).not.toHaveAttribute('disabled');
      expect(button).toHaveAccessibleDescription(hint);
    }
    for (const title of ['Home all axes', 'Home X/Y', 'Home Z']) expect(screen.getByTitle(title)).toBeEnabled();

    const jog = screen.getByRole('button', { name: 'Jog Z positive' });
    fireEvent.focus(jog);
    expect(within(jog.parentElement!).getByRole('tooltip', { hidden: true })).toHaveTextContent(hint);
    fireEvent.click(jog);
    expect(base.onMove).not.toHaveBeenCalled();

    rerender(<MovementControlSection {...base} homedAxes="xyz" />);
    expect(screen.queryByText(hint)).not.toBeInTheDocument();
    for (const button of jogButtons()) {
      expect(button).toBeEnabled();
      expect(button).not.toHaveAttribute('aria-disabled');
      expect(button).not.toHaveAccessibleDescription();
    }
  });

  it('explains only the axes still waiting for a Home', () => {
    render(<MovementControlSection {...props()} homingConfirmationRequired homedAxes="xy" />);
    expect(screen.getByRole('button', { name: 'Jog X positive' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Jog Y negative' })).not.toHaveAccessibleDescription();
    expect(screen.getByRole('button', { name: 'Jog Z positive' })).toHaveAccessibleDescription(hint);
  });

  it.each([
    ['another backend', { homingConfirmationRequired: false }],
    ['a pending motion', { movementActionPending: true }],
    ['printing, offline or disabled', { canMove: false, canHomeAll: false, canHomeXY: false, canHomeZ: false }],
    ['no jog capability', { relativeAxes: [] as string[] }],
    ['no Home capability', { canHomeAll: false, canHomeXY: false, canHomeZ: false }],
  ])('keeps the plain disabled state for %s', (_reason, gates) => {
    render(<MovementControlSection {...props()} homingConfirmationRequired homedAxes={undefined} {...gates} />);
    expect(screen.queryByText(hint)).not.toBeInTheDocument();
    for (const button of jogButtons()) {
      expect(button).toBeDisabled();
      expect(button).not.toHaveAttribute('aria-disabled');
      expect(button).not.toHaveAccessibleDescription();
    }
  });
});
