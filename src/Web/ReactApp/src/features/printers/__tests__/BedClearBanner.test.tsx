import '@testing-library/jest-dom';
import React from 'react';
import { act, render, renderHook, screen, fireEvent, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { PrinterBackend, type AutoDispatchReadyResult, type AutoDispatchStatus } from '@/types/api';

vi.mock('@/services/api', () => ({
  apiClient: {
    getQueueJob: vi.fn(),
    getSettings: vi.fn().mockResolvedValue({ logLevel: 'Information', consoleLoggingEnabled: false }),
  },
}));

vi.mock('@/services/api/autoDispatchApi', () => ({
  confirmAutoDispatchReady: vi.fn().mockResolvedValue({}),
  skipAutoDispatchJob: vi.fn().mockResolvedValue(undefined),
  cancelAutoDispatch: vi.fn().mockResolvedValue(undefined),
  preClearAutoDispatchBed: vi.fn().mockResolvedValue({}),
  markPrinterBedClear: vi.fn().mockResolvedValue({}),
  getPrinterBedClear: vi.fn(),
  getPrinterDispatchStatus: vi.fn(),
  acknowledgeBedClearAndStart: vi.fn(),
}));

vi.mock('sonner', () => ({
  toast: {
    success: vi.fn(),
    info: vi.fn(),
    error: vi.fn(),
    warning: vi.fn(),
  },
}));

vi.mock('@/common/components/icons/MdiIcons', () => ({
  CheckCircleIcon: () => <span data-testid="check-icon" />,
  SkipForwardIcon: () => <span data-testid="skip-icon" />,
  CloseIcon: () => <span data-testid="close-icon" />,
}));

vi.mock('@/common/hooks/useApi', () => ({
  queryKeys: {
    printers: ['printers'] as const,
    printer: (id: string) => ['printers', id] as const,
  },
}));

vi.mock('@/features/printers/components/FilamentOverrideModal', () => ({
  FilamentOverrideModal: (props: {
    isOpen: boolean;
    onCancel: () => void;
    onConfirm: () => void;
    filamentCheck: { message?: string; outcome?: string } | null;
  }) => {
    if (!props.isOpen || !props.filamentCheck) return null;
    return (
      <div data-testid="filament-override-modal">
        <span data-testid="filament-warning">{props.filamentCheck.message}</span>
        <span data-testid="filament-outcome">{props.filamentCheck.outcome}</span>
        <button data-testid="print-anyway-btn" onClick={props.onConfirm}>
          Confirm and Dispatch Anyway
        </button>
        <button data-testid="cancel-modal-btn" onClick={props.onCancel}>
          Cancel
        </button>
      </div>
    );
  },
}));

import { BedClearBanner } from '../components/BedClearBanner';
import { apiClient } from '@/services/api';
import {
  confirmAutoDispatchReady,
  skipAutoDispatchJob,
  cancelAutoDispatch,
  preClearAutoDispatchBed,
  markPrinterBedClear,
  getPrinterBedClear,
  getPrinterDispatchStatus,
  acknowledgeBedClearAndStart,
} from '@/services/api/autoDispatchApi';
import { toast } from 'sonner';
import { useConfirmBedClear, usePreClearBed } from '@/features/printers/hooks/useAutoDispatch';

function createWrapper() {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  });
  return ({ children }: { children: React.ReactNode }) => (
    <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
  );
}

const baseStatus: AutoDispatchStatus = {
  printerId: 'printer-1',
  enabled: true,
  state: 'PendingReady',
  queueDepth: 2,
  dispatchStateETag: 'dispatch-v1',
  printerETag: 'printer-v1',
  nextJobId: 'job-1',
  nextJobETag: 'job-v1',
  nextJobKind: 'Standard',
};

const readyResultWithJob: AutoDispatchReadyResult = {
  status: {
    printerId: 'printer-1',
    enabled: true,
    state: 'Ready',
    queueDepth: 1,
    dispatchStateETag: 'dispatch-v2',
    printerETag: 'printer-v1',
  },
  nextJob: {
    id: 'job-1',
    name: 'benchy.gcode',
    jobKind: 'Standard',
    jobETag: 'job-v1',
    estimatedFilamentUsageG: 10,
  },
  filamentCheck: {
    outcome: 'Compatible',
    sufficient: true,
    materialMismatch: false,
  },
  dispatchInitiated: true,
};

const readyResultNoJob: AutoDispatchReadyResult = {
  status: {
    printerId: 'printer-1',
    enabled: true,
    state: 'None',
    queueDepth: 0,
    dispatchStateETag: 'dispatch-v2',
    printerETag: 'printer-v1',
  },
  nextJob: undefined,
  filamentCheck: undefined,
};

const noneStateWithFailedGate: AutoDispatchStatus = {
  printerId: 'printer-1',
  enabled: true,
  state: 'None',
  queueDepth: 1,
  readyGateChecks: [
    {
      name: 'Bed Clear Confirmed',
      passed: false,
      message: 'Waiting for operator to confirm bed is clear',
      checkedAt: '2026-03-25T00:00:00Z',
    },
  ],
  attentionMessage: 'Print completed. 1 queued job is blocked until you clear the bed and confirm ready.',
};

const readyResultMaterialMismatch: AutoDispatchReadyResult = {
  status: {
    printerId: 'printer-1',
    enabled: true,
    state: 'PendingReady',
    queueDepth: 1,
    dispatchStateETag: 'dispatch-v2',
    printerETag: 'printer-v1',
  },
  nextJob: {
    id: 'job-2',
    name: 'part.gcode',
    jobKind: 'Standard',
    jobETag: 'job-v1',
  },
  filamentCheck: {
    outcome: 'Incompatible',
    sufficient: false,
    materialMismatch: true,
    loadedMaterial: 'PLA',
    requiredMaterial: 'PETG',
    message: 'Material mismatch: loaded PLA, job requires PETG',
  },
  dispatchInitiated: false,
  requiresFilamentOverride: true,
  filamentCheckETag: 'filament-check-v1',
};

const readyResultInsufficientFilament: AutoDispatchReadyResult = {
  status: {
    printerId: 'printer-1',
    enabled: true,
    state: 'PendingReady',
    queueDepth: 1,
    dispatchStateETag: 'dispatch-v2',
    printerETag: 'printer-v1',
  },
  nextJob: {
    id: 'job-3',
    name: 'big-part.gcode',
    jobKind: 'Standard',
    jobETag: 'job-v1',
  },
  filamentCheck: {
    outcome: 'Incompatible',
    sufficient: false,
    materialMismatch: false,
    message: 'Only 50g remaining, job requires 200g',
  },
  dispatchInitiated: false,
  requiresFilamentOverride: true,
  filamentCheckETag: 'filament-check-v1',
};

