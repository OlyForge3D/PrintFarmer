import { describe, it, expect, vi, beforeAll, beforeEach, afterEach } from 'vitest';
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import type { ReactNode } from 'react';
import type {
  AutoDispatchStatus,
  FailureDetectionEvent,
  FailureDetectionMonitorStatusDto,
  FailureDetectionPrinterStatusDto,
  Printer,
} from '@/types/api';
import { __resetFailureDetectionAlertStoreForTests } from '@/features/printers/hooks/useFailureDetectionAlert';

vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission: () => true }) }));

let failureDetectionStatusMock: FailureDetectionMonitorStatusDto | undefined;
let failureDetectionPrinterStatusMock: FailureDetectionPrinterStatusDto | undefined;
let autoDispatchStatusMock: AutoDispatchStatus | null = null;

// ── Mocks for CompactPrinterCard dependencies ──

vi.mock('@/common/hooks/useApi', () => ({
  usePrinters: () => ({ data: [], isLoading: false }),
  usePrinterDetails: () => ({ data: undefined, isLoading: false }),
  useJobQueue: () => ({ data: [], isLoading: false }),
  useFailureDetectionHistory: () => ({ data: [], isLoading: false, isError: false }),
  usePrintSessionTimeline: () => ({ data: undefined, isLoading: false, isError: false }),
  usePrintJobObjects: () => ({ data: undefined, isLoading: false, isFetching: false, refetch: vi.fn() }),
  queryKeys: { printJobObjects: (printerId: string) => ['printJobObjects', printerId] },
}));

vi.mock('@/common/hooks/useSpoolmanConfigured', () => ({
  useSpoolmanConfigured: () => ({ ready: false }),
}));

vi.mock('@/common/hooks/usePrinterDisplay', () => ({
  usePrinterDisplay: (printer: Printer) => printer,
}));

vi.mock('@tanstack/react-query', () => ({
  useIsMutating: () => 0,
  useQueryClient: () => ({
    invalidateQueries: vi.fn(),
    setQueryData: vi.fn(),
  }),
  useQuery: () => ({ data: undefined, isLoading: false }),
  useMutation: () => ({
    mutate: vi.fn(),
    mutateAsync: vi.fn().mockResolvedValue({ success: true }),
    isPending: false,
  }),
}));

vi.mock('@/features/printers/hooks/useAutoDispatch', () => ({
  useAutoDispatchStatus: () => ({ data: autoDispatchStatusMock, isLoading: false }),
  useAutoDispatchReadyFlow: () => ({ confirmation: {}, markBedClear: {} }),
  usePrinterBedClear: () => ({ data: undefined }),
  useMarkPrinterBedClear: () => ({ mutate: vi.fn(), isPending: false }),
  useSetAutoDispatchEnabled: () => ({ mutateAsync: vi.fn() }),
}));

vi.mock('@/services/api', () => ({
  apiClient: {
    getPrinterDetails: vi.fn().mockResolvedValue({}),
  },
}));

vi.mock('@/features/printers/hooks/usePrinterFailureDetectionStatus', () => ({
  usePrinterFailureDetectionStatus: () => ({
    printerStatus: failureDetectionPrinterStatusMock ?? failureDetectionStatusMock?.printers[0],
    data: failureDetectionStatusMock,
    isLoading: false,
  }),
}));

vi.mock('@/features/printers/components/PrinterCameraPreview', () => ({
  PrinterCameraPreview: ({
    overlay,
  }: {
    overlay?: ReactNode;
  }) => (
    <div data-testid="camera-preview">
      {overlay}
    </div>
  ),
}));

const failureDetectionListeners: Array<(event: FailureDetectionEvent) => void> = [];

vi.mock('@/services/printer-signalr', () => ({
  printerSignalRService: {
    connect: vi.fn().mockResolvedValue(undefined),
    onFilamentCoverageChanged: vi.fn(() => () => {}),
    onFailureDetected: vi.fn((callback: (event: FailureDetectionEvent) => void) => {
      failureDetectionListeners.push(callback);
      return () => {
        const index = failureDetectionListeners.indexOf(callback);
        if (index >= 0) {
          failureDetectionListeners.splice(index, 1);
        }
      };
    }),
  },
}));

