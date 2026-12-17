import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/common/hooks/useApi';
import { useAutoDispatchReadyFlow } from '@/features/printers/hooks/useAutoDispatch';
import type { AutoDispatchStatus, Printer } from '@/types/api';

export function useBedClearReadyFlow(
  printerId: string,
  visible: AutoDispatchStatus | undefined,
  challengeAllowed: boolean,
) {
  const queryClient = useQueryClient();
  return useAutoDispatchReadyFlow(result => {
    const job = result.nextJob;
    if (!job || result.dispatchReconciliationPending) return;
    const update = (printer: Printer): Printer => printer.id === printerId
      ? { ...printer, state: 'Starting...', jobName: job.name, progress: 0 }
      : printer;
    queryClient.setQueryData<Printer[]>(queryKeys.printers, old => old?.map(update));
    queryClient.setQueryData<Printer>(queryKeys.printer(printerId), old => old && update(old));
  }, visible ? [visible] : [], challengeAllowed);
}
