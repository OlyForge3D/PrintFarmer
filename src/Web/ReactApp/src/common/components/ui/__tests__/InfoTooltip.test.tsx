import { act, render, screen, fireEvent } from '@testing-library/react';
import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { InfoTooltip } from '../InfoTooltip';

let outerHandlerCalls = 0;

describe('InfoTooltip', () => {
  beforeEach(() => {
    outerHandlerCalls = 0;
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('renders a trigger button and keeps the tooltip content in the document but hidden', () => {
    render(<InfoTooltip content="Helpful guidance text" />);

    const button = screen.getByRole('button', { name: 'More information' });
    expect(button).toBeInTheDocument();

    const tooltip = screen.getByRole('tooltip', { hidden: true });
    expect(tooltip).toHaveTextContent('Helpful guidance text');
    expect(tooltip.className).toContain('hidden');
    expect(button).toHaveAttribute('aria-expanded', 'false');
    expect(button).not.toHaveClass('any-pointer-coarse:min-h-11', 'any-pointer-coarse:min-w-11');
  });

  it('opts into a coarse-pointer target without switching to press activation', () => {
    render(<InfoTooltip content="Touch guidance" touchTarget />);
    const button = screen.getByRole('button', { name: 'More information' });
    expect(button).toHaveClass('any-pointer-coarse:min-h-11', 'any-pointer-coarse:min-w-11');
    expect(button).toHaveAttribute('type', 'button');
    expect(button).not.toHaveAttribute('popovertarget');

    fireEvent.mouseEnter(button.parentElement!);
    expect(button).toHaveAttribute('aria-expanded', 'true');
    fireEvent.mouseLeave(button.parentElement!);
    expect(button).toHaveAttribute('aria-expanded', 'false');
    fireEvent.focus(button);
    expect(button).toHaveAccessibleDescription('Touch guidance');
    expect(button).toHaveAttribute('aria-expanded', 'true');
    fireEvent.keyDown(button, { key: 'Escape' });
    expect(button).toHaveAttribute('aria-expanded', 'false');
  });

  it.each([
    { touchTarget: true, coarse: true, focused: true, staysOpen: true },
    { touchTarget: false, coarse: true, focused: true, staysOpen: false },
    { touchTarget: true, coarse: false, focused: true, staysOpen: false },
    { touchTarget: true, coarse: true, focused: false, staysOpen: false },
  ])('handles mouseleave with touchTarget=$touchTarget, coarse=$coarse, focused=$focused', ({
    touchTarget, coarse, focused, staysOpen,
  }) => {
    const media = window.matchMedia('(any-pointer: coarse)');
    vi.spyOn(window, 'matchMedia').mockReturnValue({ ...media, matches: coarse });
    render(<InfoTooltip content="Touch guidance" touchTarget={touchTarget} />);
    const button = screen.getByRole('button', { name: 'More information' });

    fireEvent.mouseEnter(button.parentElement!);
    if (focused) act(() => button.focus());
    fireEvent.mouseLeave(button.parentElement!);
    expect(button).toHaveAttribute('aria-expanded', String(staysOpen));

    if (staysOpen) {
      fireEvent.keyDown(button, { key: 'Escape' });
      expect(button).toHaveAttribute('aria-expanded', 'false');
      act(() => button.blur());
      act(() => button.focus());
      expect(button).toHaveAttribute('aria-expanded', 'true');
      act(() => button.blur());
      expect(button).toHaveAttribute('aria-expanded', 'false');
    }
  });

  it('pins open on click or tap so the emulated mouseleave after a tap does not close it', () => {
    render(
      <div>
        <InfoTooltip content="Helpful guidance text" />
        <button type="button">Outside</button>
      </div>
    );
    const button = screen.getByRole('button', { name: 'More information' });
    const wrapper = button.parentElement!;

    // iOS Safari sequence: emulated hover, click without focus, then emulated mouseleave.
    fireEvent.mouseEnter(wrapper);
    fireEvent.click(button);
    fireEvent.mouseLeave(wrapper);
    expect(button).toHaveAttribute('aria-expanded', 'true');

    fireEvent.click(button);
    expect(button).toHaveAttribute('aria-expanded', 'false');

    fireEvent.click(button);
    fireEvent.pointerDown(screen.getByRole('tooltip'));
    expect(button).toHaveAttribute('aria-expanded', 'true');
    fireEvent.pointerDown(screen.getByRole('button', { name: 'Outside' }));
    expect(button).toHaveAttribute('aria-expanded', 'false');

    fireEvent.mouseEnter(wrapper);
    fireEvent.mouseLeave(wrapper);
    expect(button).toHaveAttribute('aria-expanded', 'false');
  });

  it('consumes Escape for a pinned tooltip and then lets the next Escape reach the enclosing surface', () => {
    render(
      <div onKeyDown={(e) => { if (e.key === 'Escape') outerHandlerCalls++; }}>
        <InfoTooltip content="Helpful guidance text" />
      </div>
    );
    const button = screen.getByRole('button', { name: 'More information' });
    act(() => button.focus());
    fireEvent.click(button);
    fireEvent.mouseLeave(button.parentElement!);

    fireEvent.keyDown(button, { key: 'Escape' });
    expect(button).toHaveAttribute('aria-expanded', 'false');
    expect(outerHandlerCalls).toBe(0);
    fireEvent.mouseLeave(button.parentElement!);
    fireEvent.keyDown(button, { key: 'Escape' });
    expect(outerHandlerCalls).toBe(1);
  });

  it('keeps the default trigger a 20px circle with an invisible enlarged hit area', () => {
    render(<InfoTooltip content="Helpful guidance text" />);
    const button = screen.getByRole('button', { name: 'More information' });
    expect(button).toHaveClass('w-5', 'h-5', 'rounded-full', 'p-0!', 'relative',
      'before:absolute', 'before:-inset-0.5', 'any-pointer-coarse:before:-inset-3');
  });

  it('wires the trigger to the tooltip content via aria-describedby', () => {
    render(<InfoTooltip content="Helpful guidance text" />);

    const button = screen.getByRole('button', { name: 'More information' });
    const describedBy = button.getAttribute('aria-describedby');
    expect(describedBy).toBeTruthy();

    const tooltip = screen.getByRole('tooltip', { hidden: true });
    expect(tooltip).toHaveAttribute('id', describedBy);
  });

  it('shows the tooltip on keyboard focus (keyboard-operable)', () => {
    render(<InfoTooltip content="Helpful guidance text" />);

    const button = screen.getByRole('button', { name: 'More information' });
    act(() => {
      button.focus();
    });

    const tooltip = screen.getByRole('tooltip');
    expect(tooltip.className).not.toContain('hidden');
    expect(button).toHaveAttribute('aria-expanded', 'true');
  });

  it('hides the tooltip on blur', () => {
    render(<InfoTooltip content="Helpful guidance text" />);

    const button = screen.getByRole('button', { name: 'More information' });
    act(() => {
      button.focus();
    });
    expect(screen.getByRole('tooltip').className).not.toContain('hidden');

    act(() => {
      button.blur();
    });
    expect(screen.getByRole('tooltip', { hidden: true }).className).toContain('hidden');
  });

  it('dismisses on Escape while focused and keeps focus on the trigger button', () => {
    render(<InfoTooltip content="Helpful guidance text" />);

    const button = screen.getByRole('button', { name: 'More information' });
    act(() => {
      button.focus();
    });
    expect(screen.getByRole('tooltip').className).not.toContain('hidden');

    fireEvent.keyDown(button, { key: 'Escape' });

    expect(screen.getByRole('tooltip', { hidden: true }).className).toContain('hidden');
    expect(document.activeElement).toBe(button);
  });

  it('does not attach a global document-level Escape listener that could steal Escape from an enclosing surface', () => {
    render(
      <div
        onKeyDown={(e) => {
          if (e.key === 'Escape') outerHandlerCalls++;
        }}
      >
        <InfoTooltip content="Helpful guidance text" />
      </div>
    );

    const button = screen.getByRole('button', { name: 'More information' });
    act(() => {
      button.focus();
    });
    expect(screen.getByRole('tooltip').className).not.toContain('hidden');

    fireEvent.keyDown(button, { key: 'Escape' });

    // The tooltip's own Escape handling calls stopPropagation, so the
    // enclosing surface's own Escape handler must not fire.
    expect(outerHandlerCalls).toBe(0);
    expect(screen.getByRole('tooltip', { hidden: true }).className).toContain('hidden');
  });

  it('shows the tooltip on mouse hover and hides on mouse leave', () => {
    render(<InfoTooltip content="Helpful guidance text" />);

    const button = screen.getByRole('button', { name: 'More information' });
    const wrapper = button.parentElement!;

    fireEvent.mouseEnter(wrapper);
    expect(screen.getByRole('tooltip').className).not.toContain('hidden');

    fireEvent.mouseLeave(wrapper);
    expect(screen.getByRole('tooltip', { hidden: true }).className).toContain('hidden');
  });

  it('supports a custom accessible label', () => {
    render(<InfoTooltip content="Helpful guidance text" label="More information about engine version" />);

    expect(screen.getByRole('button', { name: 'More information about engine version' })).toBeInTheDocument();
  });

  it('ignores Escape when the tooltip is already closed', () => {
    render(<InfoTooltip content="Helpful guidance text" />);

    const button = screen.getByRole('button', { name: 'More information' });
    expect(screen.getByRole('tooltip', { hidden: true }).className).toContain('hidden');

    expect(() => fireEvent.keyDown(button, { key: 'Escape' })).not.toThrow();
    expect(screen.getByRole('tooltip', { hidden: true }).className).toContain('hidden');
  });

  it('hides the decorative info icon from assistive technologies', () => {
    render(<InfoTooltip content="Helpful guidance text" />);

    const button = screen.getByRole('button', { name: 'More information' });
    const decorativeWrapper = button.querySelector('[aria-hidden="true"]');
    expect(decorativeWrapper).not.toBeNull();
    expect(decorativeWrapper?.querySelector('svg')).not.toBeNull();
  });
});
