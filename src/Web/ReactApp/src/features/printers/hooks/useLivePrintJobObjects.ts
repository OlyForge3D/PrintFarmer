import { useEffect, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/useApi';
import { printerSignalRService, type PrintObjectsUpdatedEvent } from '@/services/printer-signalr';
import type { PrintJobObjectListDto } from '@/types/api';

export interface PrintObjectsMergeResult {
  /** Cache value after the update, or the previous value when nothing changed. */
  next: PrintJobObjectListDto | undefined;
  /** The event names a different job or objects the cache does not know: refetch the list. */
  needsRefetch: boolean;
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

  if (event.jobName && previous.jobName && event.jobName !== previous.jobName) {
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
    function subscribe() {
      const attempt = ++generation;
      setLive(false);
      if (!connected) return;
      void printerSignalRService.subscribeToPrinter(printerId).then(() => {
        if (generation === attempt) setLive(true);
      }, error => {
        if (generation === attempt) console.warn('Could not subscribe to live print objects', error);
      });
    }
    subscribe();
    const unsubscribeUpdates = printerSignalRService.onPrintObjectsUpdated(event => {
      if (event.printerId !== printerId) {
        return;
      }

      const previous = queryClient.getQueryData<PrintJobObjectListDto>(key);
      const { next, needsRefetch } = mergePrintObjectsUpdate(previous, event);
      if (next && next !== previous) {
        queryClient.setQueryData(key, next);
      }

      if (needsRefetch) {
        void queryClient.invalidateQueries({ queryKey: key });
      }
    });
    const unsubscribeConnection = printerSignalRService.onConnectionStateChange(next => {
      if (connected === next) return;
      connected = next;
      subscribe();
      if (connected) {
        // Events missed while disconnected are not replayed; resync from the printer.
        void queryClient.invalidateQueries({ queryKey: key });
      }

    });

    return () => {
      generation++;
      unsubscribeUpdates();
      unsubscribeConnection();
    };
  }, [enabled, printerId, queryClient]);

  return enabled && live;
}
