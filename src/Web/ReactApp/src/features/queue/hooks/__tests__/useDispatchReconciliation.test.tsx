import type { ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { useStuckDispatchClaim } from '../useDispatchReconciliation';

const { apiMock } = vi.hoisted(() => ({ apiMock: { getDispatchReconciliation: vi.fn() } }));
vi.mock('@/services/api', () => ({ apiClient: apiMock }));

const claim = (printingMatchFileName: string | null) => ({
  reconciliation: {
    printerId: 'p1', printerName: 'Cedar', hasIndeterminateClaim: true, dispatchAttemptId: 'a1', claimRevision: 3,
    recoveryPermission: true, printingMatchFileName,
  },
  etag: '"rev-3"',
});

function wrapper({ children }: { children: ReactNode }) {
  return <QueryClientProvider client={new QueryClient()}>{children}</QueryClientProvider>;
}

describe('useStuckDispatchClaim', () => {
  afterEach(() => vi.useRealTimers());

  it('re-reads an unresolved claim so a print that starts matching later is offered', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    apiMock.getDispatchReconciliation.mockResolvedValueOnce(claim(null)).mockResolvedValue(claim('plate.gcode'));

    const { result } = renderHook(() => useStuckDispatchClaim('p1', 'Starting'), { wrapper });

    await waitFor(() => expect(result.current?.hasIndeterminateClaim).toBe(true));
    expect(result.current?.printingMatchFileName).toBeNull();

    await act(() => vi.advanceTimersByTimeAsync(10_000));

    await waitFor(() => expect(result.current?.printingMatchFileName).toBe('plate.gcode'));
  });
});