vi.mock('sonner', () => ({
  toast: { success: vi.fn(), error: vi.fn(), info: vi.fn() },
}));

vi.mock('lucide-react', async (importOriginal) => ({
  ...(await importOriginal<typeof import('lucide-react')>()),
  PanelRightOpen: () => <span data-testid="panel-icon" />,
  Zap: () => <span data-testid="zap-icon" />,
}));

vi.mock('@/features/printers/components/PrinterHistoryModal', () => ({
  PrinterHistoryModal: () => null,
}));

vi.mock('@/features/printers/components/PrinterFilesModal', () => ({
  PrinterFilesModal: () => null,
}));

vi.mock('@/features/printers/components/SpoolPickerModal', () => ({
  SpoolPickerModal: () => null,
}));

vi.mock('@/features/printers/components/MaterialLoadout', () => ({
  MaterialLoadout: () => <div data-testid="material-loadout" />,
}));

vi.mock('@/features/printers/components/TemperatureControlSection', () => ({
  TemperatureControlSection: () => <div data-testid="temp-section" />,
}));

vi.mock('@/features/printers/components/MovementControlSection', () => ({
  MovementControlSection: () => <div data-testid="movement-section" />,
}));


vi.mock('@/features/printers/components/PrinterActionBar', () => ({
  PrinterActionBar: () => <div data-testid="action-bar" />,
}));

vi.mock('@/features/printers/components/BedClearBanner', () => ({
  BedClearBanner: () => <div data-testid="bed-clear-banner" />,
}));

vi.mock('@/features/printers/components/PrintProgressBar', () => ({
  PrintProgressBar: () => <div data-testid="print-progress" />,
}));

vi.mock('@/components/TaggingModal', () => ({
  TaggingModal: () => null,
}));

function makePrinter(overrides: Partial<Printer> = {}): Printer {
  return {
    id: 'test-printer-1',
    name: 'Test Printer',
    serverUrl: 'http://test.local',
    backendPort: 7125,
    backend: 'Moonraker',
    isOnline: true,
    isEnabled: true,
    state: 'Idle',
    hotendTemp: 25,
    hotendTarget: 0,
    bedTemp: 25,
    bedTarget: 0,
    progress: 0,
    fileName: null,
    cameraStreamUrl: null,
    cameraSnapshotUrl: null,
    obicoEnabled: false,
    obicoServerId: null,
    ...overrides,
  } as Printer;
}

function emitFailureDetected(event: FailureDetectionEvent) {
  failureDetectionListeners.forEach(listener => listener(event));
}

beforeEach(() => {
  failureDetectionListeners.splice(0, failureDetectionListeners.length);
  failureDetectionStatusMock = undefined;
  failureDetectionPrinterStatusMock = undefined;
  autoDispatchStatusMock = null;
  // The failure-detection alert store is module-level (#1146 item 3: one
  // SignalR handler/timer per grid, not one per card), so it persists across
  // tests in this file unless explicitly reset — otherwise a later test
  // could see a "recent failure" leftover from an earlier one that used the
  // same default printer id.
  __resetFailureDetectionAlertStoreForTests();
});

afterEach(cleanup);

// ── FailureDetectionEvent type shape test ──

describe('FailureDetectionEvent type', () => {
  it('should have the correct shape when used as an object', async () => {
    const event = {
      provider: 'Obico',
      printerId: 'abc-123',
      printerName: 'My Printer',
      jobId: 'job-1',
      confidence: 0.855,
      detectedAt: '2026-01-01T00:00:00Z',
      snapshotUrl: 'http://example.com/snapshot.jpg',
      autoPaused: true,
    } satisfies import('@/types/api').FailureDetectionEvent;

    expect(event.printerId).toBe('abc-123');
    expect(event.printerName).toBe('My Printer');
    expect(event.confidence).toBe(0.855);
    expect(event.detectedAt).toBe('2026-01-01T00:00:00Z');
    expect(event.snapshotUrl).toBe('http://example.com/snapshot.jpg');
    expect(event.autoPaused).toBe(true);
    expect(event.jobId).toBe('job-1');
  });

  it('should allow optional jobId to be undefined', () => {
    const event: FailureDetectionEvent = {
      provider: 'Obico',
      printerId: 'abc-123',
      printerName: 'Printer',
      confidence: 0.5,
      detectedAt: '2026-01-01T00:00:00Z',
      autoPaused: false,
    };

    expect(event.jobId).toBeUndefined();
  });
});

