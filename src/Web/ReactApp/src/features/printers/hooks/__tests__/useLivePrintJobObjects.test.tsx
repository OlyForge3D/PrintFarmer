import { act, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { describe, expect, it, vi } from 'vitest';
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

describe('live print objects', () => {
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
      const { result, unmount } = renderHook(() => useLivePrintJobObjects('p', true), {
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
      expect(client.getQueryState(key)?.isInvalidated).toBe(true);
      unmount();
      expect(unsubscribe).toHaveBeenCalledOnce();
      expect(disconnect).toHaveBeenCalledOnce();
    } finally {
      vi.restoreAllMocks();
      client.clear();
    }
  });
});
