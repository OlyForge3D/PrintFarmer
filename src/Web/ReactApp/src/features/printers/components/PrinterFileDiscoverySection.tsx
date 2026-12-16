import { useEffect, useId, useState } from 'react';
import { Link } from 'react-router';
import { useIsMutating, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDistanceStrict } from 'date-fns';
import { toast } from 'sonner';
import { Alert, Button, InfoTooltip, Spinner, Toggle, Tooltip } from '@/common/components/ui';
import { RefreshIcon } from '@/common/components/icons/MdiIcons';
import { useAuth } from '@/features/auth/hooks/useAuth';
import { describeReasonCode, toValidDate } from '@/features/files/utils/fileDisplay';
import { describePrinterFileFailure } from '@/features/files/utils/printerFileBulk';
import { apiClient } from '@/services/api';
import type { PrinterFileScanOutcome } from '@/types/api';

interface PrinterFileDiscoverySectionProps {
  printerId: string;
  showHints: boolean;
}

type DiscoveryChange = { kind: 'refresh' } | { kind: 'enabled'; enabled: boolean };

const RELATIVE_TIME_INTERVAL_MS = 60_000;
const INDEX_DESCRIPTION = 'Indexes the files on this printer, including captured metadata and thumbnails. Copying to the local library is a separate action under Files > On printers.';
const INDEX_HINT = 'Changes apply immediately and are not saved with this form. Scans run only while the printer is idle. Force refresh bypasses automatic-discovery settings and backoff; it waits briefly for file I/O capacity, but never interrupts printing. Global scan cadence and budgets are in Admin Settings > Files.';

const OUTCOME_LABEL: Record<PrinterFileScanOutcome, string> = {
  NeverScanned: 'Never scanned',
  Complete: 'Complete',
  Partial: 'Partial',
  Unavailable: 'Unavailable',
  Unsupported: 'Unsupported',
  Cancelled: 'Cancelled',
  Deferred: 'Deferred',
  AuthenticationRequired: 'Authentication required',
};

function ScanTime({ date, now, label }: { date: Date; now: number; label: string }) {
  const exactTime = `${label}: ${date.toLocaleString()}`;
  const relativeTime = formatDistanceStrict(date, now, { addSuffix: true });
  return (
    <Tooltip content={exactTime} className="w-max max-w-64 whitespace-normal!" wrapperClassName="align-middle" touchTarget>
      <Button
        type="button"
        variant="unstyled"
        aria-label={`${label}: ${relativeTime}`}
        className="cursor-help rounded-xs any-pointer-coarse:min-h-11 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-pf-accent"
      >
        <time dateTime={date.toISOString()}>{relativeTime}</time>
      </Button>
    </Tooltip>
  );
}

/**
 * Per-printer "files on printer" discovery controls for the Edit Printer modal. Changes are
 * applied immediately through their own endpoints; nothing here is part of the printer form
 * (buttons are type="button" so they never submit it).
 */
