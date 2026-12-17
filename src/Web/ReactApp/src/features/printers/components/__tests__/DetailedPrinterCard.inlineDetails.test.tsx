import '@testing-library/jest-dom';
import React from 'react';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { describe, it, expect, vi, beforeEach } from 'vitest';
import { toast } from 'sonner';
import {
  PrinterBackend,
  type Printer,
  type PrintJobObjectDto,
  type PrintJobObjectListDto,
} from '@/types/api';

vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission: () => true }) }));

// Regression coverage for #1584: detailed print cards must show the same
// level of print detail previously only available behind the "Open details
// sidebar" action, and that action must be removed from the detailed card.

const usePrinterDetailsMock = vi.hoisted(() => vi.fn(() => ({ data: undefined, isLoading: false })));
const useSpoolmanConfiguredMock = vi.hoisted(() => vi.fn(() => ({ ready: true })));
interface PrintJobObjectsHookResult {
  data: PrintJobObjectListDto | undefined;
  isError?: boolean;
  error?: { statusCode: number };
  isLoading: boolean;
  isFetching: boolean;
  refetch: () => void;
}

const usePrintJobObjectsMock = vi.hoisted(() =>
  vi.fn<() => PrintJobObjectsHookResult>(() => ({
    data: undefined,
    isLoading: false,
    isFetching: false,
    refetch: vi.fn(),
  }))
);
const useQueryMock = vi.hoisted(() => vi.fn());
const excludePrintJobObjectMock = vi.hoisted(() => vi.fn());
const getPrinterVersionInfoMock = vi.hoisted(() => vi.fn());
const setQueryDataMock = vi.hoisted(() => vi.fn());
const useAutoDispatchStatusMock = vi.hoisted(() => vi.fn(() => ({
  data: { enabled: false, dispatchStateETag: 'dispatch-etag', printerETag: 'printer-etag' },
  isLoading: false,
})));
const setAutoDispatchEnabledMock = vi.hoisted(() => vi.fn());
const autoDispatchMutation = vi.hoisted(() => ({ isPending: false }));

vi.mock('@/common/hooks/useApi', () => ({
  usePrinterDetails: usePrinterDetailsMock,
  usePrintJobObjects: usePrintJobObjectsMock,
  queryKeys: { printJobObjects: (printerId: string) => ['printJobObjects', printerId] },
}));

vi.mock('@/common/hooks/useSpoolmanConfigured', () => ({
  useSpoolmanConfigured: useSpoolmanConfiguredMock,
}));

vi.mock('@/services/maintenanceService', () => ({
  maintenanceService: { getPrinterStatistics: vi.fn() },
}));

vi.mock('@/services/api', () => ({
  apiClient: {
    getPrinterVersionInfo: getPrinterVersionInfoMock,
    excludePrintJobObject: excludePrintJobObjectMock,
  },
}));

// The real useMutation actually invokes mutationFn/onSuccess/onError, so this fake
// preserves that contract instead of stubbing `mutate` to a bare spy — otherwise a
// regression like #1651 (a mutation quietly writing to the wrong cache key, or never
// calling the API with the right options) would not be caught by any test using it.
const useMutationMock = vi.hoisted(() =>
  vi.fn(
    (options: {
      mutationFn: (arg?: unknown) => unknown;
      onSuccess?: (data: unknown, arg?: unknown) => void;
      onError?: (error: unknown) => void;
    }) => ({
      mutate: (arg?: unknown) => {
        const result = options.mutationFn(arg);
        Promise.resolve(result).then(
          (data) => options.onSuccess?.(data, arg),
          (error) => options.onError?.(error)
        );
      },
      mutateAsync: async (arg?: unknown) => {
        try {
          const data = await options.mutationFn(arg);
          await options.onSuccess?.(data, arg);
          return data;
        } catch (error) {
          await options.onError?.(error);
          throw error;
        }
      },
      isPending: false,
    })
  )
);

