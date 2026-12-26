import React, { use, Suspense, useState, useMemo, useEffect, useLayoutEffect, useRef, useCallback } from 'react';
import { Button, Checkbox, Select, Spinner } from '@/common/components/ui';
import { Modal } from '@/common/components/modals/Modal';
import { apiClient, type QueueJobRevisions } from '@/services/api';
import { manualStartDeadline, needsStartCheck, startPrinterName } from '@/services/api/manualStart';
import { ManualStartCheck } from '@/features/queue/components/ManualStartCheck';
import { EnqueueRequestCheck } from '@/features/queue/components/EnqueueRequestCheck';
import { generateUUID } from '@/utils/uuid';
import { printJobQueueService, EnqueuePrintJobRequest } from '@/services/printJobQueueService';
import { ToolheadSpoolPicker } from '@/features/printers/components/ToolheadSpoolPicker';
import { usePrinterDetails } from '@/common/hooks/useApi';
import { GcodeFile, SpoolmanFilament } from '@/types/api';
import type { DispatchReconciliationRequiredError } from '@/types/api';
import { DispatchRecoveryDialog } from '@/features/queue/components/DispatchRecoveryDialog';
import { AlertCircleIcon, CheckCircleIcon, PrinterIcon, ClockIcon } from '@/common/components/icons/MdiIcons';

interface Props {
  file: GcodeFile;
  isOpen: boolean;
  onClose: (added?: boolean) => void;
}

interface PrinterOption {
  id: string;
  name: string;
  model: string;
  /** Slicer-specific model names that map to this printer's model (e.g., "COREONEL", "MK4IS") */
  modelAliases?: string[];
  isAvailable: boolean;
  nozzleDiameter?: number;
  supportedMaterials?: string[];
}

/**
 * React 19 async function to fetch compatible printers.
 * Model and nozzle filtering is done server-side; material is advisory and never excludes printers.
 */
async function fetchPrinters(requiredModel?: string, requiredNozzle?: number, requiredMaterial?: string): Promise<PrinterOption[]> {
  const list = await apiClient.getQueueOverview(requiredModel, requiredNozzle, requiredMaterial);
  return list.map(p => ({
    id: p.printerId,
    name: p.printerName,
    model: p.printerModel,
    modelAliases: p.modelAliases,
    isAvailable: p.isAvailable,
    nozzleDiameter: p.nozzleDiameter,
    supportedMaterials: p.supportedMaterials
  }));
}

/**
 * Inner content component using React 19 use() hook for async data
 * This must be inside the Suspense boundary to work correctly
 */
function QueueGcodeModalInner({ file, printerPromise, isOpen, onClose }: { 
  file: GcodeFile;
  printerPromise: Promise<PrinterOption[]>;
  isOpen: boolean;
  onClose: (added?: boolean) => void;
}) {
  // Call use() here, inside the actual component render
  const printers = use(printerPromise);
  const requiredModel = file.extractedPrinterModel || file.extractedPrinterModelName;
  
  return (
    <QueueGcodeModalContent
      key={file.id}
      file={file}
      printers={printers}
      requiredModel={requiredModel || undefined}
      isOpen={isOpen}
      onClose={onClose}
    />
  );
}

/**
 * Success state shown after job is queued
 */
type SuccessState = {
  jobId: string;
  printerId?: string;
  checking?: boolean;
  attemptId?: string | null;
  reviewedRowVersion?: string | null;
  printerName: string;
  isStarting: boolean;
  isStarted: boolean;
  startError?: string;
  /** Entered from a request check: move focus to the summary, never to Start. */
  focusSummary?: boolean;
};

/**
 * Content component with modal UI
 */
