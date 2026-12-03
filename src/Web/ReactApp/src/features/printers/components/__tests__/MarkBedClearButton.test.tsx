import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { MarkBedClearButton } from '@/features/printers/components/MarkBedClearButton';

const { api, auth, toast, fleet } = vi.hoisted(() => ({
  api: {
    getPrinterBedClear: vi.fn(),
    markPrinterBedClear: vi.fn(),
  },
  auth: { hasPermission: vi.fn(() => true) },
  toast: { success: vi.fn(), error: vi.fn(), warning: vi.fn() },
  fleet: { data: undefined as { printingCount: number } | undefined, isPending: false },
}));

vi.mock('@/services/api/autoDispatchApi', () => api);
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => auth }));
vi.mock('sonner', () => ({ toast }));
vi.mock('@/features/printers/hooks/useQueueSummariesFleet', () => ({
  queueSummariesFleetQueryKey: ['queue-summaries', 'fleet'],
  useQueueSummaryFromFleet: () => fleet,
}));
vi.mock('@/features/printers/hooks/useAutoDispatch', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/printers/hooks/useAutoDispatch')>()),
  useAutoDispatchStatus: () => ({ data: undefined }),
}));

function renderButton(props: Partial<Parameters<typeof MarkBedClearButton>[0]> = {}) {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  });
  render(
    <QueryClientProvider client={client}>
      <MarkBedClearButton
        printerId="printer-1"
        printerName="Core One"
        isOnline
        state="Complete"
        variant="full"
        {...props}
      />
    </QueryClientProvider>
  );
}

const unconfirmed = {
  printerId: 'printer-1',
  confirmed: false,
  dispatchInitiated: false,
};

describe('MarkBedClearButton', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    auth.hasPermission.mockReturnValue(true);
    fleet.data = undefined;
    fleet.isPending = false;
    api.getPrinterBedClear.mockResolvedValue(unconfirmed);
  });

  it.each([
    ['offline', { isOnline: false }],
    ['not Complete', { state: 'Idle' }],
  ])('is hidden when the printer is %s', (_label, props) => {
    renderButton(props);
    expect(screen.queryByRole('button', { name: /mark bed clear/i })).toBeNull();
    expect(api.getPrinterBedClear).not.toHaveBeenCalled();
  });

  it('is hidden without the bed-clear permission or with an active job', () => {
    auth.hasPermission.mockReturnValue(false);
    renderButton();
    expect(screen.queryByRole('button', { name: /mark bed clear/i })).toBeNull();

    auth.hasPermission.mockReturnValue(true);
    fleet.data = { printingCount: 1 };
    renderButton();
    expect(screen.queryByRole('button', { name: /mark bed clear/i })).toBeNull();
  });

  it('confirms before marking the bed clear and reports dispatch', async () => {
    api.markPrinterBedClear.mockResolvedValue({
      ...unconfirmed,
      confirmed: true,
      dispatchInitiated: true,
    });
    renderButton();

    await userEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    expect(api.markPrinterBedClear).not.toHaveBeenCalled();
    expect(screen.getByText(/build plate on Core One is empty/)).toBeInTheDocument();

    const dialogButtons = screen.getAllByRole('button', { name: 'Mark bed clear' });
    await userEvent.click(dialogButtons[dialogButtons.length - 1]);

    await waitFor(() => expect(api.markPrinterBedClear).toHaveBeenCalledWith('printer-1'));
    await waitFor(() =>
      expect(toast.success).toHaveBeenCalledWith('Bed marked clear — starting the next queued job')
    );
    expect(await screen.findByRole('button', { name: 'Bed marked clear' })).toBeDisabled();
  });

  it('shows the server error when the confirmation is rejected', async () => {
    api.markPrinterBedClear.mockRejectedValue(
      new Error('Printer Core One must be online with fresh telemetry reporting Complete to mark the bed clear.')
    );
    renderButton();

    await userEvent.click(await screen.findByRole('button', { name: 'Mark bed clear' }));
    const dialogButtons = screen.getAllByRole('button', { name: 'Mark bed clear' });
    await userEvent.click(dialogButtons[dialogButtons.length - 1]);

    await waitFor(() =>
      expect(toast.error).toHaveBeenCalledWith(
        'Printer Core One must be online with fresh telemetry reporting Complete to mark the bed clear.'
      )
    );
  });

  it('is disabled while a valid confirmation already exists', async () => {
    api.getPrinterBedClear.mockResolvedValue({ ...unconfirmed, confirmed: true });
    renderButton();
    expect(await screen.findByRole('button', { name: 'Bed marked clear' })).toBeDisabled();
  });
});
