import { SpoolIcon } from '@/common/components/icons/SpoolIcon';
import type { PrinterDisplay } from '@/common/hooks/usePrinterDisplay';
import { resolveActiveSlot, resolveMaterialLoadout } from '@/features/printers/utils/materialLoadout';
import type { PrinterCardState } from '@/features/printers/utils/printerCardState';
import { PrinterCameraPreview } from './PrinterCameraPreview';
import { PrinterFilamentSummary } from './PrinterFilamentSummary';
import { PrinterJobThumbnail } from './PrinterJobThumbnail';

function FocusFilament({ printer }: { printer: PrinterDisplay }) {
  const mmu = printer.mmuStatus;
  const unit = mmu?.gates.length ? resolveMaterialLoadout(mmu, undefined) : null;
  if (!unit) return printer.spoolInfo ? <PrinterFilamentSummary printer={printer} />
    : <p className="text-sm text-pf-text-secondary">No filament data reported.</p>;
  const active = resolveActiveSlot(mmu, unit.kind);
  return (
    <ul className="grid gap-1 text-xs" aria-label={`${unit.unitLabel} filament slots`}>
      {unit.slots.map(slot => (
        <li key={slot.key} className="flex flex-wrap items-center gap-x-1.5 rounded-sm border border-pf-border px-2 py-1.5">
          <SpoolIcon decorative size={14} frameColor="currentColor" fillColor={slot.color} />
          <b>{slot.label}</b>
          <span className="break-words text-pf-text-secondary">{slot.disabled ? 'Disabled' : slot.filamentPresence === 'absent'
            ? 'Empty' : slot.material || (slot.filamentPresence === 'available' ? 'Filament present' : 'Unknown')}</span>
          {active && active.gcodeIndex === slot.gcodeIndex && <span className="text-pf-accent">
            {active.state === 'loaded' ? 'In use' : 'Selected'}
          </span>}
        </li>
      ))}
    </ul>
  );
}

export function FocusMedia({ printer, state, disconnected }: {
  printer: PrinterDisplay; state: PrinterCardState; disconnected: string | null;
}) {
  const outOfService = state.kind === 'out-of-service';
  const live = !outOfService && state.kind !== 'offline';
  const showModel = state.kind === 'printing' || state.kind === 'pending-ready';
  return (
    <div className="pf-focus-media pf-focus-column">
      <section aria-label="Camera" className="pf-focus-camera">
        <h2 className="pf-focus-label">Camera</h2>
        {live ? <PrinterCameraPreview printerId={printer.id} printerName={printer.name}
          cameraAccessMode={printer.cameraAccessMode} cameraStreamFormat={printer.cameraStreamFormat}
          cameraSnapshotStrategy={printer.cameraSnapshotStrategy} cameraStreamUrl={printer.cameraStreamUrl}
          cameraSnapshotUrl={printer.cameraSnapshotUrl} isPrinting={printer.state?.toLowerCase() === 'printing'} /> : (
          <div className="grid aspect-video place-content-center rounded-lg border border-dashed border-pf-border-strong bg-pf-bg-1 px-4 text-center">
            <strong>{outOfService ? 'Camera not monitored' : 'No live feed'}</strong>
            <p className="text-sm text-pf-text-secondary">{outOfService ? 'Printer is out of service.' : disconnected ? `Offline since ${disconnected}` : 'Printer is offline.'}</p>
          </div>
        )}
      </section>
      <div className="pf-focus-tiles grid grid-cols-2 items-start gap-3">
        <section aria-label="Model preview" className="pf-focus-tile">
          <h2 className="pf-focus-label">Model preview</h2>
          {showModel ? <PrinterJobThumbnail printer={printer} className="h-28 w-full" /> : (
            <p className="text-sm text-pf-text-secondary">{live ? 'No active print' : 'Last model not shown'}</p>
          )}
        </section>
        <section aria-label="Filament" className="pf-focus-tile">
          <h2 className="pf-focus-label">Filament</h2>
          {live ? <FocusFilament printer={printer} /> : <p className="text-sm text-pf-text-secondary">
            Unknown while {outOfService ? 'out of service' : 'offline'}.
          </p>}
        </section>
      </div>
    </div>
  );
}
