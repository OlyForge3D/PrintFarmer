import type { PrinterDisplay } from '@/common/hooks/usePrinterDisplay';
import type { Printer } from '@/types/api';

export function PrinterFilamentSummary({ printer }: { printer: Printer | PrinterDisplay }) {
  const gates = 'mmuStatus' in printer ? printer.mmuStatus?.gates : undefined;
  const spool = printer.spoolInfo;
  if (gates?.length) {
    const loaded = gates.filter(gate => gate.status === 1);
    return (
      <div className="flex min-w-0 items-center gap-2 text-xs text-pf-text-secondary">
        <span className="flex min-w-0 items-center gap-0.5 overflow-hidden" aria-label={`${loaded.length} of ${gates.length} gates loaded`}>
          {gates.map(gate => (
            <svg key={gate.index} className="size-3 shrink-0" viewBox="0 0 16 16" role="img" aria-label={`T${gate.index}: ${gate.status === 1 ? gate.filamentName ?? gate.material ?? 'Loaded' : 'Empty'}`}>
              <circle cx="8" cy="8" r="6.5" stroke="currentColor" strokeDasharray={gate.status === 1 ? undefined : '2 2'} fill={gate.status === 1 ? gate.color ?? '#888' : 'none'} />
            </svg>
          ))}
        </span>
        <span className="truncate">{loaded.length ? [...new Set(loaded.map(g => g.material).filter(Boolean))].join(', ') || 'Multi-material' : 'No spools loaded'}</span>
      </div>
    );
  }
  if (!spool?.hasActiveSpool) return <span className="truncate text-xs text-pf-text-secondary">No spool loaded</span>;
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