const readyResultUnknownFilament: AutoDispatchReadyResult = {
  status: {
    printerId: 'printer-1',
    enabled: true,
    state: 'PendingReady',
    queueDepth: 1,
    dispatchStateETag: 'dispatch-v1',
    printerETag: 'printer-v1',
  },
  nextJob: {
    id: 'job-4',
    name: 'unknown-filament.gcode',
    jobKind: 'Standard',
    jobETag: 'job-v1',
  },
  filamentCheck: {
    outcome: 'Unknown',
    sufficient: false,
    materialMismatch: false,
    message: 'Spoolman is unavailable, so the assigned spool could not be verified.',
  },
  dispatchInitiated: false,
  requiresFilamentOverride: true,
  filamentCheckETag: 'filament-check-v1',
};

const readyResultOverrideDispatched: AutoDispatchReadyResult = {
  ...readyResultMaterialMismatch,
  status: {
    ...readyResultMaterialMismatch.status,
    state: 'Ready',
    dispatchStateETag: 'dispatch-v2',
  },
  dispatchInitiated: true,
  requiresFilamentOverride: false,
  filamentOverrideApplied: true,
};

const readyResultOverrideReconciliationPending: AutoDispatchReadyResult = {
  ...readyResultOverrideDispatched,
  status: {
    ...readyResultOverrideDispatched.status,
    state: 'PendingReady',
  },
  dispatchOutcome: 'Unknown',
  dispatchReconciliationPending: true,
};

