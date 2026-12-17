import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/useApi';
import { useAutoDispatchReadyFlow } from '@/features/printers/hooks/useAutoDispatch';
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
    const listed = listRow();
    const detail = detailRow();
    return jobName => {
      // Both views describe one printer. A newer row in either supersedes this request's feedback.
      if (listRow() !== listed || detailRow() !== detail) return false;
      const update = (printer: Printer): Printer => printer.id === printerId
        ? { ...printer, state: 'Starting...', jobName, progress: 0 }
        : printer;
      if (listed) queryClient.setQueryData<Printer[]>(queryKeys.printers, old => old?.map(update));
      if (detail) queryClient.setQueryData<Printer>(queryKeys.printer(printerId), old => old && update(old));
      return true;
    };
  }, visible ? [visible] : [], permitted);
}
