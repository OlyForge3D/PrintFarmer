import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { lockBodyScroll, unlockBodyScroll } from '@/common/components/modals/modalStack';
import { CommandPalette } from '@/features/settings/components/CommandPalette';
import type { SettingsCommandItem } from '@/features/settings/settings-navigation';

const items: SettingsCommandItem[] = [
  {
    id: 'system.hardware.cameras',
    scopeId: 'system',
    categoryId: 'hardware',
    subPageId: 'cameras',
    label: 'Cameras',
    description: 'Manage printer cameras.',
    breadcrumb: 'Settings / System Settings / Hardware / Cameras',
    keywords: ['camera', 'hardware'],
  },
  {
    id: 'user.profile.notifications',
    scopeId: 'user',
    categoryId: 'profile',
    subPageId: 'notifications',
    label: 'Notifications',
    description: 'Configure personal alerts.',
    breadcrumb: 'Settings / User Settings / Profile / Notifications',
    keywords: ['email', 'alert', 'notification'],
  },
];

describe('CommandPalette', () => {
  beforeEach(() => {
    Object.defineProperty(window, 'matchMedia', {
      writable: true,
      value: vi.fn().mockImplementation(() => ({
        matches: false,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      })),
    });
  });

  it('keeps listbox semantics on non-button options and activates through the combobox input', () => {
    const onSelect = vi.fn();

    render(
      <CommandPalette
        isOpen
        items={items}
        onClose={vi.fn()}
        onSelect={onSelect}
      />,
    );

    const input = screen.getByRole('combobox', { name: 'Search settings command palette' });
    const listbox = screen.getByRole('listbox', { name: 'Command palette results' });
    const [firstOption, secondOption] = within(listbox).getAllByRole('option');

    expect(firstOption.tagName).toBe('DIV');
    expect(secondOption.tagName).toBe('DIV');
    expect(within(listbox).queryByRole('button')).not.toBeInTheDocument();

    input.focus();
    fireEvent.keyDown(input, { key: 'ArrowDown' });

    expect(input).toHaveFocus();
    expect(input).toHaveAttribute('aria-activedescendant', secondOption.id);
    expect(secondOption).toHaveAttribute('aria-selected', 'true');

    fireEvent.keyDown(input, { key: 'Enter' });
    expect(onSelect).toHaveBeenCalledWith(items[1]);
  });

  it('keeps typing focus in the filter field after arrow navigation', () => {
    render(
      <CommandPalette
        isOpen
        items={items}
        onClose={vi.fn()}
        onSelect={vi.fn()}
      />,
    );

    const input = screen.getByRole('combobox', { name: 'Search settings command palette' });

    input.focus();
    fireEvent.keyDown(input, { key: 'ArrowDown' });
    fireEvent.change(input, { target: { value: 'email' } });

    expect(input).toHaveFocus();
    expect(input).toHaveValue('email');
  });

  it('renders highlighted fuzzy-matched labels as a single flex item so gap spacing never lands between characters', () => {
    // Regression test for #1710: HighlightedFuzzyText previously returned a
    // bare fragment, so its per-character spans were flattened directly into
    // the label's `flex gap-2` row and the row's gap was inserted between
    // every character, overflowing the result card on mobile.
    render(
      <CommandPalette
        isOpen
        items={items}
        onClose={vi.fn()}
        onSelect={vi.fn()}
      />,
    );

    const input = screen.getByRole('combobox', { name: 'Search settings command palette' });
    // "crs" fuzzy-matches non-contiguous characters in "Cameras" (C-a-m-e-R-a-S).
    fireEvent.change(input, { target: { value: 'crs' } });

    const option = screen.getByRole('option', { name: /Cameras/ });
    const labelRow = option.querySelector('.gap-2');
    expect(labelRow).not.toBeNull();

    // Only the label's wrapping span should be a direct child of the flex
    // row (no "Confirm" badge on this non-destructive item). If the fix
    // regresses to a fragment, the per-character spans become additional
    // direct children here instead of being nested inside one wrapper.
    expect(labelRow?.children).toHaveLength(1);

    const highlightedChars = labelRow?.querySelectorAll('.break-words > span') ?? [];
    expect(highlightedChars.length).toBeGreaterThan(0);
    const wrapper = labelRow?.querySelector('.break-words');
    for (const charSpan of Array.from(highlightedChars)) {
      expect(charSpan.parentElement).toBe(wrapper);
    }
  });

  it('renders keyboard hint text in the footer', () => {
    render(
      <CommandPalette
        isOpen
        items={items}
        onClose={vi.fn()}
        onSelect={vi.fn()}
      />,
    );

    expect(screen.getByText('↑↓ navigate · ↵ open · esc close')).toBeInTheDocument();
  });

  it('shares the body scroll lock, so another overlay closing first neither unlocks the page nor leaves it stuck', () => {
    // A maximized camera or a Modal already holds the lock when the palette opens over it.
    lockBodyScroll();
    const { unmount } = render(
      <CommandPalette
        isOpen
        items={items}
        onClose={vi.fn()}
        onSelect={vi.fn()}
      />,
    );

    unlockBodyScroll();
    expect(document.body.style.overflow).toBe('hidden');

    unmount();
    expect(document.body.style.overflow).toBe('');
  });
});
