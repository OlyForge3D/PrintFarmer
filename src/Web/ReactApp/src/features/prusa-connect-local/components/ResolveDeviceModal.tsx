import { useEffect, useId, useRef, useState } from 'react';
import { toast } from 'sonner';
import { Alert, Button, RadioGroup, Spinner } from '@/common/components/ui';
import type { RadioOption } from '@/common/components/ui';
import { Modal } from '@/common/components/modals/Modal';
import { getErrorMessage, isApiError } from '@/common/utils/apiErrors';
import {
  usePrusaConnectLocalResolutionCandidates,
  useResolvePrusaConnectLocalDevice,
  useUndoPrusaConnectLocalResolution,
} from '@/features/prusa-connect-local/hooks/usePrusaConnectLocalServers';
import type { PrusaConnectLocalDevice, PrusaConnectLocalResolutionCandidate, PrusaConnectLocalServer } from '@/types/api';

const ADD_AS_NEW = 'new';
/** Server refusal code: a printer was created but not linked, so adding again would duplicate it. */
const ADDED_BUT_UNLINKED = 'addedButUnlinked';
const BACKEND_LABELS: Record<PrusaConnectLocalResolutionCandidate['backend'], string> = {
  PrusaLink: 'PrusaLink',
  PrusaConnectLocal: 'Prusa Connect Local',
};

function deviceLabel(device: PrusaConnectLocalDevice): string {
  return device.name ?? 'this device';
}

function candidateOption(candidate: PrusaConnectLocalResolutionCandidate): RadioOption {
  const details = [
    BACKEND_LABELS[candidate.backend],
    candidate.modelKnown ? candidate.modelName : 'model unknown',
    candidate.host,
  ].filter(Boolean).join(' · ');
  return {
    value: candidate.printerId,
    label: `${candidate.name} — ${details}${candidate.unavailableReason ? ' (unavailable)' : ''}`,
    disabled: !!candidate.unavailableReason,
  };
}

interface ResolveDeviceModalProps {
  server: PrusaConnectLocalServer;
  device: PrusaConnectLocalDevice;
  onClose: () => void;
}

