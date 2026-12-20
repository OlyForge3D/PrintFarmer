import { useEffect, useRef, useState } from 'react';
import { ArrowLeft, ChevronDown } from 'lucide-react';
import { EmergencyStopIcon } from '@/common/components/icons/MdiIcons';
import { Button } from '@/common/components/ui';
import { useIsMobileBreakpoint } from '@/common/hooks/useMediaQuery';
import type { PrinterDisplay } from '@/common/hooks/usePrinterDisplay';
import { useAuth } from '@/features/auth/hooks/useAuth';
import { useStuckDispatchClaim } from '@/features/queue/hooks/useDispatchReconciliation';
import { usePrinterControls } from '@/features/printers/hooks/use-printer-controls';
import { useAutoDispatchStatus } from '@/features/printers/hooks/useAutoDispatch';
import { useClock } from '@/features/printers/hooks/useClock';
import { useFailureDetectionAlert } from '@/features/printers/hooks/useFailureDetectionAlert';
import { useFailureDetectionPollingEnabled } from '@/features/printers/hooks/useFailureDetectionPolling';
import { usePrinterFailureDetectionStatus } from '@/features/printers/hooks/usePrinterFailureDetectionStatus';
import { usePrinterMenuActions } from '@/features/printers/hooks/usePrinterMenuActions';
import type { PrinterTemperatureHistory } from '@/features/printers/hooks/usePrinterTemperatureHistory';
import { formatClockTime } from '@/features/printers/utils/printJobFormat';
import { getPrinterCardState } from '@/features/printers/utils/printerCardState';
import { canEmergencyStop, canExcludeObject, getPrinterSupport } from '@/features/printers/utils/printerSupport';
import type { Printer, PrinterBackendCapabilitiesDto } from '@/types/api';
import { BedClearBanner } from './BedClearBanner';
import { CancelPrintConfirmation } from './CancelPrintConfirmation';
import { DispatchRecoveryControl } from './DispatchRecoveryBanner';
import { FailureDetectionMonitoringBadge } from './FailureDetectionMonitoringBadge';
import { FailureDetectionMonitoringSummary } from './FailureDetectionMonitoringSummary';
import { FocusMedia } from './FocusMedia';
import { SkipObjectEntry } from './skip-object/SkipObjectEntry';
import { FocusJob, FocusTemperatures } from './FocusTelemetry';
import { MovementControlSection } from './MovementControlSection';
import { PrinterOverflowMenu } from './PrinterOverflowMenu';
import { PrinterTroubleshootingModal } from './PrinterTroubleshootingButton';
import './PrinterFocusView.css';

export interface PrinterFocusViewProps {
  printer: PrinterDisplay;
  backendCapabilities?: PrinterBackendCapabilitiesDto;
  onBack: () => void;
  onEdit?: (printer: Printer) => void;
  onToggleEnabled?: (printer: Printer) => void | Promise<void>;
  /** Map returned by usePrinterTemperatureHistory(unfilteredPrinterDisplays, printer.id). */
  history: PrinterTemperatureHistory;
}

export function PrinterFocusView(props: PrinterFocusViewProps) {
  // Dialogs, including unconfirmed commands, never migrate to another printer.
  return <FocusPage key={props.printer.id} {...props} />;
}

