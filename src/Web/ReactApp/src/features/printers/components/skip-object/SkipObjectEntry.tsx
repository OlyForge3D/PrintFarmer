import { useEffect, useEffectEvent, useId, useRef, useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { Button } from '@/common/components/ui';
import { queryKeys, usePrintJobObjects } from '@/common/hooks/useApi';
import { mutationErrorMessage } from '@/common/utils/mutationError';
import { apiClient } from '@/services/api';
import type { ExcludePrintJobObjectRequest, Printer, PrintJobObjectListDto, PrintObjectRun } from '@/types/api';
import { lostPrintObjectAccess, samePrintRun, useLivePrintJobObjects } from '../../hooks/useLivePrintJobObjects';
import { SkipObjectDialog } from './SkipObjectDialog';

export interface SkipObjectEntryProps {
  printer: Printer;
  /** Why skipping is unavailable (permission, support, eligibility). The dialog never opens then. */
  blockedReason?: string;
  /** Show "8 objects · 1 skipped" above the button (details sidebar and detailed card). */
  showCounts?: boolean;
}

const PRINT_CHANGED = 'The print changed. Nothing was skipped.';
const READ_FAILED = 'Could not load the current print objects.';

/**
 * The one "Skip object…" entry point (Focus, details sidebar, detailed card): button, reason when it
 * is unavailable, and the plate-map dialog. Nothing is sent until the dialog's confirmation, and an
 * open dialog closes without sending if the job or the printer's eligibility changes.
 */
export function SkipObjectEntry({ printer, blockedReason, showCounts = false }: SkipObjectEntryProps) {
  const reasonId = useId();
  const [openRun, setOpenRun] = useState<PrintObjectRun | null>(null);
  const open = openRun !== null;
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
  const lostAccess = lostPrintObjectAccess(list.error);
  const data = blockedReason || lostAccess ? undefined : list.data;
  const sameJob = data?.printerId === printer.id && !!data.jobName &&
    (data.jobName === printer.jobName || data.jobName === printer.fileName);
  const choices = sameJob ? data.objects.filter(object => !object.isExcluded) : [];
  const reason = blockedReason || (list.isError ? READ_FAILED
    : list.isFetching ? 'Checking the current print objects…'
    : data?.objects.length && !sameJob ? 'Object metadata does not match the current job.'
    : !choices.length ? data?.objects.length ? 'All reported objects have been skipped.' : 'This file has no labelled objects.'
    : undefined);

  const mutation = useMutation({
    mutationFn: (request: ExcludePrintJobObjectRequest) => apiClient.excludePrintJobObject(printer.id, request),
    retry: false,
    networkMode: 'always',
    onSuccess: (result, request) => {
      if (result.success) {
        client.setQueryData<PrintJobObjectListDto>(queryKeys.printJobObjects(printer.id), old =>
          old && samePrintRun(old, request) ? {
            ...old,
            objects: old.objects.map(obj => obj.name === request.name ? { ...obj, isExcluded: true, isCurrent: false } : obj),
          } : undefined);
        toast.success(`Skipped object "${request.name}"`);
      } else {
        toast.error(result.error || result.message || 'The printer did not confirm the skip.');
      }
    },
    onError: error => toast.error(mutationErrorMessage(error, 'Failed to skip object')),
    onSettled: () => {
      lock.current = false;
      return client.invalidateQueries({ queryKey: queryKeys.printJobObjects(printer.id) });
    },
  });

  if (open && (blockedReason || !sameJob || !samePrintRun(openRun, data))) setOpenRun(null);

  const dismissalId = `skip-object-changed-${printer.id}`;
  const notifyDismissal = useEffectEvent((id: string) => {
    if (dismissed.current) return;
    toast.warning(lostAccess ? `${READ_FAILED} Nothing was skipped.` : PRINT_CHANGED, { id });
  });

  // A parent can remove the entire entry when the active print or capability changes.
  useEffect(() => {
    if (!open) return;
    dismissed.current = false;
    return () => notifyDismissal(dismissalId);
  }, [open, dismissalId]);

  function close() {
    dismissed.current = true;
    setOpenRun(null);
  }

  function confirm(name: string) {
    if (!open || lock.current || mutation.isPending || reason || !choices.some(obj => obj.name === name)) return;
    lock.current = true;
    close();
    mutation.mutate({ name, ...openRun });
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
        aria-describedby={reason ? reasonId : undefined} onClick={() => {
          if (!sameJob || !data.jobName) return;
          toast.dismiss(dismissalId);
          setOpenRun({ jobName: data.jobName, runId: data.runId, jobStartTime: data.jobStartTime });
        }}>
        Skip object…
      </Button>
      {reason && <p id={reasonId} className="mt-1 text-xs text-pf-text-secondary">{reason}</p>}
      {list.isError && !blockedReason && (
        <Button
          type="button"
          size="sm"
          variant="link"
          className="max-sm:min-h-11 max-sm:min-w-11 any-pointer-coarse:min-h-11 any-pointer-coarse:min-w-11"
          onClick={() => void list.refetch()}
        >
          Retry loading objects
        </Button>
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
