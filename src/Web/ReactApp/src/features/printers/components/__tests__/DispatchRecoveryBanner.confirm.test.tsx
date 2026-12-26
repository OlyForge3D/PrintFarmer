import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DispatchRecoveryControl } from '../DispatchRecoveryBanner';
import type { DispatchReconciliation } from '@/types/api';

const { apiMock } = vi.hoisted(() => ({
  apiMock: { getDispatchReconciliation: vi.fn(), confirmDispatchStarted: vi.fn() },
}));

vi.mock('@/services/api', () => ({ apiClient: apiMock }));
vi.mock('@/features/queue/components/DispatchRecoveryDialog', () => ({ DispatchRecoveryDialog: () => null }));

const PRINTER_ID = 'printer-1';
const CONFIRM = 'It’s this print: confirm Cedar is printing this queued job';

function claim(overrides: Partial<DispatchReconciliation> = {}): DispatchReconciliation {
  return {
    printerId: PRINTER_ID, printerName: 'Cedar', hasIndeterminateClaim: true, jobId: 'job-1',
    dispatchAttemptId: 'attempt-1', claimRevision: 4, recoveryPermission: true,
    printingMatchFileName: 'plate.gcode', ...overrides,
  };
}

function renderBanner(current: DispatchReconciliation | undefined) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  // The card is the stable holder focus returns to when the banner leaves.
  const ui = (value: DispatchReconciliation | undefined) => (
    <QueryClientProvider client={client}>
      <article data-start-check-focus tabIndex={-1} aria-label="Cedar card">
        <DispatchRecoveryControl printerId={PRINTER_ID} printerName="Cedar" claim={value} />
      </article>
    </QueryClientProvider>
  );
  const view = render(ui(current));
  return { rerender: (value: DispatchReconciliation | undefined) => view.rerender(ui(value)) };
}

describe('DispatchRecoveryControl banner confirmation', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    apiMock.getDispatchReconciliation.mockResolvedValue({ reconciliation: claim(), etag: '"e"' });
  });

  it('moves focus to Check again after a refused confirmation and announces it', async () => {
    apiMock.confirmDispatchStarted.mockRejectedValue({ statusCode: 409, data: { error: 'rejected_not_printing_match' } });
    const user = userEvent.setup();
    renderBanner(claim());

    await user.click(screen.getByRole('button', { name: CONFIRM }));

    const checkAgain = await screen.findByRole('button', { name: 'Check again for Cedar' });
    expect(screen.getByRole('alert')).toHaveTextContent("Cedar isn't printing this file now.");
    expect(checkAgain).toHaveFocus();
    expect(checkAgain).toHaveClass('min-h-11');
    expect(screen.getByRole('button', { name: 'Resolve Cedar' })).toHaveClass('min-h-11');
  });

  it('returns focus to the card when a confirmation clears the banner', async () => {
    apiMock.confirmDispatchStarted.mockResolvedValue(undefined);
    const user = userEvent.setup();
    const { rerender } = renderBanner(claim());

    await user.click(screen.getByRole('button', { name: CONFIRM }));
    await vi.waitFor(() => expect(apiMock.confirmDispatchStarted).toHaveBeenCalledOnce());
    rerender(undefined);

    await vi.waitFor(() => expect(screen.getByRole('article', { name: 'Cedar card' })).toHaveFocus());
  });

  it('does not carry a failure over to a newer claim', async () => {
    apiMock.confirmDispatchStarted.mockRejectedValue({ statusCode: 500 });
    const user = userEvent.setup();
    const { rerender } = renderBanner(claim());

    await user.click(screen.getByRole('button', { name: CONFIRM }));
    expect(await screen.findByText("Couldn't confirm Cedar.")).toBeInTheDocument();

    rerender(claim({ dispatchAttemptId: 'attempt-2' }));

    expect(screen.queryByText("Couldn't confirm Cedar.")).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: CONFIRM })).toBeInTheDocument();
  });
});
