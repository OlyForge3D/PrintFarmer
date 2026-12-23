import { useEffect, useRef } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/queryKeys';
import type { Printer, PrinterBackendCapabilitiesDto } from '@/types/api';

/**
 * Re-reads backend capabilities when a printer whose control discovery was inconclusive comes back
 * online, so its fail-closed controls do not wait for the cached response to go stale.
 */
export function useRefreshUnknownCapabilitiesOnReconnect(
  printers: readonly Pick<Printer, 'id' | 'isOnline'>[],
  capabilitiesByPrinterId: Readonly<Record<string, PrinterBackendCapabilitiesDto | undefined>>,
) {
  const queryClient = useQueryClient();
  const wasOnline = useRef(new Map<string, boolean>());

  useEffect(() => {
    const previous = wasOnline.current;
    const next = new Map<string, boolean>();
    let returned = false;
    for (const printer of printers) {
      const online = printer.isOnline === true;
      if (online && previous.get(printer.id) === false &&
        capabilitiesByPrinterId[printer.id]?.movementSupportStatus === 'Unknown') {
        returned = true;
      }
      next.set(printer.id, online);
    }
    wasOnline.current = next;
    if (returned) void queryClient.invalidateQueries({ queryKey: queryKeys.printerBackendCapabilities });
  }, [printers, capabilitiesByPrinterId, queryClient]);
}
