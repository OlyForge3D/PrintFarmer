import { fireEvent, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, useLocation } from 'react-router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { CompactPrinterCard } from '@/features/printers/components/CompactPrinterCard';
import { areCompactPrinterCardPropsEqual, type CompactPrinterCardMemoProps } from '@/features/printers/utils/compactPrinterCardMemo';
import type { TagDto } from '@/services/tagService';
import {
  PrinterBackend, type AutoDispatchStatus, type Printer, type PrinterBackendCapabilitiesDto,
  type PrinterQueueSummaryDto, type PrinterSensor,
} from '@/types/api';

const mocks = vi.hoisted(() => ({
  hasPermission: vi.fn(() => false),
  queue: vi.fn((): { data?: PrinterQueueSummaryDto } => ({})),
  tags: vi.fn((): { data: TagDto[]; isPending: boolean } => ({ data: [], isPending: false })),
  polling: vi.fn(() => false),
  monitoring: vi.fn(() => ({ printerStatus: undefined })),
  dispatch: vi.fn((): { data?: AutoDispatchStatus } => ({})),
  setDispatch: vi.fn(),
  ready: vi.fn().mockResolvedValue(undefined),
  coverage: vi.fn(),
  tagDialog: vi.fn(),
}));
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission: mocks.hasPermission }) }));
vi.mock('@/features/printers/hooks/usePrinterTagsFleet', () => ({ usePrinterTagsFromFleet: mocks.tags }));
vi.mock('@/features/printers/hooks/useQueueSummariesFleet', () => ({ useQueueSummaryFromFleet: mocks.queue }));
vi.mock('@/features/printers/hooks/useFailureDetectionPolling', () => ({ useFailureDetectionPollingEnabled: mocks.polling }));
vi.mock('@/features/printers/hooks/usePrinterFailureDetectionStatus', () => ({ usePrinterFailureDetectionStatus: mocks.monitoring }));
vi.mock('@/features/printers/hooks/useFailureDetectionAlert', () => ({ useFailureDetectionAlert: () => ({ recentEvents: [] }) }));
vi.mock('@/features/filament-coverage/hooks', () => ({ usePrinterCoverageFromFleet: mocks.coverage }));
vi.mock('@/features/printers/hooks/useAutoDispatch', () => ({
  useAutoDispatchStatus: mocks.dispatch,
  useSetAutoDispatchEnabled: () => ({ mutateAsync: mocks.setDispatch, isPending: false }),
  useAutoDispatchReadyFlow: () => ({ confirmReady: mocks.ready, confirmation: {}, markBedClear: {} }),
}));
vi.mock('@tanstack/react-query', () => ({
  useQuery: () => ({ data: undefined }),
  useQueryClient: () => ({ invalidateQueries: vi.fn() }),
}));
vi.mock('@/features/printers/components/PrinterHistoryModal', () => ({
  PrinterHistoryModal: ({ isOpen }: { isOpen: boolean }) => isOpen ? <div role="dialog" aria-label="Printer history" /> : null,
}));
vi.mock('@/features/printers/components/PrinterFilesModal', () => ({
  PrinterFilesModal: ({ isOpen }: { isOpen: boolean }) => isOpen ? <div role="dialog" aria-label="Printer files" /> : null,
}));
vi.mock('@/components/TaggingModal', () => ({ TaggingModal: (props: unknown) => { mocks.tagDialog(props); return null; } }));

function printer(overrides: Partial<Printer> = {}): Printer {
  return {
    id: 'printer-1', name: 'Printer 1', backend: PrinterBackend.Moonraker,
    backendUrl: 'http://printer-1.local', frontendUrl: 'http://printer-1.local',
    isOnline: true, isEnabled: true, isReachable: true, state: 'Idle', ...overrides,
  } as Printer;
}

const bedStatus: AutoDispatchStatus = { printerId: 'printer-1', state: 'PendingReady', enabled: true, queueDepth: 2 };
const rendering = (p = printer(), props: Partial<CompactPrinterCardMemoProps> = {}) =>
  render(<CompactPrinterCard printer={p} {...props} />, { wrapper: MemoryRouter });

function openMenu() {
  fireEvent.click(screen.getByRole('button', { name: 'More actions for Printer 1' }));
  return within(screen.getByRole('menu', { name: 'Actions for Printer 1' }));
}

function RouteProbe() {
  const { pathname, state } = useLocation();
  return <output aria-label="location">{pathname}{state?.fromFleet && ' from fleet'}</output>;
}

