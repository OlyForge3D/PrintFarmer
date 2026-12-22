import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { PrusaConnectLocalServersPage } from '@/features/prusa-connect-local/pages/PrusaConnectLocalServersPage';
import type { PrusaConnectLocalDevice, PrusaConnectLocalServer } from '@/types/api';

const api = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn(), put: vi.fn() }));
const toast = vi.hoisted(() => ({ success: vi.fn(), warning: vi.fn(), error: vi.fn() }));

vi.mock('@/services/api', () => ({ apiClient: api }));
vi.mock('sonner', () => ({ toast }));

const BASE = '/prusa-connect-local/servers';

function server(overrides: Partial<PrusaConnectLocalServer>): PrusaConnectLocalServer {
  return {
    id: 'north',
    name: 'North lab',
    baseUrl: 'https://north-lab.example.invalid',
    hasApiKey: true,
    isEnabled: true,
    autoEnrollEnabled: true,
    createdAtUtc: '2026-12-01T10:00:00Z',
    updatedAtUtc: '2026-12-01T10:00:00Z',
    lastSyncAttemptAtUtc: '2026-12-19T16:42:00Z',
    lastSyncSucceededAtUtc: '2026-12-19T16:42:00Z',
    lastSyncError: null,
    lastSyncStatus: 'Succeeded',
    deviceCount: 5,
    enrolledCount: 1,
    attentionCount: 2,
    missingCount: 1,
    ...overrides,
  };
}

function device(overrides: Partial<PrusaConnectLocalDevice>): PrusaConnectLocalDevice {
  return {
    id: 'row',
    deviceId: 'device',
    name: 'Bench',
    model: 'MK4S',
    serial: 'DEMO-1',
    firmware: '6.2.0',
    connected: true,
    presentOnServer: true,
    firstSeenAtUtc: '2026-12-19T16:00:00Z',
    lastSeenAtUtc: '2026-12-19T16:42:00Z',
    state: 'Enrolled',
    stateDetail: null,
    printerId: null,
    conflictPrinterId: null,
    listedByLastSync: true,
    printerName: null,
    conflictPrinterName: null,
    conflictServerName: null,
    canUndoResolution: false,
    ...overrides,
  };
}

// The API lists servers by name.
const servers = [
  server({}),
  server({ id: 'overflow', name: 'Overflow lab', baseUrl: 'https://overflow.example.invalid', isEnabled: false }),
];

const devices = [
  device({ id: 'b1', name: 'Bench 01', printerId: 'p1', printerName: 'Bench 01' }),
  device({ id: 'b3', name: 'Bench 03', state: 'AlreadyEnrolledElsewhere', conflictPrinterId: 'p3', conflictPrinterName: 'Overflow 03', conflictServerName: 'Overflow lab' }),
  device({ id: 'b4', name: 'Bench 04', state: 'IdentityUnverified', conflictPrinterId: 'p4', conflictPrinterName: 'Retired 04', stateDetail: 'The serial number of printer "Retired 04" could not be read.' }),
  device({ id: 'b5', name: 'Bench 05', presentOnServer: false, printerId: 'p5', printerName: 'Bench 05' }),
  device({ id: 'b6', name: 'Bench 06', state: 'EnrollmentFailed', stateDetail: 'Creating the printer failed.' }),
  device({ id: 'b7', name: 'Bench 07', state: 'MigrationCandidate', conflictPrinterId: 'p7', conflictPrinterName: 'Link 07' }),
  device({ id: 'b8', name: 'Bench 08', presentOnServer: false, state: 'IdentityUnverified', conflictPrinterId: 'p8', conflictPrinterName: 'Retired 08' }),
];