describe('BedClearBanner', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it('renders when state is PendingReady', () => {
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    expect(screen.getByRole('alert')).toBeInTheDocument();
    expect(screen.getByText(/confirm bed is clear/i)).toBeInTheDocument();
    expect(screen.getByText(/2 jobs queued/)).toBeInTheDocument();
  });

  it('renders nothing when state is None', () => {
    const status = { ...baseStatus, state: 'None' as const };
    const { container } = render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={status} />,
      { wrapper: createWrapper() },
    );
    expect(container.firstChild).toBeNull();
  });

  it('renders nothing when the backend says no confirmation is needed', () => {
    const status = {
      ...baseStatus,
      state: 'None' as const,
      queueDepth: 0,
      readyGateChecks: [
        {
          name: 'Bed Clear Confirmed',
          passed: false,
          message: 'No confirmation needed yet',
          checkedAt: '2026-03-25T00:00:00Z',
        },
      ],
    };
    const { container } = render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={status} />,
      { wrapper: createWrapper() },
    );
    expect(container.firstChild).toBeNull();
  });

  it('renders from the failed bed-clear gate even when state is None', () => {
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={noneStateWithFailedGate} />,
      { wrapper: createWrapper() },
    );
    expect(screen.getByRole('alert')).toBeInTheDocument();
    expect(screen.getByText(/confirm bed is clear/i)).toBeInTheDocument();
    expect(screen.getByText(/1 job queued/)).toBeInTheDocument();
  });

  it('renders nothing when live printer state is Paused but auto-dispatch is stale PendingReady', () => {
    const { container } = render(
      <BedClearBanner
        printerId="printer-1"
        printerName="MK4"
        autoDispatchStatus={baseStatus}
        printerState="Paused"
      />,
      { wrapper: createWrapper() },
    );

    expect(container.firstChild).toBeNull();
  });

  it('renders from a failed bed-clear gate with queued work even when the gate copy is blank', () => {
    const status: AutoDispatchStatus = {
      printerId: 'printer-1',
      enabled: true,
      state: 'None',
      queueDepth: 1,
      readyGateChecks: [
        {
          name: 'Bed Clear Confirmed',
          passed: false,
          message: '',
          checkedAt: '2026-03-25T00:00:00Z',
        },
      ],
    };

    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={status} />,
      { wrapper: createWrapper() },
    );

    expect(screen.getByRole('alert')).toBeInTheDocument();
    expect(screen.getByText(/1 job queued/)).toBeInTheDocument();
  });

  it('renders nothing when state is Ready', () => {
    const status = { ...baseStatus, state: 'Ready' as const };
    const { container } = render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={status} />,
      { wrapper: createWrapper() },
    );
    expect(container.firstChild).toBeNull();
  });

  it('shows singular "job" when queueDepth is 1', () => {
    const status = { ...baseStatus, queueDepth: 1 };
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={status} />,
      { wrapper: createWrapper() },
    );
    expect(screen.getByText(/1 job queued/)).toBeInTheDocument();
  });

  it('confirms bed clear and shows dispatch toast without manual dispatch call', async () => {
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultWithJob);
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await waitFor(() => {
      expect(confirmAutoDispatchReady).toHaveBeenCalledWith(
        'printer-1',
        'dispatch-v1',
      );
    });
    await waitFor(() => {
      expect(toast.success).toHaveBeenCalledWith('Dispatching "benchy.gcode" to MK4');
    });
  });

  it('optimistically updates printer cache to Starting state on dispatch', async () => {
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultWithJob);
    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
    });
    const existingPrinter = { id: 'printer-1', name: 'MK4', state: 'Idle', jobName: undefined, progress: undefined };
    queryClient.setQueryData(['printers'], [existingPrinter]);
    queryClient.setQueryData(['printers', 'printer-1'], existingPrinter);

    const wrapper = ({ children }: { children: React.ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    );

    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));

    await waitFor(() => {
      expect(toast.success).toHaveBeenCalledWith('Dispatching "benchy.gcode" to MK4');
    });

    const updatedList = queryClient.getQueryData<Array<{ id: string; state: string; jobName?: string; progress?: number }>>(['printers']);
    expect(updatedList?.[0]?.state).toBe('Starting...');
    expect(updatedList?.[0]?.jobName).toBe('benchy.gcode');
    expect(updatedList?.[0]?.progress).toBe(0);

    const updatedSingle = queryClient.getQueryData<{ state: string; jobName?: string }>(['printers', 'printer-1']);
    expect(updatedSingle?.state).toBe('Starting...');
    expect(updatedSingle?.jobName).toBe('benchy.gcode');
  });

  it('does not optimistically mark the printer Starting while reconciliation is pending', async () => {
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce({
      ...readyResultWithJob,
      dispatchOutcome: null,
      dispatchReconciliationPending: true,
    });
    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
    });
    const existingPrinter = { id: 'printer-1', name: 'MK4', state: 'Idle', jobName: undefined, progress: undefined };
    queryClient.setQueryData(['printers'], [existingPrinter]);
    queryClient.setQueryData(['printers', 'printer-1'], existingPrinter);

    const wrapper = ({ children }: { children: React.ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    );

    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));

    await waitFor(() => {
      expect(toast.warning).toHaveBeenCalledWith(
        'Print sent to MK4; waiting for the printer to confirm it started.',
        { duration: 8000 },
      );
    });
    expect(queryClient.getQueryData<Array<{ state: string }>>(['printers'])?.[0]?.state).toBe('Idle');
    expect(queryClient.getQueryData<{ state: string }>(['printers', 'printer-1'])?.state).toBe('Idle');
  });

  it.each(['list', 'detail', 'both', 'status', 'other printer'])('guards a late dispatch after a newer update to %s', async changed => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const original = { id: 'printer-1', name: 'MK4', state: 'Idle' };
    const newer = { ...original, state: 'Printing', jobName: 'current.gcode', progress: 43 };
    const other = { ...original, id: 'printer-2', name: 'Mini' };
    const list = ['printers'];
    const detail = ['printers', original.id];
    const global = ['auto-dispatch', 'global-status'];
    client.setQueryData(list, [original, other]);
    client.setQueryData(detail, original);
    client.setQueryData(global, { printers: [baseStatus] });
    let finish!: (result: AutoDispatchReadyResult) => void;
    vi.mocked(confirmAutoDispatchReady).mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    render(<QueryClientProvider client={client}>
      <BedClearBanner printerId={original.id} printerName={original.name} autoDispatchStatus={baseStatus} />
    </QueryClientProvider>);
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await waitFor(() => expect(confirmAutoDispatchReady).toHaveBeenCalledOnce());
    const nextList = changed === 'list' || changed === 'both' ? newer : original;
    const nextDetail = changed === 'detail' || changed === 'both' ? newer : original;
    const nextOther = changed === 'other printer' ? { ...other, state: 'Paused' } : other;
    const disabled = { ...baseStatus, enabled: false, state: 'None', dispatchStateETag: 'new' };
    client.setQueryData(list, [nextList, nextOther]);
    client.setQueryData(detail, nextDetail);
    if (changed === 'status' || changed === 'both') client.setQueryData(global, { printers: [disabled] });
    await act(async () => finish(readyResultWithJob));
    const starting = { ...original, state: 'Starting...', jobName: 'benchy.gcode', progress: 0 };
    expect(client.getQueryData(list)).toEqual([changed === 'other printer' ? starting : nextList, nextOther]);
    expect(client.getQueryData(detail)).toEqual(changed === 'other printer' ? starting : nextDetail);
    if (changed === 'status' || changed === 'both') expect(client.getQueryData(global)).toEqual({ printers: [disabled] });
    if (changed === 'other printer') {
      expect(toast.success).toHaveBeenCalledWith('Dispatching "benchy.gcode" to MK4');
    } else {
      expect(toast.info).toHaveBeenCalledWith('Dispatch was requested for "benchy.gcode". MK4 has a newer status.');
      expect(toast.success).not.toHaveBeenCalled();
    }
    expect(confirmAutoDispatchReady).toHaveBeenCalledOnce();
  });

  it('keeps a newer per-printer status when the shared status is not loaded', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
    const key = ['auto-dispatch', 'status', 'printer-1'];
    const newer = { ...baseStatus, enabled: false, state: 'None' as const, dispatchStateETag: 'dispatch-v3' };
    client.setQueryData(key, baseStatus);
    let finish!: (result: AutoDispatchReadyResult) => void;
    vi.mocked(confirmAutoDispatchReady).mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    const { result } = renderHook(() => useConfirmBedClear(), {
      wrapper: ({ children }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>,
    });
    let sent!: ReturnType<typeof result.current.mutateAsync>;
    act(() => { sent = result.current.mutateAsync(baseStatus); });
    await waitFor(() => expect(confirmAutoDispatchReady).toHaveBeenCalledOnce());
    client.setQueryData(key, newer);
    await act(async () => { finish(readyResultWithJob); await sent; });
    expect(client.getQueryData(key)).toEqual(newer);
    await expect(sent).resolves.toMatchObject({ kind: 'standard', superseded: true });
  });

  it('does not optimistically update cache when no next job', async () => {
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultNoJob);
    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
    });
    const existingPrinter = { id: 'printer-1', name: 'MK4', state: 'Idle' };
    queryClient.setQueryData(['printers'], [existingPrinter]);
    queryClient.setQueryData(['auto-dispatch', 'status', 'printer-1'], { ...baseStatus, printerName: 'MK4' });
    queryClient.setQueryData(['auto-dispatch', 'global-status'], {
      globalEnabled: true,
      printers: [{ ...baseStatus, printerName: 'MK4' }],
    });

    const wrapper = ({ children }: { children: React.ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    );

    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));

    await waitFor(() => {
      expect(toast.success).toHaveBeenCalledWith('Bed clear confirmed for MK4 — no jobs queued');
    });

    const updatedList = queryClient.getQueryData<Array<{ id: string; state: string }>>(['printers']);
    expect(updatedList?.[0]?.state).toBe('Idle');

    const updatedGlobalStatus = queryClient.getQueryData<{ printers: AutoDispatchStatus[] }>(['auto-dispatch', 'global-status']);
    expect(updatedGlobalStatus?.printers?.[0]).toMatchObject({
      printerId: 'printer-1',
      state: 'None',
      queueDepth: 0,
      printerName: 'MK4',
    });

    const updatedSingleStatus = queryClient.getQueryData<AutoDispatchStatus>(['auto-dispatch', 'status', 'printer-1']);
    expect(updatedSingleStatus).toMatchObject({
      printerId: 'printer-1',
      state: 'None',
      queueDepth: 0,
    });
  });

  it('shows success without dispatch when no jobs queued', async () => {
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultNoJob);
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await waitFor(() => {
      expect(toast.success).toHaveBeenCalledWith('Bed clear confirmed for MK4 — no jobs queued');
    });
  });

  it('shows the server mismatch in an explicit override modal without claiming dispatch', async () => {
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultMaterialMismatch);
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await waitFor(() => {
      expect(screen.getByTestId('filament-override-modal')).toBeInTheDocument();
    });
    expect(screen.getByTestId('filament-warning')).toHaveTextContent(
      'Material mismatch: loaded PLA, job requires PETG',
    );
    expect(screen.getByTestId('filament-outcome')).toHaveTextContent('Incompatible');
    expect(toast.success).not.toHaveBeenCalled();
    expect(toast.warning).not.toHaveBeenCalled();
  });

  it('does not reopen a previous filament challenge after the banner was hidden', async () => {
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultMaterialMismatch);
    const banner = (status?: AutoDispatchStatus) =>
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={status} />;
    const { rerender } = render(banner(baseStatus), { wrapper: createWrapper() });
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await screen.findByTestId('filament-override-modal');
    rerender(banner());
    rerender(banner(baseStatus));
    expect(screen.queryByTestId('filament-override-modal')).toBeNull();
    expect(confirmAutoDispatchReady).toHaveBeenCalledTimes(1);
  });

  it('retires a filament challenge when confirm permission is lost while the banner stays visible', async () => {
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultMaterialMismatch);
    const banner = (allowed: boolean) =>
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} canConfirmBedClear={allowed} />;
    const { rerender } = render(banner(true), { wrapper: createWrapper() });
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await screen.findByTestId('filament-override-modal');
    rerender(banner(false));
    expect(screen.getByRole('group', { name: 'Bed clear confirmation required' })).toBeInTheDocument();
    expect(screen.queryByTestId('filament-override-modal')).toBeNull();
    rerender(banner(true));
    expect(screen.queryByTestId('filament-override-modal')).toBeNull();
    expect(confirmAutoDispatchReady).toHaveBeenCalledTimes(1);
  });

  it.each([
    ['confirmation', 0],
    ['override', 1],
  ])('drops a challenge from a %s answered after permission was lost', async (_request, earlier) => {
    let answer!: (result: AutoDispatchReadyResult) => void;
    if (earlier) vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultMaterialMismatch);
    vi.mocked(confirmAutoDispatchReady).mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    const banner = (allowed: boolean) =>
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} canConfirmBedClear={allowed} />;
    const { rerender } = render(banner(true), { wrapper: createWrapper() });
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    if (earlier) fireEvent.click(await screen.findByTestId('print-anyway-btn'));
    await waitFor(() => expect(confirmAutoDispatchReady).toHaveBeenCalledTimes(1 + earlier));
    rerender(banner(false));
    rerender(banner(true));
    await act(async () => answer(readyResultMaterialMismatch));
    expect(screen.queryByTestId('filament-override-modal')).toBeNull();
    expect(confirmAutoDispatchReady).toHaveBeenCalledTimes(1 + earlier);
  });

  it('rejects an override after a newer individual status when the banner has no shared snapshot', async () => {
    const client = new QueryClient();
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultMaterialMismatch);
    render(<QueryClientProvider client={client}>
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />
    </QueryClientProvider>);
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    fireEvent.click(await screen.findByTestId('print-anyway-btn'));
    client.setQueryData(['auto-dispatch', 'status', 'printer-1'], { ...baseStatus, nextJobId: 'replacement' });
    await waitFor(() => expect(screen.queryByTestId('filament-override-modal')).toBeNull());
    expect(confirmAutoDispatchReady).toHaveBeenCalledOnce();
    expect(toast.success).not.toHaveBeenCalled();
  });

  it.each([
    ['Focus', 'Idle', false],
    ['Detailed', 'Idle', true],
    ['Detailed', 'Paused', false],
  ] as const)('rechecks the %s banner rules when the fleet now reports offline and %s', async (surface, state, allowed) => {
    const client = new QueryClient();
    const printer = { id: 'printer-1', name: 'MK4', backend: PrinterBackend.Moonraker, isOnline: true, state: 'Idle' };
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultMaterialMismatch);
    if (allowed) vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultOverrideDispatched);
    render(<QueryClientProvider client={client}>
      <BedClearBanner printerId={printer.id} printerName={printer.name} autoDispatchStatus={baseStatus}
        printerState={printer.state} focusPrinter={surface === 'Focus' ? printer : undefined} />
    </QueryClientProvider>);
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    fireEvent.click(await screen.findByTestId('print-anyway-btn'));
    client.setQueryData(['printers'], [{ ...printer, isOnline: false, state }]);
    await waitFor(() => expect(screen.queryByTestId('filament-override-modal')).toBeNull());
    expect(confirmAutoDispatchReady).toHaveBeenCalledTimes(allowed ? 2 : 1);
    expect(toast.success).toHaveBeenCalledTimes(allowed ? 1 : 0);
  });

  it('retries with an explicit server override and only reports dispatch after acceptance', async () => {
    vi.mocked(confirmAutoDispatchReady)
      .mockResolvedValueOnce(readyResultMaterialMismatch)
      .mockResolvedValueOnce(readyResultOverrideDispatched);
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await waitFor(() => {
      expect(screen.getByTestId('filament-override-modal')).toBeInTheDocument();
    });
    fireEvent.click(screen.getByTestId('print-anyway-btn'));
    await waitFor(() => {
      expect(confirmAutoDispatchReady).toHaveBeenNthCalledWith(
        2,
        'printer-1',
        'dispatch-v2',
        true,
        'job-v1',
        'filament-check-v1',
      );
    });
    await waitFor(() => {
      expect(toast.success).toHaveBeenCalledWith(
        'Dispatching "part.gcode" to MK4 (filament override confirmed)',
      );
    });
    expect(screen.queryByTestId('filament-override-modal')).not.toBeInTheDocument();
  });

  it('closes the override modal and surfaces the server reason when dispatch is rejected', async () => {
    vi.mocked(confirmAutoDispatchReady)
      .mockResolvedValueOnce(readyResultInsufficientFilament)
      .mockRejectedValueOnce(
        new Error("Printer 'qp4-1' is eliminated: Printer is in maintenance"),
      );
    render(
      <BedClearBanner printerId="printer-1" printerName="qp4-1" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for qp4-1'));
    await waitFor(() => {
      expect(screen.getByTestId('filament-override-modal')).toBeInTheDocument();
    });

    fireEvent.click(screen.getByTestId('print-anyway-btn'));

    await waitFor(() => {
      expect(toast.error).toHaveBeenCalledWith(
        "Printer 'qp4-1' is eliminated: Printer is in maintenance",
      );
    });
    await waitFor(() => {
      expect(screen.queryByTestId('filament-override-modal')).not.toBeInTheDocument();
    });
    expect(toast.success).not.toHaveBeenCalled();
    expect(screen.getByLabelText('Confirm bed clear for qp4-1')).not.toBeDisabled();

    // Stale consent is discarded: a new review must start from a fresh challenge.
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultInsufficientFilament);
    fireEvent.click(screen.getByLabelText('Confirm bed clear for qp4-1'));
    await waitFor(() => {
      expect(confirmAutoDispatchReady).toHaveBeenNthCalledWith(3, 'printer-1', 'dispatch-v1');
    });
  });

  it('reports reconciliation pending without claiming dispatch was rejected', async () => {
    vi.mocked(confirmAutoDispatchReady)
      .mockResolvedValueOnce(readyResultMaterialMismatch)
      .mockResolvedValueOnce(readyResultOverrideReconciliationPending);
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await waitFor(() => {
      expect(screen.getByTestId('filament-override-modal')).toBeInTheDocument();
    });

    fireEvent.click(screen.getByTestId('print-anyway-btn'));

    await waitFor(() => {
      expect(toast.warning).toHaveBeenCalledWith(
        'Print sent to MK4; waiting for the printer to confirm it started.',
        { duration: 8000 },
      );
    });
    expect(toast.error).not.toHaveBeenCalled();
    expect(toast.success).not.toHaveBeenCalled();
  });

  it('uses the name-less pending message when the printer name is unavailable', async () => {
    vi.mocked(confirmAutoDispatchReady)
      .mockResolvedValueOnce(readyResultMaterialMismatch)
      .mockResolvedValueOnce({
        ...readyResultOverrideReconciliationPending,
        nextJob: { ...readyResultOverrideReconciliationPending.nextJob!, name: '' },
      });
    render(
      <BedClearBanner printerId="printer-1" printerName="" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText(/^Confirm bed clear for/));
    await waitFor(() => {
      expect(screen.getByTestId('filament-override-modal')).toBeInTheDocument();
    });

    fireEvent.click(screen.getByTestId('print-anyway-btn'));

    await waitFor(() => {
      expect(toast.warning).toHaveBeenCalledWith(
        'Print sent; waiting for the printer to confirm it started.',
        { duration: 8000 },
      );
    });
  });

  it('shows a changed filament reason before accepting a retry', async () => {
    const changedChallenge: AutoDispatchReadyResult = {
      ...readyResultMaterialMismatch,
      filamentCheckETag: 'filament-check-v2',
      filamentCheckChanged: true,
      filamentCheck: {
        ...readyResultMaterialMismatch.filamentCheck!,
        message: 'Only 20g remaining, job requires 100g',
      },
    };
    vi.mocked(confirmAutoDispatchReady)
      .mockResolvedValueOnce(readyResultUnknownFilament)
      .mockResolvedValueOnce(changedChallenge);
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await waitFor(() => {
      expect(screen.getByTestId('filament-override-modal')).toBeInTheDocument();
    });

    fireEvent.click(screen.getByTestId('print-anyway-btn'));

    await waitFor(() => {
      expect(confirmAutoDispatchReady).toHaveBeenNthCalledWith(
        2,
        'printer-1',
        'dispatch-v1',
        true,
        'job-v1',
        'filament-check-v1',
      );
      expect(screen.getByTestId('filament-warning')).toHaveTextContent(
        'Only 20g remaining, job requires 100g',
      );
    });
    expect(toast.success).not.toHaveBeenCalled();
  });

  it('closes modal when user cancels material mismatch', async () => {
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultMaterialMismatch);
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await waitFor(() => {
      expect(screen.getByTestId('filament-override-modal')).toBeInTheDocument();
    });
    fireEvent.click(screen.getByTestId('cancel-modal-btn'));
    await waitFor(() => {
      expect(screen.queryByTestId('filament-override-modal')).not.toBeInTheDocument();
    });
  });

  it('requires explicit confirmation for known insufficient filament', async () => {
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultInsufficientFilament);
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await waitFor(() => {
      expect(screen.getByTestId('filament-override-modal')).toBeInTheDocument();
    });
    expect(screen.getByTestId('filament-warning')).toHaveTextContent(
      'Only 50g remaining, job requires 200g',
    );
    expect(toast.success).not.toHaveBeenCalled();
  });

  it('requires explicit confirmation when filament data is unknown', async () => {
    vi.mocked(confirmAutoDispatchReady).mockResolvedValueOnce(readyResultUnknownFilament);
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );

    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));

    await waitFor(() => {
      expect(screen.getByTestId('filament-override-modal')).toBeInTheDocument();
    });
    expect(screen.getByTestId('filament-outcome')).toHaveTextContent('Unknown');
    expect(screen.getByTestId('filament-warning')).toHaveTextContent(
      'Spoolman is unavailable, so the assigned spool could not be verified.',
    );
    expect(toast.success).not.toHaveBeenCalled();
  });

  it('calls skip endpoint when Skip button is clicked', async () => {
    vi.mocked(skipAutoDispatchJob).mockResolvedValueOnce(undefined);
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Skip next queued job'));
    await waitFor(() => {
      expect(skipAutoDispatchJob).toHaveBeenCalledWith(
        'printer-1',
        'dispatch-v1',
        'job-v1',
      );
    });
    await waitFor(() => {
      expect(toast.info).toHaveBeenCalledWith('Skipped next queued job');
    });
  });

  it('calls cancel endpoint when Cancel button is clicked', async () => {
    vi.mocked(cancelAutoDispatch).mockResolvedValueOnce(undefined);
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Cancel auto-dispatch'));
    await waitFor(() => {
      expect(cancelAutoDispatch).toHaveBeenCalledWith(
        'printer-1',
        'dispatch-v1',
      );
    });
    await waitFor(() => {
      expect(toast.info).toHaveBeenCalledWith('Auto-dispatch cancelled');
    });
  });

  it.each([true, false])('bounds the overlay wait and only reads on Check again (auto=%s)', async enabled => {
    vi.useFakeTimers();
    try {
      const status = { ...baseStatus, enabled };
      const read = enabled ? vi.mocked(getPrinterDispatchStatus) : vi.mocked(getPrinterBedClear);
      const write = enabled ? vi.mocked(confirmAutoDispatchReady) : vi.mocked(markPrinterBedClear);
      write.mockReturnValueOnce(new Promise<never>(() => {}));
      read.mockReturnValueOnce(new Promise<never>(() => {}));
      render(<BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={status} />,
        { wrapper: createWrapper() });
      const confirm = screen.getByLabelText('Confirm bed clear for MK4');
      fireEvent.click(confirm);
      fireEvent.click(confirm);
      await act(() => vi.advanceTimersByTimeAsync(9999));
      expect(read).not.toHaveBeenCalled();
      await act(() => vi.advanceTimersByTimeAsync(1));
      expect(screen.getByRole('status')).toHaveTextContent('Checking MK4…');
      expect(screen.queryByLabelText('Confirm bed clear for MK4')).toBeNull();
      if (enabled) expect(screen.getByLabelText('Cancel auto-dispatch')).toBeEnabled();
      await act(() => vi.advanceTimersByTimeAsync(10000));
      expect(screen.getByText('Can’t confirm MK4.')).toBeInTheDocument();
      if (enabled) vi.mocked(getPrinterDispatchStatus).mockResolvedValueOnce(status);
      else vi.mocked(getPrinterBedClear).mockResolvedValueOnce({ printerId: 'printer-1', confirmed: false, dispatchInitiated: false });
      await act(async () => fireEvent.click(screen.getByLabelText('Check again for MK4')));
      expect(screen.getByLabelText('Confirm bed clear for MK4')).toBeEnabled();
      expect(read.mock.calls).toEqual([['printer-1'], ['printer-1']]);
      expect(write).toHaveBeenCalledTimes(1);
      expect(acknowledgeBedClearAndStart).not.toHaveBeenCalled();
      expect(toast.error).not.toHaveBeenCalled();
      expect(toast.success).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it('does not offer another confirmation against stale PendingReady after a verified clear', async () => {
    const status = { ...baseStatus, enabled: false };
    vi.mocked(markPrinterBedClear).mockRejectedValueOnce(new DOMException('timeout', 'TimeoutError'));
    vi.mocked(getPrinterBedClear).mockResolvedValueOnce({ printerId: 'printer-1', confirmed: true, dispatchInitiated: false });
    const banner = (state: AutoDispatchStatus) =>
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={state} />;
    const { rerender } = render(banner(status), { wrapper: createWrapper() });
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    expect(await screen.findByText('Bed marked clear')).toBeVisible();
    rerender(banner({ ...status }));
    expect(screen.queryByLabelText('Confirm bed clear for MK4')).toBeNull();
    expect(markPrinterBedClear).toHaveBeenCalledTimes(1);
    rerender(banner({ ...status, dispatchStateETag: 'new' }));
    expect(screen.getByLabelText('Confirm bed clear for MK4')).toBeEnabled();
  });

  it.each(['accepted', 'replayed'] as const)('observes %s calibration until claimed without assuming dispatch', async kind => {
    vi.useFakeTimers();
    try {
      vi.mocked(acknowledgeBedClearAndStart).mockResolvedValueOnce({ kind, httpStatus: kind === 'accepted' ? 202 : 200 });
      const status = { ...baseStatus, nextJobKind: 'FilamentCalibration' as const };
      vi.mocked(getPrinterDispatchStatus).mockResolvedValue(status);
      const job = { id: 'job-1', assignedPrinterId: 'printer-1', rowVersion: 'rv-2' };
      vi.mocked(apiClient.getQueueJob).mockResolvedValueOnce({ ...job, hasPendingBedClear: true, status: 'Queued' })
        .mockResolvedValueOnce({ ...job, hasPendingBedClear: false, status: 'Starting',
          dispatchResult: { attemptId: 'a', outcome: 'InProgress', isRetryable: false, requiresReconciliation: false } });
      const banner = (state: AutoDispatchStatus) =>
        <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={state} />;
      const { rerender } = render(banner(status), { wrapper: createWrapper() });
      await act(async () => fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4')));
      expect(screen.getByText('Waiting in queue')).toBeVisible();
      rerender(banner({ ...status, dispatchStateETag: 'ds2', nextJobETag: 'v2' }));
      expect(screen.queryByLabelText('Confirm bed clear for MK4')).toBeNull();
      await act(() => vi.advanceTimersByTimeAsync(3000));
      expect(screen.getByText('Starting')).toBeVisible();
      expect(vi.mocked(apiClient.getQueueJob).mock.calls).toEqual([['job-1'], ['job-1']]);
      vi.mocked(apiClient.getQueueJob).mockRejectedValueOnce(new Error('offline'));
      await act(() => vi.advanceTimersByTimeAsync(3000));
      expect(screen.getByLabelText('Check again for MK4')).toBeVisible();
      expect(screen.queryByLabelText('Confirm bed clear for MK4')).toBeNull();
      rerender(banner({ ...status, nextJobId: 'job-2' }));
      expect(screen.getByLabelText('Confirm bed clear for MK4')).toBeEnabled();
      expect(acknowledgeBedClearAndStart).toHaveBeenCalledTimes(1);
      expect(toast.success).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it('offers a fresh confirmation only for the verified requeue, never for an old snapshot', async () => {
    const first = { ...baseStatus, nextJobKind: 'FilamentCalibration' as const };
    const next = { ...first, nextJobETag: 'j3', dispatchStateETag: 'd3' };
    const job = { id: 'job-1', assignedPrinterId: 'printer-1', jobKind: 'FilamentCalibration', hasPendingBedClear: false };
    vi.mocked(acknowledgeBedClearAndStart).mockRejectedValueOnce({ statusCode: 408 });
    vi.mocked(getPrinterDispatchStatus).mockResolvedValueOnce(first).mockResolvedValueOnce(next);
    vi.mocked(apiClient.getQueueJob)
      .mockResolvedValueOnce({ ...job, status: 'Printing', rowVersion: 'j2' })
      .mockResolvedValueOnce({ ...job, status: 'Queued', rowVersion: 'j3', dispatchStateRowVersion: 'd3',
        dispatchResult: { attemptId: 'a', outcome: 'Accepted', isRetryable: false, requiresReconciliation: false,
          jobRevision: 'j3', dispatchStateRevision: 'd3' } });
    const banner = (state: AutoDispatchStatus) =>
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={state} />;
    const { rerender } = render(banner(first), { wrapper: createWrapper() });
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    expect(await screen.findByText('Printing')).toBeVisible();
    rerender(banner(next));
    expect(await screen.findByLabelText('Confirm bed clear for MK4')).toBeEnabled();
    rerender(banner(first));
    expect(screen.queryByLabelText('Confirm bed clear for MK4')).toBeNull();
    expect(acknowledgeBedClearAndStart).toHaveBeenCalledTimes(1);
  });

  it('keeps the confirmed calibration text steady while background polls read', async () => {
    vi.useFakeTimers();
    try {
      vi.mocked(acknowledgeBedClearAndStart).mockResolvedValueOnce({ kind: 'accepted', httpStatus: 202 });
      const status = { ...baseStatus, nextJobKind: 'FilamentCalibration' as const };
      vi.mocked(getPrinterDispatchStatus).mockResolvedValue(status);
      const waiting = { id: 'job-1', assignedPrinterId: 'printer-1', rowVersion: 'rv-2', hasPendingBedClear: true, status: 'Queued' };
      const reads: Array<(value: typeof waiting) => void> = [];
      vi.mocked(apiClient.getQueueJob).mockResolvedValueOnce(waiting)
        .mockImplementation(() => new Promise(resolve => { reads.push(resolve); }));
      render(<BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={status} />,
        { wrapper: createWrapper() });
      await act(async () => fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4')));
      expect(screen.getByText('Waiting in queue')).toBeVisible();
      for (let poll = 1; poll <= 2; poll++) {
        await act(() => vi.advanceTimersByTimeAsync(3000));
        expect(reads).toHaveLength(poll);
        expect(screen.getByText('Waiting in queue')).toBeVisible();
        expect(screen.queryByText('Checking MK4…')).toBeNull();
        await act(async () => reads[poll - 1](waiting));
        expect(screen.getByText('Waiting in queue')).toBeVisible();
      }
      expect(acknowledgeBedClearAndStart).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });

  describe('calibration reads while confirm permission is denied', () => {
    const held = 'Checking needs bed-clear acknowledgement and start permissions.';
    const status = { ...baseStatus, nextJobKind: 'FilamentCalibration' as const };
    const waiting = { id: 'job-1', assignedPrinterId: 'printer-1', rowVersion: 'rv-2', hasPendingBedClear: true, status: 'Queued' };
    const banner = (allowed: boolean) =>
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={status} canConfirmBedClear={allowed} />;

    beforeEach(() => vi.mocked(getPrinterDispatchStatus).mockResolvedValue(status));
    // Queued answers must not leak into later tests if a read never happens.
    afterEach(() => {
      vi.mocked(apiClient.getQueueJob).mockReset();
      vi.mocked(getPrinterDispatchStatus).mockReset();
    });

    it('keeps a saved poll inert while denied, without replacing the newer check', async () => {
      vi.useFakeTimers();
      // Keep the actual callback StartCheckStatus scheduled; a revoke clears its timer, so call it directly.
      const schedule = vi.spyOn(globalThis, 'setTimeout');
      try {
        vi.mocked(acknowledgeBedClearAndStart).mockResolvedValueOnce({ kind: 'replayed', httpStatus: 200 });
        const started = { ...waiting, hasPendingBedClear: false, status: 'Starting' };
        const paused = { ...started, status: 'Paused', rowVersion: 'rv-3', dispatchStateRowVersion: 'ds-3' };
        vi.mocked(apiClient.getQueueJob).mockResolvedValueOnce(started).mockResolvedValueOnce(paused);
        const { rerender } = render(banner(true), { wrapper: createWrapper() });
        await act(async () => fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4')));
        expect(screen.getByText('Starting')).toBeVisible();
        const saved = schedule.mock.calls.find(([, delay]) => delay === 3000)?.[0];
        expect(saved).toBeTypeOf('function');
        await act(() => vi.advanceTimersByTimeAsync(3000));
        expect(screen.getByText('Paused')).toBeVisible();

        rerender(banner(false));
        expect(screen.getByRole('status')).toHaveTextContent(held);
        await act(async () => (saved as () => void)());
        expect(screen.getByRole('status')).toHaveTextContent(held);
        expect(screen.queryByRole('button', { name: /Check again|Confirm bed clear/ })).toBeNull();
        expect(apiClient.getQueueJob).toHaveBeenCalledTimes(2);
        expect(getPrinterDispatchStatus).toHaveBeenCalledTimes(2);

        // The Paused check survived: a regrant waits for its requeue instead of reading again.
        rerender(banner(true));
        await act(() => vi.advanceTimersByTimeAsync(9000));
        expect(screen.getByText('Paused')).toBeVisible();
        expect(screen.queryByLabelText('Confirm bed clear for MK4')).toBeNull();
        expect(apiClient.getQueueJob).toHaveBeenCalledTimes(2);
        expect(acknowledgeBedClearAndStart).toHaveBeenCalledOnce();
      } finally {
        schedule.mockRestore();
        vi.useRealTimers();
      }
    });

    it('withdraws Check again while denied and reads once after a regrant', async () => {
      vi.mocked(acknowledgeBedClearAndStart).mockRejectedValueOnce({ statusCode: 408 });
      vi.mocked(apiClient.getQueueJob).mockRejectedValueOnce(new Error('offline')).mockResolvedValueOnce(waiting);
      const { rerender } = render(banner(true), { wrapper: createWrapper() });
      fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
      expect(await screen.findByLabelText('Check again for MK4')).toBeEnabled();
      act(() => screen.getByLabelText('Check again for MK4').focus());
      rerender(banner(false));
      expect(screen.queryByLabelText('Check again for MK4')).toBeNull();
      expect(screen.getByRole('status')).toHaveTextContent(held);
      // The withdrawn action leaves keyboard focus on its check, not the page.
      expect(screen.getByRole('status').parentElement).toHaveFocus();
      expect(apiClient.getQueueJob).toHaveBeenCalledOnce();
      rerender(banner(true));
      expect(await screen.findByText('Waiting in queue')).toBeVisible();
      expect(vi.mocked(apiClient.getQueueJob).mock.calls).toEqual([['job-1'], ['job-1']]);
      expect(acknowledgeBedClearAndStart).toHaveBeenCalledOnce();
    });
  });

  it('ignores a late read when the same printer has a replacement calibration to check', async () => {
    const first = { ...baseStatus, nextJobKind: 'FilamentCalibration' as const };
    const second = { ...first, nextJobId: 'job-2', nextJobETag: 'job-v2', dispatchStateETag: 'ds2' };
    vi.mocked(acknowledgeBedClearAndStart).mockResolvedValue({ kind: 'accepted', httpStatus: 202 });
    vi.mocked(getPrinterDispatchStatus).mockResolvedValueOnce(first).mockResolvedValueOnce(second);
    let failFirst!: () => void;
    vi.mocked(apiClient.getQueueJob)
      .mockReturnValueOnce(new Promise((_, reject) => { failFirst = () => reject(new Error('offline')); }))
      .mockResolvedValueOnce({ id: 'job-2', assignedPrinterId: 'printer-1', rowVersion: 'rv-2',
        hasPendingBedClear: true, status: 'Queued' });
    const banner = (state: AutoDispatchStatus) =>
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={state} />;
    const { rerender } = render(banner(first), { wrapper: createWrapper() });
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    expect(await screen.findByText('Checking MK4…')).toBeVisible();
    rerender(banner(second));
    fireEvent.click(await screen.findByLabelText('Confirm bed clear for MK4'));
    expect(await screen.findByText('Waiting in queue')).toBeVisible();
    await act(async () => failFirst());
    expect(screen.getByText('Waiting in queue')).toBeVisible();
    expect(vi.mocked(apiClient.getQueueJob).mock.calls).toEqual([['job-1'], ['job-2']]);
    expect(screen.queryByLabelText('Confirm bed clear for MK4')).toBeNull();
  });

  it('preserves a typed offline rejection instead of treating it as a lost calibration response', async () => {
    vi.mocked(acknowledgeBedClearAndStart).mockResolvedValueOnce({
      kind: 'unavailable', httpStatus: 503, errorCode: 'printer_offline_or_stale', detail: 'Printer is offline.',
    });
    render(<BedClearBanner printerId="printer-1" printerName="MK4"
      autoDispatchStatus={{ ...baseStatus, nextJobKind: 'FilamentCalibration' }} />, { wrapper: createWrapper() });
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await waitFor(() => expect(toast.error).toHaveBeenCalledWith('Printer is offline.'));
    expect(apiClient.getQueueJob).not.toHaveBeenCalled();
    expect(screen.queryByText(/Checking|Can’t confirm/)).toBeNull();
  });

  it('shows error toast on confirm failure', async () => {
    vi.mocked(confirmAutoDispatchReady).mockRejectedValueOnce(new Error('Network error'));
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    fireEvent.click(screen.getByLabelText('Confirm bed clear for MK4'));
    await waitFor(() => {
      expect(toast.error).toHaveBeenCalledWith('Network error');
    });
  });

  describe('when auto-dispatch is off for the printer', () => {
    const disabledStatus: AutoDispatchStatus = { ...baseStatus, enabled: false };
    const bedClearRecorded = {
      printerId: 'printer-1',
      confirmed: true,
      dispatchInitiated: false,
    };

    it('records a printer-level bed clear without starting a job', async () => {
      vi.mocked(markPrinterBedClear).mockResolvedValueOnce(bedClearRecorded);
      render(
        <BedClearBanner printerId="printer-1" printerName="col1" autoDispatchStatus={disabledStatus} />,
        { wrapper: createWrapper() },
      );

      fireEvent.click(screen.getByLabelText('Confirm bed clear for col1'));

      await waitFor(() => {
        expect(markPrinterBedClear).toHaveBeenCalledWith('printer-1');
      });
      await waitFor(() => {
        expect(toast.success).toHaveBeenCalledWith('Bed marked clear');
      });
      expect(confirmAutoDispatchReady).not.toHaveBeenCalled();
      expect(toast.error).not.toHaveBeenCalled();
    });

    it('hides the skip and cancel auto-dispatch actions', () => {
      render(
        <BedClearBanner printerId="printer-1" printerName="col1" autoDispatchStatus={disabledStatus} />,
        { wrapper: createWrapper() },
      );

      expect(screen.getByLabelText('Confirm bed clear for col1')).toBeInTheDocument();
      expect(screen.queryByLabelText('Skip next queued job')).not.toBeInTheDocument();
      expect(screen.queryByLabelText('Cancel auto-dispatch')).not.toBeInTheDocument();
    });

    it('falls back to a printer-level bed clear when a stale status still says auto-dispatch is on', async () => {
      vi.mocked(confirmAutoDispatchReady).mockRejectedValueOnce({
        statusCode: 400,
        message: 'Auto-dispatch is off for col1, so no job was started.',
        data: {
          error: 'auto_dispatch_disabled',
          detail: 'Auto-dispatch is off for col1, so no job was started.',
        },
      });
      vi.mocked(markPrinterBedClear).mockResolvedValueOnce(bedClearRecorded);
      render(
        <BedClearBanner printerId="printer-1" printerName="col1" autoDispatchStatus={baseStatus} />,
        { wrapper: createWrapper() },
      );

      fireEvent.click(screen.getByLabelText('Confirm bed clear for col1'));

      await waitFor(() => {
        expect(markPrinterBedClear).toHaveBeenCalledWith('printer-1');
      });
      await waitFor(() => {
        expect(toast.success).toHaveBeenCalledWith('Bed marked clear');
      });
      expect(confirmAutoDispatchReady).toHaveBeenCalledWith('printer-1', 'dispatch-v1');
      expect(toast.error).not.toHaveBeenCalled();
    });

    it('reports a refused filament override instead of recording a clear bed for it', async () => {
      const detail =
        'Auto-dispatch is off for col1, so no job was started. Start the next job manually, or turn auto-dispatch on for this printer.';
      // The shared HTTP client rejects with a plain ApiError carrying the server body.
      const refusal = {
        message: detail, statusCode: 400, details: 'auto_dispatch_disabled', isAxiosError: true,
        data: { error: 'auto_dispatch_disabled', detail },
      };
      vi.mocked(confirmAutoDispatchReady)
        .mockResolvedValueOnce(readyResultMaterialMismatch)
        .mockRejectedValueOnce(refusal);
      render(
        <BedClearBanner printerId="printer-1" printerName="col1" autoDispatchStatus={baseStatus} />,
        { wrapper: createWrapper() },
      );
      fireEvent.click(screen.getByLabelText('Confirm bed clear for col1'));
      await screen.findByTestId('filament-override-modal');

      fireEvent.click(screen.getByTestId('print-anyway-btn'));

      await waitFor(() => expect(toast.error).toHaveBeenCalledExactlyOnceWith(detail));
      await waitFor(() => expect(screen.queryByTestId('filament-override-modal')).not.toBeInTheDocument());
      expect(confirmAutoDispatchReady).toHaveBeenCalledTimes(2);
      expect(confirmAutoDispatchReady).toHaveBeenLastCalledWith(
        'printer-1', 'dispatch-v2', true, 'job-v1', 'filament-check-v1',
      );
      expect(markPrinterBedClear).not.toHaveBeenCalled();
      expect(toast.success).not.toHaveBeenCalled();

      // Only a new press records the clear bed, through the ordinary fallback.
      vi.mocked(confirmAutoDispatchReady).mockRejectedValueOnce(refusal);
      vi.mocked(markPrinterBedClear).mockResolvedValueOnce(bedClearRecorded);
      fireEvent.click(screen.getByLabelText('Confirm bed clear for col1'));
      await waitFor(() => expect(toast.success).toHaveBeenCalledWith('Bed marked clear'));
      expect(markPrinterBedClear).toHaveBeenCalledExactlyOnceWith('printer-1');
      expect(confirmAutoDispatchReady).toHaveBeenCalledTimes(3);
      expect(toast.error).toHaveBeenCalledOnce();
    });

    it('fences stale calibration confirmation and stays busy until printer bed-clear settles', async () => {
      vi.mocked(acknowledgeBedClearAndStart).mockResolvedValueOnce({
        kind: 'conflict',
        httpStatus: 409,
        errorCode: 'auto_dispatch_disabled',
        detail: 'Auto-dispatch is off for col1, so no job was started.',
      });
      let finishBedClear!: (value: typeof bedClearRecorded) => void;
      vi.mocked(markPrinterBedClear).mockImplementationOnce(() =>
        new Promise(resolve => { finishBedClear = resolve; }),
      );
      render(
        <BedClearBanner
          printerId="printer-1"
          printerName="col1"
          autoDispatchStatus={{ ...baseStatus, nextJobKind: 'FilamentCalibration', nextJobPrinterConfigRevision: 7 }}
        />,
        { wrapper: createWrapper() },
      );

      const confirm = screen.getByLabelText('Confirm bed clear for col1');
      const user = userEvent.setup();
      await user.click(confirm);
      await waitFor(() => expect(markPrinterBedClear).toHaveBeenCalledWith('printer-1'));
      expect(acknowledgeBedClearAndStart).toHaveBeenCalledWith(expect.objectContaining({
        jobId: 'job-1',
        printerId: 'printer-1',
        expectedPrinterConfigRevision: 7,
        requireAutoDispatchEnabled: true,
      }));
      expect(confirm).toHaveFocus();
      expect(confirm).not.toBeDisabled();
      expect(confirm).toHaveAttribute('aria-disabled', 'true');
      expect(screen.queryByText(/needs bed-clear acknowledgement/)).toBeNull();
      await user.keyboard('{Enter} ');
      await user.click(confirm);
      expect(acknowledgeBedClearAndStart).toHaveBeenCalledOnce();
      expect(markPrinterBedClear).toHaveBeenCalledTimes(1);
      expect(confirmAutoDispatchReady).not.toHaveBeenCalled();

      await act(async () => { finishBedClear(bedClearRecorded); });
      expect(await screen.findByText('Bed marked clear')).toBeVisible();
      expect(screen.queryByLabelText('Confirm bed clear for col1')).toBeNull();
      expect(toast.success).toHaveBeenCalledWith('Bed marked clear');
      expect(toast.error).not.toHaveBeenCalled();
    });
  });

  it('has correct ARIA attributes', () => {
    render(
      <BedClearBanner printerId="printer-1" printerName="MK4" autoDispatchStatus={baseStatus} />,
      { wrapper: createWrapper() },
    );
    const banner = screen.getByRole('group', { name: 'Bed clear confirmation required' });
    expect(within(banner).getByRole('alert')).toHaveTextContent('Confirm bed is clear before the next print');
    // The check status mounts its own live regions, so the container must not be a second alert.
    expect(screen.getAllByRole('alert')).toHaveLength(1);
  });

  it('does not announce successful pre-clear when filament confirmation blocks it', async () => {
    vi.mocked(preClearAutoDispatchBed).mockResolvedValueOnce({
      ...baseStatus,
      bedPreConfirmed: false,
      attentionMessage: 'Filament confirmation is required before dispatch.',
    });
    const { result } = renderHook(() => usePreClearBed(), {
      wrapper: createWrapper(),
    });

    await act(async () => {
      await result.current.mutateAsync(baseStatus);
    });

    expect(toast.warning).toHaveBeenCalledWith(
      'Filament confirmation is required before dispatch.',
    );
    expect(toast.success).not.toHaveBeenCalled();
  });
});
