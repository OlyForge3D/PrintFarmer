import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { toast } from 'sonner';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PrinterFileCatalogPage, PrinterFileScanStatus } from '@/types/api';
import { PrinterFileDiscoverySection } from '@/features/printers/components/PrinterFileDiscoverySection';

const finePointerMedia = window.matchMedia('(any-pointer: coarse)');
const NOW = new Date('2026-10-25T14:00:00Z').getTime();
const mocks = vi.hoisted(() => ({
  catalog: vi.fn(), refresh: vi.fn(), enabled: vi.fn(), hasPermission: vi.fn(),
}));
vi.mock('@/services/api', () => ({
  apiClient: {
    getPrinterFileCatalog: mocks.catalog,
    refreshPrinterFileIndex: mocks.refresh,
    setPrinterFileIndexEnabled: mocks.enabled,
  },
}));
vi.mock('@/features/auth/hooks/useAuth', () => ({
  useAuth: () => ({ hasPermission: mocks.hasPermission }),
}));
vi.mock('sonner', () => ({ toast: { success: vi.fn(), error: vi.fn() } }));

const completeScan: PrinterFileScanStatus = {
  printerId: 'printer-1', enabled: true, outcome: 'Complete', reasonCode: null,
  lastAttemptAtUtc: '2026-10-25T12:00:00Z', lastCompleteScanAtUtc: '2026-10-25T12:00:00Z',
  nextScanAtUtc: null, configurationGeneration: 1, isStale: false, isScanning: false,
};
function page(overrides: Partial<PrinterFileCatalogPage> = {}): PrinterFileCatalogPage {
  return {
    items: [], total: 0, page: 1, pageSize: 1,
    printers: [{ id: 'printer-1', name: 'Voron', canManage: true, canCopy: true, canDelete: false, supportsCopy: true }],
    scans: [completeScan],
    automaticDiscoveryEnabled: true,
    ...overrides,
  };
}

/** Rendered inside a form, as in the Edit printer modal, to prove nothing here submits it. */
function renderSection(showHints = true) {
  const onSubmit = vi.fn((event: SubmitEvent) => event.preventDefault());
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
  render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter>
        <form aria-label="Edit printer" onSubmit={(event) => onSubmit(event.nativeEvent as SubmitEvent)}>
          <PrinterFileDiscoverySection printerId="printer-1" showHints={showHints} />
        </form>
      </MemoryRouter>
    </QueryClientProvider>,
  );
  return { onSubmit, queryClient };
}

function scanStatus() {
  return screen.getByRole('status', { name: 'Printer file index status' });
}

