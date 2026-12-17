import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { MarkBedClearButton, MarkBedClearCheckBanner } from '@/features/printers/components/MarkBedClearButton';
import { useMarkBedClearControl } from '@/features/printers/hooks/useMarkBedClearControl';

const { api, auth, toast, fleet } = vi.hoisted(() => ({
  api: {
    getPrinterBedClear: vi.fn(),
    markPrinterBedClear: vi.fn(),
  },
  auth: { hasPermission: vi.fn<(resource: string, action: string) => boolean>(() => true) },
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

interface HarnessProps {
  isOnline?: boolean;
  state?: string;
}

/** Mirrors DetailedPrinterCard: the icon sits in the toolbar, the check in the banner area. */
function Harness({ isOnline = true, state = 'Complete' }: HarnessProps) {
  const control = useMarkBedClearControl('printer-1', 'Core One', isOnline, state);
  return (
    <>
      <div role="toolbar" aria-label="Printer actions"><MarkBedClearButton control={control} /></div>
      {control.check && <section aria-label="Bed clear check"><MarkBedClearCheckBanner control={control} /></section>}
    </>
  );
}

function renderButton(props: HarnessProps = {}) {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  });
  const ui = (next: HarnessProps) => (
    <QueryClientProvider client={client}>
      <Harness {...next} />
    </QueryClientProvider>
  );
  const view = render(ui(props));
  return { client, rerender: (next: HarnessProps) => view.rerender(ui(next)) };
}

const banner = () => screen.queryByRole('region', { name: 'Bed clear check' });
const toolbar = () => screen.getByRole('toolbar', { name: 'Printer actions' });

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

  it.each([
    ['acknowledge-bed-clear', 'start'],
    ['start', 'acknowledge-bed-clear'],
  ])('is hidden without queue:%s even with queue:%s', (missing) => {
    auth.hasPermission.mockImplementation((_resource: string, action: string) => action !== missing);
    renderButton();
    expect(screen.queryByRole('button', { name: /mark bed clear/i })).toBeNull();
  });

  it('is hidden with an active job', () => {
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

    await userEvent.click(await screen.findByRole('button', { name: 'Mark bed clear for Core One' }));
    expect(api.markPrinterBedClear).not.toHaveBeenCalled();
    expect(screen.getByText(/build plate on Core One is empty/)).toBeInTheDocument();

    const confirmButton = screen.getByRole('button', { name: 'Mark bed clear' });
    await userEvent.click(confirmButton);

    await waitFor(() => expect(api.markPrinterBedClear).toHaveBeenCalledWith('printer-1'));
    await waitFor(() =>
      expect(toast.success).toHaveBeenCalledWith('Bed marked clear — starting the next queued job')
    );
    expect(await screen.findByRole('button', { name: 'Bed marked clear for Core One' })).toBeDisabled();
  });

  it('shows the server error when the confirmation is rejected', async () => {
    api.markPrinterBedClear.mockRejectedValue(
      new Error('Printer Core One must be online with fresh telemetry reporting Complete to mark the bed clear.')
    );
    renderButton();

    await userEvent.click(await screen.findByRole('button', { name: 'Mark bed clear for Core One' }));
    const confirmButton = screen.getByRole('button', { name: 'Mark bed clear' });
    await userEvent.click(confirmButton);

    await waitFor(() =>
      expect(toast.error).toHaveBeenCalledWith(
        'Printer Core One must be online with fresh telemetry reporting Complete to mark the bed clear.'
      )
    );
  });

  it('is disabled while a valid confirmation already exists', async () => {
    api.getPrinterBedClear.mockResolvedValue({ ...unconfirmed, confirmed: true });
    renderButton();
    expect(await screen.findByRole('button', { name: 'Bed marked clear for Core One' })).toBeDisabled();
  });

  it.each([
    ['settles from the delayed read', false],
    ['offers Check again when the read also stalls', true],
  ])('checks a first unconfirmed mark without repeating it: %s', async (_label, readStalls) => {
    renderButton();
    fireEvent.click(await screen.findByRole('button', { name: 'Mark bed clear for Core One' }));
    vi.useFakeTimers();
    try {
      api.markPrinterBedClear.mockReturnValueOnce(new Promise<never>(() => {}));
      let resolveRead: (value: typeof unconfirmed) => void = () => {};
      api.getPrinterBedClear.mockReturnValueOnce(new Promise(resolve => { resolveRead = resolve; }));
      fireEvent.click(screen.getByRole('button', { name: 'Mark bed clear' }));

      await act(() => vi.advanceTimersByTimeAsync(10_000));
      const banner = screen.getByRole('region', { name: 'Bed clear check' });
      const toolbar = screen.getByRole('toolbar', { name: 'Printer actions' });
      expect(within(banner).getByRole('status')).toHaveTextContent('Checking Core One…');
      expect(within(toolbar).queryByRole('status')).toBeNull();
      // The icon stays put but can't start a second confirmation while the check runs.
      expect(within(toolbar).getByRole('button', { name: 'Mark bed clear for Core One' })).toBeDisabled();
      expect(banner).toContainElement(document.activeElement as HTMLElement);

      if (readStalls) {
        await act(() => vi.advanceTimersByTimeAsync(10_000));
        expect(within(banner).getByRole('alert')).toHaveTextContent('Can’t confirm Core One.');
        const checkAgain = within(banner).getByRole('button', { name: 'Check again for Core One' });
        expect(within(toolbar).queryByRole('button', { name: 'Check again for Core One' })).toBeNull();
        api.getPrinterBedClear.mockResolvedValueOnce({ ...unconfirmed, confirmed: true });
        await act(async () => fireEvent.click(checkAgain));
      } else {
        await act(async () => resolveRead({ ...unconfirmed, confirmed: true }));
      }

      expect(screen.getByRole('button', { name: 'Bed marked clear for Core One' })).toBeDisabled();
      expect(screen.queryByRole('region', { name: 'Bed clear check' })).toBeNull();
      await act(async () => {});
      expect(document.activeElement).toBe(screen.getByRole('group', { name: 'Bed clear for Core One' }));
      expect(api.markPrinterBedClear).toHaveBeenCalledTimes(1);
      expect(toast.success).not.toHaveBeenCalled();
      expect(toast.error).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it('keeps one mark and a disabled icon when the printer drops out mid-check', async () => {
    const { rerender } = renderButton();
    fireEvent.click(await screen.findByRole('button', { name: 'Mark bed clear for Core One' }));
    vi.useFakeTimers();
    try {
      api.markPrinterBedClear.mockReturnValueOnce(new Promise<never>(() => {}));
      api.getPrinterBedClear.mockReturnValue(new Promise<never>(() => {}));
      fireEvent.click(screen.getByRole('button', { name: 'Mark bed clear' }));
      await act(() => vi.advanceTimersByTimeAsync(1_000));
      // Before any check exists, the in-flight mark already disables the icon.
      expect(banner()).toBeNull();
      expect(screen.getByRole('button', { name: 'Mark bed clear for Core One', hidden: true })).toBeDisabled();

      await act(() => vi.advanceTimersByTimeAsync(9_000));
      expect(within(banner()!).getByRole('status')).toHaveTextContent('Checking Core One…');

      rerender({ isOnline: false });
      expect(banner()).toBeNull();
      expect(within(toolbar()).queryByRole('button')).toBeNull();

      rerender({ isOnline: true });
      await act(async () => {});
      expect(within(toolbar()).getByRole('button', { name: 'Mark bed clear for Core One' })).toBeDisabled();
      expect(within(banner()!).getByRole('status')).toHaveTextContent('Checking Core One…');
      // Focus left with the card's controls, so the returning banner recovers it.
      expect(banner()).toContainElement(document.activeElement as HTMLElement);
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(api.markPrinterBedClear).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it.each([
    ['after the check failed', true],
    ['while its read is still pending', false],
  ])('retires a check that a later read confirms %s, so a new completion can be marked', async (_label, failFirst) => {
    const { client } = renderButton();
    fireEvent.click(await screen.findByRole('button', { name: 'Mark bed clear for Core One' }));
    vi.useFakeTimers();
    try {
      api.markPrinterBedClear.mockReturnValueOnce(new Promise<never>(() => {}));
      api.getPrinterBedClear.mockReturnValueOnce(new Promise<never>(() => {}));
      fireEvent.click(screen.getByRole('button', { name: 'Mark bed clear' }));
      await act(() => vi.advanceTimersByTimeAsync(failFirst ? 20_000 : 10_000));
      expect(within(banner()!).getByRole(failFirst ? 'alert' : 'status')).toBeInTheDocument();

      const read = async (confirmed: boolean) => {
        api.getPrinterBedClear.mockResolvedValueOnce({ ...unconfirmed, confirmed });
        await act(async () => {
          void client.refetchQueries();
          await vi.advanceTimersByTimeAsync(100);
        });
      };
      await read(true);
      expect(banner()).toBeNull();
      expect(within(toolbar()).getByRole('button', { name: 'Bed marked clear for Core One' })).toBeDisabled();

      // A new print used the confirmation and completed again before the check's own read
      // gave up; that late read can't revive the check.
      await read(false);
      await act(() => vi.advanceTimersByTimeAsync(10_000));
      expect(banner()).toBeNull();
      expect(within(toolbar()).getByRole('button', { name: 'Mark bed clear for Core One' })).toBeEnabled();
      expect(api.markPrinterBedClear).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it.each([
    ['answers', true],
    ['gives up', false],
  ])('keeps a newer check authoritative when a settled check\'s read %s late', async (_label, answers) => {
    const { client } = renderButton();
    fireEvent.click(await screen.findByRole('button', { name: 'Mark bed clear for Core One' }));
    vi.useFakeTimers();
    try {
      const read = async (confirmed: boolean) => {
        api.getPrinterBedClear.mockResolvedValueOnce({ ...unconfirmed, confirmed });
        await act(async () => {
          void client.refetchQueries();
          await vi.advanceTimersByTimeAsync(100);
        });
      };
      api.markPrinterBedClear.mockReturnValueOnce(new Promise<never>(() => {}));
      let answerFirstRead: (value: typeof unconfirmed) => void = () => {};
      api.getPrinterBedClear.mockReturnValueOnce(new Promise(resolve => { answerFirstRead = resolve; }));
      fireEvent.click(screen.getByRole('button', { name: 'Mark bed clear' }));
      await act(() => vi.advanceTimersByTimeAsync(10_000));
      await read(true);
      await read(false);

      // A second mark fails without an answer, so its check starts while the first read is still out.
      api.markPrinterBedClear.mockRejectedValueOnce(Object.assign(new Error('Network Error'), { isAxiosError: true }));
      api.getPrinterBedClear.mockReturnValueOnce(new Promise<never>(() => {}));
      fireEvent.click(within(toolbar()).getByRole('button', { name: 'Mark bed clear for Core One' }));
      fireEvent.click(screen.getByRole('button', { name: 'Mark bed clear' }));
      await act(() => vi.advanceTimersByTimeAsync(100));
      expect(within(banner()!).getByRole('status')).toHaveTextContent('Checking Core One…');

      await act(async () => {
        if (answers) answerFirstRead({ ...unconfirmed });
        await vi.advanceTimersByTimeAsync(answers ? 100 : 9_750);
      });
      expect(within(banner()!).getByRole('status')).toHaveTextContent('Checking Core One…');
      expect(within(toolbar()).getByRole('button', { name: 'Mark bed clear for Core One' })).toBeDisabled();
      expect(api.markPrinterBedClear).toHaveBeenCalledTimes(2);
    } finally {
      vi.useRealTimers();
    }
  });
});
