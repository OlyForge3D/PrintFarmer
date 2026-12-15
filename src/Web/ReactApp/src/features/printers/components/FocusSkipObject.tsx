import { useId, useRef, useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { Modal } from '@/common/components/modals/Modal';
import { Button, Select } from '@/common/components/ui';
import { queryKeys, usePrintJobObjects } from '@/common/hooks/useApi';
import { mutationErrorMessage } from '@/common/utils/mutationError';
import { apiClient } from '@/services/api';
import type { Printer, PrintJobObjectListDto } from '@/types/api';

/** Mounted for the current printer/job only; losing eligibility discards any unconfirmed choice. */
export function FocusSkipObject({ printer, blockedReason }: { printer: Printer; blockedReason?: string }) {
  const reasonId = useId();
  const selectId = useId();
  const [open, setOpen] = useState(false);
  const [name, setName] = useState('');
  const lock = useRef(false);
  const client = useQueryClient();
  const list = usePrintJobObjects(printer.id, {
    enabled: !blockedReason,
    staleTime: 0,
    refetchOnMount: 'always',
  });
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

  // Never carry consent past a withdrawn capability, object or job identity.
  if (open && (blockedReason || !sameJob || (name && !choices.some(obj => obj.name === name)))) {
    setOpen(false);
    setName('');
  }
  const canConfirm = open && !reason && !mutation.isPending && choices.some(obj => obj.name === name);
  function confirm() {
    if (!canConfirm || lock.current) return;
    lock.current = true;
    setOpen(false);
    setName('');
    mutation.mutate(name);
  }

  return (
    <div>
      <Button type="button" variant="secondary" className="min-h-11 w-full justify-start"
        aria-haspopup="dialog" disabled={!!reason || mutation.isPending} explainedDisabled
        aria-describedby={reason ? reasonId : undefined} onClick={() => { setName(''); setOpen(true); }}>
        Skip object…
      </Button>
      {reason && <p id={reasonId} className="mt-1 text-xs text-pf-text-secondary">{reason}</p>}
      {list.isError && !blockedReason && (
        <Button type="button" size="sm" variant="link" onClick={() => void list.refetch()}>Retry loading objects</Button>
      )}
      <Modal isOpen={open} onClose={() => setOpen(false)} title="Skip print object?" size="sm" footer={(
        <div className="flex flex-wrap justify-end gap-2">
          <Button type="button" variant="secondary" className="min-h-11" onClick={() => setOpen(false)}>Keep printing</Button>
          <Button type="button" variant="danger" className="min-h-11" disabled={!canConfirm} onClick={confirm}>Skip object</Button>
        </div>
      )}>
        <label htmlFor={selectId} className="mb-2 block text-sm">Object to skip on {printer.name}</label>
        <Select id={selectId} value={name} onChange={event => setName(event.target.value)}>
          <option value="" disabled>Choose an object</option>
          {choices.map(obj => <option key={obj.name} value={obj.name}>{obj.name}{obj.isCurrent ? ' (printing)' : ''}</option>)}
        </Select>
        <p className="mt-3 break-words text-sm text-pf-text-secondary">
          {name ? `Skip "${name}" in ${data?.jobName}? ` : ''}The remaining objects will keep printing. This cannot be undone.
        </p>
      </Modal>
    </div>
  );
}
