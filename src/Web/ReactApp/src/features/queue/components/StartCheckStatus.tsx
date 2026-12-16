import { Button } from '@/common/components/ui';
import { startPrinterName } from '@/services/api/manualStart';

export interface StartCheckState {
  failed: boolean;
  onCheck: () => void;
}

export function StartCheckStatus({ printerName, failed, onCheck, compact }: StartCheckState & {
  printerName: string;
  compact?: boolean;
}) {
  const name = startPrinterName(printerName);
  if (!failed) {
    return <span role="status" className={`block text-sm text-pf-text-secondary ${compact ? 'truncate' : '[overflow-wrap:anywhere]'}`} title={name}>Checking {name}…</span>;
  }
  return (
    <div role="alert" className={compact
      ? 'flex min-w-0 items-center gap-1 text-xs text-pf-warning-text'
      : 'flex flex-wrap items-center gap-2 text-sm text-pf-warning-text'}>
      <span className={compact ? 'truncate' : 'break-words'} title={name}>Can’t confirm {name}.</span>
      <Button variant="secondary" size="sm" className="min-h-11 shrink-0"
        onClick={event => { event.stopPropagation(); onCheck(); }}
        aria-label={`Check again for ${name}`}>Check again</Button>
    </div>
  );
}
