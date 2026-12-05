import { describe, it, expect, beforeEach } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { toast } from 'sonner';
import { AppToaster } from '@/common/components/AppToaster';
import { ThemeProvider, useTheme } from '@/contexts/ThemeContext';
import type { Theme } from '@/design-system/themes/registry';

const STORAGE_KEY = 'pf-test-app-toaster-theme';

function ThemeSetter({ next }: { next: Theme }) {
  const { setTheme } = useTheme();
  return <button onClick={() => setTheme(next)}>switch theme</button>;
}

function renderToaster(defaultTheme: Theme, next: Theme = defaultTheme) {
  return render(
    <ThemeProvider defaultTheme={defaultTheme} storageKey={STORAGE_KEY}>
      <ThemeSetter next={next} />
      <AppToaster />
    </ThemeProvider>,
  );
}

function toasterElement(): HTMLElement {
  const el = document.querySelector<HTMLElement>('[data-sonner-toaster]');
  if (!el) throw new Error('Sonner toaster not rendered');
  return el;
}

describe('AppToaster', () => {
  beforeEach(() => {
    localStorage.removeItem(STORAGE_KEY);
    toast.dismiss();
  });

  it('follows the active theme, using Sonner dark for non-light PrintFarmer themes', async () => {
    renderToaster('light', 'forge');
    act(() => {
      toast('Settings saved');
    });

    await waitFor(() => expect(toasterElement()).toHaveAttribute('data-sonner-theme', 'light'));

    await userEvent.click(screen.getByRole('button', { name: 'switch theme' }));

    await waitFor(() => expect(toasterElement()).toHaveAttribute('data-sonner-theme', 'dark'));
  });

  it('renders a labelled close button that dismisses the toast', async () => {
    renderToaster('dark');
    act(() => {
      toast.error('Failed to start print');
    });

    const dismiss = await screen.findByRole('button', { name: 'Dismiss notification' });
    expect(screen.getByText('Failed to start print')).toBeInTheDocument();

    fireEvent.click(dismiss);

    await waitFor(() => expect(screen.queryByText('Failed to start print')).not.toBeInTheDocument());
  });
});
