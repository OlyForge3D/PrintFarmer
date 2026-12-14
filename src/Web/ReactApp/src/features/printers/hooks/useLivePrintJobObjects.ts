import { useEffect, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/useApi';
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
    let connected = printerSignalRService.isConnected;
    let generation = 0;
    // Events go to the printer's group. The service keeps desired groups across reconnects; like the
    // runtime-factors hook this never unsubscribes, because the dashboard may share the subscription.
    function subscribe(resync: boolean) {
      const attempt = ++generation;
      setLive(false);
      if (!connected) return;
      void printerSignalRService.subscribeToPrinter(printerId).then(async () => {
        if (generation !== attempt) return;
        if (resync) {
          // Only take the reconnect snapshot after joining the group: events aren't replayed.
          await queryClient.invalidateQueries({ queryKey: key, exact: true }, { throwOnError: true });
        }
        if (generation === attempt) setLive(true);
      }).catch(error => {
        if (generation === attempt) console.warn('Could not synchronize live print objects', error);
      });
    }
    const cache = queryClient.getQueryCache();
    const filter = { queryKey: key, exact: true };
    let pending: PrintObjectsUpdatedEvent | undefined;
    // An HTTP response can predate an event delivered while it was in flight. Replay the
    // latest complete live state on that response, not on our own manual cache writes.
    const unsubscribeCache = cache.subscribe(change => {
      if (!pending || change.type !== 'updated' || change.query !== cache.find(filter)) return;
      if (change.action.type === 'error' || change.action.type === 'fetch') {
        pending = undefined;
      } else if (change.action.type === 'success' && !change.action.manual) {
        const event = pending;
        pending = undefined;
        queryClient.setQueryData<PrintJobObjectListDto>(key, old => mergePrintObjectsUpdate(old, event).next);
      }
    });
    const unsubscribeUpdates = printerSignalRService.onPrintObjectsUpdated(event => {
      if (event.printerId !== printerId) {
        return;
      }

      const previous = queryClient.getQueryData<PrintJobObjectListDto>(key);
      if (previous && !samePrintRun(previous, event)) {
        pending = undefined;
        void queryClient.resetQueries(filter);
        return;
      }
      if (queryClient.isFetching(filter)) pending = event;
      const { next, needsRefetch } = mergePrintObjectsUpdate(previous, event);
      if (next && next !== previous) {
        queryClient.setQueryData(key, next);
      }

      if (needsRefetch) {
        void queryClient.invalidateQueries(filter);
      }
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
