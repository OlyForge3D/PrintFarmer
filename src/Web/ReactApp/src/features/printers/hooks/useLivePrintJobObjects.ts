import { useEffect, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/useApi';
import { mutationErrorStatus } from '@/common/utils/mutationError';
import { printerSignalRService, type PrintObjectsUpdatedEvent } from '@/services/printer-signalr';
import type { PrintJobObjectListDto, PrintObjectRun } from '@/types/api';

export interface PrintObjectsMergeResult {
  /** Cache value after the update, or the previous value when nothing changed. */
  next: PrintJobObjectListDto | undefined;
  /** The event names a different job or objects the cache does not know: refetch the list. */
  needsRefetch: boolean;
}

export function samePrintRun(a: PrintObjectRun, b: PrintObjectRun) {
  return a.jobName === b.jobName && (a.runId ?? null) === (b.runId ?? null)
    && (a.jobStartTime ?? null) === (b.jobStartTime ?? null);
}

export function lostPrintObjectAccess(error: unknown) {
  return [401, 403, 404].includes(mutationErrorStatus(error) ?? 0);
}

/**
 * Applies a live `printobjectsupdated` event to the cached object list. Skips are monotonic within a
 * job, so a late event never un-skips an object the dialog already knows was skipped.
 */
export function mergePrintObjectsUpdate(
  previous: PrintJobObjectListDto | undefined,
  event: PrintObjectsUpdatedEvent,
): PrintObjectsMergeResult {
  if (!previous || previous.printerId !== event.printerId) {
    return { next: previous, needsRefetch: !!previous };
  }

  if (!samePrintRun(previous, event)) {
    return { next: previous, needsRefetch: true };
  }

  const known = new Set(previous.objects.map(object => object.name));
  const excluded = new Set(event.excludedObjects);
  const needsRefetch = (!!event.currentObject && !known.has(event.currentObject))
    || event.excludedObjects.some(name => !known.has(name));

  let changed = false;
  const objects = previous.objects.map(object => {
    const isExcluded = object.isExcluded || excluded.has(object.name);
    const isCurrent = object.name === event.currentObject && !isExcluded;
    if (isCurrent === object.isCurrent && isExcluded === object.isExcluded) {
      return object;
    }

    changed = true;
    return { ...object, isCurrent, isExcluded };
  });

  return { next: changed ? { ...previous, objects } : previous, needsRefetch };
}

/**
 * Keeps the cached print-object list in step with the printer while `enabled`: merges live
 * `printobjectsupdated` events and refetches after the hub reconnects. Returns whether the live
 * feed is connected, so the dialog can say when "Printing now" may be out of date.
 */
export function useLivePrintJobObjects(printerId: string, enabled: boolean): boolean {
  const queryClient = useQueryClient();
  const [live, setLive] = useState(false);

  useEffect(() => {
    if (!enabled) {
      return undefined;
    }

    const key = queryKeys.printJobObjects(printerId);
    const cache = queryClient.getQueryCache();
    const filter = { queryKey: key, exact: true };
    let connected = printerSignalRService.isConnected;
    let joined = false;
    let generation = 0;
    // Events go to the printer's group. The service keeps desired groups across reconnects; like the
    // runtime-factors hook this never unsubscribes, because the dashboard may share the subscription.
    function subscribe(resync: boolean) {
      const attempt = ++generation;
      joined = false;
      setLive(false);
      if (!connected) return;
      void printerSignalRService.subscribeToPrinter(printerId).then(() => {
        if (generation !== attempt) return;
        joined = true;
        if (!resync) {
          setLive(true);
          return;
        }
        // Invalidation reuses an in-flight first read. It may predate the join, so replace it.
        if (queryClient.isFetching(filter) && !queryClient.getQueryData(key)) {
          void queryClient.resetQueries(filter);
        } else {
          void queryClient.invalidateQueries(filter);
        }
      }).catch(error => {
        if (generation === attempt) console.warn('Could not synchronize live print objects', error);
      });
    }

    let pending: PrintObjectsUpdatedEvent | undefined;
    function applyUpdate(event: PrintObjectsUpdatedEvent) {
      const previous = queryClient.getQueryData<PrintJobObjectListDto>(key);
      if (!previous) return;
      if (!samePrintRun(previous, event)) {
        pending = undefined;
        void queryClient.resetQueries(filter);
        return;
      }
      // A manual cache write also clears React Query's error and enables confirmation.
      if (queryClient.getQueryState(key)?.status === 'error') return;
      const { next, needsRefetch } = mergePrintObjectsUpdate(previous, event);
      if (next !== previous) queryClient.setQueryData(key, next);
      if (needsRefetch) void queryClient.invalidateQueries(filter);
    }

    function clearDeniedData() {
      const query = cache.find(filter);
      if (query?.state.data && lostPrintObjectAccess(query.state.error)) {
        // Preserve the failed request and Retry control, but discard the revoked snapshot.
        query.setState({ data: undefined, dataUpdatedAt: 0 });
      }
    }
    clearDeniedData();
    const unsubscribeCache = cache.subscribe(change => {
      if (change.type !== 'updated' || change.query.queryKey[1] !== printerId || change.query !== cache.find(filter)) return;
      if (change.action.type === 'error' || change.action.type === 'fetch') {
        pending = undefined;
        if (change.action.type === 'error') clearDeniedData();
      } else if (change.action.type === 'success' && !change.action.manual) {
        // Only an HTTP success after this join (including a later Retry) restores Live.
        const event = pending;
        pending = undefined;
        if (event) applyUpdate(event);
        if (joined && !queryClient.isFetching(filter)) setLive(true);
      }
    });
    const unsubscribeUpdates = printerSignalRService.onPrintObjectsUpdated(event => {
      if (event.printerId !== printerId) return;
      if (queryClient.isFetching(filter)) pending = event;
      applyUpdate(event);
    });
    subscribe(false);
    const unsubscribeConnection = printerSignalRService.onConnectionStateChange(next => {
      if (connected === next) return;
      connected = next;
      pending = undefined;
      subscribe(true);
    });

    return () => {
      generation++;
      unsubscribeCache();
      unsubscribeUpdates();
      unsubscribeConnection();
    };
  }, [enabled, printerId, queryClient]);

  return enabled && live;
}
