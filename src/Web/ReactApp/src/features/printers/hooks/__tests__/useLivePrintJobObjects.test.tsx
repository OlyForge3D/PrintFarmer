import { act, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { queryKeys } from '@/common/hooks/useApi';
import { printerSignalRService, type PrintObjectsUpdatedEvent } from '@/services/printer-signalr';
import type { PrintJobObjectListDto } from '@/types/api';
import { mergePrintObjectsUpdate, useLivePrintJobObjects } from '../useLivePrintJobObjects';

const snapshot: PrintJobObjectListDto = {
  printerId: 'p', jobName: 'boat.gcode', objects: [
    { name: 'hull', isCurrent: true, isExcluded: false, center: { x: 20, y: 35 } },
    { name: 'cabin', isCurrent: false, isExcluded: false },
  ],
};
const update: PrintObjectsUpdatedEvent = {
  printerId: 'p', jobName: 'boat.gcode', currentObject: 'cabin', excludedObjects: ['hull'],
};

function observeSnapshots(initial?: PrintJobObjectListDto) {
  const client = new QueryClient();
  const key = queryKeys.printJobObjects('p');
  if (initial) client.setQueryData(key, initial);
  const reads: Array<{
    resolve: (value: PrintJobObjectListDto) => void;
    reject: (reason: Error) => void;
  }> = [];
  const fetch = () => new Promise<PrintJobObjectListDto>((resolve, reject) => reads.push({ resolve, reject }));
  vi.spyOn(printerSignalRService, 'isConnected', 'get').mockReturnValue(false);
  vi.spyOn(printerSignalRService, 'subscribeToPrinter').mockResolvedValue();
  const events = vi.spyOn(printerSignalRService, 'onPrintObjectsUpdated').mockReturnValue(vi.fn());
  const connections = vi.spyOn(printerSignalRService, 'onConnectionStateChange').mockReturnValue(vi.fn());
  const renderedRuns: Array<string | null | undefined> = [];
  const { result } = renderHook(() => {
    const { data, error, isError, refetch } = useQuery({ queryKey: key, queryFn: fetch, staleTime: Infinity, retry: false });
    renderedRuns.push(data?.runId);
    return { live: useLivePrintJobObjects('p', true), query: { data, error, isError, refetch } };
  }, { wrapper: ({ children }) => <QueryClientProvider client={client}>{children}</QueryClientProvider> });
  return {
    result, reads, renderedRuns,
    emit: events.mock.calls[0][0], connect: connections.mock.calls[0][0],
    cached: () => client.getQueryData<PrintJobObjectListDto>(key),
  };
}

describe('live print objects', () => {
  afterEach(() => { vi.restoreAllMocks(); });

  it('does not take a first read from before joining as the reconnect snapshot', async () => {
    const { reads, connect, result, cached } = observeSnapshots();
    await act(async () => connect(true));
    expect(reads).toHaveLength(2);
    await act(async () => reads[0].resolve({ ...snapshot, runId: 'before-join' }));
    expect(cached()).toBeUndefined();
    expect(result.current.live).toBe(false);
    await act(async () => reads[1].resolve({ ...snapshot, runId: 'after-join' }));
    await waitFor(() => expect(result.current.live).toBe(true));
    expect(result.current.query.data?.runId).toBe('after-join');
  });

  it('never offers a delayed first snapshot when a same-file restart arrived during that read', async () => {
    const { reads, emit, renderedRuns, result, cached } = observeSnapshots();
    act(() => emit({ ...update, runId: 'B' }));
    await act(async () => reads[0].resolve({ ...snapshot, runId: 'A' }));
    expect(reads).toHaveLength(2);
    expect(cached()).toBeUndefined();
    await act(async () => reads[1].resolve({ ...snapshot, runId: 'B' }));
    await waitFor(() => expect(result.current.query.data?.runId).toBe('B'));
    expect(renderedRuns).not.toContain('A');
  });

  it('refetches geometry for an unknown live object during the initial read', async () => {
    const { reads, emit, result } = observeSnapshots();
    act(() => emit({ ...update, currentObject: 'propeller' }));
    await act(async () => reads[0].resolve(snapshot));
    expect(reads).toHaveLength(2);
    await act(async () => reads[1].resolve({
      ...snapshot, objects: [...snapshot.objects, { name: 'propeller', isCurrent: true, isExcluded: false }],
    }));
    await waitFor(() => expect(result.current.query.data?.objects[2].name).toBe('propeller'));
  });

  it('restores Live on a successful post-join retry, never on a frame or a late disconnected read', async () => {
    const { reads, result, connect, emit } = observeSnapshots(snapshot);
    await act(async () => connect(true));
    await act(async () => reads[0].reject(new Error('offline')));
    await waitFor(() => expect(result.current.query.isError).toBe(true));
    act(() => emit(update));
    expect(result.current.live).toBe(false);
    expect(result.current.query.isError).toBe(true);
    act(() => { void result.current.query.refetch(); });
    await act(async () => reads[1].resolve(snapshot));
    await waitFor(() => expect(result.current.live).toBe(true));
    act(() => { void result.current.query.refetch(); connect(false); });
    await act(async () => reads[2].resolve(snapshot));
    expect(result.current.live).toBe(false);
  });

  it.each([401, 403, 404])('discards revoked data on %i through frames and failed retries until GET succeeds', async statusCode => {
    const { reads, result, connect, emit, cached } = observeSnapshots(snapshot);
    await act(async () => connect(true));
    await act(async () => reads[0].reject(Object.assign(new Error('denied'), { statusCode })));
    await waitFor(() => expect(result.current.query.isError).toBe(true));
    act(() => emit(update));
    expect(cached()).toBeUndefined();
    expect(result.current.query.data).toBeUndefined();
    act(() => { void result.current.query.refetch(); emit(update); });
    await act(async () => reads[1].reject(new Error('offline')));
    act(() => emit({ ...update, runId: 'different' }));
    expect(cached()).toBeUndefined();
    await waitFor(() => expect(result.current.query.error?.message).toBe('offline'));
    act(() => { void result.current.query.refetch(); });
    await act(async () => reads[2].resolve(snapshot));
    await waitFor(() => expect(result.current.query.data).toEqual(snapshot));
    expect(result.current.live).toBe(true);
  });

  it('preserves geometry and never undoes a known skip with a late frame', () => {
    const { next } = mergePrintObjectsUpdate(snapshot, update);
    expect(next?.objects[0]).toMatchObject({ center: { x: 20, y: 35 }, isExcluded: true, isCurrent: false });
    expect(next?.objects[1].isCurrent).toBe(true);
    expect(mergePrintObjectsUpdate(next, update).next).toBe(next);
    const late = mergePrintObjectsUpdate(next, { ...update, currentObject: 'hull', excludedObjects: [] });
    expect(late.next?.objects[0]).toMatchObject({ isExcluded: true, isCurrent: false });
    expect(late.next?.objects[1].isCurrent).toBe(false);
  });

  it('requests fresh metadata for unknown names and refuses to merge another job', () => {
    expect(mergePrintObjectsUpdate(snapshot, { ...update, jobName: 'other.gcode' }))
      .toEqual({ next: snapshot, needsRefetch: true });
    expect(mergePrintObjectsUpdate(snapshot, { ...update, currentObject: 'propeller' }).needsRefetch).toBe(true);
    expect(mergePrintObjectsUpdate(snapshot, { ...update, excludedObjects: ['propeller'] }).needsRefetch).toBe(true);
    const first = { ...snapshot, jobStartTime: 123 };
    expect(mergePrintObjectsUpdate(first, { ...update, jobStartTime: 456 }))
      .toEqual({ next: first, needsRefetch: true });
    expect(mergePrintObjectsUpdate({ ...snapshot, runId: 'second' }, { ...update, runId: 'first' }))
      .toEqual({ next: { ...snapshot, runId: 'second' }, needsRefetch: true });
  });

  it('joins the group before resync and keeps an external skip received during the stale HTTP read', async () => {
    const client = new QueryClient();
    const key = queryKeys.printJobObjects('p');
    client.setQueryData(key, snapshot);
    let join!: () => void;
    let resolve!: (data: PrintJobObjectListDto) => void;
    const fetch = vi.fn(() => new Promise<PrintJobObjectListDto>(done => { resolve = done; }));
    vi.spyOn(printerSignalRService, 'isConnected', 'get').mockReturnValue(false);
    vi.spyOn(printerSignalRService, 'subscribeToPrinter').mockReturnValue(new Promise<void>(done => { join = done; }));
    const events = vi.spyOn(printerSignalRService, 'onPrintObjectsUpdated').mockReturnValue(vi.fn());
    const connections = vi.spyOn(printerSignalRService, 'onConnectionStateChange').mockReturnValue(vi.fn());
    try {
      const { result, unmount } = renderHook(() => {
        const query = useQuery({ queryKey: key, queryFn: fetch, staleTime: Infinity });
        return { live: useLivePrintJobObjects('p', true), objects: query.data?.objects };
      }, { wrapper: ({ children }) => <QueryClientProvider client={client}>{children}</QueryClientProvider> });
      act(() => connections.mock.calls[0][0](true));
      expect(fetch).not.toHaveBeenCalled();
      await act(async () => join());
      expect(fetch).toHaveBeenCalledOnce();
      expect(result.current.live).toBe(false);
      act(() => events.mock.calls[0][0](update));
      await act(async () => resolve(snapshot));
      await waitFor(() => expect(result.current.live).toBe(true));
      expect(result.current.objects?.[0].isExcluded).toBe(true);
      expect(result.current.objects?.[1].isCurrent).toBe(true);
      unmount();
    } finally {
      vi.restoreAllMocks();
      client.clear();
    }
  });

  it('filters printer groups, resyncs after reconnect and releases both listeners', async () => {
    const client = new QueryClient();
    const key = queryKeys.printJobObjects('p');
    client.setQueryData(key, snapshot);
    const unsubscribe = vi.fn();
    const disconnect = vi.fn();
    vi.spyOn(printerSignalRService, 'isConnected', 'get').mockReturnValue(true);
    vi.spyOn(printerSignalRService, 'subscribeToPrinter').mockResolvedValue();
    const events = vi.spyOn(printerSignalRService, 'onPrintObjectsUpdated').mockReturnValue(unsubscribe);
    const connections = vi.spyOn(printerSignalRService, 'onConnectionStateChange').mockReturnValue(disconnect);
    try {
      const { result, unmount } = renderHook(() => {
        useQuery({ queryKey: key, queryFn: async () => snapshot, staleTime: Infinity });
        return useLivePrintJobObjects('p', true);
      }, {
        wrapper: ({ children }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>,
      });
      await waitFor(() => expect(result.current).toBe(true));
      const emit = events.mock.calls[0][0];
      const connect = connections.mock.calls[0][0];
      act(() => emit({ ...update, printerId: 'other' }));
      expect(client.getQueryData(key)).toEqual(snapshot);
      act(() => emit(update));
      expect(client.getQueryData<PrintJobObjectListDto>(key)?.objects[1].isCurrent).toBe(true);
      act(() => connect(false));
      expect(result.current).toBe(false);
      expect(client.getQueryState(key)?.isInvalidated).toBe(false);
      act(() => connect(true));
      await waitFor(() => expect(result.current).toBe(true));
      expect(client.getQueryData(key)).toEqual(snapshot);
      unmount();
      expect(unsubscribe).toHaveBeenCalledOnce();
      expect(disconnect).toHaveBeenCalledOnce();
    } finally {
      vi.restoreAllMocks();
      client.clear();
    }
  });
});