// ── ShieldIcon tests ──

describe('ShieldIcon', () => {
  // Loaded once here rather than awaited inside each test body (#1098), matching
  // the treatment the card components already get below.
  //
  // Vitest's timeout wrapper does not cancel the promise it gave up on. If an
  // `await import(...)` inside a test body exceeds the budget, Vitest fails that
  // test and runs its `afterEach` while nothing is mounted yet — then the
  // abandoned continuation resumes and calls `render(...)` during the *next*
  // test, so the next query matches two elements. Cleanup cannot prevent that,
  // because the stray render happens after cleanup has already run.
  //
  // The `vi.resetModules()` that used to sit in a `beforeEach` here is gone with
  // it: it cleared each test's evaluated-module state, so the second import
  // re-executed the module instead of reusing the first — `resetModules` clears
  // evaluation state, not Vite's transform cache. ShieldIcon is a stateless SVG,
  // so re-evaluating it changes nothing here.
  let ShieldIcon: (typeof import('@/common/components/icons/MdiIcons'))['ShieldIcon'];

  beforeAll(async () => {
    ({ ShieldIcon } = await import('@/common/components/icons/MdiIcons'));
  });

  it('renders without errors', () => {
    render(<ShieldIcon />);
    const svg = screen.getByRole('img');
    expect(svg).toBeTruthy();
  });

  it('renders with custom ariaLabel', () => {
    render(<ShieldIcon ariaLabel="ML Monitoring Active" />);
    const svg = screen.getByLabelText('ML Monitoring Active');
    expect(svg).toBeTruthy();
  });
});

function makeFailureDetectionStatus(
  printerId: string,
  printerName = 'Test Printer'
): FailureDetectionMonitorStatusDto {
  return {
    monitoringEnabled: true,
    confidenceThreshold: 0.8,
    scanIntervalSeconds: 30,
    configuredPrinterCount: 1,
    activelyMonitoredPrinterCount: 1,
    lastAnalyzedPrinterCount: 1,
    lastFailureCount: 0,
    lastScanCompletedAt: '2026-01-01T00:00:00Z',
    printers: [
      {
        printerId,
        printerName,
        state: 'monitoring',
        reason: 'Monitoring via pooled server.',
        isPrinting: true,
        detectionSource: 'pooled',
        detectionTarget: 'Primary',
        lastAnalyzedAt: '2026-01-01T00:00:00Z',
        lastOutcome: 'healthy',
        lastConfidence: 0.12,
      },
    ],
  };
}

// ── CompactPrinterCard monitoring badge tests ──