vi.mock('@tanstack/react-query', () => ({
  useIsMutating: () => 0,
  useQueryClient: () => ({
    getQueryCache: () => ({ find: vi.fn(), subscribe: () => vi.fn() }),
    invalidateQueries: vi.fn(), setQueryData: setQueryDataMock,
  }),
  useQuery: useQueryMock,
  useMutation: useMutationMock,
}));

vi.mock('@/features/printers/hooks/useAutoDispatch', () => ({
  useAutoDispatchStatus: useAutoDispatchStatusMock,
  usePrinterBedClear: () => ({ data: undefined }),
  useMarkPrinterBedClear: () => ({ mutate: vi.fn(), isPending: false }),
  useSetAutoDispatchEnabled: () => ({
    mutateAsync: setAutoDispatchEnabledMock,
    isPending: autoDispatchMutation.isPending,
  }),
}));

vi.mock('@/services/assetService', () => ({
  assetService: {
    getCoverImageUrl: (manufacturer: string, model: string) => `/covers/${manufacturer}/${model}.png`,
    getFallbackImageUrl: () => '/assets/printers/generic-corexy.svg',
  },
}));

vi.mock('@/features/printers/hooks/useFailureDetectionAlert', () => ({
  useFailureDetectionAlert: () => ({ event: undefined, recentEvents: [] }),
}));

vi.mock('@/features/printers/hooks/usePrinterFailureDetectionStatus', () => ({
  usePrinterFailureDetectionStatus: () => ({ printerStatus: undefined, data: undefined, isLoading: false }),
}));

vi.mock('@/features/printers/hooks/useFailureDetectionPolling', () => ({
  useFailureDetectionPollingEnabled: () => false,
}));

vi.mock('@/features/filament-coverage/components/FilamentCoverageBreakdown', () => ({
  FilamentCoverageBreakdown: () => null,
}));

vi.mock('@/features/printers/components/PrinterHistoryModal', () => ({ PrinterHistoryModal: () => null }));
vi.mock('@/features/printers/components/PrinterFilesModal', () => ({ PrinterFilesModal: () => null }));
vi.mock('@/features/printers/components/SpoolPickerModal', () => ({ SpoolPickerModal: () => null }));
vi.mock('@/features/printers/components/MaterialLoadout', () => ({
  MaterialLoadout: () => <div data-testid="material-loadout" />,
}));
vi.mock('@/features/printers/components/TemperatureControlSection', () => ({
  TemperatureControlSection: ({ showHeading }: { showHeading?: boolean }) => (
    <div data-testid="temp-section" data-show-heading={String(showHeading !== false)} />
  ),
}));
vi.mock('@/features/printers/components/MovementControlSection', () => ({
  MovementControlSection: ({ rightContent }: { rightContent?: React.ReactNode }) => (
    <div data-testid="movement-section">{rightContent}</div>
  ),
}));
vi.mock('@/features/printers/components/PrinterActionBar', () => ({ PrinterActionBar: () => <div data-testid="action-bar" /> }));
vi.mock('@/features/printers/components/BedClearBanner', () => ({ BedClearBanner: () => null }));
vi.mock('@/features/printers/components/PrintProgressBar', () => ({
  PrintProgressBar: ({ showInactiveState }: { showInactiveState?: boolean }) => (
    <div data-testid="print-progress" data-show-inactive-state={String(!!showInactiveState)} />
  ),
}));
vi.mock('@/features/printers/components/EstimatedCompletionBadge', () => ({
  EstimatedCompletionBadge: ({ reserveSpace }: { reserveSpace?: boolean }) => (
    <div data-testid="estimated-completion" data-reserve-space={String(!!reserveSpace)} />
  ),
}));
vi.mock('@/features/printers/components/FailureDetectionBadge', () => ({ FailureDetectionBadge: () => null }));
vi.mock('@/features/printers/components/FailureDetectionMonitoringBadge', () => ({ FailureDetectionMonitoringBadge: () => null }));
vi.mock('@/features/printers/components/FailureDetectionMonitoringSummary', () => ({ FailureDetectionMonitoringSummary: () => null }));
vi.mock('@/features/printers/components/OfflineTroubleshootingGuide', () => ({ OfflineTroubleshootingGuide: () => null }));
vi.mock('@/features/printers/components/PrinterCameraPreview', () => ({ PrinterCameraPreview: () => <div data-testid="camera-preview" /> }));
vi.mock('sonner', () => ({ toast: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn(), dismiss: vi.fn() } }));