function FocusPage({ printer, backendCapabilities, history, onBack, onEdit, onToggleEnabled }: PrinterFocusViewProps) {
  const { hasPermission } = useAuth();
  const canStart = hasPermission('queue', 'start');
  const canCancelDispatch = hasPermission('queue', 'cancel');
  const { data: dispatch } = useAutoDispatchStatus(printer.id);
  const claim = useStuckDispatchClaim(printer.id, dispatch?.state);
  const state = getPrinterCardState({
    state: printer.state, isOnline: printer.isOnline, isEnabled: printer.isEnabled, autoDispatchStatus: dispatch,
  });
  const offline = state.kind === 'offline';
  const outOfService = state.kind === 'out-of-service';
  const live = !offline && !outOfService;
  const isPrinting = live && printer.state?.toLowerCase() === 'printing';
  const isActive = isPrinting || state.isPaused;
  const starting = dispatch?.state === 'Starting' || state.label === 'Starting';
  const ready = state.kind === 'idle' && ['Idle', 'Ready', 'Complete', 'Completed', 'Cancelled'].includes(state.label) && !starting;
  const now = useClock(true);
  const disconnected = offline ? formatClockTime(printer.lastDisconnectedUtc, now) : null;
  const small = useIsMobileBreakpoint();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => { heading.current?.focus({ preventScroll: true }); }, []);

  const menu = usePrinterMenuActions({
    printer, backendCapabilities,
    onEdit: hasPermission('printers', 'update') ? onEdit : undefined,
    onToggleEnabled: hasPermission('printers', 'admin') ? onToggleEnabled : undefined,
  });
  const menuButton = <PrinterOverflowMenu printerId={printer.id} printerName={printer.name} items={menu.items} />;
  const files = menu.items.find(item => item.id === 'files');
  const fileReason = !canStart ? 'Queue start permission required.'
    : !backendCapabilities ? 'Waiting for printer capabilities.'
    : !backendCapabilities.supportsStartPrint || !files || files.disabled ? 'File printing is not available on this printer.' : undefined;
  const controls = usePrinterControls(printer, backendCapabilities);
  const actions = controls.actionBarProps;
  const pauseOrResume = actions.isPaused ? 'Resume' : 'Pause';
  const supportsCommands = backendCapabilities?.supportsControlOperations === true;
  // Service and dispatch banners can supersede the card state, not a live print.
  const showPrintControls = (!claim && state.kind === 'printing')
    || (printer.isOnline && (printer.state?.toLowerCase() === 'printing' || actions.isPaused));
  const [moveOpen, setMoveOpen] = useState(false);
  const [troubleshoot, setTroubleshoot] = useState(false);
  const [detailsOpen, setDetailsOpen] = useState(false);
  const { recentEvents } = useFailureDetectionAlert(printer.id);
  const polling = useFailureDetectionPollingEnabled();
  const { printerStatus } = usePrinterFailureDetectionStatus(printer.id, polling);
  // A lagging "monitoring" poll must not claim an idle/disconnected printer is guarded.
  const monitoring = !isPrinting && printerStatus?.state === 'monitoring' ? undefined : printerStatus;
  const detectionEnabled = !!(printer.obicoEnabled || printer.printGuardEnabled);
  const support = getPrinterSupport(backendCapabilities, { supportsControlOperations: false });
  const skipAllowed = canExcludeObject({
    isOnline: printer.isOnline, isEnabled: printer.isEnabled, isPrinting, isPaused: state.isPaused,
    support,
  });
  // Service status is not a physical interlock. Unlike the combined sidebar
  // stop/restart pad, this control has exactly one meaning in every state.
  const stopAllowed = canEmergencyStop({ isOnline: printer.isOnline, support }) && !actions.emergencyStopPending;
  const stopReason = !printer.isOnline ? 'Printer is offline.'
    : !backendCapabilities ? 'Waiting for printer capabilities.' : !support.supportsControlOperations ? 'Printer does not support control operations.'
    : actions.emergencyStopPending ? 'An Emergency Stop request is pending.' : undefined;
  const showMove = !claim && !starting && (ready || isActive);
  const canTroubleshoot = !claim && !outOfService && (offline || state.isFault);
  const bedClearStatus = !claim && !outOfService && !canTroubleshoot && state.kind === 'pending-ready' ? dispatch : undefined;
  if (troubleshoot && !canTroubleshoot) setTroubleshoot(false);
  const jobKey = JSON.stringify([printer.id, printer.fileName, printer.jobName]);
  // The shared hook already invalidates consent on printer/job/capability changes.
  if (!supportsCommands && controls.cancelConfirmation.isOpen) {
    controls.cancelConfirmation.onClose();
  }

  return (
    <article aria-labelledby="printer-focus-heading" className="pf-focus rounded-lg border border-pf-border bg-pf-bg-0 text-pf-text-primary">
      <header className="pf-focus-header">
        <div className="pf-focus-backrow">
          <Button type="button" className="pf-focus-back min-h-11" variant="secondary" onClick={onBack}
            aria-label="Back to Fleet" iconLeft={<ArrowLeft className="size-4" />}>
            {small ? 'Fleet' : 'Back to Fleet'}
          </Button>
          <nav aria-label="Breadcrumb" className="pf-focus-breadcrumb min-w-0 truncate text-sm text-pf-text-secondary">
            Printers <span aria-hidden="true">/</span> <span aria-current="page" className="text-pf-text-primary">{printer.name}</span>
          </nav>
        </div>
        <div className="pf-focus-idrow">
          <h1 ref={heading} id="printer-focus-heading" tabIndex={-1} title={printer.name}
            className="pf-focus-title min-w-0 truncate text-3xl font-semibold focus:outline-hidden">{printer.name}</h1>
          <div className="pf-focus-identity flex min-w-0 flex-wrap items-center gap-x-3 gap-y-1">
            <span data-pf-radius="full" className={`rounded-full border border-pf-border px-2.5 py-0.5 text-sm font-medium ${state.headerClassName}`}>
              <span aria-hidden="true">{state.glyph} </span>{state.label}
            </span>
            <span className="break-all text-sm text-pf-text-secondary">{[printer.modelName, printer.ipAddress].filter(Boolean).join(' · ')}</span>
          </div>
          <div className="pf-focus-tools ml-auto flex shrink-0">
            <FailureDetectionMonitoringBadge alwaysVisible size="touch" printerId={printer.id} printerName={printer.name}
              enabled={live && detectionEnabled} isPrinting={isPrinting} status={monitoring} recentEvents={recentEvents}
              detailsOpen={detailsOpen} onDetailsOpenChange={setDetailsOpen} />
            {!small && menuButton}
          </div>
        </div>
      </header>

      <div className="pf-focus-columns">
        <FocusMedia printer={printer} state={state} disconnected={disconnected} />

        <div className="pf-focus-telemetry pf-focus-column">
          <FocusJob printer={printer} state={state} now={now} />
          <FocusTemperatures printer={printer} state={state} now={now} samples={history[printer.id] ?? []} />
        </div>

        <div className="pf-focus-operations pf-focus-column">
          <h2 className="pf-focus-label pf-focus-controls-label">Controls</h2>
          <div className="pf-focus-primary" role="group" aria-label="Primary printer controls">
            <DispatchRecoveryControl printerId={printer.id} printerName={printer.name} claim={claim} />
            <BedClearBanner printerId={printer.id} printerName={printer.name} printerState={printer.state}
              autoDispatchStatus={bedClearStatus} canCancelDispatch={canCancelDispatch}
              canConfirmBedClear={canStart && hasPermission('queue', 'acknowledge-bed-clear')} />
            {!claim && !bedClearStatus && (
              outOfService ? (
                <Button type="button" variant="secondary" disabled={!menu.toggleService || menu.servicePending} explainedDisabled
                  className={showPrintControls ? 'pf-focus-service' : undefined}
                  title={!menu.toggleService ? 'Printer administrator permission required.' : undefined}
                  onClick={() => void menu.toggleService?.()}>Return to service</Button>
              ) : canTroubleshoot ? (
                <Button type="button" variant="secondary" aria-haspopup="dialog" aria-expanded={troubleshoot}
                  onClick={() => setTroubleshoot(true)}>Troubleshoot</Button>
              ) : ready ? (
                <Button type="button" variant="primary" aria-haspopup="dialog" disabled={!!fileReason} title={fileReason}
                  explainedDisabled onClick={files?.onSelect}>Print a file…</Button>
              ) : !showPrintControls && <p className="text-sm text-pf-text-secondary">{starting ? 'Waiting for start confirmation.' : 'No print controls available.'}</p>
            )}
            {showPrintControls && <>
              <Button type="button" variant="secondary"
                disabled={!supportsCommands || !actions.canPauseOrResume || actions.controlActionPending}
                onClick={() => void actions.onControlAction(actions.isPaused ? 'resume' : 'pause')}
                aria-label={`${pauseOrResume} print`}>
                {small ? pauseOrResume : `${pauseOrResume} print`}
              </Button>
              <Button type="button" variant="secondary" className="border-pf-error text-pf-error-text" aria-haspopup="dialog"
                disabled={!supportsCommands || !actions.canCancel}
                aria-label="Cancel print…" onClick={() => void actions.onControlAction('cancel')}>{small ? 'Cancel…' : 'Cancel print…'}</Button>
            </>}
            {actions.showEmergencyStop && <Button type="button" variant="danger" className="pf-focus-stop" disabled={!stopAllowed} explainedDisabled
              aria-label="Emergency Stop" title={stopReason ?? 'Emergency Stop'} aria-description={stopReason}
              iconLeft={small ? undefined : <EmergencyStopIcon className="size-4" />}
              onClick={() => { if (stopAllowed) void actions.onControlAction('stop'); }}>
              Emergency Stop
            </Button>}
            {!actions.showEmergencyStop && <p className="pf-focus-stop-note text-xs text-pf-text-secondary">
              {small ? 'No emergency stop on this printer.'
                : `This printer has no emergency stop. ${isActive ? 'Cancel the print or use' : 'Use'} the printer's power switch.`}
            </p>}
            {small && menuButton}
          </div>
          {!claim && isActive && <div className="pf-focus-extra">
            <SkipObjectEntry key={jobKey} printer={printer}
              blockedReason={!skipAllowed ? 'Object exclusion is not supported on this printer.' : undefined} />
          </div>}
          {showMove && <div className="pf-focus-extra">
            <Button type="button" variant="secondary" className="min-h-11 w-full justify-start" aria-expanded={moveOpen}
              aria-controls="printer-focus-motion" onClick={() => setMoveOpen(open => !open)}
              iconLeft={<ChevronDown className={`size-4 ${moveOpen ? '' : '-rotate-90'}`} />}>Move axes</Button>
            <div id="printer-focus-motion" hidden={!moveOpen} className="mt-2">
              {moveOpen && (backendCapabilities ? (
                <MovementControlSection {...controls.movementProps} layout="sidebar" printerX={printer.x} printerY={printer.y} printerZ={printer.z} />
              ) : <p className="text-sm text-pf-text-secondary">Waiting for printer capabilities.</p>)}
            </div>
          </div>}
          <section aria-label="Failure detection advisory" className="pf-focus-advisory rounded-lg border border-pf-border bg-pf-bg-1 p-3">
            <h2 className="mb-1 text-sm font-semibold">Failure detection (advisory)</h2>
            {!live ? <p className="text-sm">No live monitoring status while {offline ? 'offline' : 'out of service'}.</p>
              : !detectionEnabled && !monitoring && !recentEvents.length ? <p className="text-sm">Failure detection is off.</p>
              : <FailureDetectionMonitoringSummary enabled={detectionEnabled} status={monitoring} recentEvents={recentEvents}
                variant="detailed" printerName={printer.name} />}
            <p className="my-2 text-xs text-pf-text-secondary">Alerts an operator; it does not control the printer.</p>
            <Button type="button" variant="secondary" size="sm" className="min-h-11" aria-haspopup="dialog"
              aria-expanded={detailsOpen} onClick={() => setDetailsOpen(true)}>Open details</Button>
          </section>
        </div>
      </div>
      {menu.dialogs}
      {supportsCommands && <CancelPrintConfirmation {...controls.cancelConfirmation} />}
      <PrinterTroubleshootingModal printer={printer} isOpen={troubleshoot} onClose={() => setTroubleshoot(false)} />
    </article>
  );
}
