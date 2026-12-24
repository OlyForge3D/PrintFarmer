import { act, fireEvent, render, renderHook, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { useState, type PropsWithChildren } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { PrinterBackend, type CommandResult, type Printer, type PrinterBackendCapabilitiesDto } from '@/types/api';
import { DetailedPrinterCard } from '@/features/printers/components/DetailedPrinterCard';
import { PrinterDetailsSidebar } from '@/features/printers/components/PrinterDetailsSidebar';
import { usePrinterControls } from '@/features/printers/hooks/use-printer-controls';

const commands = vi.hoisted(() => ({
  cancelPrint: vi.fn(), pausePrint: vi.fn(), resumePrint: vi.fn(),
  emergencyStop: vi.fn(), firmwareRestart: vi.fn(), disableMotors: vi.fn(),
  homePrinter: vi.fn(), homeXY: vi.fn(), homeZ: vi.fn(),
  movePrinter: vi.fn(), movePrinterTo: vi.fn(), extrudeFilament: vi.fn(),
  setTemperatures: vi.fn(), turnOffHeaters: vi.fn(),
  loadFilament: vi.fn(), unloadFilament: vi.fn(),
  getPrinterVersionInfo: vi.fn(),
}));
const errorToast = vi.hoisted(() => vi.fn());
const successToast = vi.hoisted(() => vi.fn());
const warningToast = vi.hoisted(() => vi.fn());
const dismissToast = vi.hoisted(() => vi.fn());
vi.mock('@/services/api', () => ({ apiClient: commands }));
vi.mock('sonner', () => ({ toast: {
  error: errorToast, success: successToast, warning: warningToast, dismiss: dismissToast, info: vi.fn(),
} }));
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission: () => true }) }));
vi.mock('@/features/printers/hooks/use-printer-controls-mode', () => ({
  usePrinterControlsMode: () => ({ mode: 'guided' }),
}));
vi.mock('@/common/hooks/usePrinterDisplay', () => ({ usePrinterDisplay: (printer: Printer) => printer }));
vi.mock('@/common/hooks/useSpoolmanConfigured', () => ({ useSpoolmanConfigured: () => ({ ready: false }) }));
vi.mock('@/common/hooks/useApi', () => ({
  queryKeys: { printers: ['printers'], printJobObjects: (id: string) => ['printers', id, 'objects'] },
  usePrinter: () => ({ data: undefined, isLoading: false, refetch: vi.fn() }),
  usePrinterDetails: () => ({ data: undefined }),
  usePrintJobObjects: () => ({ data: undefined }),
}));
vi.mock('@/features/printers/hooks/useAutoDispatch', () => ({
  useAutoDispatchStatus: () => ({ data: undefined }),
  usePrinterBedClear: () => ({ data: undefined }),
  useMarkPrinterBedClear: () => ({ mutate: vi.fn(), isPending: false }),
  useSetAutoDispatchEnabled: () => ({ mutateAsync: vi.fn() }),
}));
vi.mock('@/features/printers/hooks/useFailureDetectionAlert', () => ({
  useFailureDetectionAlert: () => ({ event: undefined, recentEvents: [] }),
}));
vi.mock('@/features/printers/hooks/useFailureDetectionPolling', () => ({
  useFailureDetectionPollingEnabled: () => false,
}));
vi.mock('@/features/printers/hooks/usePrinterFailureDetectionStatus', () => ({
  usePrinterFailureDetectionStatus: () => ({ printerStatus: undefined }),
}));
vi.mock('@/features/printers/components/PrinterHistoryModal', () => ({ PrinterHistoryModal: () => null }));
vi.mock('@/features/printers/components/BedClearBanner', () => ({ BedClearBanner: () => null }));
vi.mock('@/features/printers/components/PrinterFilesModal', () => ({ PrinterFilesModal: () => null }));
vi.mock('@/features/printers/components/SpoolPickerModal', () => ({ SpoolPickerModal: () => null }));
vi.mock('@/features/printers/components/PrinterServiceStatus', () => ({ PrinterServiceStatus: () => null }));
vi.mock('@/features/printers/components/PrinterTroubleshootingButton', () => ({ PrinterTroubleshootingButton: () => null }));
vi.mock('@/features/printers/components/RuntimeFactorControls', () => ({ RuntimeFactorControls: () => null }));