describe('PrinterFileDiscoverySection', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    vi.spyOn(Date, 'now').mockReturnValue(NOW);
    vi.mocked(window.matchMedia).mockReturnValue(finePointerMedia);
    mocks.hasPermission.mockReturnValue(true);
    mocks.catalog.mockResolvedValue(page());
    mocks.refresh.mockResolvedValue(undefined);
    mocks.enabled.mockResolvedValue(undefined);
  });

  afterEach(() => {
    vi.restoreAllMocks();
    vi.useRealTimers();
  });

  it('reads this printer\'s status from a one-item catalog page and shows relative scan age with the exact timestamp', async () => {
    renderSection();
    expect(await screen.findByRole('heading', { name: 'Printer file index' })).toBeInTheDocument();
    await screen.findByRole('status', { name: 'Printer file index status' });
    expect(scanStatus()).toHaveTextContent(/^Complete · 2 hours ago$/);
    expect(mocks.catalog).toHaveBeenCalledWith({ printerId: 'printer-1', pageSize: 1 }, expect.any(AbortSignal));
    const completedAt = new Date('2026-10-25T12:00:00Z');
    const time = within(scanStatus()).getByText('2 hours ago');
    expect(time.tagName).toBe('TIME');
    expect(time).toHaveAttribute('dateTime', completedAt.toISOString());
    expect(within(scanStatus()).getByRole('button', { name: 'Last complete scan: 2 hours ago' })).toContainElement(time);
    expect(time).not.toHaveAttribute('title');
  });

  it.each([0, 1, 1234])('links the catalog total of %i files to this printer without counting the one-item page', async total => {
    mocks.catalog.mockResolvedValue(page({ total }));
    const { onSubmit } = renderSection();
    const link = await screen.findByRole('link', { name: `${total.toLocaleString()} ${total === 1 ? 'file' : 'files'}` });
    expect(link).toHaveAttribute('href', '/files?source=printers&printer=printer-1');
    await userEvent.setup().click(link);
    expect(onSubmit).not.toHaveBeenCalled();
    expect(mocks.refresh).not.toHaveBeenCalled();
    expect(mocks.enabled).not.toHaveBeenCalled();
  });

  it('hides the None sentinel and uses relative next-scan time only when no real reason exists', async () => {
    const nextScan = new Date('2026-10-25T14:25:00Z');
    mocks.catalog.mockResolvedValue(page({
      scans: [{ ...completeScan, reasonCode: 'None', nextScanAtUtc: nextScan.toISOString() }],
    }));
    renderSection();
    const nextTime = await screen.findByText('in 25 minutes');
    expect(screen.getByText('Next scan', { exact: true })).toHaveTextContent(/^Next scan in 25 minutes$/);
    expect(screen.getByRole('button', { name: 'Next scan: in 25 minutes' })).toContainElement(nextTime);
    expect(nextTime).toHaveAttribute('dateTime', nextScan.toISOString());
    expect(screen.queryByText(/^None$/)).not.toBeInTheDocument();
  });

  it.each([
    ['Last complete scan', '2 hours ago', '2026-10-25T12:00:00Z'],
    ['Next scan', 'in 25 minutes', '2026-10-25T14:25:00Z'],
  ])('reveals %s with keyboard focus and dismisses it without submitting or changing the printer', async (label, relativeTime, timestamp) => {
    mocks.catalog.mockResolvedValue(page({
      scans: [{ ...completeScan, nextScanAtUtc: '2026-10-25T14:25:00Z' }],
    }));
    const user = userEvent.setup();
    const { onSubmit } = renderSection();
    const trigger = await screen.findByRole('button', { name: `${label}: ${relativeTime}` });
    for (let tab = 0; tab < 5 && document.activeElement !== trigger; tab++) await user.tab();
    expect(trigger).toHaveFocus();
    const exactTime = `${label}: ${new Date(timestamp).toLocaleString()}`;
    expect(screen.getByRole('tooltip')).toHaveTextContent(exactTime);
    expect(trigger).toHaveAccessibleDescription(exactTime);
    await user.keyboard('{Enter} ');
    expect(onSubmit).not.toHaveBeenCalled();
    expect(mocks.refresh).not.toHaveBeenCalled();
    expect(mocks.enabled).not.toHaveBeenCalled();
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('tooltip')).not.toBeInTheDocument();
    expect(trigger).toHaveFocus();
  });

  it.each([null, 'not-a-date'])('omits unavailable scan timestamps rather than inventing an age (%s)', async timestamp => {
    mocks.catalog.mockResolvedValue(page({
      scans: [{ ...completeScan, outcome: 'NeverScanned', reasonCode: 'None',
        lastCompleteScanAtUtc: timestamp, nextScanAtUtc: timestamp }],
    }));
    renderSection();
    await screen.findByRole('status', { name: 'Printer file index status' });
    expect(scanStatus()).toHaveTextContent(/^Never scanned$/);
    expect(screen.queryByText(/^Next scan/)).not.toBeInTheDocument();
    expect(screen.queryByText(/^None$/)).not.toBeInTheDocument();
  });

  it('updates scan age while open even when the catalog data has not changed', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'] });
    const { queryClient } = renderSection();
    await act(async () => { await vi.advanceTimersByTimeAsync(1); });
    expect(scanStatus()).toHaveTextContent('2 hours ago');

    vi.mocked(Date.now).mockReturnValue(NOW + 60 * 60 * 1000);
    await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });
    expect(scanStatus()).toHaveTextContent('3 hours ago');
    expect(queryClient.getQueryData(['printer-file-catalog', 'discovery', 'printer-1'])).toEqual(page());
  });

  it.each([true, false])('keeps the refresh action available with showHints=%s', async showHints => {
    renderSection(showHints);
    expect(await screen.findByRole('button', { name: 'Force refresh' })).toBeEnabled();
    const hint = screen.getByText(/Changes apply immediately.*Global scan cadence/);
    if (showHints) expect(hint.closest('[role="tooltip"]')).toBeNull();
    else expect(hint.closest('[role="tooltip"]')).toHaveClass('hidden');
  });

  it('explains the immediate effect on demand in Expert without changing or submitting the form', async () => {
    const user = userEvent.setup();
    const { onSubmit } = renderSection(false);
    const help = await screen.findByRole('button', { name: 'About the printer file index' });
    const tooltip = screen.getByRole('tooltip');
    expect(tooltip).toHaveClass('hidden');
    expect(within(tooltip).getByText(/Indexes the files on this printer/)).toBeInTheDocument();
    expect(within(tooltip).getByText(/Changes apply immediately.*Global scan cadence/)).toBeInTheDocument();
    expect(help).toHaveAttribute('aria-expanded', 'false');

    await user.hover(help);
    expect(screen.getByRole('tooltip')).toHaveTextContent(/Copying to the local library is a separate action/);
    expect(screen.getByRole('tooltip')).toHaveTextContent(/Changes apply immediately and are not saved with this form/);
    expect(help).toHaveAttribute('aria-expanded', 'true');
    await user.unhover(help);
    expect(help).toHaveAttribute('aria-expanded', 'false');

    await user.tab();
    expect(help).toHaveFocus();
    expect(help).toHaveAccessibleDescription(expect.stringContaining('Changes apply immediately and are not saved with this form.'));
    expect(help).toHaveAttribute('aria-expanded', 'true');
    await user.keyboard('{Enter}');
    expect(onSubmit).not.toHaveBeenCalled();
    expect(mocks.enabled).not.toHaveBeenCalled();
    expect(mocks.refresh).not.toHaveBeenCalled();
    await user.keyboard('{Escape}');
    expect(help).toHaveAttribute('aria-expanded', 'false');
    await user.tab();
    expect(screen.getByRole('checkbox', { name: 'Auto-index' })).toHaveFocus();
  });

  it('keeps the paragraph and omits the info tooltip in Guided', async () => {
    renderSection(true);
    await screen.findByRole('checkbox', { name: 'Auto-index' });
    expect(screen.getByText(/Indexes the files on this printer/)).toBeVisible();
    expect(screen.getByText(/Changes apply immediately.*Global scan cadence/)).toBeVisible();
    expect(screen.queryByRole('button', { name: 'About the printer file index' })).not.toBeInTheDocument();
    expect(screen.queryByRole('tooltip', { hidden: true })).not.toBeInTheDocument();
  });

  it('applies the automatic-discovery toggle immediately without submitting the printer form', async () => {
    let complete!: () => void;
    mocks.enabled.mockReturnValue(new Promise<void>(resolve => { complete = resolve; }));
    const user = userEvent.setup();
    const { onSubmit } = renderSection();
    const toggle = await screen.findByRole('checkbox', { name: 'Auto-index' });
    expect(toggle).toBeChecked();
    await user.click(toggle);
    await waitFor(() => expect(mocks.enabled).toHaveBeenCalledWith('printer-1', false));
    expect(mocks.enabled).toHaveBeenCalledTimes(1);
    expect(mocks.refresh).not.toHaveBeenCalled();
    expect(onSubmit).not.toHaveBeenCalled();
    const refresh = screen.getByRole('button', { name: 'Force refresh' });
    expect(refresh).toHaveAttribute('aria-disabled', 'true');
    expect(refresh).toHaveAttribute('aria-busy', 'false');
    await act(async () => complete());
    // The catalog (and this status) is refreshed from the server after the change.
    await waitFor(() => expect(mocks.catalog).toHaveBeenCalledTimes(2));
  });

  it('keeps its icon-only button disabled through the scan and cache reload without submitting the form', async () => {
    let complete!: () => void;
    let reload!: (page: PrinterFileCatalogPage) => void;
    mocks.refresh.mockReturnValue(new Promise<void>(resolve => { complete = resolve; }));
    mocks.catalog.mockResolvedValueOnce(page())
      .mockImplementationOnce(() => new Promise<PrinterFileCatalogPage>(resolve => { reload = resolve; }));
    const user = userEvent.setup();
    const { onSubmit, queryClient } = renderSection();
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries');
    const refresh = await screen.findByRole('button', { name: 'Force refresh' });
    expect(refresh).toHaveAttribute('type', 'button');
    expect(refresh).toHaveAttribute('title', expect.stringMatching(/Requires an idle printer and a free I\/O slot/));
    expect(refresh.textContent).toBe('');
    await user.click(refresh);
    await waitFor(() => expect(mocks.refresh).toHaveBeenCalledWith('printer-1', true));
    expect(refresh).toHaveAttribute('aria-disabled', 'true');
    expect(refresh).toHaveAttribute('aria-busy', 'true');
    await user.click(refresh);
    await user.keyboard('{Enter} ');
    expect(mocks.refresh).toHaveBeenCalledTimes(1);
    expect(screen.getByRole('checkbox', { name: 'Auto-index' })).toBeDisabled();
    expect(toast.success).not.toHaveBeenCalled();
    expect(invalidate).not.toHaveBeenCalled();

    await act(async () => complete());
    await waitFor(() => expect(toast.success).toHaveBeenCalledWith('Force refresh completed. Previews reload on demand.'));
    await waitFor(() => expect(mocks.catalog).toHaveBeenCalledTimes(2));
    expect(refresh).toHaveAttribute('aria-disabled', 'true');
    expect(refresh).toHaveAttribute('aria-busy', 'true');
    await user.click(refresh);
    await user.keyboard('{Enter} ');
    expect(mocks.refresh).toHaveBeenCalledTimes(1);
    await act(async () => reload(page()));
    await waitFor(() => expect(invalidate).toHaveBeenCalledWith({ queryKey: ['printer-file-thumbnail'] }));
    expect(invalidate).toHaveBeenCalledWith({ queryKey: ['printer-file-catalog'] });
    expect(invalidate).toHaveBeenCalledWith({ queryKey: ['printer-file-preview'] });
    expect(mocks.refresh).toHaveBeenCalledTimes(1);
    expect(mocks.enabled).not.toHaveBeenCalled();
    expect(onSubmit).not.toHaveBeenCalled();
    await waitFor(() => expect(refresh).not.toHaveAttribute('aria-disabled', 'true'));
    expect(refresh).toHaveAttribute('aria-busy', 'false');
  });

  it('allows refresh during background I/O without mistaking the lease for a pending user request', async () => {
    let complete!: () => void;
    mocks.refresh.mockReturnValue(new Promise<void>(resolve => { complete = resolve; }));
    mocks.catalog.mockResolvedValue(page({ scans: [{ ...completeScan, isScanning: true }] }));
    const user = userEvent.setup();
    const { onSubmit } = renderSection();
    const refresh = await screen.findByRole('button', { name: 'Force refresh' });
    expect(scanStatus()).toHaveTextContent(/^Scanning \(file I\/O active\) · 2 hours ago$/);
    expect(refresh).not.toHaveAttribute('aria-disabled', 'true');
    expect(refresh).toHaveAttribute('aria-busy', 'false');
    await user.click(refresh);
    await waitFor(() => expect(mocks.refresh).toHaveBeenCalledExactlyOnceWith('printer-1', true));
    expect(refresh).toHaveAttribute('aria-disabled', 'true');
    expect(refresh).toHaveAttribute('aria-busy', 'true');
    await user.click(refresh);
    await user.keyboard('{Enter} ');
    expect(mocks.refresh).toHaveBeenCalledTimes(1);

    await act(async () => complete());
    await waitFor(() => expect(refresh).not.toHaveAttribute('aria-disabled', 'true'));
    expect(refresh).toHaveAttribute('aria-busy', 'false');
    expect(mocks.catalog).toHaveBeenCalledTimes(2);
    expect(scanStatus()).toHaveTextContent(/^Scanning \(file I\/O active\) · 2 hours ago$/);
    expect(toast.success).toHaveBeenCalledWith('Force refresh completed. Previews reload on demand.');
    expect(mocks.enabled).not.toHaveBeenCalled();
    expect(onSubmit).not.toHaveBeenCalled();
  });

  it('reports why a force refresh did not run instead of claiming success', async () => {
    const user = userEvent.setup();
    const { queryClient } = renderSection();
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries');
    mocks.refresh.mockRejectedValue({
      statusCode: 409,
      message: 'Request failed with status code 409',
      data: { code: 'waiting_for_confirmed_idle', reasonCode: 'waiting_for_confirmed_idle' },
    });
    await user.click(await screen.findByRole('button', { name: 'Force refresh' }));
    await waitFor(() => expect(toast.error).toHaveBeenCalledWith('Force refresh failed: waiting for confirmed idle'));
    expect(toast.success).not.toHaveBeenCalled();
    await waitFor(() => expect(invalidate).toHaveBeenCalledWith({ queryKey: ['printer-file-catalog'] }));
    expect(invalidate).not.toHaveBeenCalledWith({ queryKey: ['printer-file-preview'] });
  });

  it('defaults discovery on for a never-scanned printer and does not claim a completed scan', async () => {
    mocks.catalog.mockResolvedValue(page({ scans: [] }));
    renderSection();
    expect(await screen.findByRole('checkbox', { name: 'Auto-index' })).toBeChecked();
    expect(scanStatus()).toHaveTextContent(/^Never scanned$/);
    expect(within(scanStatus()).queryByText(/ago/)).not.toBeInTheDocument();
  });

  it('reports a disabled, stale, deferred printer honestly', async () => {
    mocks.catalog.mockResolvedValue(page({
      scans: [{ ...completeScan, enabled: false, outcome: 'Deferred', reasonCode: 'printer_busy', isStale: true,
        nextScanAtUtc: '2026-10-26T12:00:00Z' }],
      automaticDiscoveryEnabled: false,
    }));
    renderSection();
    expect(await screen.findByRole('checkbox', { name: 'Auto-index' })).not.toBeChecked();
    expect(scanStatus()).toHaveTextContent(/^Deferred · Stale · 2 hours ago$/);
    expect(screen.getByText('printer busy')).toBeVisible();
    expect(screen.queryByText(/^Next scan/)).not.toBeInTheDocument();
    expect(screen.getByText(/globally disabled/)).toBeInTheDocument();
  });

  it('shows status without controls when the server denies management of this printer', async () => {
    mocks.catalog.mockResolvedValue(page({ printers: [{ ...page().printers[0], canManage: false }] }));
    renderSection(false);
    expect(await screen.findByText(/do not have permission to change file discovery/)).toBeInTheDocument();
    expect(scanStatus()).toHaveTextContent(/^Complete · 2 hours ago$/);
    expect(screen.getByRole('link', { name: '0 files' })).toBeVisible();
    expect(screen.queryByRole('checkbox', { name: 'Auto-index' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Force refresh' })).not.toBeInTheDocument();
  });

  it('renders and fetches nothing without printer-file read permission', () => {
    mocks.hasPermission.mockReturnValue(false);
    renderSection();
    expect(screen.queryByRole('heading', { name: 'Printer file index' })).not.toBeInTheDocument();
    expect(mocks.hasPermission).toHaveBeenCalledWith('printer_files', 'read');
    expect(mocks.catalog).not.toHaveBeenCalled();
  });
});