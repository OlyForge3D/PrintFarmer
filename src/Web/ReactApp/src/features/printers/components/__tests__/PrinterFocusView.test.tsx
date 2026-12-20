import { useState, type PropsWithChildren } from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { PrinterBackend, type AutoDispatchStatus, type CommandResult, type PrinterBackendCapabilitiesDto, type PrinterSensor } from '@/types/api';
import type { PrinterDisplay } from '@/common/hooks/usePrinterDisplay';
import { PrinterFocusView } from '../PrinterFocusView';
import { usePrinterTemperatureHistory } from '../../hooks/usePrinterTemperatureHistory';

const mocks = vi.hoisted(() => ({
  skip: vi.fn(), cancel: vi.fn(), pause: vi.fn(), back: vi.fn(), fileList: vi.fn(), service: vi.fn(),
  emergencyStop: vi.fn(), resume: vi.fn(), firmwareRestart: vi.fn(), warning: vi.fn(), storedHistory: vi.fn(),
  permissions: new Set<string>(), mobile: false, dispatch: undefined as AutoDispatchStatus | undefined,
  claim: false, objectsJob: 'parts/case.gcode', objects: ['left', 'right'], jobStartTime: 100, runId: 'dispatch-1',
}));
vi.mock('sonner', () => ({ toast: { warning: mocks.warning, success: vi.fn(), error: vi.fn(), dismiss: vi.fn() } }));
vi.mock('@/services/api', () => ({ apiClient: {
  get: vi.fn().mockResolvedValue({ data: { printerControlMode: 'Guided' } }),
  excludePrintJobObject: mocks.skip, cancelPrint: mocks.cancel, pausePrint: mocks.pause,
  emergencyStop: mocks.emergencyStop, resumePrint: mocks.resume, firmwareRestart: mocks.firmwareRestart,
  getPrinterTemperatureHistory: mocks.storedHistory,
} }));
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission: (_: string, operation: string) => mocks.permissions.has(operation) }) }));
vi.mock('@/common/hooks/useMediaQuery', () => ({ useIsMobileBreakpoint: () => mocks.mobile }));
vi.mock('@/common/hooks/useApi', () => ({
  queryKeys: { printJobObjects: (id: string) => ['objects', id] },
  usePrintJobObjects: () => ({ data: { printerId: 'p', jobName: mocks.objectsJob, jobStartTime: mocks.jobStartTime, runId: mocks.runId, objects: mocks.objects.map(name => ({ name })) } }),
}));
vi.mock('@/features/printers/hooks/usePrinterMenuActions', () => ({
  usePrinterMenuActions: () => ({ items: [{ id: 'files', label: 'Files', onSelect: mocks.fileList }], toggleService: mocks.service }),
}));
vi.mock('@/features/printers/hooks/useAutoDispatch', () => ({
  useAutoDispatchStatus: () => ({ data: mocks.dispatch }), useSkipNextJob: () => ({}), useCancelAutoDispatch: () => ({}),
}));
vi.mock('@/features/printers/hooks/useBedClearReadyFlow', () => ({
  useBedClearReadyFlow: () => ({ confirmation: {}, markBedClear: {} }),
}));
vi.mock('@/features/queue/hooks/useDispatchReconciliation', () => ({
  useStuckDispatchClaim: () => mocks.claim ? { printerName: 'North', dispatchAttemptId: 'attempt' } : undefined,
}));
vi.mock('@/features/queue/components/DispatchRecoveryDialog', () => ({
  DispatchRecoveryDialog: ({ isOpen }: { isOpen: boolean }) => isOpen ? <div role="dialog">Review the unconfirmed start</div> : null,
}));
vi.mock('@/features/printers/hooks/useFailureDetectionAlert', () => ({ useFailureDetectionAlert: () => ({ recentEvents: [] }) }));
vi.mock('@/features/printers/hooks/useFailureDetectionPolling', () => ({ useFailureDetectionPollingEnabled: () => false }));
vi.mock('@/features/printers/hooks/usePrinterFailureDetectionStatus', () => ({ usePrinterFailureDetectionStatus: () => ({}) }));
vi.mock('@/features/printers/components/FailureDetectionStatusModal', () => ({
  FailureDetectionStatusModal: ({ isOpen }: { isOpen: boolean }) => isOpen ? <div role="dialog">Detection details</div> : null,
}));
vi.mock('@/features/printers/components/PrinterCameraPreview', () => ({
  PrinterCameraPreview: ({ density = 'default' }: { density?: string }) => <p>Camera density: {density}</p>,
}));
vi.mock('@/features/printers/components/PrinterJobThumbnail', () => ({ PrinterJobThumbnail: () => <p>Reported model thumbnail</p> }));

