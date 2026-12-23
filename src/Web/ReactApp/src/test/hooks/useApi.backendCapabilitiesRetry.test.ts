import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook } from '@testing-library/react';
import {
  queryKeys,
  UNKNOWN_CAPABILITIES_MAX_RETRIES,
  UNKNOWN_CAPABILITIES_RETRY_MS,
  usePrinterBackendCapabilities,
} from '@/common/hooks/useApi';
import { useRefreshUnknownCapabilitiesOnReconnect } from '@/features/printers/hooks/useRefreshUnknownCapabilitiesOnReconnect';
import { apiClient } from '@/services/api';
import type { PrinterBackendCapabilitiesDto, PrinterMovementSupportStatus } from '@/types/api';

function capabilities(movementSupportStatus: PrinterMovementSupportStatus): PrinterBackendCapabilitiesDto {
  return { printerId: 'p1', movementSupportStatus } as PrinterBackendCapabilitiesDto;
}

const advance = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms).then(() => undefined));

function wrapperFor(client: QueryClient) {
  return ({ children }: { children: React.ReactNode }) => React.createElement(QueryClientProvider, { client }, children);
}

describe('usePrinterBackendCapabilities Unknown discovery retry', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('re-reads a bounded number of times while discovery is Unknown', async () => {
    const read = vi.spyOn(apiClient, 'getPrinterBackendCapabilities').mockResolvedValue([capabilities('Unknown')]);
    renderHook(() => usePrinterBackendCapabilities(), { wrapper: wrapperFor(new QueryClient()) });
    await advance(0);
    expect(read).toHaveBeenCalledTimes(1);

    await advance(UNKNOWN_CAPABILITIES_RETRY_MS);
    expect(read).toHaveBeenCalledTimes(2);

    await advance(UNKNOWN_CAPABILITIES_RETRY_MS * (UNKNOWN_CAPABILITIES_MAX_RETRIES + 5));
    expect(read).toHaveBeenCalledTimes(1 + UNKNOWN_CAPABILITIES_MAX_RETRIES);
  });

  it('counts failed re-reads toward the bound', async () => {
    const read = vi.spyOn(apiClient, 'getPrinterBackendCapabilities')
      .mockResolvedValueOnce([capabilities('Unknown')])
      .mockRejectedValue(new Error('unreachable'));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    renderHook(() => usePrinterBackendCapabilities(), { wrapper: wrapperFor(client) });
    await advance(0);
    expect(read).toHaveBeenCalledTimes(1);

    await advance(UNKNOWN_CAPABILITIES_RETRY_MS * (UNKNOWN_CAPABILITIES_MAX_RETRIES + 5));
    expect(read).toHaveBeenCalledTimes(1 + UNKNOWN_CAPABILITIES_MAX_RETRIES);
  });

  it('stops re-reading once discovery becomes conclusive', async () => {
    const read = vi.spyOn(apiClient, 'getPrinterBackendCapabilities')
      .mockResolvedValueOnce([capabilities('Unknown')])
      .mockResolvedValue([capabilities('Supported')]);
    renderHook(() => usePrinterBackendCapabilities(), { wrapper: wrapperFor(new QueryClient()) });
    await advance(UNKNOWN_CAPABILITIES_RETRY_MS);
    expect(read).toHaveBeenCalledTimes(2);

    await advance(UNKNOWN_CAPABILITIES_RETRY_MS * 4);
    expect(read).toHaveBeenCalledTimes(2);
  });

  it.each(['Supported', 'Unsupported'] as const)('does not re-read when discovery is %s', async (status) => {
    const read = vi.spyOn(apiClient, 'getPrinterBackendCapabilities').mockResolvedValue([capabilities(status)]);
    renderHook(() => usePrinterBackendCapabilities(), { wrapper: wrapperFor(new QueryClient()) });
    await advance(UNKNOWN_CAPABILITIES_RETRY_MS * 4);
    expect(read).toHaveBeenCalledTimes(1);
  });
});

describe('useRefreshUnknownCapabilitiesOnReconnect', () => {
  it.each([
    ['Unknown', 1],
    ['Supported', 0],
  ] as const)('invalidates capabilities when a printer with %s discovery returns online', (status, expected) => {
    const client = new QueryClient();
    const invalidate = vi.spyOn(client, 'invalidateQueries');
    const byId = { p1: capabilities(status) };
    const { rerender } = renderHook(
      ({ isOnline }) => useRefreshUnknownCapabilitiesOnReconnect([{ id: 'p1', isOnline }], byId),
      { wrapper: wrapperFor(client), initialProps: { isOnline: false } },
    );
    rerender({ isOnline: false });
    expect(invalidate).not.toHaveBeenCalled();

    rerender({ isOnline: true });
    expect(invalidate).toHaveBeenCalledTimes(expected);
    if (expected) expect(invalidate).toHaveBeenCalledWith({ queryKey: queryKeys.printerBackendCapabilities });
  });
});
