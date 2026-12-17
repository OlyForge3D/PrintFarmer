import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/useApi';
import { requiresBedClearConfirmation } from '@/common/utils/printerStateDisplay';
import { useAutoDispatchReadyFlow } from '@/features/printers/hooks/useAutoDispatch';
import { printerSignalRService } from '@/services/printer-signalr';
import type { AutoDispatchStatus, Printer } from '@/types/api';

export function useBedClearReadyFlow(
  printerId: string,
  visible: AutoDispatchStatus | undefined,
  permitted: boolean,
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
  }, visible ? [visible] : [], permitted, row =>
    requiresBedClearConfirmation(row, printerSignalRService.getLastStatus(printerId)?.state));
}