beforeEach(() => {
  vi.clearAllMocks();
  mocks.queue.mockReturnValue({});
  mocks.tags.mockReturnValue({ data: [], isPending: false });
  mocks.polling.mockReturnValue(false);
  mocks.dispatch.mockReturnValue({});
  mocks.hasPermission.mockReturnValue(false);
});

describe('CompactPrinterCard memoization', () => {
  it('skips unchanged snapshots, but renders new progress through the exported component', () => {
    const print = { state: 'Printing', progress: 10 };
    const { rerender } = rendering(printer(print));
    const bar = screen.getByRole('progressbar', { name: 'Print progress' });
    expect(bar).toHaveAttribute('aria-valuenow', '10');
    const renders = mocks.queue.mock.calls.length;
    rerender(<CompactPrinterCard printer={printer(print)} />);
    expect(mocks.queue).toHaveBeenCalledTimes(renders);
    rerender(<CompactPrinterCard printer={printer({ ...print, progress: 11 })} />);
    expect(bar).toHaveAttribute('aria-valuenow', '11');
    expect(mocks.queue.mock.calls.length).toBeGreaterThan(renders);
  });

  it.each(['onOpenFocus', 'onEdit', 'onToggleEnabled'] as const)('does not retain an old %s callback', key => {
    const previous = { printer: printer(), [key]: vi.fn() };
    expect(areCompactPrinterCardPropsEqual(previous, { ...previous, [key]: vi.fn() })).toBe(false);
  });

  it('treats changed optional keys, nested telemetry references and capabilities as new snapshots', () => {
    const previous = { printer: printer({ fileName: undefined }) };
    expect(areCompactPrinterCardPropsEqual(previous, { printer: printer({ jobName: undefined }) })).toBe(false);
    const sensorProps = { printer: printer({ sensors: [] }) };
    expect(areCompactPrinterCardPropsEqual(sensorProps, { printer: printer({ sensors: [] }) })).toBe(false);
    const caps = { supportsHistory: true } as PrinterBackendCapabilitiesDto;
    expect(areCompactPrinterCardPropsEqual({ ...previous, backendCapabilities: caps },
      { ...previous, backendCapabilities: { ...caps, supportsHistory: false } })).toBe(false);
  });
});