export function PrinterFileDiscoverySection({ printerId, showHints }: PrinterFileDiscoverySectionProps) {
  const headingId = useId();
  const [now, setNow] = useState(Date.now);
  const { hasPermission } = useAuth();
  const canRead = hasPermission('printer_files', 'read');
  const queryClient = useQueryClient();
  useEffect(() => {
    if (!canRead) return;
    const interval = window.setInterval(() => setNow(Date.now()), RELATIVE_TIME_INTERVAL_MS);
    return () => window.clearInterval(interval);
  }, [canRead]);
  // Shared across mounts so a remounted control stays disabled while any force refresh is still running.
  const refreshPending = useIsMutating({
    mutationKey: ['printer-file-discovery'],
    predicate: mutation => (mutation.state.variables as Partial<DiscoveryChange> | undefined)?.kind !== 'enabled',
  }) > 0;
  // A one-item catalog page carries this printer's scan status and the caller's authority.
  const catalog = useQuery({
    queryKey: ['printer-file-catalog', 'discovery', printerId],
    queryFn: ({ signal }) => apiClient.getPrinterFileCatalog({ printerId, pageSize: 1 }, signal),
    enabled: canRead,
    refetchInterval: query => query.state.data?.scans.some(scan => scan.isScanning) ? 2_000 : 30_000,
  });
  const change = useMutation({
    mutationKey: ['printer-file-discovery'],
    mutationFn: (request: DiscoveryChange) => request.kind === 'refresh'
      ? apiClient.refreshPrinterFileIndex(printerId, true)
      : apiClient.setPrinterFileIndexEnabled(printerId, request.enabled),
    onSuccess: async (_result, request) => {
      toast.success(request.kind === 'refresh'
        ? 'Force refresh completed. Previews reload on demand.'
        : `Automatic file discovery ${request.enabled ? 'enabled' : 'disabled'}.`);
      await queryClient.invalidateQueries({ queryKey: ['printer-file-catalog'] });
      if (request.kind === 'refresh') {
        await Promise.all([
          queryClient.invalidateQueries({ queryKey: ['printer-file-preview'] }),
          queryClient.invalidateQueries({ queryKey: ['printer-file-thumbnail'] }),
        ]);
      }
    },
    onError: async (error: unknown, request) => {
      const action = request.kind === 'refresh' ? 'Force refresh failed' : 'Failed to update file discovery';
      toast.error(`${action}: ${describePrinterFileFailure(error).message}`);
      await queryClient.invalidateQueries({ queryKey: ['printer-file-catalog'] });
    },
  });

  if (!canRead) return null;

  const source = catalog.data?.printers.find(printer => printer.id === printerId);
  const status = catalog.data?.scans.find(scan => scan.printerId === printerId);
  // Show the requested state while the change is in flight, then the server's answer.
  const pendingEnabled = change.isPending && change.variables?.kind === 'enabled' ? change.variables.enabled : undefined;
  const enabled = pendingEnabled ?? status?.enabled ?? true;
  const reason = describeReasonCode(status?.reasonCode);
  const lastCompleteScan = toValidDate(status?.lastCompleteScanAtUtc);
  const nextScan = toValidDate(status?.nextScanAtUtc);
  // isScanning also includes background enrichment; only an interactive request makes this control busy.
  const refreshing = refreshPending;

  return (
    <section aria-labelledby={headingId} className="border-t pt-5 mt-5">
      <div className="mb-2">
        <div className="flex items-center justify-between gap-2">
          <h4 id={headingId} className="text-lg font-medium text-pf-text-primary">Printer file index</h4>
          {!showHints && (
            <InfoTooltip
              label="About the printer file index"
              content={<><p>{INDEX_DESCRIPTION}</p><p className="mt-2">{INDEX_HINT}</p></>}
              className="left-auto right-0"
              touchTarget
            />
          )}
        </div>
        {showHints && <p className="text-sm text-pf-text-secondary">{INDEX_DESCRIPTION}</p>}
      </div>
      {catalog.isLoading && (
        <div role="status" className="flex items-center gap-2 text-sm text-pf-text-secondary">
          <Spinner size="sm" /> Loading file discovery status…
        </div>
      )}
      {catalog.error && <Alert variant="error">Failed to load file discovery status: {catalog.error.message}</Alert>}
      {catalog.data && !source && (
        <p className="text-sm text-pf-text-secondary">File discovery is not available for this printer.</p>
      )}
      {catalog.data && source && (
        <div className="space-y-3">
          {catalog.data.automaticDiscoveryEnabled === false && (
            <Alert variant="info">Automatic discovery is globally disabled in Admin Settings &gt; Files.</Alert>
          )}
          <div className="flex flex-wrap items-center gap-x-4 gap-y-2 text-sm">
            {source.canManage && (
              <Toggle
                label="Auto-index"
                checked={enabled}
                disabled={change.isPending}
                onChange={event => change.mutate({ kind: 'enabled', enabled: event.target.checked })}
              />
            )}
            <div role="status" aria-label="Printer file index status" className="min-w-0 break-words text-pf-text-secondary">
              {status?.isScanning ? 'Scanning (file I/O active)' : OUTCOME_LABEL[status?.outcome ?? 'NeverScanned']}
              {status?.isStale ? ' · Stale' : ''}
              {lastCompleteScan && <> · <ScanTime date={lastCompleteScan} now={now} label="Last complete scan" /></>}
            </div>
            <div className="ml-auto flex items-center gap-3">
              <Link
                to={`/files?source=printers&printer=${encodeURIComponent(printerId)}`}
                className="inline-flex items-center whitespace-nowrap text-pf-accent underline any-pointer-coarse:min-h-11"
              >
                {catalog.data.total.toLocaleString()} {catalog.data.total === 1 ? 'file' : 'files'}
              </Link>
              {source.canManage && (
                <Button
                  type="button"
                  size="sm"
                  variant="secondary"
                  aria-label="Force refresh"
                  aria-busy={refreshing}
                  className="h-10 w-10 p-0"
                  iconLeft={<RefreshIcon aria-hidden="true" className={`h-4 w-4${refreshing ? ' animate-spin' : ''}`} />}
                  explainedDisabled
                  disabled={change.isPending || refreshing}
                  title="Bypass schedule and cached previews. Requires an idle printer and a free I/O slot; waits up to two minutes for capacity, then up to two minutes to scan."
                  onClick={() => change.mutate({ kind: 'refresh' })}
                />
              )}
            </div>
          </div>
          {reason ? (
            <p className="break-words text-xs text-pf-text-secondary">{reason}</p>
          ) : nextScan ? (
            <div className="text-xs text-pf-text-secondary">
              Next scan <ScanTime date={nextScan} now={now} label="Next scan" />
            </div>
          ) : null}
          {source.canManage && showHints && <p className="text-xs text-pf-text-secondary">{INDEX_HINT}</p>}
          {!source.canManage && (
            <p className="text-xs text-pf-text-secondary">You do not have permission to change file discovery for this printer.</p>
          )}
        </div>
      )}
    </section>
  );
}