const observedAtUtc = new Date().toISOString();
const printer: PrinterDisplay = {
  id: 'p', name: 'North', modelName: 'MK4', ipAddress: '192.0.2.1', backend: PrinterBackend.Moonraker, backendUrl: 'test',
  state: 'Printing', isOnline: true, isEnabled: true, isRealtimeStatus: true, signalRStatus: undefined,
  fileName: 'case.gcode', jobName: 'parts/case.gcode', progress: 42, currentLayer: 118, totalLayers: 281,
  printTimeLeftSeconds: 3780, hotendTemp: 247.8, hotendObservedAtUtc: observedAtUtc, bedTemp: 80.4, bedObservedAtUtc: observedAtUtc,
};
const capabilities: PrinterBackendCapabilitiesDto = {
  printerId: printer.id, printerName: printer.name, backend: printer.backend, supportsCamera: true,
  supportsFileDownload: true, supportsFileList: true, supportsFileUpload: false, supportsStartPrint: true,
  supportsControlOperations: true, supportsFileMetadata: true, supportsMovement: true,
  supportsTemperatureControl: false, supportsPrinterInformation: true, supportsHistory: false,
  supportsFilamentControl: false, supportsObjectExclusion: true,
};
function page(p = printer, caps = capabilities) {
  return <PrinterFocusView printer={p} backendCapabilities={caps} onBack={mocks.back} history={{}} />;
}
function Wrapper({ children }: PropsWithChildren) {
  const [client] = useState(() => new QueryClient({ defaultOptions: { queries: { retry: false } } }));
  return <QueryClientProvider client={client}>{children}</QueryClientProvider>;
}
function pendingRequest() {
  let settle!: (value: CommandResult) => void;
  const response = new Promise<CommandResult>(resolve => { settle = resolve; });
  return { response, settle };
}
beforeEach(() => {
  vi.clearAllMocks();
  mocks.skip.mockResolvedValue({ success: true });
  mocks.cancel.mockResolvedValue({ success: true });
  mocks.pause.mockReset().mockResolvedValue({ success: true });
  mocks.resume.mockReset().mockResolvedValue({ success: true });
  mocks.emergencyStop.mockReset().mockResolvedValue({ success: true });
  mocks.permissions = new Set(['start', 'cancel', 'acknowledge-bed-clear', 'admin']);
  mocks.storedHistory.mockReset().mockResolvedValue({ latestSampleAtUtc: null, sampleIntervalMilliseconds: 0, series: [] });
  mocks.mobile = false;
  mocks.dispatch = undefined;
  mocks.claim = false;
  mocks.objectsJob = printer.jobName!;
  mocks.jobStartTime = 100;
  mocks.runId = 'dispatch-1';
  mocks.objects = ['left', 'right'];
});