const printer: Printer = {
  id: 'printer-1', name: 'Test printer', backend: PrinterBackend.PrusaLink,
  backendUrl: 'http://printer.local', isOnline: true, isEnabled: true,
  state: 'Printing', jobName: 'folder/part.gcode', fileName: 'part.gcode', homedAxes: 'xyz',
};
const capabilities: PrinterBackendCapabilitiesDto = {
  printerId: printer.id, printerName: printer.name, backend: printer.backend,
  supportsCamera: false, supportsFileDownload: false, supportsFileList: false,
  supportsFileUpload: false, supportsStartPrint: false, supportsControlOperations: true,
  supportsFileMetadata: false, supportsMovement: true, supportsRelativeMovement: true,
  supportsAbsoluteMovement: true, supportsHoming: true, supportsHomingXY: true, supportsHomingZ: true,
  supportsTemperatureControl: true, supportsPrinterInformation: false,
  supportsHistory: false, supportsFilamentControl: true, supportsExtrusion: true,
  supportsObjectExclusion: false,
};

function Wrapper({ children }: PropsWithChildren) {
  const [client] = useState(() => new QueryClient({ defaultOptions: { queries: { retry: false } } }));
  return <QueryClientProvider client={client}>
    {children}
  </QueryClientProvider>;
}

beforeEach(() => {
  for (const command of Object.values(commands)) command.mockReset().mockResolvedValue({ success: true });
  errorToast.mockReset();
  successToast.mockReset();
  warningToast.mockReset();
  dismissToast.mockReset();
  localStorage.clear();
});