/** Asks which PrintFarmer printer a device is, then confirms switching it in place or adding a new printer. */
export function ResolveDeviceModal({ server, device, onClose }: ResolveDeviceModalProps) {
  const questionId = useId();
  const { data: candidates = [], isLoading, error } = usePrusaConnectLocalResolutionCandidates(server.id, device.id);
  const resolveMutation = useResolvePrusaConnectLocalDevice();
  const [selected, setSelected] = useState<string | null>(null);
  const [confirming, setConfirming] = useState(false);
  const [submitError, setSubmitError] = useState<string | null>(null);
  const [unlinkedError, setUnlinkedError] = useState<string | null>(null);
  const name = deviceLabel(device);
  const chosen = candidates.find((c) => c.printerId === selected) ?? null;
  const unavailable = candidates.filter((c) => c.unavailableReason);
  const unavailableId = useId();
  const confirmTextId = useId();
  const confirmBodyRef = useRef<HTMLDivElement>(null);
  const optionsRef = useRef<HTMLDivElement>(null);
  const unlinkedRef = useRef<HTMLDivElement>(null);
  const stepChanged = useRef(false);

  // Both steps share one Modal, so its open-time focus does not run again. Move focus explicitly so a
  // second Enter on the reused footer button cannot commit before the confirmation is read.
  useEffect(() => {
    if (!stepChanged.current) return;
    if (confirming) {
      confirmBodyRef.current?.focus();
    } else if (selected) {
      optionsRef.current?.querySelector<HTMLInputElement>(`input[value="${CSS.escape(selected)}"]`)?.focus();
    } else if (unlinkedError) {
      // The focused footer button becomes a disabled Continue, which would drop focus out of the dialog.
      unlinkedRef.current?.focus();
    }
  }, [confirming, selected, unlinkedError]);

  const goToStep = (next: boolean) => {
    stepChanged.current = true;
    setConfirming(next);
  };

  const identity = [device.model, device.serial ? `serial ${device.serial}` : null].filter(Boolean).join(', ');
  const options: RadioOption[] = [
    ...candidates.map(candidateOption),
    // Other states are an exact serial or device match, so the server refuses adding them again.
    ...(device.state === 'IdentityUnverified' && !unlinkedError
      ? [{ value: ADD_AS_NEW, label: 'Not in PrintFarmer — add as a new printer' }]
      : []),
  ];

  const handleConfirm = async () => {
    setSubmitError(null);
    try {
      await resolveMutation.mutateAsync({
        serverId: server.id,
        deviceRowId: device.id,
        request: chosen ? { printerId: chosen.printerId } : { addAsNew: true },
      });
      toast.success(chosen ? `${chosen.name} now connects through ${server.name}.` : `Added ${name} as a new printer.`);
      onClose();
    } catch (err) {
      const message = getErrorMessage(err, 'The device could not be resolved.');
      if (isApiError(err) && (err.data as { code?: unknown } | undefined)?.code === ADDED_BUT_UNLINKED) {
        // The printer now exists; send the admin back to pick it rather than offering to add it again.
        setUnlinkedError(message);
        setSelected(null);
        goToStep(false);
        return;
      }
      setSubmitError(message);
    }
  };

  if (confirming) {
    const title = !chosen
      ? `Add ${name} as a new printer?`
      : chosen.backend === 'PrusaConnectLocal'
        ? `Move ${chosen.name} to ${server.name}?`
        : `Switch ${chosen.name} to Prusa Connect Local?`;
    return (
      <Modal
        isOpen
        onClose={onClose}
        title={title}
        size="md"
        isDisabled={resolveMutation.isPending}
        footer={(
          <div className="flex justify-end gap-2">
            <Button variant="secondary" onClick={() => goToStep(false)} disabled={resolveMutation.isPending}>Back</Button>
            <Button variant="primary" onClick={handleConfirm} loading={resolveMutation.isPending}>
              {!chosen ? 'Add printer' : chosen.backend === 'PrusaConnectLocal' ? 'Move printer' : 'Switch printer'}
            </Button>
          </div>
        )}
      >
        {/* A labelled group with a description is announced when it receives focus. */}
        <div
          ref={confirmBodyRef}
          tabIndex={-1}
          role="group"
          aria-label={title}
          aria-describedby={confirmTextId}
          className="space-y-3 text-sm text-pf-text-primary focus:outline-hidden"
        >
          {chosen ? (
            <p id={confirmTextId}>
              {chosen.name} keeps its history, stats and settings. It will connect through {server.name}
              {chosen.host ? ` instead of ${chosen.host}` : ''}. Its {BACKEND_LABELS[chosen.backend]} address and
              credentials are kept encrypted so you can switch back.
            </p>
          ) : (
            <p id={confirmTextId}>Only do this if {name} is not already in PrintFarmer. Otherwise one printer will appear twice.</p>
          )}
          {submitError && <Alert variant="error">{submitError}</Alert>}
        </div>
      </Modal>
    );
  }

  return (
    <Modal
      isOpen
      onClose={onClose}
      title={`Resolve ${name}`}
      size="md"
      footer={(
        <div className="flex justify-end gap-2">
          <Button variant="secondary" onClick={onClose}>Cancel</Button>
          <Button variant="primary" onClick={() => goToStep(true)} disabled={!selected}>Continue</Button>
        </div>
      )}
    >
      <div className="space-y-3">
        <p id={questionId} className="text-sm text-pf-text-primary">
          Which PrintFarmer printer is &ldquo;{name}&rdquo;{identity ? ` (${identity})` : ''}?
        </p>
        {unlinkedError && (
          <div ref={unlinkedRef} tabIndex={-1} className="focus:outline-hidden">
            <Alert variant="error">{unlinkedError}</Alert>
          </div>
        )}
        {isLoading ? (
          <div className="flex justify-center py-4" role="status" aria-label="Loading printers">
            <Spinner />
          </div>
        ) : error ? (
          <Alert variant="error">{getErrorMessage(error, 'Failed to load printers.')}</Alert>
        ) : (
          <>
            <div ref={optionsRef}>
              <RadioGroup
                name={`resolve-${device.id}`}
                options={options}
                value={selected ?? undefined}
                onChange={setSelected}
                aria-labelledby={questionId}
                aria-describedby={unavailable.length > 0 ? unavailableId : undefined}
              />
            </div>
            {unavailable.length > 0 && (
              <div id={unavailableId} className="text-sm text-pf-text-secondary">
                <p>{unavailable.length === 1 ? '1 printer can’t be chosen right now:' : `${unavailable.length} printers can’t be chosen right now:`}</p>
                <ul className="mt-1 list-disc space-y-1 pl-5">
                  {unavailable.map((c) => (
                    <li key={c.printerId}>{c.name}: {c.unavailableReason}</li>
                  ))}
                </ul>
              </div>
            )}
          </>
        )}
      </div>
    </Modal>
  );
}

interface UndoResolutionModalProps {
  server: PrusaConnectLocalServer;
  device: PrusaConnectLocalDevice;
  onClose: () => void;
}

/** Confirms switching a manually linked printer back to its earlier connection. */
export function UndoResolutionModal({ server, device, onClose }: UndoResolutionModalProps) {
  const undoMutation = useUndoPrusaConnectLocalResolution();
  const [submitError, setSubmitError] = useState<string | null>(null);
  const printer = device.printerName ?? 'the printer';

  const handleUndo = async () => {
    setSubmitError(null);
    try {
      await undoMutation.mutateAsync({ serverId: server.id, deviceRowId: device.id });
      toast.success(`Switched ${printer} back.`);
      onClose();
    } catch (err) {
      setSubmitError(getErrorMessage(err, 'The printer could not be switched back.'));
    }
  };

  return (
    <Modal
      isOpen
      onClose={onClose}
      title={`Switch ${printer} back?`}
      size="md"
      isDisabled={undoMutation.isPending}
      footer={(
        <div className="flex justify-end gap-2">
          <Button variant="secondary" onClick={onClose} disabled={undoMutation.isPending}>Cancel</Button>
          <Button variant="primary" onClick={handleUndo} loading={undoMutation.isPending}>Switch back</Button>
        </div>
      )}
    >
      <div className="space-y-3 text-sm text-pf-text-primary">
        <p>
          {printer} returns to its earlier address and credentials. {deviceLabel(device)} will need resolving again.
        </p>
        {submitError && <Alert variant="error">{submitError}</Alert>}
      </div>
    </Modal>
  );
}
