import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/useApi';
import { useAutoDispatchReadyFlow } from '@/features/printers/hooks/useAutoDispatch';
import { printerSignalRService } from '@/services/printer-signalr';
import { getPrinterJobReadRevision, listPredatesPrinterRun } from '@/services/printerJobSnapshots';
import type { AutoDispatchStatus, Printer } from '@/types/api';

export function useBedClearReadyFlow(
  printerId: string,
  visible: AutoDispatchStatus | undefined,
  permitted: boolean,
) {
  const queryClient = useQueryClient();
  return useAutoDispatchReadyFlow(() => {
    const listRow = () => queryClient.getQueryData<Printer[]>(queryKeys.printers)?.find(p => p.id === printerId);
    const detailRow = () => queryClient.getQueryData<Printer>(queryKeys.printer(printerId));
    // Live reports reach the card before the rows refresh. Every report is new, so compare only the job it
    // shows, and whether this printer started a run since sending (even one that has already ended).
    const liveJob = () => {
      const s = printerSignalRService.getLastStatus(printerId);
      return JSON.stringify(s && [s.isOnline, s.state, s.jobName, s.fileName, s.progress, s.currentJobThumbnailUrl]);
    };
    const listed = listRow();
    const detail = detailRow();
    const live = liveJob();
    const runRevision = getPrinterJobReadRevision();
    return jobName => {
      // Both views describe one printer. A newer row in either, or a newer live job report, supersedes this feedback.
      if (listRow() !== listed || detailRow() !== detail || liveJob() !== live ||
          listPredatesPrinterRun(printerSignalRService.getLastStatus(printerId), runRevision)) return false;
      const update = (printer: Printer): Printer => printer.id === printerId
        ? { ...printer, state: 'Starting...', jobName, progress: 0 }
        : printer;
      if (listed) queryClient.setQueryData<Printer[]>(queryKeys.printers, old => old?.map(update));
      if (detail) queryClient.setQueryData<Printer>(queryKeys.printer(printerId), old => old && update(old));
      return true;
    };
  }, visible ? [visible] : [], permitted);
}
