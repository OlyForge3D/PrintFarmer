import type { PrinterDisplay } from '@/common/hooks/usePrinterDisplay';
import type { Printer } from '@/types/api';
import { getSlotFilamentLabel, resolveMaterialLoadout } from '../utils/materialLoadout';

export function PrinterFilamentSummary({ printer }: { printer: Printer | PrinterDisplay }) {
  const mmu = 'mmuStatus' in printer ? printer.mmuStatus : undefined;
  const spool = printer.spoolInfo;
  const loadout = mmu?.gates.length ? resolveMaterialLoadout(mmu, undefined) : null;
  if (loadout) {
    const { slots } = loadout;
    const labels = slots.map(getSlotFilamentLabel);
    const description = slots.map((slot, i) => `${slot.label}: ${labels[i]}`).join(', ');
    return (
      <div className="flex min-w-0 items-center gap-2 text-xs text-pf-text-secondary" title={description}>
        <span className="flex min-w-0 items-center gap-0.5 overflow-hidden">
          {slots.map((slot, i) => (
            <svg key={slot.key} className="size-3 shrink-0" viewBox="0 0 16 16" role="img" aria-label={`${slot.label}: ${labels[i]}`}>
              <circle cx="8" cy="8" r="6.5" stroke="currentColor" strokeDasharray={slot.filamentPresence === 'available' ? undefined : '2 2'} fill={slot.filamentPresence === 'available' ? slot.color ?? '#888' : 'none'} />
            </svg>
          ))}
        </span>
        <span className="truncate">{[...new Set(labels)].join(', ')}</span>
      </div>
    );
  }
  if (!spool?.hasActiveSpool) return <span className="truncate text-xs text-pf-text-secondary">
    {spool?.hasActiveSpool === false ? 'No spool loaded' : 'No filament data reported.'}
  </span>;
  const grams = spool.remainingWeightG;
  return (
    <div className="flex min-w-0 items-center gap-2 text-xs" title={[spool.vendor, spool.filamentName].filter(Boolean).join(' · ')}>
      <svg className="size-4 shrink-0" viewBox="0 0 16 16" aria-hidden="true">
        <circle cx="8" cy="8" r="6.5" stroke="currentColor" fill={spool.colorHex ?? '#888'} />
      </svg>
      <span className="truncate font-medium">{spool.material ?? spool.filamentName ?? 'Unknown filament'}</span>
      {grams != null && <span className="shrink-0 tabular-nums text-pf-text-secondary">{grams >= 1000 ? `${(grams / 1000).toFixed(1)}kg` : `${Math.round(grams)}g`}</span>}
    </div>
  );
}
