import { useEffect, useLayoutEffect, useRef } from 'react';
import { CheckCircle } from 'lucide-react';
import { Button } from '@/common/components/ui';
import { ConfirmationModal } from '@/common/components/modals/ConfirmationModal';
import type { MarkBedClearControl } from '@/features/printers/hooks/useMarkBedClearControl';
import { StartCheckStatus } from '@/features/queue/components/StartCheckStatus';

const CONFIRMED_TITLE =
  'Bed confirmed clear. A new print, going offline, or a state change will require confirming again.';

function focusLost() {
  const active = document.activeElement;
  return !active || active === document.body || active.matches(':disabled');
}

export function MarkBedClearButton({ control }: { control: MarkBedClearControl }) {
  const {
    printerName, isEligible, isConfirmed, check, isPending, isConfirmOpen, setIsConfirmOpen, setFocusHolder, confirm,
  } = control;
  if (!isEligible) {
    return null;
  }

  const label = isConfirmed ? 'Bed marked clear' : 'Mark bed clear';

  return (
    <>
      {/* Persists across the check so focus has somewhere to return when it ends. */}
      <span ref={setFocusHolder} role="group" aria-label={`Bed clear for ${printerName}`} tabIndex={-1} className="inline-flex min-w-0">
        <Button
          type="button"
          variant="ghost"
          size="sm"
          onClick={() => setIsConfirmOpen(true)}
          disabled={isConfirmed || isPending || !!check}
          className={`h-11 w-11 p-0 ${
            isConfirmed
              ? 'text-pf-success-text'
              : 'text-pf-text-secondary enabled:hover:text-pf-text-primary'
          }`}
          aria-label={isConfirmed ? `Bed marked clear for ${printerName}` : `Mark bed clear for ${printerName}`}
          title={isConfirmed ? CONFIRMED_TITLE : label}
          iconCenter={<CheckCircle className="h-4 w-4" aria-hidden="true" />}
        />
      </span>
      <ConfirmationModal
        isOpen={isConfirmOpen}
        title="Mark bed clear?"
        message={`Confirm that the build plate on ${printerName} is empty and ready for the next print. Eligible queued jobs may start immediately after you confirm.`}
        confirmButtonText="Mark bed clear"
        cancelButtonText="Cancel"
        isConfirming={isPending}
        onConfirm={confirm}
        onCancel={() => setIsConfirmOpen(false)}
      />
    </>
  );
}

/** Reports an unconfirmed mark in the card's banner area until a read settles it. */
export function MarkBedClearCheckBanner({ control }: { control: MarkBedClearControl }) {
  const { check, isConfirmOpen } = control;
  if (!check) return null;
  return <CheckBanner control={control} check={check} isConfirmOpen={isConfirmOpen} />;
}

function CheckBanner({ control, check, isConfirmOpen }: {
  control: MarkBedClearControl;
  check: NonNullable<MarkBedClearControl['check']>;
  isConfirmOpen: boolean;
}) {
  const banner = useRef<HTMLDivElement>(null);
  const holder = control.focusHolder;
  // The confirmation dialog closes after the check starts and its trigger is disabled,
  // so move focus here rather than leaving it on the page body. The same applies when the
  // banner returns after the card's controls dropped out (e.g. the printer briefly went
  // offline); it never takes focus from a live control.
  useEffect(() => {
    if (!isConfirmOpen && focusLost()) {
      banner.current?.querySelector<HTMLElement>('[tabindex="-1"]')?.focus({ preventScroll: true });
    }
  }, [isConfirmOpen]);
  useLayoutEffect(() => {
    const node = banner.current;
    return () => {
      if (!node?.contains(document.activeElement)) return;
      queueMicrotask(() => {
        if (holder?.isConnected && focusLost()) holder.focus({ preventScroll: true });
      });
    };
  }, [holder]);
  return (
    <div ref={banner} className="rounded-lg border border-pf-warning/30 bg-pf-warning/10 p-2.5">
      <StartCheckStatus printerName={control.printerName} stacked {...check} />
    </div>
  );
}
