import { useEffect, useId, useRef, useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { Button } from '@/common/components/ui';
import { queryKeys, usePrintJobObjects } from '@/common/hooks/useApi';
import { mutationErrorMessage } from '@/common/utils/mutationError';
import { apiClient } from '@/services/api';
import type { Printer, PrintJobObjectListDto } from '@/types/api';
import { useLivePrintJobObjects } from '../../hooks/useLivePrintJobObjects';
import { SkipObjectDialog } from './SkipObjectDialog';

export interface SkipObjectEntryProps {
  printer: Printer;
  /** Why skipping is unavailable (permission, support, eligibility). The dialog never opens then. */
  blockedReason?: string;
  /** Show "8 objects · 1 skipped" above the button (details sidebar and detailed card). */
  showCounts?: boolean;
}

const PRINT_CHANGED = 'The print changed. Nothing was skipped.';

/**
 * The one "Skip object…" entry point (Focus, details sidebar, detailed card): button, reason when it
 * is unavailable, and the plate-map dialog. Nothing is sent until the dialog's confirmation, and an
 * open dialog closes without sending if the job or the printer's eligibility changes.
 */
export function SkipObjectEntry({ printer, blockedReason, showCounts = false }: SkipObjectEntryProps) {
  const reasonId = useId();
  const [open, setOpen] = useState(false);
  const dismissed = useRef(false);
  const lock = useRef(false);
  const client = useQueryClient();
  const enabled = !blockedReason;
  const list = usePrintJobObjects(printer.id, {
    enabled,
    staleTime: 0,
    refetchOnMount: 'always',
  });
  const live = useLivePrintJobObjects(printer.id, enabled);
  const data = list.data;
  const sameJob = data?.printerId === printer.id && !!data.jobName &&
    (data.jobName === printer.jobName || data.jobName === printer.fileName);
  const choices = sameJob ? data.objects.filter(object => !object.isExcluded) : [];
  const reason = blockedReason || (list.isError ? 'Could not load the current print objects.'
    : list.isFetching ? 'Checking the current print objects…'
    : data?.objects.length && !sameJob ? 'Object metadata does not match the current job.'
    : !choices.length ? data?.objects.length ? 'All reported objects have been skipped.' : 'This file has no labelled objects.'
    : undefined);

  const mutation = useMutation({
    mutationFn: (selected: string) => apiClient.excludePrintJobObject(printer.id, selected),
    retry: false,
    networkMode: 'always',
    onSuccess: async (result, selected) => {
      if (result.success) {
        client.setQueryData<PrintJobObjectListDto>(queryKeys.printJobObjects(printer.id), old =>
          old && old.jobName === data?.jobName ? {
            ...old,
            objects: old.objects.map(obj => obj.name === selected ? { ...obj, isExcluded: true, isCurrent: false } : obj),
          } : old);
        toast.success(`Skipped object "${selected}"`);
      } else {
        toast.error(result.error || result.message || 'The printer did not confirm the skip.');
      }
      await client.invalidateQueries({ queryKey: queryKeys.printJobObjects(printer.id) });
    },
    onError: error => toast.error(mutationErrorMessage(error, 'Failed to skip object')),
    onSettled: () => { lock.current = false; },
  });

  if (open && (blockedReason || !sameJob)) setOpen(false);

  // A parent can remove the entire entry when the active print or capability changes.
  useEffect(() => {
    if (!open) return;
    dismissed.current = false;
    return () => {
      if (!dismissed.current) toast.warning(PRINT_CHANGED, { id: `skip-object-changed-${printer.id}` });
    };
  }, [open, printer.id]);

  function close() {
    dismissed.current = true;
    setOpen(false);
  }

  function confirm(name: string) {
    if (!open || lock.current || mutation.isPending || reason || !choices.some(obj => obj.name === name)) return;
    lock.current = true;
    close();
    mutation.mutate(name);
  }

  const skippedCount = sameJob ? data.objects.length - choices.length : 0;
  const counts = sameJob && data.objects.length > 0
    ? `${data.objects.length} ${data.objects.length === 1 ? 'object' : 'objects'}${skippedCount ? ` · ${skippedCount} skipped` : ''}`
    : null;

  return (
    <div>
      {showCounts && counts && <p className="mb-2 text-sm text-pf-text-secondary" data-testid="skip-object-counts">{counts}</p>}
      <Button type="button" variant="secondary" className="min-h-11 w-full justify-start"
        aria-haspopup="dialog" disabled={!!reason || mutation.isPending} explainedDisabled
        aria-describedby={reason ? reasonId : undefined} onClick={() => setOpen(true)}>
        Skip object…
      </Button>
      {reason && <p id={reasonId} className="mt-1 text-xs text-pf-text-secondary">{reason}</p>}
      {list.isError && !blockedReason && (
        <Button type="button" size="sm" variant="link" onClick={() => void list.refetch()}>Retry loading objects</Button>
      )}
      {open && data && (
        <SkipObjectDialog
          printerId={printer.id}
          printerName={printer.name}
          fileName={data.jobName ?? printer.fileName}
          objects={data.objects}
          printableArea={data.printableArea?.polygon}
          live={live}
          paused={(printer.state ?? '').toLowerCase() === 'paused'}
          confirmationBlocked={list.isError || list.isFetching ? reason : undefined}
          onClose={close}
          onConfirm={confirm}
        />
      )}
    </div>
  );
}
