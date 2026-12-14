import { useQuery } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/queryKeys';
import { apiClient } from '@/services/api';

/**
 * The temperature history the printer itself keeps, fetched once when Focus opens. It is a snapshot:
 * the readings this page collects afterwards extend it, so it is never refetched while mounted and
 * not kept once Focus closes. Printers that keep none answer with an empty history.
 */
export function useStoredPrinterTemperatureHistory(printerId: string) {
  return useQuery({
    queryKey: queryKeys.printerTemperatureHistory(printerId),
    queryFn: () => apiClient.getPrinterTemperatureHistory(printerId),
    staleTime: Infinity,
    gcTime: 0,
    retry: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
}