describe.each(['card', 'sidebar'] as const)('shared printer controls on %s', surface => {
  function content(value: Printer, caps = capabilities, selectedId = value.id) {
    return surface === 'card'
      ? <DetailedPrinterCard printer={value} backendCapabilities={caps} />
      : <PrinterDetailsSidebar printerId={selectedId} printer={value} backendCapabilities={caps} onClose={vi.fn()} />;
  }
  const cancelButton = () => screen.getByRole('button', { name: surface === 'card' ? 'Cancel' : 'Cancel print' });
  const dialog = () => screen.getByRole('dialog', { name: 'Cancel print?' });

  it('dismisses without a command and confirms exactly once, including a same-tick duplicate', async () => {
    let finish!: (result: CommandResult) => void;
    commands.cancelPrint.mockImplementation(() => new Promise<CommandResult>(resolve => { finish = resolve; }));
    render(content(printer), { wrapper: Wrapper });
    fireEvent.click(cancelButton());
    expect(dialog()).toHaveTextContent('part.gcode');
    expect(dialog()).toHaveTextContent(printer.name);
    expect(commands.cancelPrint).not.toHaveBeenCalled();
    fireEvent.click(within(dialog()).getByRole('button', { name: 'Keep printing' }));
    expect(commands.cancelPrint).not.toHaveBeenCalled();
    fireEvent.click(cancelButton());
    fireEvent.keyDown(document, { key: 'Escape' });
    expect(screen.queryByRole('dialog', { name: 'Cancel print?' })).not.toBeInTheDocument();
    expect(commands.cancelPrint).not.toHaveBeenCalled();
    fireEvent.click(cancelButton());
    const confirm = within(dialog()).getByRole('button', { name: 'Cancel print' });
    fireEvent.click(confirm);
    fireEvent.click(confirm);
    expect(commands.cancelPrint).toHaveBeenCalledExactlyOnceWith(printer.id);
    expect(cancelButton()).toBeDisabled();
    await act(async () => finish({ success: true }));
    expect(warningToast).not.toHaveBeenCalled();
  });

  it('warns once for a confirmed Cancel overlapping Start and keeps the warning after Pause settles', async () => {
    const message = 'Test printer accepted Cancel, but a print may still start. Check the printer.';
    let finishPause!: (result: CommandResult) => void;
    commands.pausePrint.mockReturnValueOnce(new Promise<CommandResult>(resolve => { finishPause = resolve; }));
    commands.cancelPrint.mockResolvedValueOnce({ success: true, warningCode: 'start_in_progress', message });
    render(content({ ...printer, isEnabled: false }), { wrapper: Wrapper });
    const pause = screen.getByRole('button', { name: surface === 'card' ? 'Pause' : 'Pause print' });
    fireEvent.click(pause);
    fireEvent.click(cancelButton());
    expect(commands.cancelPrint).not.toHaveBeenCalled();
    expect(warningToast).not.toHaveBeenCalled();
    await act(async () => { fireEvent.click(within(dialog()).getByRole('button', { name: 'Cancel print' })); });
    expect(warningToast).toHaveBeenCalledExactlyOnceWith(message);
    expect(cancelButton()).toBeEnabled();
    expect(pause).toBeDisabled();
    await act(async () => finishPause({ success: true }));
    expect(pause).toBeEnabled();
    expect(commands.cancelPrint).toHaveBeenCalledExactlyOnceWith(printer.id);
    expect(warningToast).toHaveBeenCalledTimes(1);
    expect(dismissToast).not.toHaveBeenCalled();
    expect(errorToast).not.toHaveBeenCalled();
    expect(successToast).not.toHaveBeenCalled();
  });

  it.each([
    ['printer', { ...printer, id: 'printer-2' }],
    ['filename', { ...printer, fileName: 'other.gcode' }],
    ['job path with unchanged filename', { ...printer, jobName: 'different/part.gcode' }],
    ['idle', { ...printer, state: 'Idle' }],
    ['offline', { ...printer, isOnline: false }],
  ])('invalidates consent on %s changes and does not resurrect it', (_label, changed) => {
    const { rerender } = render(content(printer), { wrapper: Wrapper });
    fireEvent.click(cancelButton());
    rerender(content(changed));
    expect(screen.queryByRole('dialog', { name: 'Cancel print?' })).not.toBeInTheDocument();
    rerender(content(printer));
    expect(screen.queryByRole('dialog', { name: 'Cancel print?' })).not.toBeInTheDocument();
    expect(commands.cancelPrint).not.toHaveBeenCalled();
  });

  it('invalidates consent when control capability is withdrawn', () => {
    const { rerender } = render(content(printer), { wrapper: Wrapper });
    fireEvent.click(cancelButton());
    rerender(content(printer, { ...capabilities, supportsControlOperations: false }));
    expect(screen.queryByRole('dialog', { name: 'Cancel print?' })).not.toBeInTheDocument();
    rerender(content(printer));
    expect(screen.queryByRole('dialog', { name: 'Cancel print?' })).not.toBeInTheDocument();
    expect(commands.cancelPrint).not.toHaveBeenCalled();
  });

  it.each([
    ['negative result', { success: false, error: printer.id }, 'Cancel request rejected for Test printer. Check the printer before retrying.'],
    ['rejection', { statusCode: 502, message: printer.id }, 'Cancel request rejected for Test printer. Check the printer before retrying.'],
    ['unknown', { statusCode: 503, message: printer.id }, 'Couldn’t confirm cancellation on Test printer. Check the printer before retrying.'],
    ['timeout', new Error('timeout'), 'Couldn’t confirm cancellation on Test printer. Check the printer before retrying.'],
    ['hidden', { statusCode: 404, message: printer.id }, 'Cancel unavailable for Test printer. Refresh and check the printer before retrying.'],
  ] as const)('shows a printer-named cancellation error for %s without replay', async (_, failure, message) => {
    if ('success' in failure) commands.cancelPrint.mockResolvedValue(failure);
    else commands.cancelPrint.mockRejectedValue(failure);
    render(content(printer), { wrapper: Wrapper });
    fireEvent.click(cancelButton());
    fireEvent.click(within(dialog()).getByRole('button', { name: 'Cancel print' }));
    await waitFor(() => expect(errorToast).toHaveBeenCalledWith(message));
    expect(successToast).not.toHaveBeenCalled();
    expect(warningToast).not.toHaveBeenCalled();
    expect(commands.cancelPrint).toHaveBeenCalledExactlyOnceWith(printer.id);
  });

  it('allows confirmed Cancel during Resume and Stop during both on an Out of Service printer', async () => {
    let finishResume!: (result: CommandResult) => void;
    let finishCancel!: (result: CommandResult) => void;
    commands.resumePrint.mockReturnValueOnce(new Promise(resolve => { finishResume = resolve; }));
    commands.cancelPrint.mockReturnValueOnce(new Promise(resolve => { finishCancel = resolve; }));
    render(content({ ...printer, state: 'Paused', isEnabled: false }), { wrapper: Wrapper });
    const resume = screen.getByRole('button', { name: surface === 'card' ? 'Resume' : 'Resume print' });
    const stop = screen.getByRole('button', { name: 'Emergency Stop' });
    fireEvent.click(resume);
    expect(commands.resumePrint).toHaveBeenCalledExactlyOnceWith(printer.id);
    expect(resume).toBeDisabled();
    expect(stop).toBeEnabled();
    fireEvent.click(cancelButton());
    expect(commands.cancelPrint).not.toHaveBeenCalled();
    fireEvent.click(within(dialog()).getByRole('button', { name: 'Cancel print' }));
    expect(commands.cancelPrint).toHaveBeenCalledExactlyOnceWith(printer.id);
    expect(cancelButton()).toBeDisabled();
    expect(successToast).not.toHaveBeenCalled();
    await act(async () => { fireEvent.click(stop); fireEvent.click(stop); });
    expect(commands.emergencyStop).toHaveBeenCalledExactlyOnceWith(printer.id);
    expect(stop).toBeEnabled();
    expect(cancelButton()).toBeDisabled();
    await act(async () => finishCancel({ success: true, message: 'queued' }));
    expect(cancelButton()).toBeEnabled();
    expect(resume).toBeDisabled();
    await act(async () => finishResume({ success: true }));
    expect(resume).toBeEnabled();
    expect(successToast).not.toHaveBeenCalled();
  });

  it.each([
    ['supported', true, true],
    ['unknown (field absent)', undefined, true],
    ['unsupported', false, false],
  ] as const)('shows Emergency Stop unless explicitly unsupported: %s', (_label, supportsEmergencyStop, visible) => {
    const caps = { ...capabilities, supportsEmergencyStop };
    const { rerender } = render(content(printer, caps), { wrapper: Wrapper });
    expect(screen.queryAllByRole('button', { name: 'Emergency Stop' })).toHaveLength(visible ? 1 : 0);
    expect(screen.queryByText('No emergency stop on this printer')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: surface === 'card' ? 'Pause' : 'Pause print' })).toBeEnabled();
    expect(cancelButton()).toBeEnabled();
    // Firmware Restart shares the pad and is not gated on emergency-stop support.
    rerender(content({ ...printer, state: 'Shutdown' }, caps));
    expect(screen.getByRole('button', { name: 'Firmware Restart' })).toBeInTheDocument();
    expect(screen.queryByText('No emergency stop on this printer')).not.toBeInTheDocument();
    expect(commands.emergencyStop).not.toHaveBeenCalled();
  });

  it('keeps Emergency Stop while capabilities are loading', () => {
    render(content(printer, undefined as unknown as PrinterBackendCapabilitiesDto), { wrapper: Wrapper });
    expect(screen.getByRole('button', { name: 'Emergency Stop' })).toBeInTheDocument();
  });

  it('keeps pause, resume, emergency stop and firmware restart immediate', async () => {
    const { rerender } = render(content(printer), { wrapper: Wrapper });
    fireEvent.click(screen.getByRole('button', { name: surface === 'card' ? 'Pause' : 'Pause print' }));
    await waitFor(() => expect(commands.pausePrint).toHaveBeenCalledExactlyOnceWith(printer.id));
    rerender(content({ ...printer, state: 'Paused' }));
    const resume = screen.getByRole('button', { name: surface === 'card' ? 'Resume' : 'Resume print' });
    await waitFor(() => expect(resume).toBeEnabled());
    fireEvent.click(resume);
    await waitFor(() => expect(commands.resumePrint).toHaveBeenCalledExactlyOnceWith(printer.id));
    const stop = screen.getByRole('button', { name: 'Emergency Stop' });
    await waitFor(() => expect(stop).toBeEnabled());
    fireEvent.click(stop);
    await waitFor(() => expect(commands.emergencyStop).toHaveBeenCalledExactlyOnceWith(printer.id));
    rerender(content({ ...printer, state: 'Shutdown' }));
    const restart = screen.getByRole('button', { name: 'Firmware Restart' });
    await waitFor(() => expect(restart).toBeEnabled());
    fireEvent.click(restart);
    await waitFor(() => expect(commands.firmwareRestart).toHaveBeenCalledExactlyOnceWith(printer.id));
    expect(commands.cancelPrint).not.toHaveBeenCalled();
  });

  it('retains per-axis affirmative homing after a full snapshot removes homing', async () => {
    const idle = { ...printer, state: 'Idle', homedAxes: 'x' };
    const { rerender } = render(content(idle), { wrapper: Wrapper });
    expect(screen.getByRole('button', { name: 'Jog X positive' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Jog Y positive' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Jog Z positive' })).toBeDisabled();
    fireEvent.click(screen.getByRole('button', { name: 'Jog X positive' }));
    await waitFor(() => expect(commands.movePrinter).toHaveBeenCalledExactlyOnceWith(printer.id, { x: surface === 'card' ? 1 : 10 }));
    rerender(content({ ...idle, homedAxes: undefined }));
    for (const axis of ['X', 'Y', 'Z']) {
      expect(screen.getByRole('button', { name: `Jog ${axis} positive` })).toBeDisabled();
    }
    expect(commands.movePrinter).toHaveBeenCalledTimes(1);
  });

  it('keeps homing and absolute controls fail-closed without explicit capabilities', () => {
    render(content({ ...printer, state: 'Idle' }, {
      ...capabilities, supportsHoming: undefined, supportsHomingXY: undefined, supportsHomingZ: undefined,
      supportsAbsoluteMovement: undefined, supportsRelativeMovement: false,
    }), { wrapper: Wrapper });
    for (const title of ['Home all axes', 'Home X/Y', 'Home Z']) expect(screen.getByTitle(title)).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Absolute' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Jog X positive' })).toBeDisabled();
    expect(commands.homePrinter).not.toHaveBeenCalled();
  });

  it.each([false, true])('sends Home but not Jog on a home-only printer with supportsMovement=%s', async supportsMovement => {
    render(content({ ...printer, state: 'Idle' }, {
      ...capabilities, supportsMovement, supportsRelativeMovement: false, supportsAbsoluteMovement: false,
      supportsHomingXY: false, supportsHomingZ: false, supportedAxes: ['x', 'y', 'z'],
    }), { wrapper: Wrapper });
    for (const button of screen.getAllByRole('button', { name: /^Jog [XYZ]/ })) {
      expect(button).toBeDisabled();
      fireEvent.click(button);
    }
    expect(screen.getByRole('spinbutton', { name: 'X movement amount' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Home X/Y' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Home Z' })).toBeDisabled();
    const home = screen.getByRole('button', { name: 'Home all axes' });
    expect(home).toBeEnabled();
    fireEvent.click(home);
    await waitFor(() => expect(commands.homePrinter).toHaveBeenCalledExactlyOnceWith(printer.id));
    expect(commands.movePrinter).not.toHaveBeenCalled();
  });

  it('only offers and sends relative moves on declared axes even when XYZ are homed', async () => {
    render(content({ ...printer, state: 'Idle' }, {
      ...capabilities, supportedAxes: ['x'], supportsAbsoluteMovement: false,
    }), { wrapper: Wrapper });
    for (const button of screen.getAllByRole('button', { name: /^Jog [YZ]/ })) {
      expect(button).toBeDisabled();
      fireEvent.click(button);
    }
    expect(screen.getByRole('spinbutton', { name: 'Y movement amount' })).toBeDisabled();
    expect(screen.getByRole('spinbutton', { name: 'X movement amount' })).toBeEnabled();
    fireEvent.click(screen.getByRole('button', { name: 'Jog X negative' }));
    await waitFor(() => expect(commands.movePrinter).toHaveBeenCalledExactlyOnceWith(printer.id, { x: surface === 'card' ? -1 : -10 }));
  });

  it.each([
    ['hotend', 'Extruder', 'Heater Bed', 210],
    ['bed', 'Heater Bed', 'Extruder', 60],
  ] as const)('only sends manual, preset, and cooldown targets to the supported %s', async (heater, label, unsupported, preset) => {
    render(content({ ...printer, state: 'Idle' }, {
      ...capabilities, supportsHotendTemperature: heater === 'hotend', supportsBedTemperature: heater === 'bed',
    }), { wrapper: Wrapper });
    const blocked = screen.getByRole('spinbutton', { name: `${unsupported} target temperature` });
    expect(blocked).toBeDisabled();
    fireEvent.change(blocked, { target: { value: '42' } });
    fireEvent.keyDown(blocked, { key: 'Enter' });
    expect(commands.setTemperatures).not.toHaveBeenCalled();

    const editable = screen.getByRole('spinbutton', { name: `${label} target temperature` });
    fireEvent.change(editable, { target: { value: '45' } });
    fireEvent.keyDown(editable, { key: 'Enter' });
    await waitFor(() => expect(commands.setTemperatures).toHaveBeenCalledExactlyOnceWith(printer.id, { [heater]: 45 }));

    const presets = screen.getByRole('button', { name: 'Apply temperature preset' });
    await waitFor(() => expect(presets).toBeEnabled());
    fireEvent.click(presets);
    const menu = within(screen.getByRole('menu', { name: 'Temperature presets' }));
    expect(menu.queryByRole('group', { name: 'Both heaters' })).not.toBeInTheDocument();
    expect(menu.queryByRole('group', { name: unsupported })).not.toBeInTheDocument();
    fireEvent.click(menu.getByRole('menuitem', { name: `${label} PLA, ${preset}°C` }));
    await waitFor(() => expect(commands.setTemperatures).toHaveBeenNthCalledWith(2, printer.id, { [heater]: preset }));

    const cooldown = screen.getByRole('button', { name: 'Cooldown' });
    await waitFor(() => expect(cooldown).toBeEnabled());
    fireEvent.click(cooldown);
    await waitFor(() => expect(commands.setTemperatures).toHaveBeenNthCalledWith(3, printer.id, { [heater]: 0 }));
    expect(commands.setTemperatures).toHaveBeenCalledTimes(3);
    expect(commands.turnOffHeaters).not.toHaveBeenCalled();
  });
});

