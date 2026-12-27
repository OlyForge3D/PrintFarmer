import '@testing-library/jest-dom';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { StartCheckStatus, type ConfirmStartedControl } from '../StartCheckStatus';

describe('StartCheckStatus when its action is withdrawn while it stays', () => {
  const check = (failed: boolean, onResolve?: () => void) => (
    <>
      <StartCheckStatus printerName="Cedar" failed={failed} onCheck={vi.fn()} onResolve={onResolve} />
      <button type="button">Elsewhere</button>
    </>
  );

  it.each([
    ['Check again', check(true), 'Check again for Cedar'],
    ['Resolve', check(false, vi.fn()), 'Resolve Cedar'],
  ] as const)('keeps keyboard focus on the check when a focused %s goes away', (_, shown, name) => {
    const { rerender } = render(shown);
    act(() => screen.getByRole('button', { name }).focus());
    rerender(check(false));
    expect(screen.getByRole('status')).toHaveTextContent('Checking Cedar…');
    expect(screen.getByRole('status').parentElement).toHaveFocus();
  });

  it('leaves focus on another control', () => {
    const { rerender } = render(check(true));
    act(() => screen.getByRole('button', { name: 'Elsewhere' }).focus());
    rerender(check(false));
    expect(screen.getByRole('button', { name: 'Elsewhere' })).toHaveFocus();
  });
});

describe('StartCheckStatus printing confirmation', () => {
  const confirm = (overrides: Partial<ConfirmStartedControl> = {}): ConfirmStartedControl => ({
    offered: true, pending: false, onConfirm: vi.fn(), onCheckAgain: vi.fn(), ...overrides,
  });

  it('offers the confirmation beside Resolve when the printer is printing this file', () => {
    const control = confirm();
    render(<StartCheckStatus printerName="Cedar" failed={false} onCheck={vi.fn()} onResolve={vi.fn()} confirmStarted={control} />);

    expect(screen.getByRole('alert')).toHaveTextContent('Cedar is printing this file.');
    const buttons = screen.getAllByRole('button');
    expect(buttons.map(button => button.textContent)).toEqual(['It’s this print', 'Resolve']);
    fireEvent.click(buttons[0]);
    expect(control.onConfirm).toHaveBeenCalledOnce();
  });

  it('disables both actions while confirming', () => {
    render(<StartCheckStatus printerName="Cedar" failed={false} onCheck={vi.fn()} onResolve={vi.fn()}
      confirmStarted={confirm({ pending: true })} />);

    // The accessible name follows the visible label while pending, so voice control still matches it.
    expect(screen.getByRole('button', { name: 'Confirming…' })).toBeDisabled();
    for (const button of screen.getAllByRole('button')) expect(button).toBeDisabled();
  });

  it('replaces the text after a refusal and offers Check again with Resolve', () => {
    const control = confirm({ failureText: "Cedar isn't printing this file now." });
    render(<StartCheckStatus printerName="Cedar" failed={false} onCheck={vi.fn()} onResolve={vi.fn()} confirmStarted={control} />);

    expect(screen.getByRole('alert')).toHaveTextContent("Cedar isn't printing this file now.");
    expect(screen.getAllByRole('button').map(button => button.textContent)).toEqual(['Check again', 'Resolve']);
    fireEvent.click(screen.getByRole('button', { name: 'Check again for Cedar' }));
    expect(control.onCheckAgain).toHaveBeenCalledOnce();
  });
  it('keeps focus in the row while confirming, then moves it to Check again on a refusal', () => {
    const row = (control: ConfirmStartedControl) => (
      <StartCheckStatus printerName="Cedar" failed={false} onCheck={vi.fn()} onResolve={vi.fn()} confirmStarted={control} />
    );
    const { rerender } = render(row(confirm()));
    const button = screen.getByRole('button', { name: 'It’s this print: confirm Cedar is printing this queued job' });
    act(() => button.focus());

    rerender(row(confirm({ pending: true })));
    expect(document.activeElement).not.toBe(document.body);
    expect(document.activeElement).not.toBeDisabled();

    rerender(row(confirm({ failureText: "Cedar isn't printing this file now." })));
    expect(screen.getByRole('button', { name: 'Check again for Cedar' })).toHaveFocus();
  });

  it('keeps focus in the row when Check again re-offers the confirmation', () => {
    const row = (control: ConfirmStartedControl) => (
      <StartCheckStatus printerName="Cedar" failed={false} onCheck={vi.fn()} onResolve={vi.fn()} confirmStarted={control} />
    );
    const { rerender } = render(row(confirm({ failureText: "Cedar isn't printing this file now." })));
    act(() => screen.getByRole('button', { name: 'Check again for Cedar' }).focus());

    rerender(row(confirm()));

    expect(document.activeElement).not.toBe(document.body);
    expect(screen.getByRole('button', { name: 'It’s this print: confirm Cedar is printing this queued job' })).toHaveFocus();
  });
});