import { DetailedPrinterCard } from '../DetailedPrinterCard';

function makePrinter(overrides: Partial<Printer> = {}): Printer {
  return {
    id: 'printer-1',
    name: 'Printer 1',
    backend: PrinterBackend.Moonraker,
    backendUrl: 'http://printer-1.local',
    frontendUrl: 'http://printer-1.local',
    isOnline: true,
    isEnabled: true,
    isReachable: true,
    state: 'Printing',
    progress: 42,
    ...overrides,
  } as Printer;
}

function makeObject(overrides: Partial<PrintJobObjectDto> = {}): PrintJobObjectDto {
  return {
    name: 'part_1',
    isCurrent: false,
    isExcluded: false,
    ...overrides,
  } as PrintJobObjectDto;
}

describe('DetailedPrinterCard inline details (#1584)', () => {
  it('does not display the configured bed type in detailed cards', () => {
    render(<DetailedPrinterCard printer={makePrinter({
      bedTypeId: 'textured',
      bedTypeName: 'Textured PEI',
      bedTypeColor: '#abcdef',
    })} />);

    expect(screen.getByText('Printer 1')).toBeInTheDocument();
    expect(screen.queryByText('Textured PEI')).not.toBeInTheDocument();
    expect(screen.queryByTitle(/bed type/i)).not.toBeInTheDocument();
  });

  beforeEach(() => {
    useAutoDispatchStatusMock.mockReturnValue({
      data: { enabled: false, dispatchStateETag: 'dispatch-etag', printerETag: 'printer-etag' },
      isLoading: false,
    });
    setAutoDispatchEnabledMock.mockReset();
    setAutoDispatchEnabledMock.mockResolvedValue(undefined);
    autoDispatchMutation.isPending = false;
    usePrinterDetailsMock.mockClear();
    usePrinterDetailsMock.mockReturnValue({ data: undefined, isLoading: false });
    useSpoolmanConfiguredMock.mockReturnValue({ ready: true });
    usePrintJobObjectsMock.mockReturnValue({ data: undefined, isLoading: false, isFetching: false, refetch: vi.fn() });
    excludePrintJobObjectMock.mockClear();
    excludePrintJobObjectMock.mockResolvedValue({ success: true });
    vi.mocked(toast.warning).mockClear();
    getPrinterVersionInfoMock.mockClear();
    getPrinterVersionInfoMock.mockResolvedValue({
      firmwareVersion: '9.9.9',
      backendVersion: '9.9.9',
      apiVersion: '9.9.9',
      supported: true,
      message: '',
    });
    setQueryDataMock.mockClear();

    useQueryMock.mockImplementation(({ queryKey, enabled }: { queryKey: unknown[]; enabled?: boolean }) => {
      if (queryKey[0] === 'printerStatistics') {
        return enabled
          ? {
              data: {
                totalPrintHours: 12.5,
                totalFilamentUsedGrams: 2500,
                totalJobsCompleted: 10,
                totalJobsFailed: 1,
                lastSyncTime: '2024-01-01T00:00:00.000Z',
              },
              isLoading: false,
              isFetching: false,
              refetch: vi.fn(),
            }
          : { data: undefined, isLoading: false, isFetching: false, refetch: vi.fn() };
      }
      if (queryKey[0] === 'printerVersion') {
        return enabled
          ? {
              data: {
                firmwareVersion: '1.2.3',
                backendVersion: '4.5.6',
                apiVersion: '7.8.9',
                supported: true,
                message: '',
              },
              isLoading: false,
              isFetching: false,
              refetch: vi.fn(),
            }
          : { data: undefined, isLoading: false, isFetching: false, refetch: vi.fn() };
      }
      return { data: undefined, isLoading: false, isFetching: false, refetch: vi.fn() };
    });
  });

  it('uses the unified Temperatures heading instead of a duplicate legacy heading', () => {
    render(<DetailedPrinterCard printer={makePrinter()} />);

    expect(screen.getByTestId('temp-section')).toHaveAttribute('data-show-heading', 'false');
    expect(screen.getAllByText('Temperatures')).toHaveLength(1);
  });

  it('renders the model cover and identity before progress, with a decorative image', () => {
    render(<DetailedPrinterCard printer={makePrinter({ manufacturerName: 'Prusa', modelName: 'MK4' })} />);

    const imageRow = screen.getByTestId('detailed-printer-image');
    const image = imageRow.querySelector('img');
    expect(image).toHaveAttribute('src', '/covers/Prusa/MK4.png');
    expect(image).toHaveAttribute('alt', '');
    expect(screen.getByText('MK4')).toBeInTheDocument();
    expect(screen.getByText('Prusa')).toBeInTheDocument();
    expect(imageRow.compareDocumentPosition(screen.getByTestId('print-progress')) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('falls back after a cover error and retries when the printer model changes', () => {
    const { rerender } = render(
      <DetailedPrinterCard printer={makePrinter({ manufacturerName: 'Prusa', modelName: 'MK4' })} />,
    );
    const image = screen.getByTestId('detailed-printer-image').querySelector('img');
    if (!image) throw new Error('Printer image not rendered');
    fireEvent.error(image);
    expect(image).toHaveAttribute('src', '/assets/printers/generic-corexy.svg');

    rerender(<DetailedPrinterCard printer={makePrinter({ manufacturerName: 'Bambu Lab', modelName: 'P1S' })} />);
    expect(screen.getByTestId('detailed-printer-image').querySelector('img'))
      .toHaveAttribute('src', '/covers/Bambu Lab/P1S.png');
  });

  it('uses the generic printer image without a linked model', () => {
    render(<DetailedPrinterCard printer={makePrinter()} />);
    expect(screen.getByTestId('detailed-printer-image').querySelector('img'))
      .toHaveAttribute('src', '/assets/printers/generic-corexy.svg');
  });

  it.each([true, false])('matches the compact auto-dispatch visual and toggle contract when enabled=%s', async (enabled) => {
    useAutoDispatchStatusMock.mockReturnValue({
      data: { enabled, dispatchStateETag: 'dispatch-etag', printerETag: 'printer-etag' },
      isLoading: false,
    });
    render(<DetailedPrinterCard printer={makePrinter()} />);

    const button = screen.getByRole('button', { name: 'Toggle auto-dispatch for Printer 1' });
    expect(button).toHaveAttribute('aria-pressed', String(enabled));
    expect(button).toHaveAttribute('title', enabled ? 'Auto-dispatch enabled' : 'Auto-dispatch disabled');
    expect(button).not.toHaveClass('bg-pf-accent-bg');
    expect(button).toHaveClass(enabled ? 'text-pf-accent' : 'text-pf-text-secondary');
    expect(button.querySelector('svg')).toHaveAttribute('fill', enabled ? 'currentColor' : 'none');

    fireEvent.click(button);
    await waitFor(() => expect(setAutoDispatchEnabledMock).toHaveBeenCalledWith({
      printerId: 'printer-1',
      enabled: !enabled,
      dispatchStateETag: 'dispatch-etag',
      printerETag: 'printer-etag',
    }));
  });

  it('disables auto-dispatch while a change is pending', () => {
    autoDispatchMutation.isPending = true;
    render(<DetailedPrinterCard printer={makePrinter()} />);

    const button = screen.getByRole('button', { name: 'Toggle auto-dispatch for Printer 1' });
    expect(button).toBeDisabled();
    fireEvent.click(button);
    expect(setAutoDispatchEnabledMock).not.toHaveBeenCalled();
  });

  it('does not render an Open details sidebar action', () => {
    render(<DetailedPrinterCard printer={makePrinter()} />);

    expect(screen.queryByRole('button', { name: /open details sidebar/i })).not.toBeInTheDocument();
    expect(screen.queryByTitle(/open details sidebar/i)).not.toBeInTheDocument();
  });

  it('keeps Statistics and Version in the sidebar only, without fetching them for the card', () => {
    render(<DetailedPrinterCard printer={makePrinter()} />);

    expect(screen.queryByText('Statistics')).not.toBeInTheDocument();
    expect(screen.queryByText('Version')).not.toBeInTheDocument();
    expect(useQueryMock.mock.calls.some(([options]) =>
      ['printerStatistics', 'printerVersion'].includes((options as { queryKey: unknown[] }).queryKey[0] as string),
    )).toBe(false);
    expect(getPrinterVersionInfoMock).not.toHaveBeenCalled();
  });

  it('places the printer actions beside the cover instead of in their own row', () => {
    render(<DetailedPrinterCard printer={makePrinter()} />);

    const imageRow = screen.getByTestId('detailed-printer-image');
    const toolbar = screen.getByRole('toolbar', { name: 'Printer actions' });
    expect(toolbar.parentElement).toBe(imageRow.parentElement);
    expect(toolbar).toHaveClass('grid-cols-[repeat(2,2.75rem)]');
    expect(within(toolbar).getByRole('button', { name: 'Edit details' })).toBeInTheDocument();
    expect(within(toolbar).getByRole('button', { name: 'Toggle auto-dispatch for Printer 1' })).toBeInTheDocument();
  });

  it('shows the same idle progress copy and reserved ETA row as the compact card', () => {
    render(<DetailedPrinterCard printer={makePrinter({ state: 'Idle' } as Partial<Printer>)} />);

    expect(screen.getByTestId('print-progress')).toHaveAttribute('data-show-inactive-state', 'true');
    expect(screen.getByTestId('estimated-completion')).toHaveAttribute('data-reserve-space', 'true');
  });

  it('renders the Objects section as counts and one Skip object entry that opens the plate-map dialog', async () => {
    usePrintJobObjectsMock.mockReturnValue({
      data: {
        printerId: 'printer-1',
        jobName: 'parts.gcode',
        objects: [makeObject({ name: 'part_1' }), makeObject({ name: 'part_2', isCurrent: true })],
      },
      isLoading: false,
      isFetching: false,
      refetch: vi.fn(),
    });

    const printer = makePrinter({ state: 'Printing', jobName: 'parts.gcode' } as Partial<Printer>);

    render(
      <DetailedPrinterCard
        printer={printer}
        backendCapabilities={{ supportsObjectExclusion: true } as unknown as Parameters<typeof DetailedPrinterCard>[0]['backendCapabilities']}
      />
    );

    expect(screen.getByText('Objects')).toBeInTheDocument();
    expect(screen.getByTestId('skip-object-counts')).toHaveTextContent('2 objects');
    expect(screen.queryByRole('button', { name: /^Skip object part_/ })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Refresh print objects' })).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Skip object…' }));
    const dialog = within(screen.getByRole('dialog', { name: 'Skip object' }));
    fireEvent.click(dialog.getByRole('option', { name: /part_1/ }));
    expect(excludePrintJobObjectMock).not.toHaveBeenCalled();
    fireEvent.click(dialog.getByRole('button', { name: 'Skip object' }));

    await waitFor(() => expect(excludePrintJobObjectMock).toHaveBeenCalledWith('printer-1', { name: 'part_1', jobName: 'parts.gcode' }));
  });
  it.each([401, 403, 404])('dismisses the choice and hides cached parts after visibility is lost (%i)', statusCode => {
    const data = { printerId: 'printer-1', jobName: 'parts.gcode', objects: [makeObject({ name: 'part_1' })] };
    const snapshot = { data, isLoading: false, isFetching: false, refetch: vi.fn() };
    usePrintJobObjectsMock.mockReturnValue(snapshot);
    const printer = makePrinter({ state: 'Printing', jobName: 'parts.gcode' } as Partial<Printer>);
    const capabilities = { supportsObjectExclusion: true } as Parameters<typeof DetailedPrinterCard>[0]['backendCapabilities'];
    const { rerender } = render(<DetailedPrinterCard printer={printer} backendCapabilities={capabilities} />);
    fireEvent.click(screen.getByRole('button', { name: 'Skip object…' }));
    fireEvent.click(screen.getByRole('option', { name: /part_1/ }));
    usePrintJobObjectsMock.mockReturnValue({ ...snapshot, isError: true, error: { statusCode } });
    rerender(<DetailedPrinterCard printer={{ ...printer }} backendCapabilities={capabilities} />);
    expect(screen.queryByRole('dialog', { name: 'Skip object' })).toBeNull();
    expect(screen.queryByTestId('skip-object-counts')).toBeNull();
    expect(excludePrintJobObjectMock).not.toHaveBeenCalled();
    expect(toast.warning).toHaveBeenCalledExactlyOnceWith(
      'Could not load the current print objects. Nothing was skipped.', { id: 'skip-object-changed-printer-1' },
    );

    vi.mocked(toast.dismiss).mockClear();
    usePrintJobObjectsMock.mockReturnValue(snapshot);
    rerender(<DetailedPrinterCard printer={{ ...printer }} backendCapabilities={capabilities} />);
    fireEvent.click(screen.getByRole('button', { name: 'Skip object…' }));
    expect(toast.dismiss).toHaveBeenCalledExactlyOnceWith('skip-object-changed-printer-1');
  });

  it('does not claim nothing was skipped when a sent command has an unknown outcome', async () => {
    usePrintJobObjectsMock.mockReturnValue({
      data: { printerId: 'printer-1', jobName: 'parts.gcode', objects: [makeObject({ name: 'part_1' })] },
      isLoading: false, isFetching: false, refetch: vi.fn(),
    });
    excludePrintJobObjectMock.mockRejectedValueOnce(new Error('Printer outcome unknown'));
    const printer = makePrinter({ state: 'Printing', jobName: 'parts.gcode' } as Partial<Printer>);
    const capabilities = { supportsObjectExclusion: true } as Parameters<typeof DetailedPrinterCard>[0]['backendCapabilities'];
    render(<DetailedPrinterCard printer={printer} backendCapabilities={capabilities} />);
    fireEvent.click(screen.getByRole('button', { name: 'Skip object…' }));
    fireEvent.click(screen.getByRole('option', { name: /part_1/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Skip object' }));
    await waitFor(() => expect(toast.error).toHaveBeenCalledWith('Printer outcome unknown'));
    expect(excludePrintJobObjectMock).toHaveBeenCalledOnce();
    expect(toast.warning).not.toHaveBeenCalled();
  });

  it('does not render the Print Objects section when the backend does not support object exclusion', () => {
    render(
      <DetailedPrinterCard
        printer={makePrinter()}
        backendCapabilities={{ supportsObjectExclusion: false } as unknown as Parameters<typeof DetailedPrinterCard>[0]['backendCapabilities']}
      />
    );

    expect(screen.queryByText('Objects')).not.toBeInTheDocument();
  });

  it.each([
    ['Idle', true],
    ['Offline', false],
    ['Error', true],
    ['Complete', true],
    ['Printing', false],
    ['Paused', false],
  ])('omits the Objects section and inactive-print copy when the printer is %s (online: %s)', (state, isOnline) => {
    usePrintJobObjectsMock.mockReturnValue({
      data: { printerId: 'printer-1', objects: [makeObject({ name: 'stale_part' })] },
      isLoading: false,
      isFetching: false,
      refetch: vi.fn(),
    });

    render(
      <DetailedPrinterCard
        printer={makePrinter({ state, isOnline } as Partial<Printer>)}
        backendCapabilities={{ supportsObjectExclusion: true } as unknown as Parameters<typeof DetailedPrinterCard>[0]['backendCapabilities']}
      />
    );

    expect(screen.queryByText('Objects')).not.toBeInTheDocument();
    expect(screen.queryByText('stale_part')).not.toBeInTheDocument();
    expect(screen.queryByText(/Object skipping is available/)).not.toBeInTheDocument();
  });

  it('keeps the Objects section for a paused active print', () => {
    usePrintJobObjectsMock.mockReturnValue({
      data: { printerId: 'printer-1', jobName: 'parts.gcode', objects: [makeObject({ name: 'part_1' })] },
      isLoading: false,
      isFetching: false,
      refetch: vi.fn(),
    });

    render(
      <DetailedPrinterCard
        printer={makePrinter({ state: 'Paused', jobName: 'parts.gcode' } as Partial<Printer>)}
        backendCapabilities={{ supportsObjectExclusion: true } as unknown as Parameters<typeof DetailedPrinterCard>[0]['backendCapabilities']}
      />
    );

    expect(screen.getByText('Objects')).toBeInTheDocument();
    expect(screen.getByTestId('skip-object-counts')).toHaveTextContent('1 object');
    expect(screen.getByRole('button', { name: 'Skip object…' })).not.toHaveAttribute('aria-disabled');
  });

  it('drops a pending skip confirmation when the active print ends', async () => {
    usePrintJobObjectsMock.mockReturnValue({
      data: { printerId: 'printer-1', jobName: 'parts.gcode', objects: [makeObject({ name: 'part_1' })] },
      isLoading: false,
      isFetching: false,
      refetch: vi.fn(),
    });
    const capabilities = { supportsObjectExclusion: true } as unknown as Parameters<typeof DetailedPrinterCard>[0]['backendCapabilities'];
    const card = (state: string) => (
      <DetailedPrinterCard printer={makePrinter({ state, jobName: 'parts.gcode' } as Partial<Printer>)} backendCapabilities={capabilities} />
    );

    const { rerender } = render(card('Printing'));
    fireEvent.click(screen.getByRole('button', { name: 'Skip object…' }));
    fireEvent.click(within(screen.getByRole('dialog', { name: 'Skip object' })).getByRole('option', { name: /part_1/ }));

    rerender(card('Complete'));
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Skip object' })).not.toBeInTheDocument());
    expect(toast.warning).toHaveBeenCalledExactlyOnceWith(
      'The print changed. Nothing was skipped.', { id: 'skip-object-changed-printer-1' },
    );

    rerender(card('Printing'));
    expect(screen.queryByRole('dialog', { name: 'Skip object' })).not.toBeInTheDocument();
    expect(excludePrintJobObjectMock).not.toHaveBeenCalled();
  });
  // Regression coverage for #1698: the card's shared sections must appear in the same
  // relative order as PrinterDetailsSidebar: Objects, Move, Temperature, Materials.
  // (Statistics and Version are sidebar-only.)
  it('renders shared sections in the same relative order as the sidebar (#1698)', () => {
    usePrintJobObjectsMock.mockReturnValue({
      data: { printerId: 'printer-1', objects: [makeObject({ name: 'part_1' })] },
      isLoading: false,
      isFetching: false,
      refetch: vi.fn(),
    });

    render(
      <DetailedPrinterCard
        printer={makePrinter()}
        backendCapabilities={{ supportsObjectExclusion: true } as unknown as Parameters<typeof DetailedPrinterCard>[0]['backendCapabilities']}
      />
    );

    const precedes = (a: Element, b: Element) =>
      Boolean(a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING);

    const objects = screen.getByText('Objects');
    const move = screen.getByTestId('movement-section');
    const temperature = screen.getByTestId('temp-section');
    const materials = screen.getByText('Materials');
    expect(screen.getByRole('button', { name: /Collapse Materials/ })).toHaveAttribute('aria-expanded', 'true');

    expect(precedes(objects, move)).toBe(true);
    expect(precedes(move, temperature)).toBe(true);
    expect(precedes(temperature, materials)).toBe(true);
  });
});
