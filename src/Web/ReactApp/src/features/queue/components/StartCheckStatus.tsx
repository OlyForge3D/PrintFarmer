import { useEffect, useLayoutEffect, useRef } from 'react';
import { Button } from '@/common/components/ui';
import { startPrinterName } from '@/services/api/manualStart';

export interface StartCheckState {
  failed: boolean;
  onCheck: () => void;
  pendingText?: string;
  poll?: boolean;
}

export function StartCheckStatus({ printerName, failed, onCheck, compact, pendingText, poll, onResolve }: StartCheckState & {
  printerName: string;
  compact?: boolean;
  onResolve?: () => void;
}) {
  const name = startPrinterName(printerName);
  const region = useRef<HTMLDivElement>(null);
  const actionable = failed || !!onResolve;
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

  return (
    <div ref={region} tabIndex={-1} role={actionable ? 'alert' : 'status'}
      className={`flex items-center ${compact ? 'min-w-0 gap-1 text-xs' : 'flex-wrap gap-2 text-sm'} ${actionable ? 'text-pf-warning-text' : 'text-pf-text-secondary'}`}>
      <span className={compact ? 'truncate' : '[overflow-wrap:anywhere]'} title={name}>
        {onResolve ? `PrintFarmer can't confirm whether ${name} started this print.`
          : failed ? `Can’t confirm ${name}.` : pendingText ?? `Checking ${name}…`}
      </span>
      {actionable && <Button variant="secondary" size="sm" className="min-h-11 shrink-0"
        onClick={event => {
          event.stopPropagation();
          if (onResolve) return onResolve();
          region.current?.focus({ preventScroll: true });
          onCheck();
        }}
        aria-label={onResolve ? `Resolve ${name}` : `Check again for ${name}`}>{onResolve ? 'Resolve' : 'Check again'}</Button>}
    </div>
  );
}
