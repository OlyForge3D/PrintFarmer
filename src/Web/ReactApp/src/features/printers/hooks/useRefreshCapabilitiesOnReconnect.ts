import { useEffect, useRef } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/queryKeys';
import type { Printer } from '@/types/api';

/** The server caches control discovery for one minute; the follow-up read lands after that window. */
export const RECONNECT_CAPABILITIES_FOLLOW_UP_MS = 65_000;

/**
 * Re-reads backend capabilities when any printer comes back online, because the device can return
 * with different verbs or permissions. A second read after the server's discovery cache expires picks
 * up results the first read could only serve from that cache.
 */
export function useRefreshCapabilitiesOnReconnect(printers: readonly Pick<Printer, 'id' | 'isOnline'>[]) {
  const queryClient = useQueryClient();
  const wasOnline = useRef(new Map<string, boolean>());
  const followUp = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);

  useEffect(() => {
    const previous = wasOnline.current;
    const next = new Map<string, boolean>();
    let returned = false;
    for (const printer of printers) {
      const online = printer.isOnline === true;
      if (online && previous.get(printer.id) === false) returned = true;
      next.set(printer.id, online);
    }
    wasOnline.current = next;
    if (!returned) return;
    const refresh = () => void queryClient.invalidateQueries({ queryKey: queryKeys.printerBackendCapabilities });
    refresh();
    clearTimeout(followUp.current);
    followUp.current = setTimeout(refresh, RECONNECT_CAPABILITIES_FOLLOW_UP_MS);
  }, [printers, queryClient]);

  useEffect(() => () => clearTimeout(followUp.current), []);
}