describe('CompactPrinterCard monitoring badge', () => {
  let CompactPrinterCard: (typeof import(
    '@/features/printers/components/CompactPrinterCard'
  ))['CompactPrinterCard'];

  beforeAll(async () => {
    ({ CompactPrinterCard } = await import(
      '@/features/printers/components/CompactPrinterCard'
    ));
  });

  function renderCompact(printer: Printer) {
    const onOpenFocus = vi.fn();
    render(<CompactPrinterCard printer={printer} onOpenFocus={onOpenFocus} />, { wrapper: MemoryRouter });
    return onOpenFocus;
  }

  it('shows guarding badge when printer is actively monitored', () => {
    const printer = makePrinter({
      obicoEnabled: true,
      state: 'Printing',
      isOnline: true,
    });
    failureDetectionStatusMock = makeFailureDetectionStatus(printer.id, printer.name);

    const onOpenFocus = renderCompact(printer);
    const shield = screen.getByRole('button', { name: /open failure detection details/i });
    expect(shield).toContainElement(screen.getByLabelText('Failure detection guarding'));
    expect(shield).toHaveAttribute('title', expect.stringContaining('Guarding'));
    fireEvent.click(shield);
    expect(screen.getByRole('dialog', { name: 'Failure detection details' })).toHaveTextContent('Guarding');
    expect(onOpenFocus).not.toHaveBeenCalled();
  });

  it('does NOT show guarding badge when printer does not have Obico monitoring enabled', () => {
    const printer = makePrinter({
      obicoEnabled: false,
      state: 'Printing',
      isOnline: true,
    });

    renderCompact(printer);
    expect(screen.queryByLabelText('Failure detection guarding')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: /open failure detection details/i })).toHaveAttribute('title', expect.stringContaining('Off'));
  });

  it('shows a ready badge when monitoring is enabled but the printer is idle', () => {
    const printer = makePrinter({
      obicoEnabled: true,
      state: 'Idle',
      isOnline: true,
    });
    failureDetectionStatusMock = {
      ...makeFailureDetectionStatus(printer.id, printer.name),
      activelyMonitoredPrinterCount: 0,
      printers: [
        {
          ...makeFailureDetectionStatus(printer.id, printer.name).printers[0],
          state: 'idle',
          isPrinting: false,
          reason: 'Printer is not actively printing.',
          lastOutcome: 'none',
          lastAnalyzedAt: undefined,
        },
      ],
    };

    renderCompact(printer);

    // Icon-only badge, no inline text
    expect(screen.queryByText('Ready')).not.toBeInTheDocument();
    // Button should exist with tooltip showing "Ready"
    expect(screen.getByRole('button', { name: /open failure detection details/i })).toHaveAttribute('title', expect.stringContaining('Ready'));
  });

  it('keeps the detection shield available alongside a Pending ready bed-clear action', () => {
    const printer = makePrinter({
      state: 'Idle',
      isOnline: true,
    });
    autoDispatchStatusMock = {
      printerId: printer.id,
      printerName: printer.name,
      enabled: true,
      isReady: false,
      queueDepth: 2,
      readyGateChecks: [],
      state: 'PendingReady',
      bedPreConfirmed: false,
    };

    renderCompact(printer);
    expect(screen.getByRole('button', { name: 'Mark bed clear' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /open failure detection details/i })).toBeInTheDocument();
  });

  it('shows the bed-clear action when the bulk status row exposes a failed bed-clear gate even if state is stale', () => {
    const printer = makePrinter({
      state: 'Idle',
      isOnline: true,
    });
    autoDispatchStatusMock = {
      printerId: printer.id,
      printerName: printer.name,
      enabled: true,
      isReady: false,
      queueDepth: 2,
      readyGateChecks: [
        {
          name: 'Bed Clear Confirmed',
          passed: false,
          message: 'Waiting for operator to confirm bed is clear',
          checkedAt: '2026-03-25T00:00:00Z',
        },
      ],
      attentionMessage: 'Print completed. 2 queued jobs are blocked until you clear the bed and confirm ready.',
      state: 'None',
      bedPreConfirmed: false,
    };

    renderCompact(printer);
    expect(screen.getByRole('link', { name: /Test Printer, Pending ready/i })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Mark bed clear' })).toBeInTheDocument();
  });

  it('does not show attention on the camera preview while a dispatched print is starting', () => {
    const printer = makePrinter({
      state: 'Starting...',
      isOnline: true,
      obicoEnabled: true,
      cameraSnapshotUrl: 'http://printer.local/webcam/?action=snapshot',
    });

    failureDetectionPrinterStatusMock = {
      printerId: printer.id,
      printerName: printer.name,
      state: 'error',
      reason: 'Failed to contact Obico ML service.',
      isPrinting: true,
      detectionSource: 'global',
      lastOutcome: 'error',
      lastAnalyzedAt: '2026-01-01T00:00:00Z',
    };

    renderCompact(printer);

    fireEvent.click(screen.getByRole('button', { name: 'Show camera preview' }));

    expect(screen.getByTestId('camera-preview')).toBeInTheDocument();
    expect(screen.queryByText('Attention')).not.toBeInTheDocument();
    expect(screen.queryByText(/Needs attention/)).not.toBeInTheDocument();
  });

  it('opens advisory details rather than navigating or editing when monitoring needs setup', () => {
    const printer = makePrinter({ obicoEnabled: true, state: 'Printing' });
    failureDetectionPrinterStatusMock = {
      ...makeFailureDetectionStatus(printer.id).printers[0], state: 'misconfigured', reason: 'Snapshot unavailable',
    };
    const onOpenFocus = renderCompact(printer);
    fireEvent.click(screen.getByRole('button', { name: 'Review detection' }));
    expect(screen.getByRole('dialog', { name: 'Failure detection details' })).toHaveTextContent('Needs setup');
    expect(onOpenFocus).not.toHaveBeenCalled();
  });

  it('offers Review detection after a matching event and preserves its confidence and snapshot in the dialog', () => {
    const printer = makePrinter({
      obicoEnabled: true,
      state: 'Printing',
      isOnline: true,
    });

    const onOpenFocus = renderCompact(printer);

    act(() => {
      emitFailureDetected({
        provider: 'Obico',
        printerId: printer.id,
        printerName: printer.name,
        confidence: 0.87,
        detectedAt: '2026-01-01T00:00:00Z',
        autoPaused: false,
        snapshotUrl: 'http://example.com/snapshot.jpg',
      });
    });

    fireEvent.click(screen.getByRole('button', { name: 'Review detection' }));
    const dialog = within(screen.getByRole('dialog', { name: 'Failure detection details' }));
    expect(dialog.getByText('Obico · 87% confidence')).toBeInTheDocument();
    expect(dialog.getByText('Review required')).toBeInTheDocument();
    expect(dialog.getByRole('link', { name: /^Open incident snapshot/ })).toHaveAttribute('href', 'http://example.com/snapshot.jpg');
    expect(onOpenFocus).not.toHaveBeenCalled();
  });
});