describe('compact fleet controls', () => {
  it('navigates through a real header link; opening the shield, menu or camera does not activate it', async () => {
    const user = userEvent.setup();
    const onOpenFocus = vi.fn();
    render(<MemoryRouter initialEntries={['/printers']}>
      <CompactPrinterCard printer={printer({ cameraStreamUrl: 'http://camera.invalid/stream' })} onOpenFocus={onOpenFocus} />
      <RouteProbe />
    </MemoryRouter>);
    const link = screen.getByRole('link', { name: /Printer 1, Idle/ });
    expect(link).toHaveAttribute('href', '/printers/printer-1/focus');
    const shield = screen.getByRole('button', { name: /failure detection details for Printer 1/i });
    const menu = screen.getByRole('button', { name: 'More actions for Printer 1' });
    expect(link.parentElement).toContainElement(shield);
    expect(link.parentElement).toContainElement(menu);
    expect(link).not.toContainElement(shield);
    expect(link).not.toContainElement(menu);
    await user.click(shield);
    expect(screen.getByRole('dialog', { name: 'Failure detection details' })).toBeInTheDocument();
    await user.keyboard('{Escape}');
    await user.click(menu);
    expect(screen.getByRole('menuitem', { name: 'Files' })).toHaveFocus();
    await user.keyboard('{Escape}');
    expect(menu).toHaveFocus();
    await user.click(screen.getByRole('button', { name: 'Show camera preview' }));
    expect(screen.getByRole('button', { name: 'Hide camera preview' })).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByLabelText('location')).toHaveTextContent(/^\/printers$/);
    expect(onOpenFocus).not.toHaveBeenCalled();
    link.focus();
    await user.keyboard('{Enter}');
    expect(onOpenFocus).toHaveBeenCalledExactlyOnceWith('printer-1');
    expect(screen.getByLabelText('location')).toHaveTextContent('/printers/printer-1/focus from fleet');
  });

  it('exposes files, history, editing and tagging only from the menu, using the current callback and fleet tags', () => {
    const p = printer();
    const oldEdit = vi.fn();
    const newEdit = vi.fn();
    mocks.tags.mockReturnValue({ data: [], isPending: true });
    const { rerender } = rendering(p, { onEdit: oldEdit });
    expect(screen.queryByRole('menuitem')).not.toBeInTheDocument();
    const browser = openMenu().getByRole('menuitem', { name: /open printer web ui/i });
    expect(browser).toHaveAttribute('href', 'http://printer-1.local');
    expect(browser).toHaveAttribute('target', '_blank');
    expect(browser).toHaveAttribute('rel', 'noopener noreferrer');
    fireEvent.click(screen.getByRole('menuitem', { name: 'Files' }));
    expect(screen.getByRole('dialog', { name: 'Printer files' })).toBeInTheDocument();
    fireEvent.click(openMenu().getByRole('menuitem', { name: 'History' }));
    expect(screen.getByRole('dialog', { name: 'Printer history' })).toBeInTheDocument();
    fireEvent.click(openMenu().getByRole('menuitem', { name: 'Tags' }));
    expect(mocks.tags).toHaveBeenCalledWith(p.id);
    expect(mocks.tagDialog).toHaveBeenLastCalledWith(expect.objectContaining({ isOpen: true, tagsLoading: true, initialTags: [] }));
    const tags = [{ id: 'tag-1', name: 'Production' }];
    mocks.tags.mockReturnValue({ data: tags, isPending: false });
    rerender(<CompactPrinterCard printer={p} onEdit={newEdit} />);
    expect(mocks.tagDialog).toHaveBeenLastCalledWith(expect.objectContaining({ isOpen: true, tagsLoading: false, initialTags: tags }));
    fireEvent.click(openMenu().getByRole('menuitem', { name: 'Edit printer' }));
    expect(newEdit).toHaveBeenCalledExactlyOnceWith(p);
    expect(oldEdit).not.toHaveBeenCalled();
  });

  it.each([
    ['ftp://printer.local', 'Printer browser URL is unavailable'],
    ['http://testemulator-11111111-1111-1111-1111-111111111111', 'Not available for simulated test printers'],
  ])('does not navigate to a non-browser target (%s)', (frontendUrl, reason) => {
    rendering(printer({ frontendUrl }));
    const action = openMenu().getByRole('menuitem', { name: /open printer web ui/i });
    expect(action).not.toHaveAttribute('href');
    expect(action).toHaveAccessibleName(expect.stringContaining(reason));
    expect(action).toHaveAttribute('aria-disabled', 'true');
    fireEvent.click(action);
    expect(screen.getByRole('menu')).toBeInTheDocument();
  });

  it.each([{ isOnline: false }, { isEnabled: false }])('explains unavailable file and history commands: %j', availability => {
    rendering(printer(availability));
    const menu = openMenu();
    for (const name of [/^Files/, /^History/]) {
      const item = menu.getByRole('menuitem', { name });
      expect(item).toHaveAttribute('aria-disabled', 'true');
      expect(item).toHaveAccessibleName(/offline|out of service/i);
      fireEvent.click(item);
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    }
  });

  it.each([
    [PrinterBackend.PrusaLink, true], [PrinterBackend.Moonraker, true], [PrinterBackend.OctoPrint, true],
    [PrinterBackend.SDCP, true], [PrinterBackend.FlashForge, false], [PrinterBackend.Unknown, false],
  ] as const)('uses backend %s for History before capabilities hydrate', (backend, expected) => {
    const p = printer({ backend });
    const { rerender } = rendering(p);
    const menu = openMenu();
    expect(!!menu.queryByRole('menuitem', { name: 'History' })).toBe(expected);
    rerender(<CompactPrinterCard printer={p} backendCapabilities={{ supportsHistory: !expected } as PrinterBackendCapabilitiesDto} />);
    expect(!!menu.queryByRole('menuitem', { name: 'History' })).toBe(!expected);
  });

  it('offers catalog review only for an admin with a pending update; service/edit without callbacks are unavailable', async () => {
    const p = printer({ hasCatalogUpdate: true, isEnabled: false });
    const { rerender } = rendering(p);
    const service = screen.getByRole('button', { name: 'Return to service' });
    expect(service).toHaveAttribute('aria-disabled', 'true');
    expect(service).toHaveAttribute('title', expect.stringMatching(/permission/i));
    const menu = openMenu();
    expect(menu.queryByRole('menuitem', { name: /edit printer|return to service|review catalog update/i })).not.toBeInTheDocument();
    mocks.hasPermission.mockReturnValue(true);
    const toggle = vi.fn();
    rerender(<CompactPrinterCard printer={p} onToggleEnabled={toggle} />);
    expect(menu.getByRole('menuitem', { name: 'Review catalog update' })).toBeInTheDocument();
    rerender(<CompactPrinterCard printer={{ ...p, hasCatalogUpdate: false }} onToggleEnabled={toggle} />);
    expect(menu.queryByRole('menuitem', { name: 'Review catalog update' })).not.toBeInTheDocument();
    await userEvent.click(menu.getByRole('menuitem', { name: 'Return to service' }));
    expect(toggle).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ id: p.id }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });
});