function renderPage() {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter>
        <PrusaConnectLocalServersPage />
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('PrusaConnectLocalServersPage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    api.get.mockImplementation(async (url: string) => {
      if (url === BASE) return { data: servers };
      if (url === `${BASE}/north/devices`) return { data: devices };
      if (url === `${BASE}/overflow/devices`) return { data: [] };
      throw new Error(`unexpected GET ${url}`);
    });
  });

  it('selects the first server by name and labels device states as approved', async () => {
    renderPage();

    const serverRows = within(await screen.findByRole('table', { name: 'Servers' })).getAllByRole('row');
    expect(serverRows[1]).toHaveTextContent('North lab');
    expect(within(serverRows[1]).getByRole('button', { name: 'Show devices for North lab' })).toHaveAttribute('aria-pressed', 'true');

    const deviceTable = await screen.findByRole('table', { name: 'Devices from North lab' });
    const row = (name: string) => within(deviceTable).getAllByRole('row').find((r) => r.querySelector('td')?.textContent === name)!;
    expect(row('Bench 01')).toHaveTextContent('Added');
    expect(within(row('Bench 01')).getByRole('link', { name: /Bench 01/ })).toHaveAttribute('href', '/printers/p1');
    expect(row('Bench 03')).toHaveTextContent('Added via another PCL server');
    expect(row('Bench 03')).toHaveTextContent('Overflow lab');
    expect(within(row('Bench 03')).getByRole('link', { name: /Overflow 03/ })).toHaveAttribute('href', '/printers/p3');
    expect(within(row('Bench 03')).getByText(/Duplicate of/)).toHaveTextContent('Duplicate of Overflow 03');
    expect(row('Bench 04')).toHaveTextContent('Identity unverified');
    expect(within(row('Bench 04')).getByText(/Blocked by/)).toHaveTextContent('Blocked by Retired 04');
    expect(within(row('Bench 04')).getByRole('link', { name: /Retired 04/ })).toHaveAttribute('href', '/printers/p4');
    expect(within(row('Bench 07')).getByText(/Managed by/)).toHaveTextContent(/^Managed by Link 07\W*\(PrusaLink\)$/);
    expect(within(row('Bench 08')).queryByRole('link')).not.toBeInTheDocument();
    expect(row('Bench 08')).not.toHaveTextContent('Blocked by');
    expect(within(row('Bench 01')).queryByText(/Blocked by|Managed by|Duplicate of/)).not.toBeInTheDocument();
    expect(row('Bench 05')).toHaveTextContent('Missing');
    expect(row('Bench 05')).not.toHaveTextContent('Added');
    expect(row('Bench 06')).toHaveTextContent('Add failed');
    expect(within(row('Bench 01')).queryByRole('button', { name: /Retry/ })).not.toBeInTheDocument();
    expect(screen.getByText('Newly added printers start with auto-dispatch off.')).toBeInTheDocument();
  });

  it('offers Edit and Sync on every server row without a visible Selected label', async () => {
    const user = userEvent.setup();
    renderPage();

    const serverTable = await screen.findByRole('table', { name: 'Servers' });
    await screen.findByRole('table', { name: 'Devices from North lab' });
    const [, northRow, overflowRow] = within(serverTable).getAllByRole('row');
    for (const [row, name] of [[northRow, 'North lab'], [overflowRow, 'Overflow lab']] as const) {
      expect(within(row).getByRole('button', { name: `Edit ${name}` })).toHaveAttribute('title', `Edit ${name}`);
      expect(within(row).getByRole('button', { name: `Sync ${name}` })).toHaveAttribute('title', `Sync ${name}`);
    }
    expect(screen.queryByText('Selected')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Edit server' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Sync now' })).not.toBeInTheDocument();

    await user.click(within(overflowRow).getByRole('button', { name: 'Edit Overflow lab' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByLabelText(/Name/)).toHaveValue('Overflow lab');
    expect(screen.getByRole('button', { name: 'Show devices for North lab', hidden: true })).toHaveAttribute('aria-pressed', 'true');
  });

  /** Each sync request stays pending until the test settles it. */
  function holdSyncs() {
    const pending = new Map<string, { resolve: (value: unknown) => void; reject: (reason: unknown) => void }>();
    api.post.mockImplementation((url: string) => new Promise((resolve, reject) => {
      pending.set(url.split('/').at(-2)!, { resolve, reject });
    }));
    return pending;
  }

  const syncResult = (serverId: string) => ({ data: { serverId, succeeded: true, error: null, devicesSeen: 0, enrolled: 0, adopted: 0, conflicts: 0 } });

  it('tracks concurrent syncs per server, keeping each row busy until its own sync settles', async () => {
    const pending = holdSyncs();
    const user = userEvent.setup();
    renderPage();

    const serverTable = await screen.findByRole('table', { name: 'Servers' });
    await user.click(within(serverTable).getByRole('button', { name: 'Sync Overflow lab' }));
    await user.click(within(serverTable).getByRole('button', { name: 'Sync North lab' }));

    const overflowBusy = within(serverTable).getByRole('button', { name: 'Syncing Overflow lab' });
    expect(overflowBusy).toHaveAttribute('aria-disabled', 'true');
    expect(overflowBusy).toHaveAttribute('aria-busy', 'true');
    const northBusy = within(serverTable).getByRole('button', { name: 'Syncing North lab' });
    expect(northBusy).toHaveAttribute('aria-busy', 'true');
    // The busy button stays focusable, so keyboard focus is not lost.
    expect(northBusy).toHaveFocus();

    await user.click(overflowBusy);
    expect(api.post.mock.calls.map(([url]) => url)).toEqual([`${BASE}/overflow/sync`, `${BASE}/north/sync`]);

    await act(async () => pending.get('north')!.resolve(syncResult('north')));
    expect(await within(serverTable).findByRole('button', { name: 'Sync North lab' })).not.toHaveAttribute('aria-disabled');
    expect(within(serverTable).getByRole('button', { name: 'Syncing Overflow lab' })).toHaveAttribute('aria-busy', 'true');

    await act(async () => pending.get('overflow')!.resolve(syncResult('overflow')));
    expect(await within(serverTable).findByRole('button', { name: 'Sync Overflow lab' })).not.toHaveAttribute('aria-busy');
    expect(toast.success).toHaveBeenCalledWith('Synced Overflow lab: 0 devices, 0 added.');
  });

  it('re-enables a row whose sync request fails', async () => {
    const pending = holdSyncs();
    const user = userEvent.setup();
    renderPage();

    const serverTable = await screen.findByRole('table', { name: 'Servers' });
    await user.click(within(serverTable).getByRole('button', { name: 'Sync Overflow lab' }));
    await act(async () => pending.get('overflow')!.reject(new Error('Network down')));

    const sync = await within(serverTable).findByRole('button', { name: 'Sync Overflow lab' });
    expect(sync).not.toHaveAttribute('aria-disabled');
    expect(sync).not.toHaveAttribute('aria-busy');
    expect(toast.error).toHaveBeenCalledWith('Failed to sync Overflow lab: Network down');
  });

  it('shows the edit dialog as syncing only for its own server', async () => {
    holdSyncs();
    const user = userEvent.setup();
    renderPage();

    const serverTable = await screen.findByRole('table', { name: 'Servers' });
    await user.click(within(serverTable).getByRole('button', { name: 'Sync North lab' }));

    await user.click(within(serverTable).getByRole('button', { name: 'Edit Overflow lab' }));
    let dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('button', { name: 'Sync now' })).toBeEnabled();
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

    await user.click(within(serverTable).getByRole('button', { name: 'Edit North lab' }));
    dialog = await screen.findByRole('dialog');
    expect(within(dialog).queryByRole('button', { name: 'Sync now' })).not.toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: 'Please wait…' })).toBeDisabled();
  });

  it('retries a failed device through the ledger retry endpoint', async () => {
    api.post.mockResolvedValue({ data: devices[3] });
    renderPage();

    await userEvent.click(await screen.findByRole('button', { name: 'Retry Bench 06 on the next sync' }));

    await waitFor(() => expect(api.post).toHaveBeenCalledWith(`${BASE}/north/devices/b6/retry`));
  });

  it('tests an edited server with its stored key and keeps the key when saving blank', async () => {
    api.post.mockResolvedValue({ data: { succeeded: true, error: null, devicesFound: 5 } });
    api.put.mockResolvedValue({ data: servers[0] });
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Edit North lab' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByLabelText('API key')).toHaveValue('');
    await user.click(within(dialog).getByRole('button', { name: 'Test connection' }));

    expect(api.post).toHaveBeenCalledWith(`${BASE}/test-connection`, {
      serverId: 'north',
      baseUrl: 'https://north-lab.example.invalid',
      apiKey: undefined,
    });
    expect(await within(dialog).findByText('Connected. 5 devices found.')).toBeInTheDocument();

    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.put).toHaveBeenCalledWith(`${BASE}/north`, {
      name: 'North lab',
      baseUrl: 'https://north-lab.example.invalid',
      apiKey: undefined,
      isEnabled: true,
      autoEnrollEnabled: true,
    }));
  });

  it('adds a server with auto-add off by default', async () => {
    api.post.mockResolvedValue({ data: server({ id: 'new', name: 'South lab' }) });
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Add server' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('checkbox', { name: 'Enabled' })).toBeChecked();
    expect(within(dialog).getByRole('checkbox', { name: 'Auto-add' })).not.toBeChecked();
    await user.type(within(dialog).getByLabelText(/Name/), 'South lab');
    await user.type(within(dialog).getByLabelText(/URL/), 'https://south.example.invalid');
    await user.type(within(dialog).getByLabelText('API key'), 'secret');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(api.post).toHaveBeenCalledWith(BASE, {
      name: 'South lab',
      baseUrl: 'https://south.example.invalid',
      apiKey: 'secret',
      isEnabled: true,
      autoEnrollEnabled: false,
    }));
  });

  it('keeps the selected server when the table is re-sorted', async () => {
    const user = userEvent.setup();
    renderPage();

    const serverTable = await screen.findByRole('table', { name: 'Servers' });
    await screen.findByRole('table', { name: 'Devices from North lab' });
    await user.click(within(within(serverTable).getByRole('columnheader', { name: /Name/ })).getByRole('button'));

    const rows = within(serverTable).getAllByRole('row');
    expect(rows[1]).toHaveTextContent('Overflow lab');
    expect(screen.getByRole('button', { name: 'Show devices for North lab' })).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByRole('table', { name: 'Devices from North lab' })).toBeInTheDocument();
  });

  it('refetches the device ledger after saving a server', async () => {
    api.put.mockResolvedValue({ data: server({ name: 'North lab renamed' }) });
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Edit North lab' }));
    const dialog = await screen.findByRole('dialog');
    const deviceFetches = () => api.get.mock.calls.filter(([url]) => url === `${BASE}/north/devices`).length;
    const before = deviceFetches();
    await user.clear(within(dialog).getByLabelText(/Name/));
    await user.type(within(dialog).getByLabelText(/Name/), 'North lab renamed');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(deviceFetches()).toBeGreaterThan(before));
  });

  it('requires a new API key before saving a different URL', async () => {
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Edit North lab' }));
    const dialog = await screen.findByRole('dialog');
    const url = within(dialog).getByLabelText(/URL/);
    await user.clear(url);
    await user.type(url, 'https://elsewhere.example.invalid');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));

    expect(await within(dialog).findByText('Enter the API key to use a different URL.')).toBeInTheDocument();
    expect(within(dialog).getByLabelText('API key')).toHaveAttribute('aria-invalid', 'true');
    expect(within(dialog).getByLabelText('API key')).toHaveFocus();
    expect(api.put).not.toHaveBeenCalled();
  });

  it.each([
    'https://NORTH-LAB.example.invalid',
    'https://north-lab.example.invalid/',
    'https://north-lab.example.invalid:443',
  ])('keeps the stored key when the URL is only rewritten as %s', async (equivalentUrl) => {
    api.put.mockResolvedValue({ data: servers[0] });
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Edit North lab' }));
    const dialog = await screen.findByRole('dialog');
    const url = within(dialog).getByLabelText(/URL/);
    await user.clear(url);
    await user.type(url, equivalentUrl);
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(api.put).toHaveBeenCalledWith(`${BASE}/north`, expect.objectContaining({ baseUrl: equivalentUrl, apiKey: undefined })));
    expect(within(dialog).queryByText('Enter the API key to use a different URL.')).not.toBeInTheDocument();
  });

  it('discards a connection test result once the URL changes', async () => {
    let resolveTest!: (value: unknown) => void;
    api.post.mockReturnValue(new Promise((resolve) => { resolveTest = resolve; }));
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Edit North lab' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: 'Test connection' }));
    await user.type(within(dialog).getByLabelText(/URL/), '/other');
    await act(async () => {
      resolveTest({ data: { succeeded: true, error: null, devicesFound: 5 } });
    });

    expect(api.post).toHaveBeenCalledTimes(1);
    expect(within(dialog).queryByText(/Connected\./)).not.toBeInTheDocument();
  });

  it('reports a failed sync without claiming success', async () => {
    api.post.mockResolvedValue({ data: { serverId: 'north', succeeded: false, error: 'Authentication failed. Check the API key.', devicesSeen: 0, enrolled: 0, adopted: 0, conflicts: 0 } });
    renderPage();

    await userEvent.click(await screen.findByRole('button', { name: 'Sync North lab' }));

    await waitFor(() => expect(toast.error).toHaveBeenCalledWith('Failed to sync North lab: Authentication failed. Check the API key.'));
    expect(api.post).toHaveBeenCalledWith(`${BASE}/north/sync`);
    expect(toast.success).not.toHaveBeenCalled();
  });

  it('resolves a device by switching a same-model printer after confirmation', async () => {
    const candidates = [
      { printerId: 'p4', name: 'Link 04', backend: 'PrusaLink', modelName: 'Prusa MK4S', modelKnown: true, isEnabled: true, host: '192.0.2.36', unavailableReason: null },
      { printerId: 'p9', name: 'Busy 09', backend: 'PrusaLink', modelName: 'Prusa MK4S', modelKnown: true, isEnabled: true, host: '192.0.2.37', unavailableReason: 'It has an active or assigned print job.' },
    ];
    const baseGet = api.get.getMockImplementation()!;
    api.get.mockImplementation(async (url: string) =>
      url === `${BASE}/north/devices/b4/resolution-candidates` ? { data: candidates } : baseGet(url));
    api.post.mockResolvedValue({ data: devices[1] });
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Resolve Bench 04' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('radio', { name: /Busy 09/ })).toBeDisabled();
    expect(within(dialog).getByRole('button', { name: 'Continue' })).toBeDisabled();
    await user.click(within(dialog).getByRole('radio', { name: /Link 04/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Continue' }));

    const confirm = await screen.findByRole('dialog', { name: 'Switch Link 04 to Prusa Connect Local?' });
    expect(api.post).not.toHaveBeenCalled();
    await user.click(within(confirm).getByRole('button', { name: 'Switch printer' }));

    await waitFor(() => expect(api.post).toHaveBeenCalledWith(`${BASE}/north/devices/b4/resolve`, { printerId: 'p4' }));
  });

  it('moves focus into the confirmation so a second Enter cannot commit, and Back returns to the choice', async () => {
    const candidates = [
      { printerId: 'p4', name: 'Link 04', backend: 'PrusaLink', modelName: 'Prusa MK4S', modelKnown: true, isEnabled: true, host: '192.0.2.36', unavailableReason: null },
      { printerId: 'p9', name: 'Busy 09', backend: 'PrusaLink', modelName: 'Prusa MK4S', modelKnown: true, isEnabled: true, host: '192.0.2.37', unavailableReason: 'It has an active or assigned print job.' },
    ];
    const baseGet = api.get.getMockImplementation()!;
    api.get.mockImplementation(async (url: string) =>
      url === `${BASE}/north/devices/b4/resolution-candidates` ? { data: candidates } : baseGet(url));
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Resolve Bench 04' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('radiogroup')).toHaveAccessibleDescription(/Busy 09: It has an active or assigned print job\./);
    await user.click(within(dialog).getByRole('radio', { name: /Link 04/ }));
    within(dialog).getByRole('button', { name: 'Continue' }).focus();
    await user.keyboard('{Enter}');

    await screen.findByRole('dialog', { name: 'Switch Link 04 to Prusa Connect Local?' });
    await waitFor(() => expect(document.activeElement).toHaveTextContent(/keeps its history/));
    expect(document.activeElement).toHaveRole('group');
    expect(document.activeElement).toHaveAccessibleName('Switch Link 04 to Prusa Connect Local?');
    expect(document.activeElement).toHaveAccessibleDescription(/keeps its history, stats and settings/);
    await user.keyboard('{Enter}');
    expect(api.post).not.toHaveBeenCalled();

    await user.click(screen.getByRole('button', { name: 'Back' }));
    await waitFor(() => expect(screen.getByRole('radio', { name: /Link 04/ })).toHaveFocus());
  });

  it('does not offer adding an exact match as a new printer', async () => {
    const baseGet = api.get.getMockImplementation()!;
    api.get.mockImplementation(async (url: string) =>
      url === `${BASE}/north/devices/b7/resolution-candidates` ? { data: [] } : baseGet(url));
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Resolve Bench 07' }));
    const dialog = await screen.findByRole('dialog', { name: 'Resolve Bench 07' });
    await waitFor(() => expect(within(dialog).queryByRole('status')).not.toBeInTheDocument());
    expect(within(dialog).queryByRole('radio', { name: /add as a new printer/ })).not.toBeInTheDocument();
  });

  it('describes moving a Prusa Connect Local printer to this server', async () => {
    const candidates = [
      { printerId: 'p5', name: 'Remote 05', backend: 'PrusaConnectLocal', modelName: 'Prusa MK4S', modelKnown: true, isEnabled: true, host: null, unavailableReason: null },
    ];
    const baseGet = api.get.getMockImplementation()!;
    api.get.mockImplementation(async (url: string) =>
      url === `${BASE}/north/devices/b4/resolution-candidates` ? { data: candidates } : baseGet(url));
    api.post.mockResolvedValue({ data: devices[1] });
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Resolve Bench 04' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('radio', { name: /Remote 05/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Continue' }));
    const confirm = await screen.findByRole('dialog', { name: 'Move Remote 05 to North lab?' });
    expect(within(confirm).queryByRole('button', { name: 'Switch printer' })).not.toBeInTheDocument();
    await user.click(within(confirm).getByRole('button', { name: 'Move printer' }));

    await waitFor(() => expect(toast.success).toHaveBeenCalledWith('Remote 05 now connects through North lab.'));
  });

  it('keeps the dialog open and shows a refusal from the server', async () => {
    const baseGet = api.get.getMockImplementation()!;
    api.get.mockImplementation(async (url: string) =>
      url === `${BASE}/north/devices/b4/resolution-candidates` ? { data: [] } : baseGet(url));
    api.post.mockRejectedValue({ isAxiosError: true, response: { status: 409, data: { error: 'Creating the printer failed. Try again.' } } });
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Resolve Bench 04' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('radio', { name: /add as a new printer/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Continue' }));
    const confirm = await screen.findByRole('dialog', { name: 'Add Bench 04 as a new printer?' });
    await user.click(within(confirm).getByRole('button', { name: 'Add printer' }));

    await waitFor(() => expect(api.post).toHaveBeenCalledWith(`${BASE}/north/devices/b4/resolve`, { addAsNew: true }));
    expect(await within(confirm).findByRole('alert')).toBeInTheDocument();
    expect(toast.success).not.toHaveBeenCalled();
  });

  it('returns to the choice without add-as-new when the added printer could not be linked', async () => {
    const baseGet = api.get.getMockImplementation()!;
    api.get.mockImplementation(async (url: string) =>
      url === `${BASE}/north/devices/b4/resolution-candidates` ? { data: [] } : baseGet(url));
    const refusal = '"Bench 04" was added but could not be linked to this device. Resolve the device to "Bench 04" instead of adding it again.';
    // apiClient rejects with the interceptor's ApiError shape.
    api.post.mockRejectedValue({ message: refusal, statusCode: 409, data: { error: refusal, code: 'addedButUnlinked' } });
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Resolve Bench 04' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('radio', { name: /add as a new printer/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Continue' }));
    const confirm = await screen.findByRole('dialog', { name: 'Add Bench 04 as a new printer?' });
    await user.click(within(confirm).getByRole('button', { name: 'Add printer' }));

    const choice = await screen.findByRole('dialog', { name: 'Resolve Bench 04' });
    const alert = await within(choice).findByRole('alert');
    expect(alert).toHaveTextContent(refusal);
    await waitFor(() => expect(document.activeElement).toContainElement(alert));
    expect(within(choice).queryByRole('radio', { name: /add as a new printer/ })).not.toBeInTheDocument();
    expect(within(choice).getByRole('button', { name: 'Continue' })).toBeDisabled();
    expect(api.post).toHaveBeenCalledTimes(1);
  });

  it('switches a manually linked printer back after confirmation', async () => {
    const linked = device({ id: 'b2', name: 'Bench 02', printerId: 'p2', printerName: 'Link 02', canUndoResolution: true });
    api.get.mockImplementation(async (url: string) => {
      if (url === BASE) return { data: servers };
      if (url === `${BASE}/north/devices`) return { data: [linked] };
      throw new Error(`unexpected GET ${url}`);
    });
    api.post.mockResolvedValue({ data: linked });
    const user = userEvent.setup();
    renderPage();

    await user.click(await screen.findByRole('button', { name: 'Undo linking Bench 02' }));
    const confirm = await screen.findByRole('dialog', { name: 'Switch Link 02 back?' });
    await user.click(within(confirm).getByRole('button', { name: 'Switch back' }));

    await waitFor(() => expect(api.post).toHaveBeenCalledWith(`${BASE}/north/devices/b2/undo-resolve`));
    expect(screen.queryByRole('button', { name: /Resolve/ })).not.toBeInTheDocument();
  });

  it('reports a partial sync only through the persistent Warning cell, without a toast', async () => {
    let synced = false;
    api.get.mockImplementation(async (url: string) => {
      if (url === BASE) {
        return { data: [synced ? server({ lastSyncStatus: 'Warning', lastSyncError: 'Listed 3 of 5 devices.' }) : server({})] };
      }
      if (url === `${BASE}/north/devices`) return { data: devices };
      throw new Error(`unexpected GET ${url}`);
    });
    api.post.mockImplementation(async () => {
      synced = true;
      return { data: { serverId: 'north', succeeded: true, error: 'Listed 3 of 5 devices.', devicesSeen: 3, enrolled: 0, adopted: 0, conflicts: 0 } };
    });
    renderPage();

    await userEvent.click(await screen.findByRole('button', { name: 'Sync North lab' }));

    const serverRow = within(await screen.findByRole('table', { name: 'Servers' })).getAllByRole('row')[1];
    await waitFor(() => expect(serverRow).toHaveTextContent('Warning'));
    expect(within(serverRow).getByRole('button', { name: 'Sync warning: Listed 3 of 5 devices.' })).toBeInTheDocument();
    expect(toast.warning).not.toHaveBeenCalled();
    expect(toast.success).not.toHaveBeenCalled();
    expect(toast.error).not.toHaveBeenCalled();
  });

  it('shows a partial last sync as a warning and unlisted devices as connection unknown', async () => {
    const partial = server({ lastSyncStatus: 'Warning', lastSyncError: 'Listed 1 of 2 devices.' });
    api.get.mockImplementation(async (url: string) => {
      if (url === BASE) return { data: [partial] };
      if (url === `${BASE}/north/devices`) {
        return {
          data: [
            device({ id: 'b1', name: 'Bench 01' }),
            device({ id: 'b2', name: 'Bench 02', connected: true, listedByLastSync: false, lastSeenAtUtc: '2026-12-19T15:00:00Z' }),
          ],
        };
      }
      throw new Error(`unexpected GET ${url}`);
    });
    renderPage();

    const serverRow = within(await screen.findByRole('table', { name: 'Servers' })).getAllByRole('row')[1];
    expect(serverRow).toHaveTextContent('Warning');
    expect(serverRow).not.toHaveTextContent('Failed');
    expect(within(serverRow).getByRole('button', { name: 'Sync warning: Listed 1 of 2 devices.' })).toBeInTheDocument();

    const deviceTable = await screen.findByRole('table', { name: 'Devices from North lab' });
    const row = (name: string) => within(deviceTable).getAllByRole('row').find((r) => r.querySelector('td')?.textContent === name)!;
    const connectedCell = (name: string) => within(row(name)).getAllByRole('cell')[3];
    expect(connectedCell('Bench 01')).toHaveTextContent(/^Yes$/);
    expect(connectedCell('Bench 02')).toHaveTextContent('Unknown');
    expect(connectedCell('Bench 02')).not.toHaveTextContent('Yes');
    expect(within(connectedCell('Bench 02')).getByRole('button', { name: /^Connection unknown: Not listed by the last sync\. Last seen .+, connected\.$/ })).toBeInTheDocument();
  });

  it('keeps a failed sync after an earlier success as failed', async () => {
    api.get.mockImplementation(async (url: string) => {
      if (url === BASE) return { data: [server({ lastSyncStatus: 'Failed', lastSyncError: 'Server unreachable.', lastSyncSucceededAtUtc: '2026-12-18T10:00:00Z' })] };
      if (url === `${BASE}/north/devices`) return { data: [] };
      throw new Error(`unexpected GET ${url}`);
    });
    renderPage();

    const serverRow = within(await screen.findByRole('table', { name: 'Servers' })).getAllByRole('row')[1];
    expect(serverRow).toHaveTextContent('Failed');
    expect(within(serverRow).getByRole('button', { name: 'Sync failed: Server unreachable.' })).toBeInTheDocument();
  });
});