// ── DetailedPrinterCard monitoring badge tests ──

describe('DetailedPrinterCard monitoring badge', () => {
  let DetailedPrinterCard: (typeof import(
    '@/features/printers/components/DetailedPrinterCard'
  ))['DetailedPrinterCard'];

  beforeAll(async () => {
    ({ DetailedPrinterCard } = await import(
      '@/features/printers/components/DetailedPrinterCard'
    ));
  });

  it('shows guarding badge when printer is actively monitored', () => {
    const printer = makePrinter({
      obicoEnabled: true,
      state: 'Printing',
      isOnline: true,
    });
    failureDetectionStatusMock = makeFailureDetectionStatus(printer.id, printer.name);

    render(
      <DetailedPrinterCard
        printer={printer}
      />
    );

    // Summary widget shows "Guarding" text; shield badge is icon-only with aria label
    expect(screen.getAllByText('Guarding').length).toBeGreaterThanOrEqual(1);
    // Shield icon with proper aria label should be present
    expect(screen.getByLabelText('Failure detection guarding')).toBeTruthy();
    // Button should exist with tooltip
    expect(screen.getByRole('button', { name: /open failure detection details/i })).toHaveAttribute('title', expect.stringContaining('Guarding'));
  });

  it('does NOT show guarding badge when printer does not have Obico monitoring enabled', () => {
    const printer = makePrinter({
      obicoEnabled: false,
      state: 'Printing',
      isOnline: true,
    });

    render(
      <DetailedPrinterCard
        printer={printer}
      />
    );

    expect(screen.queryByText('Guarding')).toBeNull();
  });

  it('shows a detailed failure operations panel when a matching failure event arrives', () => {
    const printer = makePrinter({
      obicoEnabled: true,
      state: 'Printing',
      isOnline: true,
    });

    render(
      <DetailedPrinterCard
        printer={printer}
      />
    );

    act(() => {
      emitFailureDetected({
        provider: 'Obico',
        printerId: printer.id,
        printerName: printer.name,
        confidence: 0.91,
        detectedAt: '2026-01-01T00:00:00Z',
        autoPaused: false,
        snapshotUrl: 'http://example.com/snapshot.jpg',
      });
    });

    expect(screen.getByText('Review required')).toBeTruthy();
    expect(screen.queryByText('1 incident')).not.toBeInTheDocument();
    expect(
      screen.getByText(
        /Check the live camera/
      )
    ).toBeTruthy();
    expect(screen.getByRole('link', { name: /snapshot/i })).toHaveAttribute(
      'href',
      'http://example.com/snapshot.jpg'
    );
  });
});
