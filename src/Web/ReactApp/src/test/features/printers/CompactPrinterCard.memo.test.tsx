import { act, fireEvent, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, useLocation } from 'react-router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { usePrinterDisplays, type PrinterDisplay } from '@/common/hooks/usePrinterDisplay';
import { CompactPrinterCard } from '@/features/printers/components/CompactPrinterCard';
import { printerSignalRService } from '@/services/printer-signalr';
import { areCompactPrinterCardPropsEqual, type CompactPrinterCardMemoProps } from '@/features/printers/utils/compactPrinterCardMemo';
import type { TagDto } from '@/services/tagService';
import {
  MmuGateStatus, PrinterBackend, type AutoDispatchStatus, type Printer, type PrinterBackendCapabilitiesDto,
  type PrinterQueueSummaryDto, type PrinterSensor, type PrinterStatusUpdate,
} from '@/types/api';

const mocks = vi.hoisted(() => ({
  statusFrame: new Map<string, (payload: PrinterStatusUpdate | PrinterStatusUpdate[]) => void>(),
  hasPermission: vi.fn<(resource: string, action: string) => boolean>(),
  queue: vi.fn((): { data?: PrinterQueueSummaryDto } => ({})),
  tags: vi.fn((): { data: TagDto[]; isPending: boolean } => ({ data: [], isPending: false })),
  polling: vi.fn(() => false),
  monitoring: vi.fn(() => ({ printerStatus: undefined })),
  dispatch: vi.fn((): { data?: AutoDispatchStatus } => ({})),
  setDispatch: vi.fn(),
  ready: vi.fn().mockResolvedValue(undefined),
  coverage: vi.fn(),
  tagDialog: vi.fn(),
  catalogReview: {
    canManage: true,
    differences: [
      { field: 'maxBuildVolumeX', label: 'Build volume X', currentValue: 250, templateValue: 300 },
      { field: 'hasEnclosure', label: 'Enclosure', currentValue: false, templateValue: true },
    ],
  },
}));
vi.mock('@microsoft/signalr', async importOriginal => {
  const signalr = await importOriginal<typeof import('@microsoft/signalr')>();
  return { ...signalr, HubConnectionBuilder: class extends signalr.HubConnectionBuilder {
    override build() {
      this.withUrl('http://localhost/hubs/printers');
      const connection = super.build();
      vi.spyOn(connection, 'on').mockImplementation((name, handler) => { mocks.statusFrame.set(name, handler); });
      vi.spyOn(connection, 'start').mockResolvedValue();
      return connection;
    }
  } };
});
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
  useQuery: ({ queryKey }: { queryKey: readonly unknown[] }) => ({
    data: queryKey[0] === 'printers' && queryKey[1] === 'printer-1' && queryKey[2] === 'template-differences'
      ? mocks.catalogReview : undefined,
  }),
  useMutation: () => ({ isPending: false }),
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
    mocks.hasPermission.mockImplementation((resource, action) => resource === 'printers' && action === 'update');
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

  it('does not expose Edit to a read-only operator even when the fleet supplies an edit callback', () => {
    mocks.hasPermission.mockImplementation((resource, action) => resource === 'printers' && action === 'read');
    rendering(printer(), { onEdit: vi.fn() });
    const menu = openMenu();
    expect(menu.getByRole('menuitem', { name: 'Files' })).toBeInTheDocument();
    expect(menu.queryByRole('menuitem', { name: 'Edit printer' })).not.toBeInTheDocument();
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

  it('keeps both catalog entry points hidden unless the operator is an admin and an update is pending', () => {
    const catalogIcon = () => screen.queryByRole('button', { name: 'Review catalog update for Printer 1' });
    const p = printer({ hasCatalogUpdate: true });
    mocks.hasPermission.mockImplementation((resource, action) => resource === 'printers' && action === 'update');
    const { rerender } = rendering(p);
    const menu = openMenu();
    expect(catalogIcon()).not.toBeInTheDocument();
    expect(menu.queryByRole('menuitem', { name: 'Review catalog update' })).not.toBeInTheDocument();
    mocks.hasPermission.mockImplementation((resource, action) => resource === 'printers' && action === 'admin');
    rerender(<CompactPrinterCard printer={{ ...p, hasCatalogUpdate: false }} />);
    expect(catalogIcon()).not.toBeInTheDocument();
    expect(menu.queryByRole('menuitem', { name: 'Review catalog update' })).not.toBeInTheDocument();
  });

  it('puts a separate catalog icon beside More and opens the same per-field review from either entry', async () => {
    mocks.hasPermission.mockImplementation((resource, action) => resource === 'printers' && action === 'admin');
    const user = userEvent.setup();
    const onOpenFocus = vi.fn();
    rendering(printer({ hasCatalogUpdate: true }), { onOpenFocus });
    const icon = screen.getByRole('button', { name: 'Review catalog update for Printer 1' });
    const more = screen.getByRole('button', { name: 'More actions for Printer 1' });
    expect(icon).toHaveAttribute('title', 'Catalog update available');
    expect(more.closest('header')).toContainElement(icon);
    expect(screen.getByRole('link', { name: /Printer 1, Idle/ })).not.toContainElement(icon);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    await user.click(icon);
    let dialog = within(screen.getByRole('dialog', { name: 'Review catalog update' }));
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
    expect(dialog.getByRole('button', { name: 'Save choices' })).toBeDisabled();
    await user.click(within(dialog.getByRole('group', { name: 'Choose Build volume X' })).getByRole('button', { name: 'Use template' }));
    expect(dialog.getByRole('button', { name: 'Save choices' })).toBeDisabled();
    await user.click(within(dialog.getByRole('group', { name: 'Choose Enclosure' })).getByRole('button', { name: 'Keep current' }));
    expect(dialog.getByRole('button', { name: 'Save choices' })).toBeEnabled();
    await user.click(dialog.getByRole('button', { name: 'Cancel' }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    await user.click(openMenu().getByRole('menuitem', { name: 'Review catalog update' }));
    dialog = within(screen.getByRole('dialog', { name: 'Review catalog update' }));
    expect(dialog.getByRole('group', { name: 'Choose Build volume X' })).toBeInTheDocument();
    expect(dialog.getByRole('group', { name: 'Choose Enclosure' })).toBeInTheDocument();
    expect(dialog.getByRole('button', { name: 'Save choices' })).toBeDisabled();
    expect(onOpenFocus).not.toHaveBeenCalled();
  });

  it('does not offer service/edit without callbacks and returns to service directly when permitted', async () => {
    const p = printer({ hasCatalogUpdate: true, isEnabled: false });
    const { rerender } = rendering(p);
    const service = screen.getByRole('button', { name: 'Return to service' });
    expect(service).toHaveAttribute('aria-disabled', 'true');
    expect(service).toHaveAttribute('title', expect.stringMatching(/permission/i));
    const menu = openMenu();
    expect(menu.queryByRole('menuitem', { name: /edit printer|return to service/i })).not.toBeInTheDocument();
    mocks.hasPermission.mockReturnValue(true);
    const toggle = vi.fn();
    rerender(<CompactPrinterCard printer={p} onToggleEnabled={toggle} />);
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

  it('identifies the active tool and other nozzles; keeps only primary readings and job data on the same camera frame', () => {
    const observedAt = new Date().toISOString();
    const sensor = (id: string, kind: PrinterSensor['kind'], current: number): PrinterSensor => ({
      id, kind, displayName: id, available: true, lastUpdated: observedAt,
      readings: [{ quantity: 'Temperature', value: current, unit: 'Celsius' }],
    });
    const p = { ...printer({
      state: 'Printing', currentLayer: 18, totalLayers: 90, progress: 20, printTimeLeftSeconds: 30 * 60,
      sensors: [sensor('T0', 'Nozzle', 81), sensor('T1', 'Nozzle', 214), sensor('enclosure', 'Chamber', 39)],
      activeExtruderId: 'T1', bedTemp: 62, hotendTemp: 112, cameraStreamUrl: 'http://camera.invalid/stream',
    }), bedObservedAtUtc: observedAt };
    const { rerender } = rendering(p);
    expect(screen.getByText('Layer 18/90 · 20%')).toBeInTheDocument();
    expect(screen.getByText('30m left')).toBeInTheDocument();
    expect(screen.getByText(/^ETA - /)).toBeInTheDocument();
    expect(screen.getByTestId('temperature-gauge-nozzle')).toHaveTextContent('T1 · active, 214 degrees Celsius, target unknown');
    expect(screen.getByTestId('temperature-gauge-other-nozzle')).toHaveTextContent('T0, 81 degrees Celsius');
    expect(screen.getByTestId('temperature-gauge-chamber')).toHaveTextContent('39 degrees Celsius');
    fireEvent.click(screen.getByRole('button', { name: 'Show camera preview' }));
    expect(screen.queryByTestId('compact-printer-image')).not.toBeInTheDocument();
    expect(screen.getByRole('article')).toHaveClass('h-[292px]');
    const media = screen.getByRole('img', { name: /live camera feed/i });
    expect(screen.getByText('Layer 18/90 · 20% · 30m left · T1 214° · Bed 62°')).toBeInTheDocument();
    expect(screen.getByRole('article')).not.toHaveTextContent(/T0|81°|39°/);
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

  /** Text a sighted user sees: the gauge's aria-hidden visuals, excluding the screen-reader description. */
  const visibleText = (el: HTMLElement) =>
    [...el.querySelectorAll(':scope > [aria-hidden="true"]')].map(n => n.textContent ?? '').join(' ');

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
    expect(visibleText(hotend)).not.toMatch(/stale|age|ago/);
    expect(visibleText(hotend)).toContain('191°');
    fireEvent.click(screen.getByRole('button', { name: 'Show camera preview' }));
    expect(screen.getByText('13%')).toBeInTheDocument();
    expect(screen.getByRole('article')).not.toHaveTextContent(/191|Hotend|Layer/);
  });

  it('lists every reported nozzle when the active identity is unknown without choosing one for the camera', () => {
    const p = { ...printer({ state: 'Printing', progress: 13, activeExtruderId: null, hotendTemp: 111,
      cameraStreamUrl: 'http://camera.invalid/stream', sensors: [81, 214].map((value, i) => ({
        id: `tool-${i}`, displayName: `T${i}`, kind: 'Nozzle', available: true, lastUpdated: new Date().toISOString(),
        readings: [{ quantity: 'Temperature', value, unit: 'Celsius' }],
      })) }) };
    rendering(p);
    expect(screen.getByTestId('temperature-gauge-nozzle')).toHaveTextContent('Active tool, unknown');
    const [t0, t1] = screen.getAllByTestId('temperature-gauge-other-nozzle');
    expect(visibleText(t0)).toMatch(/^T0\s+81°/);
    expect(visibleText(t1)).toMatch(/^T1\s+214°/);
    fireEvent.click(screen.getByRole('button', { name: 'Show camera preview' }));
    expect(screen.getByText('13%')).toBeVisible();
    expect(screen.getByRole('article')).not.toHaveTextContent(/81°|214°|111°|T0|T1/);
  });

  it('draws extra nozzles on their own row of gauges like the active one, with the same stale treatment', () => {
    rendering({ ...printer({ state: 'Printing', progress: 13, activeExtruderId: null, hotendTemp: 111, bedTemp: 60,
      sensors: [81, 214].map((value, i) => ({
        id: `tool-${i}`, displayName: `T${i}`, kind: 'Nozzle', available: true,
        lastUpdated: new Date(Date.now() - (i === 1 ? 3 * 60_000 : 0)).toISOString(),
        readings: [{ quantity: 'Temperature', value, unit: 'Celsius' }],
      })) }) });
    expect(screen.queryByRole('list', { name: 'Additional nozzle readings' })).not.toBeInTheDocument();
    const row = screen.getByTestId('temperature-gauge-nozzle').parentElement!;
    const extras = screen.getAllByTestId('temperature-gauge-other-nozzle')[0].parentElement!;
    expect([...row.children].map(gauge => gauge.getAttribute('data-testid'))).toEqual(['temperature-gauge-nozzle', 'temperature-gauge-bed']);
    expect([...extras.children].map(gauge => gauge.getAttribute('data-testid'))).toEqual(['temperature-gauge-other-nozzle', 'temperature-gauge-other-nozzle']);
    expect(extras).not.toBe(row);
    // The card grows for the extra row rather than squeezing every label.
    expect(screen.getByRole('article')).toHaveClass('h-[364px]');
    const [fresh, stale] = screen.getAllByTestId('temperature-gauge-other-nozzle');
    expect(fresh.className).toBe(screen.getByTestId('temperature-gauge-nozzle').className);
    expect(fresh.querySelector('svg')!.getAttribute('class')).toBe(stale.querySelector('svg')!.getAttribute('class'));
    expect(stale).toHaveAttribute('data-temperature-state', 'stale');
    expect(stale).toHaveTextContent(/T1, 214 degrees Celsius, stale · \d+m ago/);
    expect(visibleText(stale)).toMatch(/^T1\s+214°\s*$/);
    expect(stale.querySelector('svg + span')).toHaveClass('italic');
    // One continuous track on every gauge, live or stale: a dash pattern with round caps reads as a chain of dots.
    for (const gauge of [...row.children, ...extras.children]) {
      const track = gauge.querySelector('[data-arc="track"]')!;
      expect(track).toHaveAttribute('stroke-linecap', 'round');
      expect(track).not.toHaveAttribute('stroke-dasharray');
    }
  });

  it('keeps many extra nozzles at gauge width in a row that scrolls, and is reachable by keyboard only when it overflows', () => {
    const GAUGE_COLUMN_PX = 64;
    const NARROW_ROW_PX = 240;
    const scrollWidth = vi.spyOn(Element.prototype, 'scrollWidth', 'get').mockImplementation(function (this: Element) {
      return this.getAttribute('aria-label') === 'Additional nozzle readings' ? this.children.length * GAUGE_COLUMN_PX : 0;
    });
    const clientWidth = vi.spyOn(Element.prototype, 'clientWidth', 'get').mockImplementation(function (this: Element) {
      return this.getAttribute('aria-label') === 'Additional nozzle readings' ? NARROW_ROW_PX : 0;
    });
    const nozzles = (count: number) => printer({ state: 'Printing', activeExtruderId: null, hotendTemp: 111,
      sensors: Array.from({ length: count }, (_, i) => ({
        id: `tool-${i}`, displayName: `T${i}`, kind: 'Nozzle', available: true, lastUpdated: new Date().toISOString(),
        readings: [{ quantity: 'Temperature', value: 200 + i, unit: 'Celsius' }],
      })) });
    try {
      const { rerender } = rendering(nozzles(8));
      const extras = screen.getByRole('group', { name: 'Additional nozzle readings' });
      expect(within(extras).getAllByTestId('temperature-gauge-other-nozzle')).toHaveLength(8);
      // A gauge-sized minimum column keeps the 48px arcs from overlapping; the row scrolls instead of growing the card.
      expect(extras).toHaveClass('auto-cols-[minmax(4rem,1fr)]', 'overflow-x-auto');
      expect(extras).not.toHaveClass('auto-cols-fr');
      expect(screen.getByRole('article')).toHaveClass('h-[364px]');
      expect(extras).toHaveAttribute('tabindex', '0');

      rerender(<CompactPrinterCard printer={nozzles(2)} />);
      expect(screen.getByRole('group', { name: 'Additional nozzle readings' })).not.toHaveAttribute('tabindex');
    } finally {
      scrollWidth.mockRestore();
      clientWidth.mockRestore();
    }
  });

  it('ages scalar readings out of the camera chip without a new render and restores only a newly observed heater', () => {
    vi.useFakeTimers();
    try {
      const observed = { ...printer({ hotendTemp: 193, bedTemp: 25, bedTarget: 0, state: 'Printing', progress: 8,
        cameraStreamUrl: 'http://camera.invalid/stream' }), hotendObservedAtUtc: new Date().toISOString(), bedObservedAtUtc: new Date().toISOString() };
      const { rerender } = rendering(observed);
      expect(screen.getByTestId('temperature-gauge-nozzle')).toHaveTextContent('193 degrees Celsius, target unknown');
      expect(screen.getByTestId('temperature-gauge-bed')).toHaveTextContent('25 degrees Celsius, target 0, off');
      fireEvent.click(screen.getByRole('button', { name: 'Show camera preview' }));
      expect(screen.getByText('8% · Hotend 193° · Bed 25°')).toBeVisible();
      act(() => vi.advanceTimersByTime(40_000));
      expect(screen.getByText('8%')).toBeVisible();
      expect(screen.getByRole('article')).not.toHaveTextContent(/193°|25°/);
      const freshBed = { ...observed, bedObservedAtUtc: new Date().toISOString(), bedTemp: 24 };
      rerender(<CompactPrinterCard printer={freshBed} />);
      expect(screen.getByText('8% · Bed 24°')).toBeVisible();
      fireEvent.click(screen.getByRole('button', { name: 'Hide camera preview' }));
      expect(screen.getByTestId('temperature-gauge-nozzle')).toHaveTextContent('193 degrees Celsius, stale · 40s ago');
    } finally { vi.useRealTimers(); }
  });

  it('keeps hub subscription replays out of the live gauges and camera until their actual heaters report', () => {
    vi.useFakeTimers();
    const connect = vi.spyOn(printerSignalRService, 'connect').mockResolvedValue();
    try {
      const p = printer({ id: 'replay-card', backend: PrinterBackend.PrusaLink,
        hotendTemp: 194, bedTemp: 62, bedTarget: 65, state: 'Printing', progress: 13,
        cameraStreamUrl: 'http://camera.invalid/stream' });
      const fleet = [p, printer({ id: 'other' })];
      function FleetCard() { return <CompactPrinterCard printer={usePrinterDisplays(fleet)[0]} />; }
      render(<FleetCard />, { wrapper: MemoryRouter });
      const send = (payload: PrinterStatusUpdate, batch = false) => act(() => {
        const event = batch ? 'printerstatusesreplayed' : 'printerupdated';
        mocks.statusFrame.get(event)!(batch ? [payload] : payload);
        vi.advanceTimersByTime(1000); // fleet batching
      });
      const cached = { id: p.id, isOnline: true, state: 'Printing', progress: 13, hotendTemp: 194, bedTemp: 62, bedTarget: 65 };
      send(cached, true);
      const nozzle = () => screen.getByTestId('temperature-gauge-nozzle');
      const bed = () => screen.getByTestId('temperature-gauge-bed');
      expect(nozzle()).toHaveTextContent('194 degrees Celsius, stale');
      expect(visibleText(nozzle())).not.toMatch(/stale|age|ago/);
      expect(visibleText(nozzle())).toContain('194°');
      expect(nozzle().querySelector('line')).toBeNull();
      expect(bed().querySelector('line')).toBeNull();
      fireEvent.click(screen.getByRole('button', { name: 'Show camera preview' }));
      const card = screen.getByRole('article');
      expect(card).not.toHaveTextContent(/194°|62°/);
      send({ ...cached, isBackendUpdate: true });
      expect(card).not.toHaveTextContent(/194°|62°/); // even a backend frame isn't evidence that either heater was measured
      const measured = { ...cached, hotendObservedAtUtc: new Date().toISOString(), bedObservedAtUtc: new Date().toISOString() };
      send({ ...measured, isBackendUpdate: true });
      expect(card).toHaveTextContent('13% · Hotend 194° · Bed 62°');
      act(() => vi.advanceTimersByTime(40_000));
      send({ ...measured, progress: 14, isBackendUpdate: true }); // new progress, retained measurements
      expect(card).not.toHaveTextContent(/194°|62°/);
      send({ ...measured }, true); // reconnect, same cached measurements in new objects
      send({ ...measured, id: 'other', hotendObservedAtUtc: new Date().toISOString(), isBackendUpdate: true });
      send({ ...measured }); // single subscribe / RequestPrinterStatus reply
      expect(card).not.toHaveTextContent(/194°|62°/);
      fireEvent.click(screen.getByRole('button', { name: 'Hide camera preview' }));
      expect(nozzle()).toHaveTextContent(/194 degrees Celsius, stale · \d+s ago/);
      expect(bed()).toHaveTextContent(/62 degrees Celsius, stale · \d+s ago/);
      expect(visibleText(nozzle())).not.toMatch(/stale|age|ago/);
      expect(visibleText(bed())).not.toMatch(/stale|age|ago/);
      expect(nozzle().querySelector('line')).toBeNull();
      expect(bed().querySelector('line')).toBeNull();
      const liveBed = { ...measured, bedObservedAtUtc: new Date().toISOString(), isBackendUpdate: true };
      send(liveBed);
      expect(nozzle().querySelector('line')).toBeNull();
      expect(bed().querySelector('line')).not.toBeNull();
      fireEvent.click(screen.getByRole('button', { name: 'Show camera preview' }));
      expect(card).toHaveTextContent('13% · Bed 62°');
      expect(card).not.toHaveTextContent('194°');
      act(() => vi.advanceTimersByTime(40_000));
      expect(card).not.toHaveTextContent('62°');
      send({ ...liveBed, bedObservedAtUtc: new Date().toISOString() }); // same-value measurement
      expect(card).toHaveTextContent('13% · Bed 62°');

      const sensor = (id: string, kind: PrinterSensor['kind'], current: number, lastUpdated: string): PrinterSensor => ({
        id, kind, displayName: id, available: true, lastUpdated, readings: [{ quantity: 'Temperature', value: current, unit: 'Celsius' }],
      });
      const old = measured.hotendObservedAtUtc;
      const sensors = [sensor('T0', 'Nozzle', 194, old), sensor('bed', 'Bed', 62, old)];
      send({ ...cached, progress: 14, sensors, isBackendUpdate: true }); // retained OctoPrint snapshot on a progress frame
      expect(card).not.toHaveTextContent(/194°|62°/);
      send({ ...cached, sensors: [sensors[0], { ...sensors[1], lastUpdated: new Date().toISOString() }] });
      expect(card).toHaveTextContent('13% · Bed 62°');
      expect(card).not.toHaveTextContent('194°');
    } finally {
      connect.mockRestore();
      vi.useRealTimers();
    }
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

  it('distinguishes an active spool, confirmed empty and unreported filament without fetching a coverage verdict', () => {
    const { rerender } = rendering(printer({ spoolInfo: { hasActiveSpool: true, material: 'PETG', remainingWeightG: 265 } }));
    expect(screen.getByText('PETG')).toBeInTheDocument();
    expect(screen.getByText('265g')).toBeInTheDocument();
    rerender(<CompactPrinterCard printer={printer({ spoolInfo: { hasActiveSpool: false } })} />);
    expect(screen.getByText('No spool loaded')).toBeInTheDocument();
    for (const spoolInfo of [undefined, {}]) {
      rerender(<CompactPrinterCard printer={printer({ state: 'Printing', spoolInfo })} />);
      expect(screen.getByText(/no filament data reported/i)).toBeVisible();
      expect(screen.queryByText('No spool loaded')).not.toBeInTheDocument();
    }
    expect(mocks.coverage).not.toHaveBeenCalled();
  });

  it('distinguishes unknown, disabled, empty, and available MMU gates, ignoring old material for absent filament', () => {
    const gates = [
      { index: 0, status: MmuGateStatus.Unknown, spoolId: -1, material: 'ABS' },
      { index: 1, status: MmuGateStatus.Disabled, spoolId: -1, material: 'Nylon' },
      { index: 2, status: MmuGateStatus.Empty, spoolId: -1, material: 'PLA' },
      { index: 3, status: MmuGateStatus.Available, spoolId: 7, material: 'PETG' },
    ];
    const mmu = { mmuType: 'HappyHare', enabled: true, gates, numGates: gates.length, activeGate: 3, activeTool: 3,
      isHomed: true, hasBypass: false, endlessSpool: false, clogDetection: false };
    const display: PrinterDisplay = { ...printer(), isRealtimeStatus: true, signalRStatus: undefined, mmuStatus: mmu };
    const { rerender } = rendering(display);
    for (const [gate, label] of [['G1', 'Unknown'], ['G2', 'Disabled'], ['G3', 'Empty'], ['G4', 'PETG']]) {
      expect(screen.getByRole('img', { name: `${gate}: ${label}` })).toBeInTheDocument();
      expect(screen.getByText(new RegExp(label))).toBeVisible();
    }
    expect(screen.queryByText(/ABS|Nylon|PLA/)).not.toBeInTheDocument();
    rerender(<CompactPrinterCard printer={{ ...display, mmuStatus: { ...mmu, gates: gates.slice(0, 3), numGates: 3, activeGate: -1, activeTool: -1 } }} />);
    expect(screen.queryByText(/no spools? loaded/i)).not.toBeInTheDocument();
    expect(screen.getByRole('img', { name: 'G1: Unknown' })).toBeInTheDocument();
  });
});
