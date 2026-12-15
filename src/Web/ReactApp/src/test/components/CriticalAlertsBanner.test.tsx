import '@testing-library/jest-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { TestRouter } from '@/test/utils/TestRouter';
import { CriticalAlertsBanner } from '@/features/printers/components/CriticalAlertsBanner';
import { MaintenanceAlertStatus, type MaintenanceAlert } from '@/types/maintenance';

const state = vi.hoisted(() => ({
  userId: 'operator-a' as string | undefined,
  isAdmin: false,
  alerts: [] as Pick<MaintenanceAlert, 'id' | 'status' | 'severity' | 'createdAt'>[],
}));

vi.mock('@/features/auth/hooks/useAuth', () => ({
  useAuth: () => ({ user: state.userId ? { id: state.userId } : undefined, hasPermission: () => state.isAdmin }),
}));
vi.mock('@/services/api', () => ({
  apiClient: { getBackgroundServicesSummary: vi.fn().mockResolvedValue({ servicesWithErrors: 2 }) },
}));
vi.mock('@/features/maintenance/hooks/useMaintenanceAlerts', () => ({
  useMaintenanceAlerts: () => ({ alerts: state.alerts, isLoading: false, error: null }),
}));
vi.mock('@/features/maintenance/hooks/useMaintenanceComponents', () => ({
  useMaintenanceComponents: () => ({ data: [], isLoading: false }),
}));

function mountBanner() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(<CriticalAlertsBanner />, {
    wrapper: ({ children }) => (
      <QueryClientProvider client={client}><TestRouter>{children}</TestRouter></QueryClientProvider>
    ),
  });
}

describe('CriticalAlertsBanner catalog updates', () => {
  beforeEach(() => {
    localStorage.clear();
    state.userId = 'operator-a';
    state.isAdmin = false;
    state.alerts = [{
      id: 'alert-a',
      status: MaintenanceAlertStatus.Active,
      severity: 1,
      createdAt: '2026-11-06T12:00:00Z',
    }];
  });

  afterEach(() => {
    cleanup();
  });

  it('does not show the removed catalog Apply All action', () => {
    mountBanner();

    expect(screen.getByText('1 overdue maintenance task needs attention')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Apply All/i })).not.toBeInTheDocument();
    expect(screen.queryByText(/configuration update available/i)).not.toBeInTheDocument();
  });

  it('still loads background service failures for administrators', async () => {
    state.isAdmin = true;
    mountBanner();

    expect(await screen.findByRole('link', { name: '2 background services with errors' })).toHaveAttribute('href', '/admin/workers');
  });

  it('keeps maintenance dismissals across remounts', () => {
    const first = mountBanner();
    fireEvent.click(screen.getByRole('button', { name: /Dismiss 1 overdue/ }));
    expect(screen.queryByText(/overdue maintenance/)).not.toBeInTheDocument();
    first.unmount();

    mountBanner();

    expect(screen.queryByText(/overdue maintenance/)).not.toBeInTheDocument();
  });

  it('does not persist an anonymous maintenance dismissal', () => {
    state.userId = undefined;
    const first = mountBanner();
    fireEvent.click(screen.getByRole('button', { name: /Dismiss 1 overdue/ }));
    expect(localStorage.length).toBe(0);
    first.unmount();

    mountBanner();

    expect(screen.getByText('1 overdue maintenance task needs attention')).toBeInTheDocument();
  });
});
