import { Toaster } from 'sonner';
import { useTheme } from '@/contexts/ThemeContext';

export const TOAST_DISMISS_LABEL = 'Dismiss notification';

/**
 * Global toast host. Follows the active PrintFarmer theme; colours come from
 * `--pf-*` tokens in `styles/sonner.css`.
 */
export function AppToaster() {
  const { isDark } = useTheme();

  return (
    <Toaster
      position="top-right"
      richColors
      closeButton
      theme={isDark ? 'dark' : 'light'}
      toastOptions={{ closeButtonAriaLabel: TOAST_DISMISS_LABEL }}
    />
  );
}
