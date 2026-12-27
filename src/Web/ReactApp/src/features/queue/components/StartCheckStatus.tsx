import { useCallback, useEffect, useLayoutEffect, useRef } from 'react';
import { Button } from '@/common/components/ui';
import { START_CHECK_FOCUS_ATTR, focusLost } from '@/features/queue/hooks/useActionFocus';
import { startPrinterName } from '@/services/api/manualStart';

export interface StartCheckState {
  failed: boolean;
  onCheck: () => void;
  pendingText?: string;
  poll?: boolean;
  /** Read-only until the operator regains permission; its explanation is never truncated. */
  held?: boolean;
}



export interface ConfirmStartedControl {
  /** The server offers the confirmation for this claim. */
  offered: boolean;
  pending: boolean;
  /** Replaces the warning after a refused or failed confirmation. */
  failureText?: string;
  onConfirm: () => void;
  onCheckAgain: () => void;
}


export function StartCheckStatus({
  printerName, failed, onCheck, compact, pendingText, poll, held, onResolve,
  checkingText, failedText, checkLabel, centered, autoFocus, stacked, confirmStarted,
}: StartCheckState & {
  printerName: string;
  compact?: boolean;
  onResolve?: () => void;
  /** Offered beside Resolve when the printer is printing this claim's file. */
  confirmStarted?: ConfirmStartedControl;
  checkingText?: string;
  failedText?: string;
  checkLabel?: string;
  centered?: boolean;
  /** Puts the action on its own row, centered under the message. */
  stacked?: boolean;
  /** Takes focus on mount when the control that started the check was disabled or removed. */
  autoFocus?: boolean;
}) {
  const name = startPrinterName(printerName);
  const region = useRef<HTMLDivElement>(null);
  const actionable = failed || !!onResolve;
  // Set as the action leaves the page, while it can still hold focus.
  const actionHadFocus = useRef(false);
  const action = useCallback((node: HTMLButtonElement | null) => {
    if (!node) return;
    return () => { if (document.activeElement === node) actionHadFocus.current = true; };
  }, []);
  useEffect(() => {
    if (!poll) return;
    const timer = setTimeout(onCheck, 3000);
    return () => clearTimeout(timer);
  }, [poll, onCheck]);
  useLayoutEffect(() => {
    if (actionable && document.activeElement === region.current) {
      region.current?.querySelector('button')?.focus();
    }
  }, [actionable]);
  // The region holds focus only while a disabled action waits for its request.
  const parked = useRef(false);
  useLayoutEffect(() => {
    const node = region.current;
    const active = document.activeElement;
    if (parked.current) {
      const next = active === node ? node?.querySelector<HTMLElement>('button:not(:disabled)') : undefined;
      if (active !== node || next) parked.current = false;
      next?.focus({ preventScroll: true });
    }
    if (node && active instanceof HTMLElement && active !== node && node.contains(active) && active.matches(':disabled')) {
      node.focus({ preventScroll: true });
      parked.current = true;
    }
    // An action withdrawn while focused, by a revoke or a newer check, leaves focus here as clicking it does.
    if (!actionHadFocus.current) return;
    actionHadFocus.current = false;
    if (!focusLost()) return;
    const next = node?.querySelector<HTMLElement>('button:not(:disabled)');
    if (next) next.focus({ preventScroll: true });
    else node?.focus({ preventScroll: true });
  });
  useLayoutEffect(() => {
    const node = region.current;
    if (autoFocus && focusLost()) node?.focus({ preventScroll: true });
    return () => {
      if (!node?.contains(document.activeElement)) return;
      const scope = node.parentElement?.closest<HTMLElement>(`[${START_CHECK_FOCUS_ATTR}]`);
      // After the commit, unless something else already took focus.
      queueMicrotask(() => {
        if (scope?.isConnected && focusLost()) scope.focus({ preventScroll: true });
      });
    };
  }, [autoFocus]);

  const confirm = onResolve ? confirmStarted : undefined;
  const text = confirm?.failureText ? confirm.failureText
    : confirm?.offered ? `${name} is printing this file.`
    : onResolve ? `PrintFarmer can't confirm whether ${name} started this print.`
    : failed ? failedText ?? `Can’t confirm ${name}.` : pendingText ?? checkingText ?? `Checking ${name}…`;
  const layout = stacked ? 'flex flex-col gap-2 text-sm' : `flex items-center ${compact ? 'min-w-0 gap-1 text-xs' : 'flex-wrap gap-2 text-sm'} ${
    centered ? 'justify-center text-center' : ''}`;
  // Compact rows truncate, except an explanation the operator can't act on: it wraps instead of needing hover.
  const label = <span className={compact && !held ? 'truncate' : '[overflow-wrap:anywhere]'} title={text}>{text}</span>;

  // The focus holder never changes role; each announcement mounts as its own live region.
  return (
    <div ref={region} tabIndex={-1} className={compact ? 'min-w-0' : undefined}>
      {actionable ? (
        <div key={confirm?.failureText ? 'refused' : 'alert'} role="alert" className={`${layout} text-pf-warning-text`}>
          {label}
          {confirm?.failureText ? (
            <Button ref={action} variant="secondary" size="sm" className={`min-h-11 shrink-0${stacked ? ' self-center' : ''}`}
              onClick={event => {
                event.stopPropagation();
                confirm.onCheckAgain();
              }}
              aria-label={`Check again for ${name}`}>Check again</Button>
          ) : confirm?.offered && (
            <Button ref={action} variant="primary" size="sm" className={`min-h-11 shrink-0${stacked ? ' self-center' : ''}`}
              disabled={confirm.pending}
              onClick={event => {
                event.stopPropagation();
                confirm.onConfirm();
              }}
              aria-label={confirm.pending ? undefined : `It’s this print: confirm ${name} is printing this queued job`}>{confirm.pending ? 'Confirming…' : 'It’s this print'}</Button>
          )}
          <Button ref={action} variant="secondary" size="sm" className={`min-h-11 shrink-0${stacked ? ' self-center' : ''}`}
            disabled={confirm?.pending}
            onClick={event => {
              event.stopPropagation();
              if (onResolve) return onResolve();
              region.current?.focus({ preventScroll: true });
              onCheck();
            }}
            aria-label={onResolve ? `Resolve ${name}` : checkLabel ?? `Check again for ${name}`}>{onResolve ? 'Resolve' : 'Check again'}</Button>
        </div>
      ) : (
        <div key="status" role="status" className={`${layout} text-pf-text-secondary`}>{label}</div>
      )}
    </div>
  );
}
