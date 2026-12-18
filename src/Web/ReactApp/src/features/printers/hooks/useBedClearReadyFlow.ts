import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/useApi';
import { requiresBedClearConfirmation } from '@/common/utils/printerStateDisplay';
import { useAutoDispatchReadyFlow } from '@/features/printers/hooks/useAutoDispatch';
import { hasActiveFailureDetectionAlert } from '@/features/printers/hooks/useFailureDetectionAlert';
import { FAILURE_DETECTION_STATUS_QUERY_KEY } from '@/features/printers/hooks/usePrinterFailureDetectionStatus';
import { getPrinterCardState } from '@/features/printers/utils/printerCardState';
import { dispatchReconciliationQueryKey } from '@/features/queue/hooks/useDispatchReconciliation';
import { printerSignalRService } from '@/services/printer-signalr';
import type { AutoDispatchStatus, DispatchReconciliationSnapshot, FailureDetectionMonitorStatusDto, Printer } from '@/types/api';

export function useBedClearReadyFlow(
  printerId: string,
  visible: AutoDispatchStatus | undefined,
  permitted: boolean,
  card?: { view: 'compact' | 'focus'; printer: Printer },
) {
  const queryClient = useQueryClient();
  // The ready flow applies this only to an answer whose printer list row, detail record and live job are
  // unchanged since sending, so the views showing this printer still hold the rows it was sent against.
  return useAutoDispatchReadyFlow(jobName => {
    const update = (printer: Printer): Printer => printer.id === printerId
      ? { ...printer, state: 'Starting...', jobName, progress: 0 }
      : printer;
    if (queryClient.getQueryData<Printer[]>(queryKeys.printers)?.some(p => p.id === printerId)) {
      queryClient.setQueryData<Printer[]>(queryKeys.printers, old => old?.map(update));
    }
    queryClient.setQueryData<Printer>(queryKeys.printer(printerId), old => old && update(old));
  }, visible ? [visible] : [], permitted, row => {
    const fleet = queryClient.getQueryData<Printer[]>(queryKeys.printers);
    const printer = fleet ? fleet.find(p => p.id === printerId) : card?.printer;
    if (fleet && !printer) return false;
    const live = printerSignalRService.getLastStatus(printerId);
    const state = live?.state ?? printer?.state;
    // Only Compact and Focus replace the bed action with service, troubleshooting or recovery.
    if (!card) return requiresBedClearConfirmation(row, state);
    const recovery = queryClient.getQueryData<DispatchReconciliationSnapshot>(dispatchReconciliationQueryKey(printerId));
    if (!printer || recovery?.reconciliation.hasIndeterminateClaim) return false;
    if (card.view === 'compact') {
      const monitoring = queryClient.getQueryData<FailureDetectionMonitorStatusDto>(FAILURE_DETECTION_STATUS_QUERY_KEY);
      if (hasActiveFailureDetectionAlert(printerId) ||
          monitoring?.printers.find(p => p.printerId === printerId)?.state === 'misconfigured') return false;
    }
    return getPrinterCardState({
      state, isOnline: live?.isOnline ?? printer.isOnline, isEnabled: printer.isEnabled, autoDispatchStatus: row,
    }).kind === 'pending-ready';
  });
}
