vi.mock('@/features/printers/components/MmuControlBox', () => ({ MmuControlBox: () => <div data-testid="mmu-controls" /> }));
const authMock = vi.hoisted(() => ({ allowed: true }));
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => ({ hasPermission: () => authMock.allowed }) }));
const controlsModeMock = vi.hoisted(() => ({ mode: "guided" as "guided" | "expert" }));
vi.mock("@/features/printers/hooks/use-printer-controls-mode", () => ({
  usePrinterControlsMode: () => ({ mode: controlsModeMock.mode }),
}));

import {
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import type { UseQueryOptions } from "@tanstack/react-query";
import { describe, expect, it, vi, beforeEach } from "vitest";
import {
  PrinterBackend,
  type CommandResult,
  type Printer,
  type PrinterDetails,
  type PrinterSensor,
  type PrinterBackendCapabilitiesDto,
  type PrintJobObjectListDto,
} from "@/types/api";
import { PrinterDetailsSidebar } from "../PrinterDetailsSidebar";
import { PrintProgressBar } from "@/features/printers/components/PrintProgressBar";
import type { PrinterStatistics } from "@/types/maintenance";
import { AuthContext } from "@/common/contexts/auth-context";
import type { AuthContextType } from "@/contexts/AuthContextValue";
import type { PrinterMovement } from "@/features/printers/hooks/use-printer-movement";

function chooseTemperaturePreset(value: string) {
  fireEvent.click(screen.getByRole('button', { name: 'Apply temperature preset' }));
  const label = value.includes(':') ? value.replace('hotend:', 'Extruder ').replace('bed:', 'Heater Bed ') : `Both heaters ${value}`;
  fireEvent.click(screen.getByRole('menuitem', { name: new RegExp(`^${label},`) }));
}

const mockInvalidateQueries = vi.fn();
const mockSetQueryData = vi.fn();
const mockRefetch = vi.fn();
const mockPrintJobObjectsRefetch = vi.fn();
const mockExcludePrintJobObject = vi.fn();
const mockHomePrinter = vi.fn();
const mockHomeXY = vi.fn();
const mockHomeZ = vi.fn();
const mockMovePrinter = vi.fn();
const mockToastError = vi.fn();
const mockMovePrinterTo = vi.fn();
const mockGetPrinterVersionInfo = vi.fn();
const mockSetTemperatures = vi.fn();
const mockTurnOffHeaters = vi.fn();
const mockCancelPrint = vi.fn();
const mockPausePrint = vi.fn();
let mockPrinterDetails: Partial<PrinterDetails> | undefined;
vi.mock("@/features/printers/hooks/use-printer-movement", () => ({
  usePrinterMovement: (printer: Printer) => ({
    blocked: false,
    execute: async ({ kind, ...move }: PrinterMovement) => {
      switch (kind) {
        case "HomeAll":
          return mockHomePrinter(printer.id);
        case "HomeXY":
          return mockHomeXY(printer.id);
        case "HomeZ":
          return mockHomeZ(printer.id);
        case "Jog":
          return mockMovePrinter(printer.id, move);
        case "MoveTo":
          return mockMovePrinterTo(printer.id, move);
      }
    },
  }),
}));
let capturedStatisticsQueryOptions:
  UseQueryOptions<PrinterStatistics> | undefined;
let mockStatisticsData: PrinterStatistics | undefined;
let mockPrintJobObjectsData: PrintJobObjectListDto | undefined;
let mockVersionData: Record<string, unknown> | undefined;

vi.mock("sonner", () => ({
  toast: {
    error: (...args: unknown[]) => mockToastError(...args),
    success: vi.fn(),
  },
}));

vi.mock("@tanstack/react-query", () => ({
  useQuery: (options: UseQueryOptions<PrinterStatistics>) => {
    if (
      Array.isArray(options.queryKey) &&
      options.queryKey[0] === "printerStatistics"
    ) {
      capturedStatisticsQueryOptions = options;
      return {
        data: mockStatisticsData,
        isLoading: false,
        refetch: mockRefetch,
      };
    }

    if (
      Array.isArray(options.queryKey) &&
      options.queryKey[0] === "printerVersion"
    ) {
      return {
        data: mockVersionData,
        isLoading: false,
        refetch: mockRefetch,
      };
    }

    return {
      data: undefined,
      isLoading: false,
      refetch: mockRefetch,
    };
  },
  useQueryClient: () => ({
    invalidateQueries: mockInvalidateQueries,
    setQueryData: mockSetQueryData,
  }),
  useMutation: (options: {
    mutationFn: (name: string) => Promise<CommandResult>;
    onSuccess?: (result: CommandResult, name: string) => void | Promise<void>;
    onError?: (error: Error) => void;
  }) => ({
    isPending: false,
    mutate: (name: string) => {
      void options
        .mutationFn(name)
        .then((result) => options.onSuccess?.(result, name))
        .catch((error: Error) => options.onError?.(error));
    },
  }),
}));

vi.mock("@/common/hooks/useApi", () => ({
  queryKeys: {
    printJobObjects: (printerId: string) => [
      "printers",
      printerId,
      "printjob",
      "objects",
    ],
  },
  usePrinter: () => ({
    data: undefined,
    isLoading: false,
    refetch: mockRefetch,
  }),
  usePrinterDetails: () => ({ data: mockPrinterDetails }),
  usePrintJobObjects: () => ({
    data: mockPrintJobObjectsData,
    isLoading: false,
    isFetching: false,
    refetch: mockPrintJobObjectsRefetch,
  }),
}));

vi.mock("@/services/api", () => ({
  apiClient: {
    cancelPrint: (printerId: string) => mockCancelPrint(printerId),
    pausePrint: (printerId: string) => mockPausePrint(printerId),
    turnOffHeaters: (printerId: string) => mockTurnOffHeaters(printerId),
    setTemperatures: (printerId: string, targets: object) => mockSetTemperatures(printerId, targets),
    getPrinterVersionInfo: (printerId: string, options?: { forceRefresh?: boolean }) =>
      mockGetPrinterVersionInfo(printerId, options),
    excludePrintJobObject: (printerId: string, name: string) =>
      mockExcludePrintJobObject(printerId, name),
    homePrinter: (printerId: string) => mockHomePrinter(printerId),
    homeXY: (printerId: string) => mockHomeXY(printerId),
    homeZ: (printerId: string) => mockHomeZ(printerId),
    movePrinter: (printerId: string, move: unknown) =>
      mockMovePrinter(printerId, move),
    movePrinterTo: (printerId: string, move: unknown) =>
      mockMovePrinterTo(printerId, move),
  },
}));

vi.mock("@/common/hooks/usePrinterDisplay", () => ({
  usePrinterDisplay: (printer: Printer) => printer,
}));

vi.mock("@/common/hooks/useSpoolmanConfigured", () => ({
  useSpoolmanConfigured: () => ({ ready: false }),
}));

vi.mock("@/features/printers/hooks/useAutoDispatch", () => ({
  useAutoDispatchStatus: () => ({ data: undefined }),
  usePrinterBedClear: () => ({ data: undefined }),
  useMarkPrinterBedClear: () => ({ mutate: vi.fn(), isPending: false }),
}));

vi.mock("@/features/printers/components/PrinterHistoryModal", () => ({
  PrinterHistoryModal: () => null,
}));

vi.mock("@/features/printers/components/PrinterFilesModal", () => ({
  PrinterFilesModal: () => null,
}));

vi.mock("@/features/printers/components/SpoolPickerModal", () => ({
  SpoolPickerModal: () => null,
}));

const printer: Printer = {
  id: "printer-1",
  name: "Printer Alpha",
  manufacturerName: "Prusa",
  modelName: "MK4",
  backend: PrinterBackend.PrusaLink,
  isOnline: true,
  backendUrl: "http://printer.local",
  isReachable: true,
  isEnabled: true,
  state: "Idle",
  homedAxes: "xyz",
  hotendTemp: 25,
  hotendTarget: 0,
  bedTemp: 23,
  bedTarget: 0,
  x: 0,
  y: 0,
  z: 0,
};

function capabilities(
  overrides: Partial<PrinterBackendCapabilitiesDto> = {},
): PrinterBackendCapabilitiesDto {
  return {
    printerId: printer.id,
    printerName: printer.name,
    backend: printer.backend,
    supportsCamera: true,
    supportsFileDownload: true,
    supportsFileList: true,
    supportsFileUpload: true,
    supportsStartPrint: true,
    supportsControlOperations: true,
    supportsFileMetadata: true,
    supportsMovement: true,
    supportsRelativeMovement: true,
    supportsAbsoluteMovement: true,
    supportsHoming: true,
    supportsHomingXY: true,
    supportsHomingZ: true,
    supportsTemperatureControl: true,
    supportsPrinterInformation: true,
    supportsHistory: true,
    supportsFilamentControl: false,
    supportsObjectExclusion: false,
    ...overrides,
  };
}

describe("PrinterDetailsSidebar", () => {
  beforeEach(() => {
    authMock.allowed = true;
    capturedStatisticsQueryOptions = undefined;
    mockStatisticsData = undefined;
    mockPrintJobObjectsData = undefined;
    mockVersionData = undefined;
    mockGetPrinterVersionInfo.mockReset();
    mockPrinterDetails = undefined;
    mockSetTemperatures.mockReset().mockResolvedValue({ success: true });
    mockTurnOffHeaters.mockReset().mockResolvedValue({ success: true });
    mockCancelPrint.mockReset().mockResolvedValue({ success: true });
    mockPausePrint.mockReset().mockResolvedValue({ success: true });
    mockInvalidateQueries.mockClear();
    mockRefetch.mockClear();
    mockPrintJobObjectsRefetch.mockClear();
    mockSetQueryData.mockClear();
    mockExcludePrintJobObject.mockReset();
    mockExcludePrintJobObject.mockResolvedValue({
      success: true,
      message: "Object skipped",
    });
    mockHomePrinter.mockReset();
    mockHomeXY.mockReset();
    mockHomeZ.mockReset();
    mockMovePrinter.mockReset();
    mockToastError.mockReset();
    localStorage.clear();
    for (const command of [
      mockHomePrinter,
      mockHomeXY,
      mockHomeZ,
      mockMovePrinter,
      mockMovePrinterTo,
    ]) {
      command.mockReset().mockResolvedValue({ success: true });
    }
  });

  it.each([true, false])("does not show service status in the sidebar when isEnabled is %s", (isEnabled) => {
    render(<PrinterDetailsSidebar printerId={printer.id} printer={{ ...printer, isEnabled }} onClose={vi.fn()} />);
    const sidebar = screen.getByRole("complementary", { name: `${printer.name} details` });
    expect(within(sidebar).getByText("Live printer controls and status")).toBeInTheDocument();
    expect(within(sidebar).queryByText(/^(In|Out of) Service$/i)).not.toBeInTheDocument();
  });

  it("only cancels after explicit confirmation and leaves pause unchanged", async () => {
    render(<PrinterDetailsSidebar printerId={printer.id} printer={{ ...printer, state: "Printing", jobName: "benchy.gcode" }}
      backendCapabilities={capabilities()} onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole("button", { name: "Pause print" }));
    await waitFor(() => expect(mockPausePrint).toHaveBeenCalledExactlyOnceWith(printer.id));
    fireEvent.click(screen.getByRole("button", { name: "Cancel print" }));
    expect(mockCancelPrint).not.toHaveBeenCalled();
    const dialog = screen.getByRole("dialog", { name: "Cancel print?" });
    expect(dialog).toHaveTextContent('benchy.gcode');
    expect(dialog).toHaveTextContent(printer.name);
    fireEvent.click(within(dialog).getByRole("button", { name: "Keep printing" }));
    expect(mockCancelPrint).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Cancel print" }));
    fireEvent.click(within(screen.getByRole("dialog", { name: "Cancel print?" })).getByRole("button", { name: "Cancel print" }));
    await waitFor(() => expect(mockCancelPrint).toHaveBeenCalledExactlyOnceWith(printer.id));
  });

  it("dismisses a stale confirmation when the printer, print or state changes", () => {
    const current = { ...printer, state: "Printing", jobName: "benchy.gcode" };
    const renderPrinter = (value: Printer) => <PrinterDetailsSidebar printerId={value.id} printer={value}
      backendCapabilities={capabilities()} onClose={vi.fn()} />;
    const { rerender } = render(renderPrinter(current));
    for (const changed of [
      { ...current, id: "printer-2" },
      { ...current, jobName: "different.gcode" },
      { ...current, state: "Idle" },
    ]) {
      rerender(renderPrinter(current));
      fireEvent.click(screen.getByRole("button", { name: "Cancel print" }));
      expect(screen.getByRole("dialog", { name: "Cancel print?" })).toBeInTheDocument();
      rerender(renderPrinter(changed));
      expect(screen.queryByRole("dialog", { name: "Cancel print?" })).not.toBeInTheDocument();
      rerender(renderPrinter(current));
      expect(screen.queryByRole("dialog", { name: "Cancel print?" })).not.toBeInTheDocument();
    }
    expect(mockCancelPrint).not.toHaveBeenCalled();
  });

  it.each(['Printing', 'Paused'])('keeps manual edits but disables presets and uses explicit heater shutdown while %s', async state => {
    render(<PrinterDetailsSidebar printerId={printer.id} printer={{ ...printer, state, backend: PrinterBackend.Moonraker,
      activeExtruderId: 'extruder', sensors: [{ id: 'extruder', displayName: 'Extruder', kind: 'Nozzle', available: true, readings: [],
        writable: [{ quantity: 'TargetTemperature', unit: 'Celsius', min: 0, max: 300, step: null, allowZero: true }] }] }}
      backendCapabilities={capabilities({ backend: PrinterBackend.Moonraker, supportsHeaterShutdown: true })}
      onClose={vi.fn()} />);
    expect(screen.getByRole('spinbutton', { name: 'Extruder target temperature' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Apply temperature preset' })).toBeDisabled();
    fireEvent.click(screen.getByRole('button', { name: 'Cooldown' }));
    await waitFor(() => expect(mockTurnOffHeaters).toHaveBeenCalledExactlyOnceWith(printer.id));
    expect(mockSetTemperatures).not.toHaveBeenCalled();
  });

  it('allows the native Moonraker hotend command when REST omits its identity', () => {
    render(<PrinterDetailsSidebar printerId={printer.id} printer={{ ...printer, backend: PrinterBackend.Moonraker }}
      backendCapabilities={capabilities({ backend: PrinterBackend.Moonraker })} onClose={vi.fn()} />);
    expect(screen.getByRole('spinbutton', { name: 'Extruder target temperature' })).toBeEnabled();
  });

  it("mutes heater glyphs like the compact card when hot telemetry disappears despite retained display values", () => {
    const hot = { ...printer, hotendTemp: 205, bedTemp: 60 };
    const contents = (current: Printer) => <>
      <div data-testid="compact-temperature-reference">
        <PrintProgressBar progress={0} jobName={null} isActive={false} showTemperatures
          hotendTemp={current.hotendTemp} bedTemp={current.bedTemp} isOnline={current.isOnline} />
      </div>
      <PrinterDetailsSidebar printerId={printer.id} printer={current}
        backendCapabilities={capabilities()} onClose={vi.fn()} />
    </>;
    const { container, rerender } = render(contents(hot));
    const thermal = () => container.querySelector('[data-printer-sensor-section="Temperatures"]')!;
    for (const svg of thermal().querySelectorAll('[data-sensor-glyph] svg')) {
      expect(svg).toHaveClass("opacity-100");
    }
    rerender(contents({ ...hot, hotendTemp: undefined, bedTemp: undefined }));
    expect(thermal()).toHaveTextContent("205.0°C");
    expect(thermal()).toHaveTextContent("60.0°C");
    for (const [kind, title] of [["Nozzle", "Extruder temperature"], ["Bed", "Heater Bed temperature"]]) {
      const actual = thermal().querySelector(`[data-sensor-glyph="${kind}"] svg`)!;
      const compact = within(screen.getByTestId("compact-temperature-reference")).getByTitle(title).querySelector("svg")!;
      expect(actual).toHaveClass("opacity-40");
      expect(actual.querySelector("path")).toHaveAttribute("d", compact.querySelector("path")!.getAttribute("d"));
      for (const color of ["text-pf-error", "text-pf-accent"]) {
        expect(actual.classList.contains(color)).toBe(compact.classList.contains(color));
      }
    }
    expect(mockSetTemperatures).not.toHaveBeenCalled();
  });

  it('does not resurrect last-known numbers after an authoritative Moonraker snapshot clears them', () => {
    const hot: Printer = { ...printer, backend: PrinterBackend.Moonraker, activeExtruderId: 'extruder3',
      hotendTemp: 205, bedTemp: 60, sensors: [] };
    const contents = (current: Printer) => <PrinterDetailsSidebar printerId={printer.id} printer={current}
      backendCapabilities={capabilities({ backend: PrinterBackend.Moonraker })} onClose={vi.fn()} />;
    const { container, rerender } = render(contents(hot));
    const thermal = () => container.querySelector('[data-printer-sensor-section="Temperatures"]')!;
    expect(thermal()).toHaveTextContent('205.0°C');
    expect(thermal()).toHaveTextContent('60.0°C');
    rerender(contents({ ...hot, activeExtruderId: null, hotendTemp: undefined, bedTemp: undefined }));
    expect(thermal()).not.toHaveTextContent('205.0°C');
    expect(thermal()).not.toHaveTextContent('60.0°C');
    expect(screen.getByRole('spinbutton', { name: 'Extruder target temperature' })).toBeEnabled();
    expect(mockSetTemperatures).not.toHaveBeenCalled();
  });

  it.each([PrinterBackend.Moonraker, PrinterBackend.PrusaLink])(
    "routes %s Home All/XY/Z, jog and edited-axis Enter through direct commands",
    async (backend) => {
      localStorage.setItem("auth-token", crypto.randomUUID());
      const moonraker = {
        ...printer,
        id: "11111111-1111-4111-8111-111111111111",
        backend, homedAxes: 'xyz',
      };
      const auth = {
        isAuthenticated: true,
        user: { id: "sidebar-user" },
        hasRole: () => false,
        hasPermission: () => false,
      } as unknown as AuthContextType;
      render(
        <AuthContext.Provider value={auth}>
          <PrinterDetailsSidebar
            printerId={moonraker.id}
            printer={moonraker}
            backendCapabilities={capabilities({ backend, supportsAbsoluteMovement: backend === PrinterBackend.Moonraker })}
            onClose={vi.fn()}
          />
        </AuthContext.Provider>,
      );
      for (const [title, command] of [
        ["Home all axes", mockHomePrinter],
        ["Home X/Y", mockHomeXY],
        ["Home Z", mockHomeZ],
      ] as const) {
        await waitFor(() => expect(screen.getByTitle(title)).toBeEnabled());
        fireEvent.click(screen.getByTitle(title));
        await waitFor(() =>
          expect(command).toHaveBeenLastCalledWith(moonraker.id),
        );
      }
      await waitFor(() =>
        expect(
          screen.getByRole("button", { name: "Jog Y positive" }),
        ).toBeEnabled(),
      );
      fireEvent.click(screen.getByRole("button", { name: "Jog Y positive" }));
      await waitFor(() =>
        expect(mockMovePrinter).toHaveBeenLastCalledWith(moonraker.id, {
          y: 10,
        }),
      );
      if (backend !== PrinterBackend.Moonraker) {
        expect(screen.getByRole('button', { name: 'Absolute' })).toBeDisabled();
        const input = screen.getByLabelText('X movement amount');
        await waitFor(() => expect(input).toBeEnabled());
        fireEvent.change(input, { target: { value: '-5' } });
        fireEvent.keyDown(input, { key: 'Enter' });
        await waitFor(() => expect(mockMovePrinter).toHaveBeenLastCalledWith(moonraker.id, { x: -5 }));
        expect(mockMovePrinterTo).not.toHaveBeenCalled();
        return;
      }
      await waitFor(() =>
        expect(screen.getByLabelText("X absolute target")).toBeEnabled(),
      );
      fireEvent.change(screen.getByLabelText("X absolute target"), {
        target: { value: "110" },
      });
      fireEvent.change(screen.getByLabelText("Y absolute target"), {
        target: { value: "120" },
      });
      expect(screen.queryByText("GO")).not.toBeInTheDocument();
      fireEvent.keyDown(screen.getByLabelText("X absolute target"), {
        key: "Enter",
      });
      await waitFor(() =>
        expect(mockMovePrinterTo).toHaveBeenLastCalledWith(moonraker.id, {
          x: 110,
        }),
      );
      await waitFor(() =>
        expect(screen.getByLabelText("Z absolute target")).toBeEnabled(),
      );
      fireEvent.change(screen.getByLabelText("Z absolute target"), {
        target: { value: "15" },
      });
      fireEvent.keyDown(screen.getByLabelText("Z absolute target"), {
        key: "Enter",
      });
      await waitFor(() =>
        expect(mockMovePrinterTo).toHaveBeenLastCalledWith(moonraker.id, {
          z: 15,
        }),
      );
      expect(mockMovePrinterTo).toHaveBeenCalledTimes(2);
      expect(
        screen.queryByText(/Motion Ready|Operation ID/i),
      ).not.toBeInTheDocument();
    },
  );

  it("bounds content layout on desktop and lets the inner region scroll", () => {
    const { container } = render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={printer}
        onClose={vi.fn()}
        layout="content"
      />,
    );

    const shell = container.firstElementChild;
    expect(shell).toHaveClass(
      "w-full",
      "max-w-sm",
      "overflow-hidden",
      "flex",
      "flex-col",
    );
    expect(shell).toHaveClass("lg:max-h-[calc(100dvh-5rem)]", "lg:min-h-0");

    const scrollRegion = shell?.querySelector(".overflow-y-auto");
    expect(scrollRegion).toHaveClass("flex-1", "min-h-0", "overflow-y-auto");
  });

  it.each([
    ["queue/start permission is denied", false, true, true, true, true],
    ["the printer is disabled", true, false, true, true, true],
    ["control is permitted and the printer is enabled", true, true, true, true, true],
    ["the printer is offline", true, true, false, true, true],
    ["the sensor is unavailable", true, true, true, false, true],
    ["the backend cannot write sensors", true, true, true, true, false],
  ])("gates sensor write controls when %s", (_label, allowed, enabled, online, available, control) => {
    authMock.allowed = allowed;
    const fan: PrinterSensor = {
      id: "fan0",
      displayName: "Part fan",
      kind: "Fan",
      fanRole: "PartCooling",
      readings: [{ quantity: "FanSpeed", value: 40, unit: "Percent" }],
      available,
      writable: [{ quantity: "FanSpeed", min: 0, max: 100, step: null, unit: "Percent" }],
    };
    const heater: PrinterSensor = {
      id: 'heater_generic box1', kind: 'Chamber', displayName: 'Heater Box1', available,
      readings: [{ quantity: 'Temperature', value: 36, unit: 'Celsius' }, { quantity: 'TargetTemperature', value: 40, unit: 'Celsius' }],
      writable: [{ quantity: 'TargetTemperature', min: 0, max: 80, step: 1, unit: 'Celsius' }],
    };
    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={{ ...printer, isEnabled: enabled, isOnline: online, sensors: [fan, heater] }}
        backendCapabilities={capabilities({ supportsSensorControl: control })}
        onClose={vi.fn()}
        layout="content"
      />,
    );

    for (const role of ['spinbutton', 'slider'] as const) {
      const input = screen.getByRole(role, { name: /^Set Part Fan/ });
      if (allowed && enabled && online && control) expect(input).toBeEnabled();
      else expect(input).toBeDisabled();
    }
    expect(screen.getByRole('spinbutton', { name: 'Set Heater Box1 Target' })).toHaveProperty(
      'disabled', !(allowed && enabled && online && control),
    );
  });

  it.each([
    ['Extruder', 250, 'hotend', '210.5', '220'],
    ['Heater Bed', 100, 'bed', '60.5', '65'],
  ] as const)('enforces persisted %s limits and integer precision without writable descriptors', async (name, max, heater, fractional, accepted) => {
    mockPrinterDetails = { capabilities: {
      id: 'caps', printerId: printer.id, printerName: printer.name, maxHotendTemp: 250, maxBedTemp: 100,
      hasHeatedBed: true, hasEnclosure: false, multiMaterial: false, isAvailable: true,
      supportsAutoLeveling: false, lastUpdated: new Date(),
    } };
    render(<PrinterDetailsSidebar printerId={printer.id} printer={{ ...printer, rowVersion: 'v1' }}
      backendCapabilities={capabilities()} onClose={vi.fn()} />);
    const input = screen.getByRole('spinbutton', { name: `${name} target temperature` });
    expect(input).toHaveAttribute('max', String(max));
    expect(input).toHaveAttribute('step', '1');
    expect(input).toBeEnabled();
    expect(input).not.toHaveAccessibleDescription(/maximum temperature unknown/);
    for (const value of [String(max + 1), '2100', fractional]) {
      fireEvent.change(input, { target: { value } });
      fireEvent.keyDown(input, { key: 'Enter' });
      fireEvent.blur(input);
      expect(mockSetTemperatures).not.toHaveBeenCalled();
      expect(input).toHaveAttribute('aria-invalid', 'true');
    }
    fireEvent.change(input, { target: { value: accepted } });
    fireEvent.keyDown(input, { key: 'Enter' });
    await waitFor(() => expect(mockSetTemperatures).toHaveBeenCalledExactlyOnceWith(printer.id, { [heater]: Number(accepted) }));
  });

  it.each([['Extruder', 'hotend'], ['Heater Bed', 'bed']] as const)('allows integer %s entry with an associated firmware-limit warning when limits are unknown', async (name, heater) => {
    render(<PrinterDetailsSidebar printerId={printer.id} printer={printer}
      backendCapabilities={capabilities()} onClose={vi.fn()} />);
    const input = screen.getByRole('spinbutton', { name: `${name} target temperature` });
    expect(input).toBeEnabled();
    expect(input).not.toHaveAttribute('max');
    expect(input).toHaveAccessibleDescription(new RegExp(`${name} maximum temperature unknown.*firmware limits.*does not enforce an upper bound`));
    expect(screen.getByRole('button', { name: 'Cooldown' })).toBeEnabled();
    fireEvent.change(input, { target: { value: '60.5' } });
    fireEvent.keyDown(input, { key: 'Enter' });
    expect(mockSetTemperatures).not.toHaveBeenCalled();
    fireEvent.change(input, { target: { value: '65' } });
    fireEvent.keyDown(input, { key: 'Enter' });
    await waitFor(() => expect(mockSetTemperatures).toHaveBeenCalledExactlyOnceWith(printer.id, { [heater]: 65 }));
    expect(input).toHaveAccessibleDescription(/maximum temperature unknown/);
  });

  it.each(['persisted', 'descriptor'])('rejects combined and per-heater PC presets above %s maximums without changing valid presets or cooldown', async source => {
    mockPrinterDetails = { capabilities: {
      id: 'caps', printerId: printer.id, printerName: printer.name,
      maxHotendTemp: source === 'persisted' ? 250 : 300, maxBedTemp: source === 'persisted' ? 100 : 120,
      hasHeatedBed: true, hasEnclosure: false, multiMaterial: false, isAvailable: true,
      supportsAutoLeveling: false, lastUpdated: new Date(),
    } };
    render(<PrinterDetailsSidebar printerId={printer.id}
      printer={{ ...printer, sensors: source === 'descriptor' ? [
        { id: 'extruder', kind: 'Nozzle', displayName: 'Nozzle', available: true, readings: [],
          writable: [{ quantity: 'TargetTemperature', min: 0, max: 250, step: 1, unit: 'Celsius' }] },
        { id: 'heater_bed', kind: 'Bed', displayName: 'Bed', available: true, readings: [],
          writable: [{ quantity: 'TargetTemperature', min: 0, max: 100, step: 1, unit: 'Celsius' }] },
      ] : undefined }} backendCapabilities={capabilities()} onClose={vi.fn()} />);
    const presets = screen.getByRole('button', { name: 'Apply temperature preset' });
    for (const preset of ['PC', 'hotend:PC', 'bed:PC']) {
      chooseTemperaturePreset(preset);
      expect(mockSetTemperatures).not.toHaveBeenCalled();
      expect(mockToastError).toHaveBeenLastCalledWith(expect.stringMatching(/exceeds maximum.*Nothing sent/));
    }
    expect(mockToastError).toHaveBeenCalledTimes(3);
    let count = 0;
    for (const [preset, targets] of [
      ['PLA', { hotend: 210, bed: 60 }], ['hotend:PLA', { hotend: 210 }], ['bed:PLA', { bed: 60 }],
    ] as const) {
      chooseTemperaturePreset(preset);
      await waitFor(() => expect(presets).toBeEnabled());
      expect(mockSetTemperatures).toHaveBeenCalledTimes(++count);
      expect(mockSetTemperatures).toHaveBeenLastCalledWith(printer.id, targets);
    }
    fireEvent.click(screen.getByRole('button', { name: 'Cooldown' }));
    await waitFor(() => expect(mockSetTemperatures).toHaveBeenCalledTimes(4));
    expect(mockSetTemperatures).toHaveBeenLastCalledWith(printer.id, { hotend: 0, bed: 0 });
  });

  it.each([[250, 120], [300, 100]])('does not partially apply a combined preset if only one heater exceeds %s/%s', (maxHotendTemp, maxBedTemp) => {
    mockPrinterDetails = { capabilities: {
      id: 'caps', printerId: printer.id, printerName: printer.name, maxHotendTemp, maxBedTemp,
      hasHeatedBed: true, hasEnclosure: false, multiMaterial: false, isAvailable: true,
      supportsAutoLeveling: false, lastUpdated: new Date(),
    } };
    render(<PrinterDetailsSidebar printerId={printer.id} printer={printer}
      backendCapabilities={capabilities()} onClose={vi.fn()} />);
    chooseTemperaturePreset('PC');
    expect(mockSetTemperatures).not.toHaveBeenCalled();
    expect(mockToastError).toHaveBeenCalledWith(expect.stringMatching(/exceeds maximum.*Nothing sent/));
  });

  it('retains all PC preset scopes and cooldown with the user-selected unknown-limit warning', async () => {
    render(<PrinterDetailsSidebar printerId={printer.id} printer={printer}
      backendCapabilities={capabilities()} onClose={vi.fn()} />);
    const presets = screen.getByRole('button', { name: 'Apply temperature preset' });
    let count = 0;
    for (const [preset, targets] of [
      ['PC', { hotend: 280, bed: 110 }], ['hotend:PC', { hotend: 280 }], ['bed:PC', { bed: 110 }],
    ] as const) {
      chooseTemperaturePreset(preset);
      await waitFor(() => expect(presets).toBeEnabled());
      expect(mockSetTemperatures).toHaveBeenCalledTimes(++count);
      expect(mockSetTemperatures).toHaveBeenLastCalledWith(printer.id, targets);
    }
    expect(screen.getByRole('spinbutton', { name: 'Extruder target temperature' })).toHaveAccessibleDescription(/maximum temperature unknown.*firmware limits/);
    fireEvent.click(screen.getByRole('button', { name: 'Cooldown' }));
    await waitFor(() => expect(mockSetTemperatures).toHaveBeenCalledTimes(4));
    expect(mockSetTemperatures).toHaveBeenLastCalledWith(printer.id, { hotend: 0, bed: 0 });
  });

  it("deduplicates primary temperatures while retaining independent nozzle and chamber telemetry after Temps", () => {
    const heater = (id: string, kind: PrinterSensor['kind']): PrinterSensor => ({
      id, kind, displayName: id, available: true,
      readings: [{ quantity: 'Temperature', value: 30, unit: 'Celsius' }],
    });
    const { rerender } = render(
      <PrinterDetailsSidebar printerId={printer.id} printer={{ ...printer, hotendTemp: 30, bedTemp: 30,
        sensors: [heater('extruder', 'Nozzle'), heater('heater_bed', 'Bed'), heater('extruder1', 'Nozzle'), heater('chamber', 'Chamber')] }}
        onClose={vi.fn()} layout="content" />,
    );
    expect(screen.queryByTestId('sensor-extruder')).not.toBeInTheDocument();
    expect(screen.queryByTestId('sensor-heater_bed')).not.toBeInTheDocument();
    expect(screen.getByTestId('sensor-extruder1')).toBeInTheDocument();
    expect(screen.getByTestId('sensor-chamber')).toBeInTheDocument();
    expect(screen.getAllByText('Temperatures')).toHaveLength(1);
    expect(screen.getAllByRole('region', { name: 'Temperatures' })[0]).toContainElement(screen.getByTestId('sensor-chamber'));
    rerender(<PrinterDetailsSidebar printerId={printer.id} printer={{ ...printer, hotendTemp: 30, sensors: [heater('extruder', 'Nozzle')] }}
      backendCapabilities={capabilities({ supportsSensorTelemetry: true })} onClose={vi.fn()} layout="content" />);
    expect(screen.queryByText('Sensors & fans')).not.toBeInTheDocument();
  });

  it("shows exactly one Temperatures heading", () => {
    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={printer}
        onClose={vi.fn()}
        layout="content"
      />,
    );

    expect(screen.getAllByText("Temperatures")).toHaveLength(1);
  });

  it("keeps the drawer layout height contract unchanged", () => {
    const { container } = render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={printer}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    const shell = container.firstElementChild;
    expect(shell).toHaveClass(
      "w-[calc(100%-1.5rem)]",
      "h-[calc(100%-1.5rem)]",
      "shrink-0",
    );
    expect(shell).not.toHaveClass("lg:max-h-[calc(100dvh-5rem)]");
  });

  it("renders the manufacturer and model in the subtitle when metadata is known", () => {
    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={printer}
        onClose={vi.fn()}
        layout="content"
      />,
    );

    expect(screen.getByText("Prusa MK4")).toBeInTheDocument();
  });

  it('collapses the backend "Unknown" / "Unknown Model" sentinel pair into a single coherent subtitle', () => {
    const unknownPrinter: Printer = {
      ...printer,
      manufacturerName: "Unknown",
      modelName: "Unknown Model",
    };

    render(
      <PrinterDetailsSidebar
        printerId={unknownPrinter.id}
        printer={unknownPrinter}
        onClose={vi.fn()}
        layout="content"
      />,
    );

    expect(screen.getByText("Unknown model")).toBeInTheDocument();
    expect(screen.queryByText(/unknown.*unknown/i)).not.toBeInTheDocument();
  });

  it("replaces GO with explicit coordinate modes", () => {
    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={printer}
        backendCapabilities={capabilities()}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    expect(screen.queryByText('GO')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Absolute' })).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByRole('button', { name: 'Relative' })).toBeEnabled();
  });

  it("does not retry printer statistics query on client errors", () => {
    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={printer}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    expect(capturedStatisticsQueryOptions?.retry).toBeTypeOf("function");
    const retry = capturedStatisticsQueryOptions!.retry as (
      failureCount: number,
      error: unknown,
    ) => boolean;
    expect(retry(0, { statusCode: 404 })).toBe(false);
    expect(retry(0, { response: { status: 404 } })).toBe(false);
    expect(retry(0, { statusCode: 500 })).toBe(true);
    expect(retry(2, { statusCode: 500 })).toBe(false);
  });

  it("renders never-synced statistics with an em dash last sync", () => {
    mockStatisticsData = {
      id: printer.id,
      printerId: printer.id,
      totalPrintHours: 0,
      totalJobsCompleted: 0,
      totalJobsFailed: 0,
      totalFilamentUsedGrams: 0,
      totalFilamentUsedMeters: 0,
      lastSyncTime: "0001-01-01T00:00:00",
      createdAt: "0001-01-01T00:00:00",
      updatedAt: "0001-01-01T00:00:00",
    };

    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={printer}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    fireEvent.click(screen.getByText("Statistics"));

    const lastSyncTerm = screen.getByText("Last sync");
    const lastSyncRow = lastSyncTerm.closest("div");

    expect(lastSyncRow).not.toBeNull();
    expect(within(lastSyncRow!).getByText("—")).toBeInTheDocument();
  });

  it("force-refreshes version info and updates the sidebar query cache (#1651)", async () => {
    const refreshedVersion = {
      firmwareVersion: "9.9.9",
      backendVersion: "9.9.9",
      apiVersion: "9.9.9",
      supported: true,
      message: "",
    };
    mockGetPrinterVersionInfo.mockResolvedValue(refreshedVersion);
    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={printer}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    fireEvent.click(screen.getByRole("button", { name: "Refresh version info" }));

    expect(mockGetPrinterVersionInfo).toHaveBeenCalledWith(printer.id, { forceRefresh: true });
    await waitFor(() => expect(mockSetQueryData).toHaveBeenCalledWith(
      ["printerVersion", printer.id],
      refreshedVersion,
    ));
  });

  it("labels the firmware reading as unrecorded when no recorded identity is returned (#1656)", () => {
    mockVersionData = {
      firmwareVersion: "1.2.3",
      backendVersion: "4.5.6",
      apiVersion: "7.8.9",
      supported: true,
      message: "",
    };

    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={printer}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    expect(
      screen.getByText("No recorded firmware identity"),
    ).toBeInTheDocument();
    expect(
      screen.queryByText("Recorded firmware identity"),
    ).not.toBeInTheDocument();
  });

  it("labels the firmware reading as recorded when the version endpoint returns an identity (#1656)", () => {
    mockVersionData = {
      firmwareVersion: "1.2.3",
      backendVersion: "4.5.6",
      apiVersion: "7.8.9",
      supported: true,
      message: "",
      recordedFirmwareIdentity: {
        family: "Klipper",
        gcodeDialect: "Klipper",
        detectionSource: "printer",
        version: "1.2.3",
        detectionVersion: "moonraker-printer-info-v1",
        detectionConfidence: 1,
        detectedAtUtc: "2024-01-01T00:00:00.000Z",
        verified: false,
      },
    };

    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={printer}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    expect(screen.getByText("Recorded firmware identity")).toBeInTheDocument();
    expect(
      screen.queryByText("No recorded firmware identity"),
    ).not.toBeInTheDocument();
  });

  it.each([
    ["guided", true],
    ["expert", false],
  ] as const)("follows the User Settings %s mode with no local mode selector", (mode, showsHelp) => {
    controlsModeMock.mode = mode;
    try {
      render(
        <PrinterDetailsSidebar
          printerId={printer.id}
          printer={printer}
          onClose={vi.fn()}
          layout="panel"
        />,
      );
      expect(screen.queryByRole("group", { name: "Printer controls mode" })).not.toBeInTheDocument();
      expect(screen.queryByRole("button", { name: "Guided" })).not.toBeInTheDocument();
      expect(screen.queryByRole("button", { name: "Expert" })).not.toBeInTheDocument();
      expect(screen.queryByText(/Motion help/i)).not.toBeInTheDocument();
      if (showsHelp) expect(screen.getByText(/Jog moves by/)).toBeInTheDocument();
      else expect(screen.queryByText(/Jog moves by/)).not.toBeInTheDocument();
    } finally {
      controlsModeMock.mode = "guided";
    }
  });

  it("hides object skip controls when backend capability is false", () => {
    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={{ ...printer, state: "Printing" }}
        backendCapabilities={capabilities({ supportsObjectExclusion: false })}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    expect(screen.queryByText("Objects")).not.toBeInTheDocument();
    expect(screen.queryByLabelText("Skip object cube")).not.toBeInTheDocument();
  });

  it.each([
    ["Idle", true],
    ["Offline", false],
    ["Error", true],
    ["Complete", true],
    ["Printing", false],
    ["Paused", false],
  ])("omits the Objects section and inactive-print copy when %s (online: %s)", (state, isOnline) => {
    mockPrintJobObjectsData = {
      printerId: printer.id,
      jobName: "plate.gcode",
      objects: [{ name: "cube", isExcluded: false, isCurrent: false }],
    };

    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={{ ...printer, state, isOnline }}
        backendCapabilities={capabilities({ supportsObjectExclusion: true })}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    expect(screen.queryByText("Objects")).not.toBeInTheDocument();
    expect(screen.queryByLabelText("Skip object cube")).not.toBeInTheDocument();
    expect(screen.queryByText(/Object skipping is available/)).not.toBeInTheDocument();
  });

  it("keeps the Objects section for a paused active print", () => {
    mockPrintJobObjectsData = {
      printerId: printer.id,
      jobName: "plate.gcode",
      objects: [{ name: "cube", isExcluded: false, isCurrent: true }],
    };

    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={{ ...printer, state: "Paused" }}
        backendCapabilities={capabilities({ supportsObjectExclusion: true })}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    expect(screen.getByText("Objects")).toBeInTheDocument();
    expect(screen.getByLabelText("Skip object cube")).toBeInTheDocument();
  });

  it("calls the skip object mutation after confirmation", async () => {
    mockPrintJobObjectsData = {
      printerId: printer.id,
      jobName: "plate.gcode",
      objects: [{ name: "cube", isExcluded: false, isCurrent: true }],
    };

    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={{
          ...printer,
          backend: PrinterBackend.Moonraker,
          state: "Printing",
        }}
        backendCapabilities={capabilities({
          backend: PrinterBackend.Moonraker,
          supportsObjectExclusion: true,
        })}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    fireEvent.click(screen.getByLabelText("Skip object cube"));
    fireEvent.click(screen.getByRole("button", { name: "Skip object" }));

    await waitFor(() => {
      expect(mockExcludePrintJobObject).toHaveBeenCalledWith(
        printer.id,
        "cube",
      );
    });

    expect(mockSetQueryData).toHaveBeenCalledWith(
      ["printers", printer.id, "printjob", "objects"],
      expect.any(Function),
    );
    const updateCache = mockSetQueryData.mock.calls[0][1] as (
      old: PrintJobObjectListDto,
    ) => PrintJobObjectListDto;
    expect(updateCache(mockPrintJobObjectsData!).objects[0]).toMatchObject({
      name: "cube",
      isExcluded: true,
      isCurrent: false,
    });
  });

  it("enables object skipping while a print is paused", async () => {
    mockPrintJobObjectsData = {
      printerId: printer.id,
      jobName: "plate.gcode",
      objects: [{ name: "cube", isExcluded: false, isCurrent: true }],
    };

    render(
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={{
          ...printer,
          backend: PrinterBackend.Moonraker,
          state: "Paused",
        }}
        backendCapabilities={capabilities({
          backend: PrinterBackend.Moonraker,
          supportsObjectExclusion: true,
        })}
        onClose={vi.fn()}
        layout="panel"
      />,
    );

    fireEvent.click(screen.getByLabelText("Skip object cube"));
    fireEvent.click(screen.getByRole("button", { name: "Skip object" }));

    await waitFor(() => {
      expect(mockExcludePrintJobObject).toHaveBeenCalledWith(
        printer.id,
        "cube",
      );
    });
  });

  it("drops a pending skip confirmation when the active print ends", async () => {
    mockPrintJobObjectsData = {
      printerId: printer.id,
      jobName: "plate.gcode",
      objects: [{ name: "cube", isExcluded: false, isCurrent: true }],
    };
    const renderWithState = (state: string) => (
      <PrinterDetailsSidebar
        printerId={printer.id}
        printer={{ ...printer, backend: PrinterBackend.Moonraker, state }}
        backendCapabilities={capabilities({
          backend: PrinterBackend.Moonraker,
          supportsObjectExclusion: true,
        })}
        onClose={vi.fn()}
        layout="panel"
      />
    );

    const { rerender } = render(renderWithState("Printing"));
    fireEvent.click(screen.getByLabelText("Skip object cube"));
    expect(screen.getByText("Skip print object?")).toBeInTheDocument();

    rerender(renderWithState("Complete"));
    await waitFor(() => expect(screen.queryByText("Skip print object?")).not.toBeInTheDocument());

    rerender(renderWithState("Printing"));
    expect(screen.queryByText("Skip print object?")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Skip object" })).not.toBeInTheDocument();
    expect(mockExcludePrintJobObject).not.toHaveBeenCalled();
  });

  describe("Move controls while Klippy is shutdown (#1909)", () => {
    it("disables Home and jog controls when the printer reports a shutdown state", () => {
      render(
        <PrinterDetailsSidebar
          printerId={printer.id}
          printer={{
            ...printer,
            backend: PrinterBackend.Moonraker,
            state: "Shutdown",
          }}
          backendCapabilities={capabilities({
            backend: PrinterBackend.Moonraker,
          })}
          onClose={vi.fn()}
          layout="panel"
        />,
      );

      expect(screen.getByTitle("Home all axes")).toBeDisabled();
      expect(screen.getByTitle("Home X/Y")).toBeDisabled();
      expect(screen.getByTitle("Home Z")).toBeDisabled();
      expect(screen.getByLabelText("X absolute target")).toBeDisabled();
    });

    it("enables idle online Moonraker controls without fetching tracking status", () => {
      render(
        <PrinterDetailsSidebar
          printerId={printer.id}
          printer={{
            ...printer,
            backend: PrinterBackend.Moonraker,
            state: "Idle",
          }}
          backendCapabilities={capabilities({
            backend: PrinterBackend.Moonraker,
          })}
          onClose={vi.fn()}
          layout="panel"
        />,
      );

      expect(screen.getByTitle("Home all axes")).toBeEnabled();
      expect(screen.getByTitle("Home X/Y")).toBeEnabled();
      expect(screen.getByTitle("Home Z")).toBeEnabled();
    });

    it("preserves the error toast for direct Home failures", async () => {
      localStorage.setItem("auth-token", crypto.randomUUID());
      const auth = {
        isAuthenticated: true,
        user: { id: "sidebar-legacy-user" },
        hasRole: () => false,
        hasPermission: () => false,
      } as unknown as AuthContextType;
      mockHomePrinter.mockRejectedValue(
        new Error("reconciliation is required"),
      );

      render(
        <AuthContext.Provider value={auth}>
          <PrinterDetailsSidebar
            printerId={printer.id}
            printer={{
              ...printer,
              backend: PrinterBackend.PrusaLink,
              state: "Idle",
            }}
            backendCapabilities={capabilities({
              backend: PrinterBackend.PrusaLink,
            })}
            onClose={vi.fn()}
            layout="panel"
          />
        </AuthContext.Provider>,
      );

      await waitFor(() =>
        expect(screen.getByTitle("Home all axes")).toBeEnabled(),
      );
      fireEvent.click(screen.getByTitle("Home all axes"));

      await waitFor(() => {
        expect(mockHomePrinter).toHaveBeenCalledWith(printer.id);
      });
      await waitFor(() => {
        expect(mockToastError).toHaveBeenCalled();
      });
    });
  });
});


it.each([
  ['Qidibox', true], ['HappyHare', true], ['Afc', true],
  ['SnapmakerU1', true], ['Qidibox', false],
] as const)('sidebar has no standalone M600 or load/unload group for %s (enabled %s)', (mmuType, enabled) => {
  const mmuPrinter = { ...printer, backend: PrinterBackend.Moonraker, mmuStatus: {
    mmuType, enabled, gates: [], activeGate: -1, activeTool: -1,
  } } as Printer;
  render(<PrinterDetailsSidebar printerId={printer.id} printer={mmuPrinter} onClose={vi.fn()}
    backendCapabilities={capabilities({ backend: PrinterBackend.Moonraker, supportsFilamentControl: true })} />);
  // Load/unload live in the shared slot panel only.
  expect(screen.queryByTitle('Load Filament')).not.toBeInTheDocument();
  expect(screen.queryByTitle('Unload Filament')).not.toBeInTheDocument();
  expect(screen.queryByTitle('Change Filament (M600)')).not.toBeInTheDocument();
  expect(screen.queryByText('Macros')).not.toBeInTheDocument();
  expect(screen.queryByText('Fallback Groups')).not.toBeInTheDocument();
});

it('labels the collapsed Move section without Macros or M600 wording', () => {
  render(<PrinterDetailsSidebar printerId={printer.id} printer={printer} onClose={vi.fn()} />);
  fireEvent.click(screen.getByLabelText('Collapse Move').closest('[role="button"]') as HTMLElement);
  const header = screen.getByText('Movement and Manual Move');
  expect(header).toBeInTheDocument();
  expect(header.textContent).not.toMatch(/macro|m600/i);
});