describe('compact fleet telemetry and layout', () => {
  it.each([
    ['printing', 'Printing', { state: 'Printing', fileName: 'gear.gcode' }, 'gear.gcode'],
    ['idle', 'Idle', {}, 'No active print'],
    ['pending-ready', 'Pending ready', { fileName: 'gear.gcode' }, 'Bed not cleared · 2 queued'],
    ['offline', 'Offline', { isOnline: false, state: 'Printing', fileName: 'gear.gcode' }, 'Last known: gear.gcode'],
    ['out-of-service', 'Out of service', { isEnabled: false, isOnline: false }, 'Not monitored'],
  ] as const)('keeps the fixed-height card and correct job context for %s', (kind, label, props, details) => {
    if (kind !== 'idle') mocks.dispatch.mockReturnValue({ data: bedStatus });
    rendering(printer({ hotendTemp: 247, ...props }));
    const card = screen.getByRole('article');
    expect(card).toHaveAttribute('data-card-state', kind);
    // jsdom has no layout engine. Browser coverage measures the rendered bounding box.
    expect(card).toHaveClass('h-[292px]');
    expect(within(card).getByRole('link', { name: `Printer 1, ${label}. Open printer` })).toBeInTheDocument();
    expect(within(card).getByText(details, { exact: true })).toBeInTheDocument();
    if (kind === 'offline' || kind === 'out-of-service') {
      expect(card).not.toHaveTextContent('247°');
      expect(within(card).getByRole('button', { name: 'Show camera preview' })).toHaveAttribute('aria-disabled', 'true');
    }
  });

  it('uses the active tool and reported chamber only; keeps real layers, percent and time on the same camera frame', () => {
    const sensor = (id: string, kind: PrinterSensor['kind'], current: number): PrinterSensor => ({
      id, kind, displayName: id, available: true, readings: [{ quantity: 'Temperature', value: current, unit: 'Celsius' }],
    });
    const p = printer({
      state: 'Printing', currentLayer: 18, totalLayers: 90, progress: 20, printTimeLeftSeconds: 30 * 60,
      sensors: [sensor('T0', 'Nozzle', 81), sensor('T1', 'Nozzle', 214), sensor('enclosure', 'Chamber', 39)],
      activeExtruderId: 'T1', bedTemp: 62, hotendTemp: 112, cameraStreamUrl: 'http://camera.invalid/stream',
    });
    const { rerender } = rendering(p);
    expect(screen.getByText('Layer 18/90 · 20%')).toBeInTheDocument();
    expect(screen.getByText('30m left')).toBeInTheDocument();
    expect(screen.getByText(/^ETA - /)).toBeInTheDocument();
    expect(screen.getByTestId('temperature-gauge-nozzle')).toHaveTextContent('214 degrees Celsius');
    expect(screen.getByTestId('temperature-gauge-chamber')).toHaveTextContent('39 degrees Celsius');
    fireEvent.click(screen.getByRole('button', { name: 'Show camera preview' }));
    expect(screen.queryByTestId('compact-printer-image')).not.toBeInTheDocument();
    expect(screen.getByRole('article')).toHaveClass('h-[292px]');
    const media = screen.getByRole('img', { name: /live camera feed/i });
    expect(screen.getByText('Layer 18/90 · 20% · 30m left · Hotend 214° · Bed 62°')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Maximize camera' }));
    const full = screen.getByRole('dialog', { name: 'Printer 1 camera' });
    expect(within(full).getByRole('img', { name: /live camera feed/i })).toBe(media);
    fireEvent.click(within(full).getByRole('button', { name: 'Restore camera' }));
    expect(within(screen.getByRole('article')).getByRole('img', { name: /live camera feed/i })).toBe(media);
    const noLayers = { ...p, currentLayer: undefined, sensors: [], hotendTemp: undefined, bedTemp: undefined };
    rerender(<CompactPrinterCard printer={noLayers} />);
    expect(screen.getByText('20% · 30m left')).toBeInTheDocument();
    expect(screen.queryByText(/Layer|Hotend|Chamber/)).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Hide camera preview' }));
    expect(screen.getByText('20%')).toBeInTheDocument();
    expect(screen.getByText('No temperature data reported')).toBeInTheDocument();
    expect(screen.queryByTestId('temperature-gauge-chamber')).not.toBeInTheDocument();
  });

  it('labels old sensor values as stale and omits them from the live camera readout', () => {
    rendering(printer({
      state: 'Printing', progress: 13, cameraStreamUrl: 'http://camera.invalid/stream',
      sensors: [{ id: 'tool', displayName: 'T0', kind: 'Nozzle', available: true,
        readings: [{ quantity: 'Temperature', value: 191, unit: 'Celsius' }],
        lastUpdated: new Date(Date.now() - 3 * 60_000).toISOString(),
      }],
    }));
    const hotend = screen.getByTestId('temperature-gauge-nozzle');
    expect(hotend).toHaveTextContent(/191 degrees Celsius, stale · \d+m ago/);
    fireEvent.click(screen.getByRole('button', { name: 'Show camera preview' }));
    expect(screen.getByText('13%')).toBeInTheDocument();
    expect(screen.getByRole('article')).not.toHaveTextContent(/191|Hotend|Layer/);
  });

  it('reports the disconnect time only when supplied; never shows stale job progress or temperatures as live', () => {
    const disconnected = new Date();
    disconnected.setHours(7, 42, 0, 0);
    const p = printer({ isOnline: false, state: 'Printing', jobName: 'yesterday.gcode', progress: 70, hotendTemp: 225 });
    const { rerender } = rendering(p);
    expect(screen.queryByText(/Offline since/)).not.toBeInTheDocument();
    expect(screen.getByText('Last known: yesterday.gcode')).toBeInTheDocument();
    rerender(<CompactPrinterCard printer={{ ...p, lastDisconnectedUtc: disconnected.toISOString() }} />);
    const time = disconnected.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
    expect(screen.getByText(`Offline since ${time}`)).toBeInTheDocument();
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument();
    expect(screen.getByTestId('temperature-gauge-nozzle')).toHaveTextContent('no live data');
    expect(screen.getByTestId('temperature-gauge-nozzle')).not.toHaveTextContent('225');
  });

  it.each([
    ['Idle', true, 0, 3, null, '1 of 3'],
    ['Printing', true, 1, 2, 2, '2 of 3'],
    ['Paused', true, 1, 1, 1, '1 of 2'],
    ['Printing', false, 1, 1, 1, '1 of 2'],
    ['Printing', true, 1, 0, 1, null],
  ] as const)('reads queue position from the shared fleet summary: %s online=%s printing=%s queued=%s', (state, isOnline, printingCount, queuedCount, printingPosition, label) => {
    mocks.queue.mockReturnValue({ data: { printerId: 'printer-1', printingCount, queuedCount, printingPosition } });
    rendering(printer({ state, isOnline }));
    expect(mocks.queue).toHaveBeenCalledWith('printer-1');
    if (label) expect(screen.getByText(label)).toBeInTheDocument();
    else expect(screen.queryByText(/\d+ of \d+/)).not.toBeInTheDocument();
  });

  it.each([true, false])('uses fleet-wide monitoring poll=%s rather than the individual printer setting', enabled => {
    mocks.polling.mockReturnValue(enabled);
    rendering(printer({ obicoEnabled: !enabled }));
    expect(mocks.monitoring).toHaveBeenCalledWith('printer-1', enabled);
  });

  it('shows the reported spool rather than fetching a filament-coverage verdict', () => {
    const { rerender } = rendering(printer({ spoolInfo: { hasActiveSpool: true, material: 'PETG', remainingWeightG: 265 } }));
    expect(screen.getByText('PETG')).toBeInTheDocument();
    expect(screen.getByText('265g')).toBeInTheDocument();
    rerender(<CompactPrinterCard printer={printer({ state: 'Printing' })} />);
    expect(screen.getByText('No spool loaded')).toBeInTheDocument();
    expect(mocks.coverage).not.toHaveBeenCalled();
  });
});