describe('shared command handlers', () => {
  it('never infers a warning from message text or a warning code on an unrelated command', async () => {
    const message = 'Test printer accepted Cancel, but a print may still start. Check the printer.';
    commands.cancelPrint.mockResolvedValueOnce({ success: true, message });
    commands.emergencyStop.mockResolvedValueOnce({ success: true, warningCode: 'start_in_progress', message });
    const { result } = renderHook(() => usePrinterControls(printer, capabilities), { wrapper: Wrapper });
    await act(async () => result.current.actionBarProps.onControlAction('cancel'));
    await act(async () => result.current.cancelConfirmation.onConfirm());
    await act(async () => result.current.actionBarProps.onControlAction('stop'));
    expect(commands.cancelPrint).toHaveBeenCalledExactlyOnceWith(printer.id);
    expect(commands.emergencyStop).toHaveBeenCalledExactlyOnceWith(printer.id);
    expect(warningToast).not.toHaveBeenCalled();
    expect(successToast).not.toHaveBeenCalled();
    expect(errorToast).not.toHaveBeenCalled();
  });

  it('permits Cancel confirmation during Stop but drops same-tick ordinary commands without replay', async () => {
    let finish!: (value: CommandResult) => void;
    commands.emergencyStop.mockReturnValueOnce(new Promise<CommandResult>(resolve => { finish = resolve; }));
    const { result } = renderHook(() => usePrinterControls(printer, capabilities), { wrapper: Wrapper });
    const send = result.current.actionBarProps.onControlAction;
    act(() => {
      void send('stop');
      void send('stop');
      void send('pause');
      void send('resume');
      void send('cancel');
      void send('firmware-restart');
      result.current.movementProps.onDisableMotors();
    });
    expect(result.current.actionBarProps.controlActionPending).toBe(true);
    expect(result.current.cancelConfirmation.isOpen).toBe(true);
    act(() => result.current.cancelConfirmation.onClose());
    await act(async () => finish({ success: false, error: 'Stop request refused' }));
    expect(errorToast).toHaveBeenCalledWith('Emergency Stop request rejected for Test printer. Check the printer before retrying.');
    expect(result.current.actionBarProps.controlActionPending).toBe(false);
    expect(commands.emergencyStop).toHaveBeenCalledExactlyOnceWith(printer.id);
    for (const command of [commands.pausePrint, commands.resumePrint, commands.cancelPrint, commands.firmwareRestart, commands.disableMotors]) {
      expect(command).not.toHaveBeenCalled();
    }
    expect(result.current.cancelConfirmation.isOpen).toBe(false);
  });

  it('does not lock the newly selected printer or attribute a late reply to it', async () => {
    let finish!: (value: CommandResult) => void;
    commands.emergencyStop.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    const { result, rerender } = renderHook((value: Printer) => usePrinterControls(value, capabilities), {
      initialProps: printer, wrapper: Wrapper,
    });
    act(() => { void result.current.actionBarProps.onControlAction('stop'); });
    rerender({ ...printer, id: 'other', name: 'Workshop' });
    expect(result.current.actionBarProps.emergencyStopPending).toBe(false);
    await act(async () => { await result.current.actionBarProps.onControlAction('stop'); });
    expect(commands.emergencyStop).toHaveBeenLastCalledWith('other');
    await act(async () => finish({ success: false }));
    expect(errorToast).toHaveBeenCalledExactlyOnceWith('Emergency Stop request rejected for Test printer. Check the printer before retrying.');
    expect(successToast).not.toHaveBeenCalled();
  });

  it('guards duplicate confirmation callbacks before React publishes pending state', async () => {
    let finish!: (value: CommandResult) => void;
    commands.cancelPrint.mockImplementation(() => new Promise<CommandResult>(resolve => { finish = resolve; }));
    const { result } = renderHook(() => usePrinterControls(printer, capabilities), { wrapper: Wrapper });
    await act(async () => { await result.current.actionBarProps.onControlAction('cancel'); });
    const confirm = result.current.cancelConfirmation.onConfirm;
    act(() => { confirm(); confirm(); });
    expect(commands.cancelPrint).toHaveBeenCalledExactlyOnceWith(printer.id);
    await act(async () => finish({ success: true }));
  });

  it('invalidates sidebar consent before a newly selected printer finishes loading', () => {
    const { rerender } = render(<PrinterDetailsSidebar printerId={printer.id} printer={printer}
      backendCapabilities={capabilities} onClose={vi.fn()} />, { wrapper: Wrapper });
    fireEvent.click(screen.getByRole('button', { name: 'Cancel print' }));
    rerender(<PrinterDetailsSidebar printerId="loading-printer" printer={printer}
      backendCapabilities={capabilities} onClose={vi.fn()} />);
    expect(screen.queryByRole('dialog', { name: 'Cancel print?' })).not.toBeInTheDocument();
    expect(commands.cancelPrint).not.toHaveBeenCalled();
  });

  it('guards motion handlers as well as buttons and retains axis-specific homing APIs', async () => {
    const { result } = renderHook(() => usePrinterControls({ ...printer, state: 'Idle', homedAxes: 'x' }, capabilities), { wrapper: Wrapper });
    await act(async () => {
      await result.current.movementProps.onMove('Y', 1);
      await result.current.movementProps.onMoveTo?.({ y: 5 });
      await result.current.movementProps.onMoveTo?.({ x: Number.NaN });
    });
    expect(commands.movePrinter).not.toHaveBeenCalled();
    expect(commands.movePrinterTo).not.toHaveBeenCalled();
    await act(async () => { await result.current.movementProps.onHome('xy'); });
    expect(commands.homeXY).toHaveBeenCalledExactlyOnceWith(printer.id);
    await act(async () => { await result.current.movementProps.onHome('z'); });
    expect(commands.homeZ).toHaveBeenCalledExactlyOnceWith(printer.id);
    expect(commands.homePrinter).not.toHaveBeenCalled();
  });

  it('blocks heat presets and heater shutdown while printing, then enforces heater limits and uses shutdown when idle', async () => {
    const { result, rerender } = renderHook(({ value }) => usePrinterControls(value,
      { ...capabilities, supportsHeaterShutdown: true }, { capabilities: {
        id: 'limits-1', printerId: printer.id, printerName: printer.name,
        hasHeatedBed: true, hasEnclosure: false, multiMaterial: false, isAvailable: true,
        supportsAutoLeveling: false, lastUpdated: new Date('2026-11-15T00:00:00Z'),
        maxHotendTemp: 180, maxBedTemp: 120,
      } }),
    { initialProps: { value: printer }, wrapper: Wrapper });
    expect(result.current.temperatureProps.canCooldown).toBe(false);
    await act(async () => {
      await result.current.temperatureProps.onApplyPreset('PLA');
      await result.current.temperatureProps.onApplyPreset('cooldown');
    });
    expect(commands.turnOffHeaters).not.toHaveBeenCalled();
    expect(commands.setTemperatures).not.toHaveBeenCalled();
    rerender({ value: { ...printer, state: 'Idle' } });
    await act(async () => { await result.current.temperatureProps.onApplyPreset('PLA'); });
    expect(errorToast).toHaveBeenCalledWith(expect.stringContaining('180'));
    expect(commands.setTemperatures).not.toHaveBeenCalled();
    await act(async () => { await result.current.temperatureProps.onApplySingleHeaterPreset('bed', 'PLA'); });
    expect(commands.setTemperatures).toHaveBeenCalledExactlyOnceWith(printer.id, { bed: 60 });
    await act(async () => { await result.current.temperatureProps.onApplyPreset('cooldown'); });
    expect(commands.turnOffHeaters).toHaveBeenCalledExactlyOnceWith(printer.id);
  });

  it.each([
    ['Printing', false], ['Paused', false], ['Printing', true], ['Paused', true],
  ] as const)('disables cooldown and presets while %s (heater shutdown: %s), keeping manual targets', async (state, supportsHeaterShutdown) => {
    const caps = { ...capabilities, supportsHotendTemperature: true, supportsBedTemperature: true,
      supportsTemperatureControlDuringPrint: true, supportsHeaterShutdown };
    const { result } = renderHook(() => usePrinterControls({ ...printer, state }, caps), { wrapper: Wrapper });
    expect(result.current.temperatureProps.canCooldown).toBe(false);
    expect(result.current.temperatureProps.presetsDisabled).toBe(true);
    expect(result.current.temperatureProps.canSetTemperatures).toBe(true);
    await act(async () => {
      await result.current.temperatureProps.onApplyPreset('cooldown');
      await result.current.temperatureProps.onApplyPreset('PLA');
      await result.current.temperatureProps.onApplySingleHeaterPreset('bed', 'PLA');
    });
    expect(commands.setTemperatures).not.toHaveBeenCalled();
    expect(commands.turnOffHeaters).not.toHaveBeenCalled();
  });

  it.each([
    ['omitted', { supportsRelativeMovement: undefined, supportedAxes: undefined }, ['X', 'Y', 'Z']],
    ['partial', { supportedAxes: ['y'] }, ['Y']],
    ['empty', { supportedAxes: [] }, []],
    ['home-only', { supportsRelativeMovement: false, supportedAxes: ['x', 'y', 'z'] }, []],
  ] satisfies [string, Partial<PrinterBackendCapabilitiesDto>, string[]][])('guards direct jog sends with %s axis capabilities', async (_label, flags, expected) => {
    const { result } = renderHook(() => usePrinterControls({ ...printer, state: 'Idle' }, { ...capabilities, ...flags }),
      { wrapper: Wrapper });
    for (const axis of ['X', 'Y', 'Z'] as const) {
      await act(async () => { await result.current.movementProps.onMove(axis, 2); });
    }
    expect(commands.movePrinter.mock.calls).toEqual(expected.map(axis => [printer.id, { [axis.toLowerCase()]: 2 }]));
  });

  it.each([
    ['legacy', {}, { hotend: 210, bed: 60 }, { hotend: 0, bed: 0 }],
    ['bed only', { supportsHotendTemperature: false, supportsBedTemperature: true, supportsHeaterShutdown: true }, { bed: 60 }, { bed: 0 }],
    ['neither', { supportsHotendTemperature: false, supportsBedTemperature: false, supportsHeaterShutdown: true }, null, null],
  ] satisfies [string, Partial<PrinterBackendCapabilitiesDto>, object | null, object | null][])('filters combined presets and cooldown with %s heater capabilities', async (_label, flags, heat, cool) => {
    const caps = { ...capabilities, ...flags };
    const { result } = renderHook(() => usePrinterControls({ ...printer, state: 'Idle' }, caps),
      { wrapper: Wrapper });
    await act(async () => {
      if (caps.supportsHotendTemperature === false) await result.current.temperatureProps.onApplySingleHeaterPreset('hotend', 'PLA');
      await result.current.temperatureProps.onApplyPreset('PLA');
      await result.current.temperatureProps.onApplyPreset('cooldown');
    });
    expect(commands.setTemperatures.mock.calls).toEqual(heat ? [[printer.id, heat], [printer.id, cool]] : []);
    expect(commands.turnOffHeaters).not.toHaveBeenCalled();
  });

  it.each([
    ['PCL while capabilities load or fail', 'PrusaConnectLocal', undefined, false],
    ['PCL without discovered heater verbs', 'PrusaConnectLocal', {}, false],
    ['PCL with discovered heater verbs', 'PrusaConnectLocal', { supportsHotendTemperature: true, supportsBedTemperature: true }, true],
    ['PrusaLink while capabilities load', PrinterBackend.PrusaLink, undefined, true],
  ] satisfies [string, string, Partial<PrinterBackendCapabilitiesDto> | undefined, boolean][])('gates heater edits and presets for %s', async (_label, backend, flags, allowed) => {
    const pcl = { ...printer, state: 'Idle', backend: backend as PrinterBackend };
    const caps = flags && { ...capabilities, backend: pcl.backend, ...flags };
    const { result } = renderHook(() => usePrinterControls(pcl, caps), { wrapper: Wrapper });
    const { temperatureProps } = result.current;
    expect([temperatureProps.canSetTemperatures, temperatureProps.canCooldown,
      temperatureProps.supportsHotendTemperature, temperatureProps.supportsBedTemperature]).toEqual(Array(4).fill(allowed));
    await act(async () => {
      await temperatureProps.onApplyPreset('PLA');
      await temperatureProps.onApplySingleHeaterPreset('bed', 'PLA');
      await temperatureProps.onApplyPreset('cooldown');
    });
    expect(commands.setTemperatures).toHaveBeenCalledTimes(allowed ? 3 : 0);
  });

  it.each([
    ['PrusaConnectLocal', true],
    [PrinterBackend.PrusaLink, false],
  ] as const)('requires confirmed homing before jog only for %s', (backend, required) => {
    const value = { ...printer, state: 'Idle', backend: backend as PrinterBackend };
    const { result } = renderHook(() => usePrinterControls(value, { ...capabilities, backend: value.backend }), { wrapper: Wrapper });
    expect(result.current.movementProps.homingConfirmationRequired).toBe(required);
  });

  it('retains filament load/unload, extrusion direction and speed conversion', async () => {
    const { result, rerender } = renderHook(({ value }) => usePrinterControls(value, capabilities),
      { initialProps: { value: { ...printer, state: 'Idle' } }, wrapper: Wrapper });
    await act(async () => { result.current.filamentControl?.onAction('load'); });
    await waitFor(() => expect(commands.loadFilament).toHaveBeenCalledExactlyOnceWith(printer.id));
    await act(async () => { result.current.filamentControl?.onAction('unload'); });
    await waitFor(() => expect(commands.unloadFilament).toHaveBeenCalledExactlyOnceWith(printer.id));
    await act(async () => {
      result.current.movementProps.onExtrudeStepChange(10);
      result.current.movementProps.onExtrudeSpeedChange(5);
    });
    await act(async () => { await result.current.movementProps.onExtrude('retract'); });
    expect(commands.extrudeFilament).toHaveBeenCalledExactlyOnceWith(printer.id, -10, 300);
    rerender({ value: { ...printer, state: 'Printing' } });
    await act(async () => { result.current.filamentControl?.onAction('load'); });
    expect(commands.loadFilament).toHaveBeenCalledTimes(1);
    expect(result.current.filamentControl?.blockedReason).toBe('Not available while printing');
  });
});