describe('PrinterFocusView', () => {
  it('names the printer in the confirmed Cancel warning even when the acknowledgement omits its message', async () => {
    mocks.cancel.mockResolvedValueOnce({ success: true, warningCode: 'start_in_progress' });
    render(page(), { wrapper: Wrapper });
    fireEvent.click(screen.getByRole('button', { name: 'Cancel print…' }));
    expect(mocks.warning).not.toHaveBeenCalled();
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Cancel print' })); });
    expect(mocks.cancel).toHaveBeenCalledExactlyOnceWith(printer.id);
    expect(mocks.warning).toHaveBeenCalledExactlyOnceWith('North accepted Cancel, but a print may still start. Check the printer.');
  });

  it.each([
    ['supported', { ...capabilities, supportsEmergencyStop: true }, true],
    ['unknown (field absent)', capabilities, true],
    ['loading', undefined, true],
    ['unsupported', { ...capabilities, supportsEmergencyStop: false }, false],
  ] as const)('shows the Focus Emergency Stop unless explicitly unsupported: %s', (_label, caps, visible) => {
    render(<PrinterFocusView printer={printer} backendCapabilities={caps} onBack={mocks.back} history={{}} />, { wrapper: Wrapper });
    const bar = within(screen.getByRole('group', { name: 'Primary printer controls' }));
    expect(bar.queryAllByRole('button', { name: 'Emergency Stop' })).toHaveLength(visible ? 1 : 0);
    expect(bar.queryAllByText(/no emergency stop/i)).toHaveLength(visible ? 0 : 1);
    expect(bar.getByRole('button', { name: 'Cancel print…' })).toBeVisible();
    expect(mocks.emergencyStop).not.toHaveBeenCalled();
  });

  it.each([
    ['printing desktop', 'Printing', false, "This printer has no emergency stop. Cancel the print or use the printer's power switch."],
    ['idle desktop', 'Idle', false, "This printer has no emergency stop. Use the printer's power switch."],
    ['phone sticky bar', 'Printing', true, 'No emergency stop on this printer.'],
  ] as const)('explains a missing emergency stop inside the primary controls: %s', (_label, state, mobile, text) => {
    mocks.mobile = mobile;
    render(<PrinterFocusView printer={{ ...printer, state }} backendCapabilities={{ ...capabilities, supportsEmergencyStop: false }}
      onBack={mocks.back} history={{}} />, { wrapper: Wrapper });
    const bar = within(screen.getByRole('group', { name: 'Primary printer controls' }));
    expect(bar.getByText(text)).toBeVisible();
  });

  it.each([false, true])('exposes an independent immediate stop in the primary controls (mobile=%s)', async mobile => {
    mocks.mobile = mobile;
    render(page(), { wrapper: Wrapper });
    const bar = within(screen.getByRole('group', { name: 'Primary printer controls' }));
    expect(bar.getByRole('button', { name: 'Cancel print…' })).toBeVisible();
    const stop = bar.getByRole('button', { name: 'Emergency Stop' });
    expect(stop).toBeVisible();
    expect(stop).not.toHaveAttribute('aria-disabled', 'true');
    await act(async () => { fireEvent.click(stop); fireEvent.click(stop); });
    expect(mocks.emergencyStop).toHaveBeenCalledExactlyOnceWith(printer.id);
    expect(mocks.cancel).not.toHaveBeenCalled();
    expect(mocks.firmwareRestart).not.toHaveBeenCalled();
  });

  describe.each(['desktop', 'phone'])('%s Focus controls', layout => {
    it.each(['pause', 'stop'] as const)('submits one Stop during unresolved Pause (%s response arrives first)', async first => {
      mocks.mobile = layout === 'phone';
      const requests = { pause: pendingRequest(), stop: pendingRequest() };
      mocks.pause.mockReturnValueOnce(requests.pause.response);
      mocks.emergencyStop.mockReturnValueOnce(requests.stop.response);
      const { rerender } = render(page(), { wrapper: Wrapper });
      const bar = within(screen.getByRole('group', { name: 'Primary printer controls' }));
      const pause = bar.getByRole('button', { name: 'Pause print' });
      const cancel = bar.getByRole('button', { name: 'Cancel print…' });
      const stop = bar.getByRole('button', { name: 'Emergency Stop' });
      expect(pause.textContent).toBe(layout === 'phone' ? 'Pause' : 'Pause print');
      fireEvent.click(pause);
      expect(mocks.pause).toHaveBeenCalledExactlyOnceWith(printer.id);
      expect(pause).toBeDisabled();
      expect(cancel).toBeEnabled();
      expect(stop).not.toHaveAttribute('aria-disabled', 'true');
      act(() => { fireEvent.click(stop); fireEvent.click(stop); });
      expect(mocks.emergencyStop).toHaveBeenCalledExactlyOnceWith(printer.id);
      expect(stop).toHaveAttribute('aria-disabled', 'true');
      fireEvent.click(stop);
      fireEvent.click(cancel);
      expect(mocks.cancel).not.toHaveBeenCalled();
      await act(async () => {
        fireEvent.click(within(screen.getByRole('dialog', { name: 'Cancel print?' })).getByRole('button', { name: 'Cancel print' }));
      });
      expect(mocks.cancel).toHaveBeenCalledExactlyOnceWith(printer.id);

      // Telemetry can change independently of either HTTP response.
      rerender(page({ ...printer, state: 'Paused' }));
      const resume = bar.getByRole('button', { name: 'Resume print' });
      await act(async () => requests[first].settle({ success: true }));
      expect(resume).toBeDisabled();
      expect(cancel).toBeEnabled();
      if (first === 'pause') expect(stop).toHaveAttribute('aria-disabled', 'true');
      else expect(stop).not.toHaveAttribute('aria-disabled', 'true');
      fireEvent.click(resume);
      await act(async () => requests[first === 'pause' ? 'stop' : 'pause'].settle({ success: true }));
      expect(resume).toBeEnabled();
      expect(cancel).toBeEnabled();
      expect(stop).not.toHaveAttribute('aria-disabled', 'true');
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
      expect(mocks.pause).toHaveBeenCalledTimes(1);
      expect(mocks.emergencyStop).toHaveBeenCalledTimes(1);
      expect(mocks.cancel).toHaveBeenCalledTimes(1);
      expect(mocks.resume).not.toHaveBeenCalled();
      expect(mocks.firmwareRestart).not.toHaveBeenCalled();
    });
  });

  it.each(['Printing', 'Paused'])('allows direct controls without queue permissions while Out of Service and %s', async state => {
    mocks.permissions.clear();
    const active = { ...printer, isEnabled: false, state };
    const { rerender } = render(page(active), { wrapper: Wrapper });
    expect(screen.getByRole('button', { name: 'Return to service' })).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Move axes' })).not.toBeInTheDocument();
    const paused = state === 'Paused';
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: paused ? 'Resume print' : 'Pause print' })); });
    expect(paused ? mocks.resume : mocks.pause).toHaveBeenCalledExactlyOnceWith(printer.id);
    mocks.claim = true;
    rerender(page(active));
    expect(screen.getByRole('button', { name: 'Resolve North' })).toBeVisible();
    fireEvent.click(screen.getByRole('button', { name: 'Cancel print…' }));
    expect(mocks.cancel).not.toHaveBeenCalled();
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Cancel print' })); });
    expect(mocks.cancel).toHaveBeenCalledExactlyOnceWith(printer.id);
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Emergency Stop' })); });
    expect(mocks.emergencyStop).toHaveBeenCalledExactlyOnceWith(printer.id);
  });

  it('preserves the service exception and offline and capability gates during pending Pause', async () => {
    const pause = pendingRequest();
    mocks.pause.mockReturnValueOnce(pause.response);
    const unavailable = { ...printer, isEnabled: false, state: 'Shutdown' };
    const { rerender } = render(page(), { wrapper: Wrapper });
    fireEvent.click(screen.getByRole('button', { name: 'Pause print' }));
    expect(mocks.pause).toHaveBeenCalledExactlyOnceWith(printer.id);
    rerender(page(unavailable));
    const stop = () => screen.getByRole('button', { name: 'Emergency Stop' });
    expect(screen.queryByRole('button', { name: /firmware restart|cancel print/i })).not.toBeInTheDocument();
    mocks.permissions.delete('cancel');
    rerender(page(unavailable));
    expect(stop()).not.toHaveAttribute('aria-disabled', 'true');
    rerender(page({ ...unavailable, isOnline: false }));
    expect(stop()).toHaveAttribute('aria-disabled', 'true');
    fireEvent.click(stop());
    rerender(page(unavailable, { ...capabilities, supportsControlOperations: false }));
    expect(stop()).toHaveAttribute('aria-disabled', 'true');
    fireEvent.click(stop());
    expect(mocks.emergencyStop).not.toHaveBeenCalled();
    mocks.permissions.delete('start');
    mocks.claim = true;
    rerender(page(unavailable));
    await act(async () => { fireEvent.click(stop()); });
    expect(mocks.emergencyStop).toHaveBeenCalledExactlyOnceWith(printer.id);
    await act(async () => pause.settle({ success: true }));
    expect(mocks.cancel).not.toHaveBeenCalled();
    expect(mocks.resume).not.toHaveBeenCalled();
    expect(mocks.firmwareRestart).not.toHaveBeenCalled();
  });

  it.each([
    ['Cancelled', undefined, null, 'Print cancelled · bed not cleared'],
    ['Cancelled', 26, 26, 'Print cancelled · bed not cleared'],
    ['Idle', undefined, null, 'Bed not cleared'],
    ['Complete', undefined, 100, 'Print complete · bed not cleared'],
    ['Completed', 99.3, 99.3, 'Print complete · bed not cleared'],
  ] as const)('reports job evidence independently of the bed-clear gate: %s, %s', (state, progress, percent, outcome) => {
    mocks.dispatch = { printerId: printer.id, enabled: true, state: 'PendingReady', queueDepth: 1 };
    render(page({ ...printer, state, progress }), { wrapper: Wrapper });
    const job = within(screen.getByRole('region', { name: 'Job' }));
    expect(job.getByText(outcome)).toBeVisible();
    if (percent === null) {
      expect(job.queryByRole('progressbar')).not.toBeInTheDocument();
      expect(job.getByText('Progress not reported')).toBeVisible();
    } else {
      expect(job.getByRole('progressbar')).toHaveAttribute('aria-valuenow', String(percent));
    }
    const banner = screen.getByRole('group', { name: 'Bed clear confirmation required' });
    expect(banner).toHaveTextContent('Confirm bed is clear before the next print');
    expect(banner).not.toHaveTextContent(/print complete/i);
  });

  it('opens on identity and camera, uses reported job values and independent controls', () => {
    render(page(), { wrapper: Wrapper });
    expect(screen.getByRole('heading', { level: 1, name: 'North' })).toHaveFocus();
    expect(screen.getByRole('navigation', { name: 'Breadcrumb' })).toHaveTextContent('Printers / North');
    expect(screen.getByText('Camera density: default')).toBeInTheDocument();
    expect(screen.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '42');
    expect(screen.getByText('Layer 118/281')).toBeInTheDocument();
    expect(screen.getByText('1h 3m left')).toBeInTheDocument();
    expect(screen.getByText(/^ETA - /)).toBeInTheDocument();
    expect(screen.getByTestId('temperature-gauge-nozzle')).toHaveTextContent('247.8°');
    expect(screen.getByRole('button', { name: 'Move axes' })).toHaveAttribute('aria-expanded', 'false');
    fireEvent.click(screen.getByRole('button', { name: 'Open details' }));
    expect(screen.getByRole('dialog')).toHaveTextContent('Detection details');
    expect(mocks.pause).not.toHaveBeenCalled();
    expect(mocks.cancel).not.toHaveBeenCalled();
    expect(mocks.back).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: 'Back to Fleet' }));
    expect(mocks.back).toHaveBeenCalledOnce();
  });

  it('keeps offline/out-of-service distinct and never presents the last camera, temperatures, or progress as live', () => {
    const offline = { ...printer, isOnline: false };
    const { rerender } = render(page(offline), { wrapper: Wrapper });
    expect(screen.getByText('No live feed')).toBeVisible();
    expect(screen.getByText('Last known file: case.gcode')).toBeVisible();
    expect(screen.getByRole('button', { name: 'Troubleshoot' })).toBeVisible();
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument();
    rerender(page({ ...offline, isEnabled: false }));
    expect(screen.getByText('Camera not monitored')).toBeVisible();
    expect(screen.getByTestId('temperature-gauge-nozzle')).not.toHaveTextContent('247.8');
    expect(screen.getByTestId('temperature-gauge-nozzle')).toHaveTextContent('not monitored');
    expect(screen.queryByText('Camera density: default')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Return to service' })).toBeVisible();
  });

  it.each([
    ['reconnect', { isOnline: true }],
    ['removal from service', { isEnabled: false }],
    ['dispatch recovery', {}],
  ] as const)('dismisses troubleshooting on %s and does not reopen it when the action returns', (change, props) => {
    const offline = { ...printer, isOnline: false };
    const { rerender } = render(page(offline), { wrapper: Wrapper });
    const trigger = screen.getByRole('button', { name: 'Troubleshoot' });
    expect(trigger).toHaveAttribute('aria-expanded', 'false');
    fireEvent.click(trigger);
    expect(trigger).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getByRole('dialog', { name: 'Troubleshooting' })).toBeVisible();
    mocks.claim = change === 'dispatch recovery';
    rerender(page({ ...offline, ...props }));
    expect(screen.queryByRole('dialog', { name: 'Troubleshooting' })).not.toBeInTheDocument();
    mocks.claim = false;
    rerender(page(offline));
    expect(screen.getByRole('button', { name: 'Troubleshoot' })).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByRole('dialog', { name: 'Troubleshooting' })).not.toBeInTheDocument();
  });

  it('ages a sensor on the shared clock; only a newer measurement restores the live gauge', () => {
    vi.useFakeTimers();
    try {
      const tool: PrinterSensor = {
        id: 'tool', kind: 'Nozzle', displayName: 'Tool', available: true, lastUpdated: new Date().toISOString(),
        readings: [{ quantity: 'Temperature', value: 247.8, unit: 'Celsius' }],
      };
      const observed = { ...printer, sensors: [tool] };
      function LiveFocus({ p }: { p: PrinterDisplay }) {
        const history = usePrinterTemperatureHistory([p], p.id);
        return <PrinterFocusView printer={p} history={history} backendCapabilities={capabilities} onBack={mocks.back} />;
      }
      const { rerender, unmount } = render(<LiveFocus p={observed} />, { wrapper: Wrapper });
      const gauge = () => screen.getByTestId('temperature-gauge-nozzle');
      expect(gauge()).not.toHaveAttribute('data-temperature-state', 'stale');
      expect(screen.getByRole('figure', { name: 'Temperature history in degrees Celsius' })).toBeVisible();
      expect(screen.getByRole('heading', { name: 'First reading' })).toBeVisible();
      act(() => vi.advanceTimersByTime(40_000));
      expect(gauge()).toHaveAttribute('data-temperature-state', 'stale');
      rerender(<LiveFocus p={{ ...observed, progress: 50, sensors: [{ ...tool }] }} />);
      expect(gauge()).toHaveAttribute('data-temperature-state', 'stale');
      expect(gauge().querySelector('line')).toBeNull();
      expect(screen.getByRole('img', { name: /Hotend: last reported 247\.8 degrees Celsius at .*, no longer current/ })).toBeVisible();
      expect(screen.getByRole('heading', { name: 'First reading' })).toBeVisible();
      rerender(<LiveFocus p={{ ...observed, sensors: [{ ...tool, lastUpdated: new Date().toISOString() }] }} />);
      expect(gauge()).not.toHaveAttribute('data-temperature-state', 'stale');
      expect(screen.getByRole('heading', { name: 'Last 40 seconds' })).toBeVisible();
      unmount();
    } finally { vi.useRealTimers(); }
  });

  it('distinguishes undated, old and freshly reported scalars without adding them to history', () => {
    vi.useFakeTimers();
    try {
      function ScalarFocus({ p }: { p: PrinterDisplay }) {
        const history = usePrinterTemperatureHistory([p], p.id);
        return <PrinterFocusView printer={p} history={history} backendCapabilities={capabilities} onBack={mocks.back} />;
      }
      const undated = { ...printer, hotendObservedAtUtc: undefined, bedObservedAtUtc: undefined };
      const { rerender } = render(<ScalarFocus p={undated} />, { wrapper: Wrapper });
      const hotend = screen.getByTestId('temperature-gauge-nozzle');
      expect(hotend).toHaveTextContent('247.8 degrees Celsius, age unknown');
      expect(hotend.querySelector('line')).toBeNull();
      const measuredAt = new Date().toISOString();
      const fresh = { ...printer, hotendObservedAtUtc: measuredAt, bedObservedAtUtc: measuredAt, bedTarget: 0 };
      rerender(<ScalarFocus p={fresh} />);
      expect(hotend).toHaveTextContent('247.8 degrees Celsius, target unknown');
      expect(hotend.querySelector('line')).not.toBeNull();
      expect(screen.getByTestId('temperature-gauge-bed')).toHaveTextContent('80.4 degrees Celsius, target 0.0, cooling');
      act(() => vi.advanceTimersByTime(40_000));
      expect(hotend).toHaveTextContent('247.8 degrees Celsius, stale · 40s ago');
      expect(hotend.querySelector('line')).toBeNull();
      rerender(<ScalarFocus p={{ ...fresh, hotendObservedAtUtc: new Date().toISOString(), hotendTemp: 248, hotendTarget: 248.2 }} />);
      expect(hotend).toHaveTextContent('248.0 degrees Celsius, target 248.2, at temp');
      expect(screen.getByTestId('temperature-gauge-bed')).toHaveTextContent('stale · 40s ago');
      expect(screen.getByText('Waiting for readings')).toBeVisible();
    } finally { vi.useRealTimers(); }
  });

  it('opens on the printer’s own history, plots only the active and heating tools by T-name, and fetches once', async () => {
    const latestSampleAtUtc = new Date().toISOString();
    const ramp = (from: number) => Array.from({ length: 1200 }, (_, i) => from + i / 20);
    mocks.storedHistory.mockResolvedValue({
      latestSampleAtUtc, sampleIntervalMilliseconds: 1_000,
      series: [
        { sensorId: 'extruder', displayName: 'Extruder', kind: 'Nozzle', temperatures: ramp(200), targets: Array(1200).fill(260) },
        { sensorId: 'extruder2', displayName: 'Extruder 2', kind: 'Nozzle', temperatures: ramp(50), targets: Array(1200).fill(235) },
        { sensorId: 'heater_bed', displayName: 'Heater Bed', kind: 'Bed', temperatures: ramp(60), targets: [] },
      ],
    });
    const heater = (id: string, kind: PrinterSensor['kind'], displayName: string, temperature: number, target?: number): PrinterSensor => ({
      id, kind, displayName, available: true, lastUpdated: latestSampleAtUtc,
      readings: [{ quantity: 'Temperature', value: temperature, unit: 'Celsius' },
        ...(target === undefined ? [] : [{ quantity: 'TargetTemperature' as const, value: target, unit: 'Celsius' as const }])],
    });
    const u1: PrinterDisplay = { ...printer, activeExtruderId: 'extruder', sensors: [
      heater('extruder', 'Nozzle', 'Extruder', 259.9, 260), heater('extruder1', 'Nozzle', 'Extruder 1', 53, 0),
      heater('extruder2', 'Nozzle', 'Extruder 2', 80, 235), heater('extruder3', 'Nozzle', 'Extruder 3', 52, 0),
      heater('heater_bed', 'Bed', 'Heater Bed', 119, 120),
    ] };
    render(page(u1), { wrapper: Wrapper });
    expect(await screen.findByRole('heading', { name: 'Last 20 minutes' })).toBeVisible();
    expect(screen.getByRole('img', { name: /T0: .*T2: .*Bed: / })).not.toHaveAccessibleName(/T1|T3/);
    expect(within(screen.getByRole('region', { name: 'Temperatures' })).getByText(/^T0 · active, 259\.9.*target 260\.0/)).toBeInTheDocument();
    const readings = within(screen.getByRole('region', { name: 'Temperatures' }));
    const idleHeading = readings.getByRole('heading', { name: 'Other nozzles' });
    const isIdle = (reading: HTMLElement) => Boolean(idleHeading.compareDocumentPosition(reading) & Node.DOCUMENT_POSITION_FOLLOWING);
    expect(isIdle(readings.getByText(/^T2, 80\.0.*target 235\.0/))).toBe(false);
    expect(isIdle(readings.getByText(/^T1, 53\.0/))).toBe(true);
    expect(isIdle(readings.getByText(/^T3, 52\.0/))).toBe(true);
    fireEvent.click(screen.getByRole('button', { name: 'View recorded readings' }));
    expect(screen.getByRole('status')).toHaveTextContent('1–9 of 3,600');
    expect(mocks.storedHistory).toHaveBeenCalledExactlyOnceWith(printer.id);
  });

  it('distinguishes the named active tool from the other physical nozzle reports, including an unknown active identity', () => {
    const p: PrinterDisplay = { ...printer, activeExtruderId: 'tool-1',
      sensors: [31.2, 214.6].map((value, i) => ({ id: `tool-${i}`, displayName: `T${i}`, kind: 'Nozzle', available: true,
        lastUpdated: new Date().toISOString(), readings: [{ quantity: 'Temperature', value, unit: 'Celsius' }] })) };
    const { rerender } = render(page(p), { wrapper: Wrapper });
    const readings = within(screen.getByRole('region', { name: 'Temperatures' }));
    expect(readings.getByText('T1 · active, 214.6 degrees Celsius, target unknown')).toBeInTheDocument();
    expect(readings.getByText('T0, 31.2 degrees Celsius, target unknown')).toBeInTheDocument();
    rerender(page({ ...p, activeExtruderId: null }));
    expect(readings.getByText('Active tool, unknown')).toBeInTheDocument();
    expect(readings.getByRole('heading', { name: 'Reported nozzles' })).toBeVisible();
    expect(readings.getByText('T1, 214.6 degrees Celsius, target unknown')).toBeInTheDocument();
    expect(readings.getByText('T0, 31.2 degrees Celsius, target unknown')).toBeInTheDocument();
    expect(readings.queryByText(/247.8|T[01] · active/)).not.toBeInTheDocument();
  });

  it('promotes a heating tool to a full gauge even when the active tool is unknown', () => {
    const at = new Date().toISOString();
    const tool = (index: number, value: number, target?: number): PrinterSensor => ({
      id: `tool-${index}`, displayName: `T${index}`, kind: 'Nozzle', available: true, lastUpdated: at,
      readings: [{ quantity: 'Temperature', value, unit: 'Celsius' },
        ...(target === undefined ? [] : [{ quantity: 'TargetTemperature' as const, value: target, unit: 'Celsius' as const }])],
    });
    render(page({ ...printer, activeExtruderId: null, sensors: [tool(0, 31.2), tool(1, 184.6, 235)] }), { wrapper: Wrapper });
    const readings = within(screen.getByRole('region', { name: 'Temperatures' }));
    const idleHeading = readings.getByRole('heading', { name: 'Reported nozzles' });
    const isIdle = (reading: HTMLElement) => Boolean(idleHeading.compareDocumentPosition(reading) & Node.DOCUMENT_POSITION_FOLLOWING);
    expect(isIdle(readings.getByText(/^T1, 184\.6.*target 235\.0/))).toBe(false);
    expect(isIdle(readings.getByText(/^T0, 31\.2/))).toBe(true);
  });

  it('puts a single menu and primary controls in the phone bar; confirmation is job-scoped', () => {
    mocks.mobile = true;
    const { rerender } = render(page(), { wrapper: Wrapper });
    const bar = within(screen.getByRole('group', { name: 'Primary printer controls' }));
    expect(bar.getByRole('button', { name: 'More actions for North' })).toBeVisible();
    fireEvent.click(bar.getByRole('button', { name: 'Cancel print…' }));
    expect(screen.getByRole('dialog', { name: 'Cancel print?' })).toHaveTextContent('case.gcode');
    rerender(page({ ...printer, jobName: 'different/case.gcode' }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(mocks.cancel).not.toHaveBeenCalled();
  });

  it('allows Move without queue:start but still gates print start and respects printer state', () => {
    mocks.permissions.delete('start');
    const caps = { ...capabilities, supportsHoming: true };
    const { rerender } = render(page({ ...printer, state: 'Idle' }, caps), { wrapper: Wrapper });
    expect(screen.getByRole('button', { name: 'Print a file…' })).toHaveAttribute('aria-disabled', 'true');
    fireEvent.click(screen.getByRole('button', { name: 'Move axes' }));
    expect(screen.getByRole('button', { name: 'Home all axes' })).toBeEnabled();
    rerender(page(printer, caps));
    expect(screen.getByRole('button', { name: 'Home all axes' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Pause print' })).toBeEnabled();
  });

  it('allows Skip object without queue:start only after choosing a labelled object and confirming the displayed run', async () => {
    mocks.permissions.clear();
    render(page(), { wrapper: Wrapper });
    expect(screen.getByRole('button', { name: 'Cancel print…' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Emergency Stop' })).not.toHaveAttribute('aria-disabled', 'true');
    fireEvent.click(screen.getByRole('button', { name: 'Skip object…' }));
    const dialog = within(screen.getByRole('dialog', { name: 'Skip object' }));
    expect(dialog.getByRole('button', { name: 'Skip object' })).toHaveAttribute('aria-disabled', 'true');
    fireEvent.click(dialog.getByRole('button', { name: 'Skip object' }));
    fireEvent.click(dialog.getByRole('option', { name: /right/ }));
    expect(mocks.skip).not.toHaveBeenCalled();
    fireEvent.click(dialog.getByRole('button', { name: 'Skip object' }));
    await waitFor(() => expect(mocks.skip).toHaveBeenCalledExactlyOnceWith('p', {
      name: 'right', jobName: 'parts/case.gcode', jobStartTime: 100, runId: 'dispatch-1',
    }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it.each(['runId', 'jobStartTime'])('discards confirmation on a same-file restart detected by %s', field => {
    const { rerender } = render(page(), { wrapper: Wrapper });
    fireEvent.click(screen.getByRole('button', { name: 'Skip object…' }));
    fireEvent.click(screen.getByRole('option', { name: /right/ }));
    if (field === 'runId') mocks.runId = 'dispatch-2';
    else mocks.jobStartTime++;
    rerender(page());
    expect(screen.queryByRole('dialog')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Skip object…' }));
    expect(screen.getByRole('button', { name: 'Skip object' })).toHaveAttribute('aria-disabled', 'true');
    expect(mocks.skip).not.toHaveBeenCalled();
  });

  it('explains unavailable object metadata and enforces capabilities and independent command permissions', () => {
    mocks.objects = [];
    const { rerender } = render(page(), { wrapper: Wrapper });
    expect(screen.getByRole('button', { name: 'Skip object…' })).toHaveAccessibleDescription('This file has no labelled objects.');
    mocks.objects = ['right'];
    mocks.objectsJob = 'old-job.gcode';
    rerender(page());
    expect(screen.getByRole('button', { name: 'Skip object…' })).toHaveAccessibleDescription('Object metadata does not match the current job.');
    mocks.permissions.delete('start');
    mocks.objectsJob = printer.jobName!;
    rerender(page());
    expect(screen.getByRole('button', { name: 'Pause print' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Cancel print…' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Skip object…' })).not.toHaveAttribute('aria-disabled', 'true');
    rerender(page(printer, { ...capabilities, supportsObjectExclusion: false }));
    expect(screen.getByRole('button', { name: 'Skip object…' })).toHaveAttribute('aria-disabled', 'true');
    rerender(page(printer, { ...capabilities, supportsControlOperations: false }));
    expect(screen.getByRole('button', { name: 'Cancel print…' })).toBeDisabled();
    expect(mocks.skip).not.toHaveBeenCalled();
  });

  it('keeps full bed-clear actions and their separate permissions; recovery replaces new-start controls', () => {
    mocks.dispatch = { printerId: 'p', enabled: true, state: 'PendingReady', queueDepth: 2 };
    mocks.permissions.delete('cancel');
    const idle = { ...printer, state: 'Idle' };
    const { rerender } = render(page(idle), { wrapper: Wrapper });
    const banner = within(screen.getByRole('group', { name: 'Bed clear confirmation required' }));
    expect(banner.getByRole('button', { name: 'Confirm bed clear for North' })).toBeEnabled();
    for (const name of ['Skip next queued job', 'Cancel auto-dispatch']) {
      const action = banner.getByRole('button', { name });
      expect(action).toHaveAttribute('aria-disabled', 'true');
      expect(action).toHaveAccessibleDescription('Skip and Cancel need queue cancel permission.');
    }
    mocks.permissions.delete('start');
    rerender(page(idle));
    const confirm = banner.getByRole('button', { name: 'Confirm bed clear for North' });
    expect(confirm).toHaveAttribute('aria-disabled', 'true');
    expect(confirm).toHaveAccessibleDescription('Confirming needs bed-clear acknowledgement and start permissions.');
    mocks.dispatch = { ...mocks.dispatch, state: 'Starting' };
    mocks.claim = true;
    rerender(page(idle));
    expect(screen.queryByRole('button', { name: 'Print a file…' })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Resolve North' }));
    expect(screen.getByRole('dialog')).toHaveTextContent('Review the unconfirmed start');
  });
});
