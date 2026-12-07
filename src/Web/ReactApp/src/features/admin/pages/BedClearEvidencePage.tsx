import { useMemo, useState } from 'react';
import { Link } from 'react-router';
import { AdminLoading, AdminError, AdminEmpty } from '@/common/components/admin';
import { PrinterIcon } from '@/common/components/icons/MdiIcons';
import { ToolbarField } from '@/common/components/ui';
import { Select } from '@/common/components/ui/Select';
import { usePrintersFast } from '@/common/hooks/useApi';
import { BedClearEvidencePanel } from '@/features/printers/components/BedClearEvidencePanel';

export function BedClearEvidencePage() {
  // includeDisabled is farm_admin-only on the API; queue:read operators must still load this page.
  const { data: printers, isLoading, error, refetch } = usePrintersFast();
  const cameraPrinters = useMemo(
    () =>
      (printers ?? [])
        .filter(printer => Boolean(printer.cameraSnapshotUrl || printer.cameraStreamUrl))
        .sort((a, b) => a.name.localeCompare(b.name)),
    [printers]
  );
  const [selectedId, setSelectedId] = useState<string>('');
  const activeId = cameraPrinters.some(p => p.id === selectedId) ? selectedId : cameraPrinters[0]?.id ?? '';

  if (isLoading) {
    return <AdminLoading label="Loading printers" />;
  }

  if (error) {
    return <AdminError title="Could not load printers" error={error} onRetry={() => void refetch()} />;
  }

  if (cameraPrinters.length === 0) {
    return (
      <AdminEmpty
        icon={<PrinterIcon className="w-8 h-8" />}
        title="No enabled printers with cameras"
        description="Bed-clear evidence is only collected for printers with a linked camera. Evidence for disabled printers remains available through the API."
        secondaryAction={
          <Link
            to="/cameras"
            className="text-sm font-medium text-pf-accent underline underline-offset-2 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-pf-accent"
          >
            Manage cameras
          </Link>
        }
      />
    );
  }

  return (
    <div className="flex flex-col gap-4">
      <ToolbarField label="Printer" htmlFor="bed-clear-evidence-printer" className="max-w-sm">
        <Select id="bed-clear-evidence-printer" value={activeId} onChange={event => setSelectedId(event.target.value)}>
          {cameraPrinters.map(printer => (
            <option key={printer.id} value={printer.id}>
              {printer.name}
            </option>
          ))}
        </Select>
      </ToolbarField>
      {activeId && <BedClearEvidencePanel key={activeId} printerId={activeId} />}
    </div>
  );
}
