import '@testing-library/jest-dom';
import { act, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { StartCheckStatus } from '../StartCheckStatus';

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