function QueueGcodeModalContent({ file, printers, requiredModel, isOpen, onClose }: { 
  file: GcodeFile; 
  printers: PrinterOption[];
  /** The model filter that was used when fetching printers (for messaging) */
  requiredModel?: string;
  isOpen: boolean;
  onClose: (added?: boolean) => void;
}) {
  const [selectedPrinter, setSelectedPrinter] = useState<string | undefined>(undefined);
  const [autoAssign, setAutoAssign] = useState(true);
  const [loading, setLoading] = useState(false);
  const [startNowLoading, setStartNowLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [successState, setSuccessState] = useState<SuccessState | null>(null);
  const [recovery, setRecovery] = useState<Pick<DispatchReconciliationRequiredError,
    'printerId' | 'printerName' | 'jobId' | 'dispatchAttemptId'> | null>(null);
  const startLock = useRef(false);
  const [requestCheck, setRequestCheck] = useState<{ requestId: string; printerName?: string } | null>(null);
  const enqueueUnknown = requestCheck !== null;
  useLayoutEffect(() => () => { startLock.current = false; }, []);
  const summaryRef = useRef<HTMLDivElement>(null);
  const focusSummary = successState?.focusSummary;
  useLayoutEffect(() => {
    if (focusSummary) summaryRef.current?.focus({ preventScroll: true });
  }, [focusSummary]);
  const closeForm = () => {
    startLock.current = false;
    onClose(false);
  };

  // Override state: allows user to bypass model matching and see all printers
  const [overrideModelFilter, setOverrideModelFilter] = useState(false);
  const [allPrinters, setAllPrinters] = useState<PrinterOption[] | null>(null);
  const [loadingAllPrinters, setLoadingAllPrinters] = useState(false);

  // Use overridden printer list when model filter is bypassed
  const effectivePrinters = overrideModelFilter && allPrinters ? allPrinters : printers;
  const hasPerExtruderColorTargets = file.filamentPerExtruderColorHex !== undefined;
  const {
    data: selectedPrinterDetails,
    isLoading: selectedPrinterDetailsLoading,
    refetch: refetchSelectedPrinterDetails,
  } = usePrinterDetails(selectedPrinter ?? '', {
    enabled: !!selectedPrinter && !autoAssign && hasPerExtruderColorTargets,
  });

  // Filament picker state
  const [filaments, setFilaments] = useState<SpoolmanFilament[]>([]);
  // undefined = user hasn't chosen yet; null = user explicitly cleared
  const [userSelectedFilamentId, setUserSelectedFilamentId] = useState<number | null | undefined>(undefined);

  // Load filaments from Spoolman (graceful fallback if not configured)
  useEffect(() => {
    let cancelled = false;
    apiClient.getFilaments()
      .then(data => { if (!cancelled) setFilaments(data); })
      .catch(() => { /* Spoolman not configured — no filaments available */ });
    return () => { cancelled = true; };
  }, []);

  // Filter filaments by the G-code file's required material type
  const filteredFilaments = useMemo(() => {
    if (!file.extractedMaterial) return filaments;
    const needle = file.extractedMaterial.toLowerCase();
    return filaments.filter(f => f.material?.toLowerCase() === needle);
  }, [filaments, file.extractedMaterial]);

  // Auto-select filament matching extracted material (only when user hasn't chosen)
  const effectiveFilamentId = useMemo(() => {
    if (userSelectedFilamentId !== undefined) return userSelectedFilamentId ?? undefined;
    // Auto-select: find first filament matching extracted material
    if (filteredFilaments.length > 0 && file.extractedMaterial) {
      return filteredFilaments[0]?.id;
    }
    return undefined;
  }, [filteredFilaments, file.extractedMaterial, userSelectedFilamentId]);

  const selectedFilament = useMemo(
    () => filaments.find(f => f.id === effectiveFilamentId),
    [filaments, effectiveFilamentId]
  );

  const handleShowAllPrinters = async () => {
    setLoadingAllPrinters(true);
    try {
      const all = await fetchPrinters(
        undefined,
        file.extractedNozzleDiameter,
        file.extractedMaterial || undefined
      );
      setAllPrinters(all);
      setOverrideModelFilter(true);
      setAutoAssign(false);
    } finally {
      setLoadingAllPrinters(false);
    }
  };

  const buildRequest = (): EnqueuePrintJobRequest => {
    const req: EnqueuePrintJobRequest = {
      gcodeFileId: file.id,
      assignedPrinterId: autoAssign ? undefined : (selectedPrinter || undefined),
      priority: 'Normal'
    };

    // Support extracted fields from lightweight GcodeFile
    const requiredNozzle = file.extractedNozzleDiameter;
    const requiredMaterial = file.extractedMaterial;
    const requiredModelValue = file.extractedPrinterModel || file.extractedPrinterModelName;

    if (typeof requiredNozzle === 'number') req.requiredNozzleDiameter = requiredNozzle;
    if (typeof requiredMaterial === 'string' && requiredMaterial.length > 0) req.requiredMaterialType = requiredMaterial;
    // Omit model filter when user overrides — they've explicitly chosen a printer
    if (!overrideModelFilter && typeof requiredModelValue === 'string' && requiredModelValue.length > 0) req.requiredPrinterModel = requiredModelValue;

    // Include selected Spoolman filament
    if (selectedFilament) {
      req.spoolmanFilamentId = selectedFilament.id;
      req.filamentName = selectedFilament.name || undefined;
      req.filamentVendor = selectedFilament.vendor || undefined;
      req.filamentColor = selectedFilament.colorHex || undefined;
    }

    return req;
  };

  const handleQueue = async () => {
    setLoading(true);
    setError(null);
    try {
      const req = buildRequest();
      const result = await printJobQueueService.enqueue(req);
      setLoading(false);
      
      // Show success state instead of closing
      setSuccessState({
        jobId: result.id,
        printerId: result.assignedPrinterId,
        reviewedRowVersion: result.rowVersion,
        printerName: result.assignedPrinterName || 'Unknown Printer',
        isStarting: false,
        isStarted: false
      });
    } catch (err) {
      setLoading(false);
      setError(err instanceof Error ? err.message : 'Failed to queue job');
    }
  };

  const dispatchReviewedJob = async (target: SuccessState, wait = manualStartDeadline()) => {
    const { jobId, reviewedRowVersion } = target;
    if (!reviewedRowVersion) {
      throw new Error('This job has no reviewed revision. Refresh and review it before starting.');
    }
    let result;
    try {
      result = await wait(() => apiClient.dispatchPrintQueueJob(jobId, reviewedRowVersion));
    } catch (err) {
      if (!needsStartCheck(err)) throw err;
      setSuccessState({ ...target, isStarting: false, checking: true });
      return;
    }
    if (result.kind === 'accepted') {
      setSuccessState({ ...target, isStarting: false, isStarted: true });
      return;
    }
    if (result.kind === 'conflict' && result.recovery) {
      setSuccessState({ ...target, isStarting: false });
      setRecovery(result.recovery);
      return;
    }
    if (result.kind === 'reconciliation' || result.kind === 'unavailable') {
      setSuccessState({ ...target, isStarting: false, checking: true, attemptId: result.job?.dispatchResult?.attemptId });
      return;
    }
    if (!('errorCode' in result)) {
      throw new Error('Dispatch returned an unexpected outcome.');
    }
    if (result.errorCode === 'backend_rejected' && result.detail) {
      // A fixed server sentence that already names the printer and what to do.
      throw new Error(result.detail);
    }
    throw new Error(
      `${result.errorCode}: ${result.detail ?? 'Dispatch was not accepted.'}${
        result.job?.dispatchResult?.isRetryable
          ? ' Refresh, review, and retry.'
          : ''
      }`
    );
  };

  const handleSaved = useCallback((job: QueueJobRevisions) => {
    setSuccessState(current => {
      if (!current || current.jobId !== job.id) return current;
      const started = job.dispatchResult?.outcome === 'Accepted' && (job.status === 'Printing' || job.status === 'Paused');
      if (job.status === 'Queued' && job.rowVersion === current.reviewedRowVersion &&
          !job.dispatchResult && job.hasPendingBedClear === false) {
        return { ...current, checking: false };
      }
      return { ...current, checking: false, isStarted: started, reviewedRowVersion: null,
        startError: started ? undefined : 'Review this job in the queue.' };
    });
  }, []);

  const handleRequestFound = useCallback((job: QueueJobRevisions) => {
    const started = job.dispatchResult?.outcome === 'Accepted' && (job.status === 'Printing' || job.status === 'Paused');
    const untouched = job.status === 'Queued' && !job.dispatchResult && job.hasPendingBedClear === false;
    setRequestCheck(null);
    setSuccessState({
      jobId: job.id,
      printerId: job.assignedPrinterId ?? undefined,
      reviewedRowVersion: untouched ? job.rowVersion ?? null : null,
      printerName: job.assignedPrinterName || 'Unknown Printer',
      isStarting: false,
      isStarted: started,
      startError: started || untouched ? undefined : 'Review this job in the queue.',
      focusSummary: true,
    });
  }, []);

  const handleQueueAndStart = async () => {
    if (startLock.current || enqueueUnknown) return;
    startLock.current = true;
    const wait = manualStartDeadline();
    const requestId = generateUUID();
    setStartNowLoading(true);
    setError(null);
    let queuedState: SuccessState | null = null;
    try {
      const req = buildRequest();
      const result = await wait(() => printJobQueueService.enqueue(req, { allowAuthReplay: false, requestId }));
      if (!startLock.current) return;
      const printerName = result.assignedPrinterName || 'Unknown Printer';
      queuedState = {
        jobId: result.id,
        printerId: result.assignedPrinterId,
        reviewedRowVersion: result.rowVersion,
        printerName,
        isStarting: true,
        isStarted: false,
      };
      setSuccessState(queuedState);

      await dispatchReviewedJob(queuedState, wait);
      setStartNowLoading(false);
    } catch (err) {
      setStartNowLoading(false);
      if (queuedState) {
        // The job is queued, so the success view is showing; surface the start failure there.
        setSuccessState({
          ...queuedState,
          isStarting: false,
          startError: err instanceof Error ? err.message : 'Failed to start print',
        });
      } else if (needsStartCheck(err)) {
        // No job ID was returned. Read back only this request's job; never start it from here.
        const printer = effectivePrinters.find(p => !autoAssign && p.id === selectedPrinter);
        setRequestCheck({ requestId, printerName: printer?.name });
      } else {
        setError(err instanceof Error ? err.message : 'Failed to queue and start job');
      }
    } finally {
      startLock.current = false;
    }
  };

  const handleStartNow = async () => {
    if (!successState || startLock.current || successState.checking) return;
    startLock.current = true;

    setSuccessState({ ...successState, isStarting: true, startError: undefined });
    try {
      await dispatchReviewedJob({ ...successState, startError: undefined });
    } catch (err) {
      setSuccessState({
        ...successState,
        isStarting: false,
        startError: err instanceof Error ? err.message : 'Failed to start print'
      });
    } finally {
      startLock.current = false;
    }
  };

  // All printer compatibility filtering is done server-side (model and nozzle).
  // Material never filters printers (issue #3947).
  // When override is active, effectivePrinters contains all printers (no model filter).

  if (!isOpen) return null;
  if (recovery) {
    return (
      <DispatchRecoveryDialog
        isOpen
        printerId={recovery.printerId}
        printerName={recovery.printerName}
        jobId={recovery.jobId}
        dispatchAttemptId={recovery.dispatchAttemptId}
        blockedJobName={successState && recovery.jobId !== successState.jobId ? file.name || 'The selected job' : undefined}
        onClose={() => setRecovery(null)}
      />
    );
  }

  // Use effectivePrinters for availability checks (respects override mode)
  const noPrintersAvailable = effectivePrinters.length === 0;
  const availablePrinters = effectivePrinters.filter(p => p.isAvailable);
  const noAvailablePrinters = availablePrinters.length === 0;
  // Original model-filtered list is empty but we haven't overridden yet
  const noModelMatch = printers.length === 0 && !!requiredModel && !overrideModelFilter;

  // Success state - show after job is queued
  if (successState) {
    // A found job that changed after creation is not a success to celebrate.
    const reviewOnly = !successState.isStarted && !successState.checking &&
      !successState.reviewedRowVersion && !!successState.startError;
    return (
      <Modal
        isOpen={isOpen}
        onClose={() => onClose(true)}
        title={successState.isStarted ? "Print Started!" : reviewOnly ? "Review This Job" : "Job Queued Successfully!"}
        footer={
          <div className="flex gap-2 justify-end">
            {!successState.isStarted && !successState.checking && successState.reviewedRowVersion && (
              <Button 
                variant="primary" 
                onClick={handleStartNow}
                disabled={successState.isStarting}
                loading={successState.isStarting}
                iconLeft={<PrinterIcon className="w-4 h-4" />}
              >
                Start Print Now
              </Button>
            )}
            <Button variant="secondary" onClick={() => onClose(true)}>
              {successState.isStarted ? 'Done' : 'Close'}
            </Button>
          </div>
        }
      >
        <div className="text-center py-4">
          <div className={`w-16 h-16 mx-auto mb-4 rounded-full flex items-center justify-center ${
            successState.isStarted 
              ? 'bg-pf-success-bg/20' 
              : reviewOnly ? 'bg-pf-warning/10' : 'bg-pf-accent-bg/20'
          }`}>
            {successState.isStarted ? (
              <PrinterIcon className="w-8 h-8 text-pf-success" />
            ) : reviewOnly ? (
              <AlertCircleIcon className="w-8 h-8 text-pf-warning" ariaLabel="Needs review" />
            ) : (
              <CheckCircleIcon className="w-8 h-8 text-pf-accent" />
            )}
          </div>
          
          <div ref={summaryRef} tabIndex={-1} data-start-check-focus className="space-y-2">
            <div className="text-lg font-medium text-pf-text-primary">
              {file.name}
            </div>
            <div className="text-pf-text-secondary flex items-center justify-center gap-2">
              <PrinterIcon className="w-4 h-4" />
              {startPrinterName(successState.printerName)}
            </div>
            {successState.checking ? (
              <ManualStartCheck
                key={successState.jobId}
                jobId={successState.jobId}
                printerId={successState.printerId}
                printerName={successState.printerName}
                reviewedVersion={successState.reviewedRowVersion}
                attemptId={successState.attemptId}
                centered
                offerConfirmStarted={false}
                onSettled={handleSaved}
                onResolve={(printerId, dispatchAttemptId) => setRecovery({
                  printerId, dispatchAttemptId, jobId: successState.jobId, printerName: successState.printerName,
                })}
              />
            ) : successState.isStarted ? (
              <div className="text-pf-success font-medium flex items-center justify-center gap-2 mt-4">
                <CheckCircleIcon className="w-5 h-5" />
                Print job dispatched to printer
              </div>
            ) : !successState.reviewedRowVersion && successState.startError ? null : (
              <div className="text-pf-text-tertiary flex items-center justify-center gap-2 mt-4">
                <ClockIcon className="w-4 h-4" />
                Waiting in queue
              </div>
            )}
          </div>

          {successState.startError && (
            <div role="alert" className="mt-4 text-sm text-pf-error bg-pf-error/10 p-3 rounded-lg">
              {successState.startError}
            </div>
          )}
        </div>
      </Modal>
    );
  }

  // Normal queue form
  return (
    <Modal
      isOpen={isOpen}
      onClose={closeForm}
      title="Queue G-code for Printing"
      footer={
        <div className="flex w-full flex-wrap justify-between gap-2">
          <Button variant="secondary" onClick={closeForm}>
            Cancel
          </Button>
          <div className="flex flex-wrap justify-end gap-2">
            <Button 
              variant="secondary" 
              onClick={handleQueue} 
              disabled={loading || startNowLoading || enqueueUnknown || noPrintersAvailable || noAvailablePrinters || (!autoAssign && !selectedPrinter)}
            >
              {loading ? 'Queueing…' : 'Queue for Later'}
            </Button>
            <Button 
              variant="primary" 
              onClick={handleQueueAndStart} 
              disabled={loading || startNowLoading || enqueueUnknown || noPrintersAvailable || noAvailablePrinters || (!autoAssign && !selectedPrinter)}
            >
              {startNowLoading ? (
                <span className="flex items-center gap-2">
                  <Spinner size="sm" />
                  Starting...
                </span>
              ) : (
                'Queue & Start Now'
              )}
            </Button>
          </div>
        </div>
      }
    >
      <fieldset className="m-0 min-w-0 space-y-4 border-0 p-0" disabled={startNowLoading || enqueueUnknown}>
        <div>
          <div className="text-sm text-pf-text-secondary mb-1">File</div>
          <div className="font-medium text-pf-text-primary">{file.name}</div>
        </div>

        {noModelMatch && (
          <div className="text-sm text-pf-warning bg-pf-warning/10 p-3 rounded-lg">
            <div className="font-medium">No compatible printers found</div>
            <div className="text-sm mt-1">
              No printers match the required model &ldquo;{requiredModel}&rdquo;.
              You can add a matching alias to a printer, or select any printer manually.
            </div>
            <Button
              variant="secondary"
              className="mt-2"
              onClick={handleShowAllPrinters}
              disabled={loadingAllPrinters || startNowLoading || enqueueUnknown}
            >
              {loadingAllPrinters ? (
                <span className="flex items-center gap-2">
                  <Spinner size="sm" />
                  Loading printers…
                </span>
              ) : (
                'Show all printers'
              )}
            </Button>
          </div>
        )}

        {noPrintersAvailable && !requiredModel && !overrideModelFilter && (
          <div className="text-sm text-pf-warning bg-pf-warning/10 p-3 rounded-lg">
            <div className="font-medium">No printers configured</div>
            <div className="text-sm mt-1">Add at least one printer before queuing jobs.</div>
          </div>
        )}

        {overrideModelFilter && (
          <div className="text-sm text-pf-accent bg-pf-accent-bg/15 p-3 rounded-lg">
            <div className="font-medium">Model filter bypassed</div>
            <div className="text-sm mt-1">
              Showing all printers. The file expects model &ldquo;{requiredModel}&rdquo; — select the correct printer manually.
            </div>
          </div>
        )}

        {!noPrintersAvailable && noAvailablePrinters && (
          <div className="text-sm text-pf-warning bg-pf-warning/10 p-3 rounded-lg">
            <div className="font-medium">All compatible printers are offline</div>
            <div className="text-sm mt-1">Please wait for at least one printer to come online.</div>
          </div>
        )}

        {!noPrintersAvailable && availablePrinters.length > 0 && !overrideModelFilter && (
          <div>
            <Checkbox 
              label="Auto-assign best available printer (recommended)" 
              checked={autoAssign} 
              disabled={startNowLoading || enqueueUnknown}
              onChange={(e) => setAutoAssign((e.target as HTMLInputElement).checked)} 
            />
          </div>
        )}

        {!noPrintersAvailable && !autoAssign && availablePrinters.length > 0 && (
          <div>
            <div className="text-sm text-pf-text-secondary mb-2">Select Printer</div>
            <div>
              <Select
                aria-label={`Select printer for ${file.name}`}
                value={selectedPrinter ?? ''}
                onChange={(e) => setSelectedPrinter((e.target as HTMLSelectElement).value || undefined)}
              >
                <option value="">-- Select printer --</option>
                {effectivePrinters.map(p => (
                  <option key={p.id} value={p.id} disabled={!p.isAvailable}>
                    {p.name} — {p.model} {p.isAvailable ? '' : '(offline)'}
                  </option>
                ))}
              </Select>
            </div>
          </div>
        )}

        {hasPerExtruderColorTargets && autoAssign && (
          <div className="text-sm text-pf-text-secondary bg-pf-bg-2 p-3 rounded-lg">
            Select a printer manually to review automatic color-to-spool suggestions before starting this multi-tool file.
          </div>
        )}

        {hasPerExtruderColorTargets && !autoAssign && selectedPrinter && (
          <div className="rounded-lg border border-pf-border bg-pf-bg-1 p-3">
            <div className="mb-3">
              <div className="text-sm font-medium text-pf-text-primary">Loaded spool auto-match</div>
              <div className="text-xs text-pf-text-tertiary">
                Suggestions compare the file&apos;s per-extruder colors with the selected printer&apos;s loaded spools.
              </div>
            </div>

            {selectedPrinterDetailsLoading ? (
              <div className="flex items-center gap-2 text-sm text-pf-text-secondary">
                <Spinner size="sm" />
                Loading toolhead spools…
              </div>
            ) : selectedPrinterDetails?.toolheads && selectedPrinterDetails.toolheads.length > 1 ? (
              <ToolheadSpoolPicker
                printerId={selectedPrinter}
                toolheads={selectedPrinterDetails.toolheads}
                reviewedRowVersion={selectedPrinterDetails.rowVersion}
                targetFilamentColorHex={file.filamentPerExtruderColorHex}
                targetFilamentType={file.filamentPerExtruderType}
                onSpoolChange={() => {
                  void refetchSelectedPrinterDetails();
                }}
              />
            ) : (
              <div className="text-sm text-pf-text-tertiary">
                This printer does not expose multiple loaded toolhead spools to match.
              </div>
            )}
          </div>
        )}

        {/* Filament picker (optional, loads from Spoolman) — filtered by required material */}
        {filaments.length > 0 && (
          <div>
            <label htmlFor="filament-select" className="text-sm text-pf-text-secondary mb-2 block">
              Filament{file.extractedMaterial ? ` (${file.extractedMaterial})` : ''} {selectedFilament && (
                <span
                  className="inline-block w-3 h-3 rounded-full ml-1 align-middle border border-pf-border"
                  style={{ backgroundColor: selectedFilament.colorHex || '#888' }}
                  aria-hidden="true"
                />
              )}
            </label>
            <Select
              id="filament-select"
              aria-label={`Select filament for ${file.name}`}
              value={effectiveFilamentId?.toString() ?? ''}
              onChange={(e) => {
                const val = (e.target as HTMLSelectElement).value;
                setUserSelectedFilamentId(val ? parseInt(val, 10) : null);
              }}
            >
              <option value="">-- No filament --</option>
              {filteredFilaments.map(f => (
                <option key={f.id} value={f.id.toString()}>
                  {f.vendor ? `${f.vendor} — ` : ''}{f.name || 'Unnamed'}{f.material ? ` (${f.material})` : ''}
                </option>
              ))}
            </Select>
          </div>
        )}

        {error && (
          <div role="alert" className="text-sm text-pf-error bg-pf-error/10 p-3 rounded-lg">
            {error}
          </div>
        )}

        {(file.extractedPrinterModel || file.extractedPrinterModelName || file.extractedNozzleDiameter || file.extractedMaterial) && (
          <div className="text-sm text-pf-text-secondary bg-pf-bg-2 p-3 rounded-lg">
            <div className="font-medium mb-1">Compatibility required for this file:</div>
            {(file.extractedPrinterModel || file.extractedPrinterModelName) && <div>- Printer Model: {file.extractedPrinterModel || file.extractedPrinterModelName}</div>}
            {file.extractedNozzleDiameter && <div>- Nozzle: {file.extractedNozzleDiameter} mm</div>}
            {file.extractedMaterial && <div>- Material: {file.extractedMaterial}</div>}
          </div>
        )}

        {/* Print details from gcode metadata */}
        {(file.totalLayers || file.objectDimensionX || file.supportEnabled || file.extractedPrintTime) && (
          <div className="text-sm text-pf-text-secondary bg-pf-bg-2 p-3 rounded-lg">
            <div className="font-medium mb-1">Print details:</div>
            {file.totalLayers != null && (
              <div>- Layers: {file.totalLayers.toLocaleString()}{file.extractedLayerHeight ? ` @ ${file.extractedLayerHeight}mm` : ''}{file.firstLayerHeight ? ` (first: ${file.firstLayerHeight}mm)` : ''}</div>
            )}
            {file.objectDimensionX != null && file.objectDimensionY != null && (
              <div>- Dimensions: {file.objectDimensionX} × {file.objectDimensionY} × {file.objectDimensionZ ?? '?'} mm</div>
            )}
            {file.supportEnabled && (
              <div className="text-pf-warning">- ⚠ Support material enabled (extra filament + post-processing)</div>
            )}
            {file.toolChangesCount != null && file.toolChangesCount > 0 && (
              <div>- Tool changes: {file.toolChangesCount}</div>
            )}
            {file.objectCount != null && file.objectCount > 1 && (
              <div>- Objects on plate: {file.objectCount}</div>
            )}
          </div>
        )}
      </fieldset>
      {requestCheck && (
        <div className="mt-4">
          <EnqueueRequestCheck
            requestId={requestCheck.requestId}
            fileName={file.name}
            printerName={requestCheck.printerName}
            onFound={handleRequestFound}
          />
        </div>
      )}
    </Modal>
  );
}

/**
 * React 19 wrapper with Suspense boundary for printer list loading.
 * Model and nozzle filtering is done server-side; material is advisory and never excludes printers.
 */
export const QueueGcodeModal: React.FC<Props> = ({ file, isOpen, onClose }) => {
  // Extract all filter criteria from the file
  const requiredModel = file?.extractedPrinterModel || file?.extractedPrinterModelName;
  const requiredNozzle = file?.extractedNozzleDiameter;
  const requiredMaterial = file?.extractedMaterial;
  
  // Memoize the printer promise - re-fetch when any filter criteria changes
  // Pass all criteria to server for filtering (consistent with auto-assign logic)
  const printerPromise = useMemo(
    () => fetchPrinters(requiredModel || undefined, requiredNozzle, requiredMaterial || undefined), 
    [requiredModel, requiredNozzle, requiredMaterial]
  );

  if (!isOpen || !file) return null;

  return (
    <Suspense fallback={
      <Modal
        isOpen={isOpen}
        onClose={() => onClose(false)}
        title="Queue G-code for Printing"
      >
        <div className="flex items-center justify-center py-8">
          <div className="text-center">
            <Spinner size="lg" className="mx-auto mb-2" />
            <p className="text-pf-text-secondary">Loading compatible printers...</p>
          </div>
        </div>
      </Modal>
    }>
      <QueueGcodeModalInner 
        file={file}
        printerPromise={printerPromise}
        isOpen={isOpen}
        onClose={onClose}
      />
    </Suspense>
  );
};
