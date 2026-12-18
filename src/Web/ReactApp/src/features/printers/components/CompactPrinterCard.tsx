import { memo, useEffect, useRef, useState } from 'react';
import { Link } from 'react-router';
import { Camera, Zap } from 'lucide-react';
import clsx from 'clsx';
import { toast } from 'sonner';
import { PrinterImage } from '@/common/components/PrinterImage';
import { Button } from '@/common/components/ui';
import { useAuth } from '@/features/auth/hooks/useAuth';
import { useStuckDispatchClaim } from '@/features/queue/hooks/useDispatchReconciliation';
import { useAutoDispatchStatus, useSetAutoDispatchEnabled } from '../hooks/useAutoDispatch';
import { useBedClearReadyFlow } from '../hooks/useBedClearReadyFlow';
import { StartCheckStatus } from '@/features/queue/components/StartCheckStatus';
import { useClock } from '../hooks/useClock';
import { useFailureDetectionAlert } from '../hooks/useFailureDetectionAlert';
import { useFailureDetectionPollingEnabled } from '../hooks/useFailureDetectionPolling';
import { usePrinterFailureDetectionStatus } from '../hooks/usePrinterFailureDetectionStatus';
import { usePrinterMenuActions } from '../hooks/usePrinterMenuActions';
import { useQueueSummaryFromFleet } from '../hooks/useQueueSummariesFleet';
import { areCompactPrinterCardPropsEqual, type CompactPrinterCardMemoProps } from '../utils/compactPrinterCardMemo';
import { formatClockTime, formatEta, formatTimeLeft, getBedClearJobProgress, getProgressPercent, getReportedLayers, getSecondsLeft } from '../utils/printJobFormat';
import { getPrinterCardState } from '../utils/printerCardState';
import { getOtherNozzleTemperatures, getPrinterTemperatureTelemetry, getTemperaturePlaceholders } from '../utils/printerTemperatureTelemetry';
import { DispatchRecoveryControl } from './DispatchRecoveryBanner';
import { FailureDetectionMonitoringBadge } from './FailureDetectionMonitoringBadge';
import { FilamentOverrideModal } from './FilamentOverrideModal';
import { PrinterCameraPreview } from './PrinterCameraPreview';
import { PrinterFilamentSummary } from './PrinterFilamentSummary';
import { PrinterJobThumbnail } from './PrinterJobThumbnail';
import { PrinterOverflowMenu } from './PrinterOverflowMenu';
import { PrinterTroubleshootingModal } from './PrinterTroubleshootingButton';
import { TemperatureArcGauge } from './TemperatureArcGauge';

type Slot = 'resolve' | 'service' | 'troubleshoot' | 'review' | 'bed' | 'filament';
const actionLabels = { service: 'Return to service', troubleshoot: 'Troubleshoot', review: 'Review detection', bed: 'Mark bed clear' };

export const CompactPrinterCard = memo(function CompactPrinterCard({
  printer, backendCapabilities, onOpenFocus, onEdit, onToggleEnabled,
}: CompactPrinterCardMemoProps) {
  const { hasPermission } = useAuth();
  const canConfirmBed = hasPermission('queue', 'acknowledge-bed-clear') && hasPermission('queue', 'start');
  const canChangeDispatch = hasPermission('dispatch-settings', 'manage');
  const { data: dispatch } = useAutoDispatchStatus(printer.id);
  const setDispatch = useSetAutoDispatchEnabled();
  const claim = useStuckDispatchClaim(printer.id, dispatch?.state);
  const { data: queue } = useQueueSummaryFromFleet(printer.id);
  const { event, recentEvents } = useFailureDetectionAlert(printer.id);
  const polling = useFailureDetectionPollingEnabled();
  const { printerStatus: monitoring } = usePrinterFailureDetectionStatus(printer.id, polling);
  const menu = usePrinterMenuActions({ printer, backendCapabilities, onEdit, onToggleEnabled });
  const [camera, setCamera] = useState(false);
  const [review, setReview] = useState(false);
  const [troubleshoot, setTroubleshoot] = useState(false);
  const state = getPrinterCardState({ state: printer.state, isOnline: printer.isOnline, isEnabled: printer.isEnabled, autoDispatchStatus: dispatch });
  const offline = state.kind === 'offline';
  const disabled = state.kind === 'out-of-service';
  const live = !offline && !disabled;
  const printing = state.kind === 'printing';
  const complete = state.kind === 'pending-ready';
  const activelyPrinting = live && printer.state?.toLowerCase() === 'printing';
  const effectiveMonitoring = !activelyPrinting && monitoring?.state === 'monitoring' ? undefined : monitoring;
  const now = useClock(live);
  const gauges = live ? getPrinterTemperatureTelemetry(printer, now) : getTemperaturePlaceholders(printer);
  const otherNozzles = live && !camera ? getOtherNozzleTemperatures(printer, now) : [];
  const progress = complete ? getBedClearJobProgress(printer.state, printer.progress) : printing ? getProgressPercent(printer.progress) : null;
  const layers = printing ? getReportedLayers(printer.currentLayer, printer.totalLayers) : null;
  const position = [layers && `Layer ${layers.current}/${layers.total}`, progress !== null && `${Math.round(progress)}%`].filter(Boolean).join(' · ');
  const seconds = printing ? getSecondsLeft(printer.printTimeLeftSeconds, printer.estimatedCompletionTimeUtc, now) : null;
  const left = seconds !== null ? formatTimeLeft(seconds) : null;
  const eta = printing ? formatEta(printer.estimatedCompletionTimeUtc, seconds, now) : null;
  const disconnected = offline ? formatClockTime(printer.lastDisconnectedUtc, now) : null;
  const file = printer.fileName || printer.jobName;
  const queueCount = (queue?.printingCount ?? 0) + (queue?.queuedCount ?? 0);
  const title = printing || complete ? file || 'File name unavailable'
    : disabled ? 'Out of service' : offline ? 'Live status unavailable' : state.isFault ? state.label : 'No active print';
  const ended = /^completed?$/i.test(printer.state ?? '') ? 'Print complete' : /^cancell?ed$/i.test(printer.state ?? '') ? 'Print cancelled' : null;
  const subtitle = printing ? position : complete ? [ended, position].filter(Boolean).join(' · ')
    : disabled ? 'Deliberately removed from fleet work' : offline ? file && `Last known: ${file}`
    : state.isFault ? 'Printer needs attention' : state.label === 'Idle' || state.label === 'Ready' ? 'Ready for the next job' : state.label;
  const detail = disabled ? 'Not monitored' : offline ? disconnected && `Offline since ${disconnected}`
    : complete ? `Bed not cleared${dispatch?.queueDepth ? ` · ${dispatch.queueDepth} queued` : ''}` : null;
  const cameraAvailable = live && !!(printer.cameraStreamUrl || printer.cameraSnapshotUrl);
  const slot: Slot = claim ? 'resolve' : disabled ? 'service' : offline || state.isFault ? 'troubleshoot'
    : event || monitoring?.state === 'misconfigured' ? 'review' : complete ? 'bed' : 'filament';
  if (troubleshoot && slot !== 'troubleshoot') setTroubleshoot(false);
  const [held, setHeld] = useState<Slot | null>(null);
  const dwell = useRef({ pointer: false, focus: false });
  const shown = held ?? slot;
  const ready = useBedClearReadyFlow(
    printer.id, canConfirmBed && shown === 'bed' && slot === 'bed' ? dispatch : undefined, canConfirmBed,
    { view: 'compact', printer },
  );
  const check = dispatch && ready.checkFor?.(dispatch);
  // Consent that closes because the bed action ended also removes the button that opened it;
  // keep keyboard focus in this card's action area rather than the page.
  const footer = useRef<HTMLDivElement>(null);
  const consentOpen = canConfirmBed && !!ready.challenge;
  const consentWasOpen = useRef(false);
  useEffect(() => {
    const closed = consentWasOpen.current && !consentOpen;
    consentWasOpen.current = consentOpen;
    if (!closed) return;
    const frame = requestAnimationFrame(() => {
      const active = document.activeElement;
      if (!active || active === document.body || active.matches(':disabled')) footer.current?.focus({ preventScroll: true });
    });
    return () => cancelAnimationFrame(frame);
  }, [consentOpen]);
  const frozen = shown !== slot ? `Printer status changed to ${state.label}. Leave this action to update it.` : undefined;
  function hold(source: 'pointer' | 'focus', active: boolean) {
    dwell.current[source] = active;
    if (active) setHeld(old => old ?? slot);
    else if (!dwell.current.pointer && !dwell.current.focus) setHeld(null);
  }
  async function toggleDispatch() {
    if (!live || !canChangeDispatch || setDispatch.isPending || !dispatch?.dispatchStateETag || !dispatch.printerETag) return;
    try {
      await setDispatch.mutateAsync({ printerId: printer.id, enabled: !dispatch.enabled,
        dispatchStateETag: dispatch.dispatchStateETag, printerETag: dispatch.printerETag });
      toast.success(dispatch.enabled ? 'Auto-dispatch disabled' : 'Auto-dispatch enabled');
    } catch { toast.error('Failed to toggle auto-dispatch'); }
  }
  function invokeAction() {
    if (frozen) return;
    if (shown === 'service') void menu.toggleService?.();
    if (shown === 'troubleshoot') setTroubleshoot(true);
    if (shown === 'review') setReview(true);
    if (shown === 'bed' && canConfirmBed && dispatch) void ready.confirmReady(dispatch, printer.name).catch(() => { /* Mutation reports the typed error. */ });
  }
  const cameraReadout = live ? [
    position, left, ...gauges.filter(g => g.kind !== 'Chamber' && g.current !== null && g.state !== 'stale')
      .map(g => `${g.label} ${Math.round(g.current!)}°`),
  ].filter(Boolean).join(' · ') : '';
  return (
    <article data-pf-card data-card-state={state.kind} className={clsx(
      'relative grid h-[292px] w-full min-w-0 grid-rows-[48px_minmax(0,1fr)_56px] rounded-lg border bg-pf-card shadow-sm',
      offline ? 'border-pf-warning/60' : disabled ? 'border-dashed border-pf-border-strong' : 'border-pf-border',
    )}>
      <header className={clsx('flex min-w-0 items-center gap-0.5 rounded-t-lg pr-1', state.headerClassName)}>
        <Link to={`/printers/${printer.id}/focus`} state={{ fromFleet: true }}
          data-focus-link-for={printer.id} aria-label={`${printer.name}, ${state.label}. Open printer`}
          onClick={e => { if (!e.metaKey && !e.ctrlKey && !e.shiftKey && !e.altKey && e.button === 0) onOpenFocus?.(printer.id); }}
          className="group flex h-full min-w-0 flex-1 items-center gap-1 rounded-tl-lg pl-3 pr-1 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-pf-accent">
          <span title={printer.name} className="truncate font-bebas text-lg font-bold uppercase tracking-wide group-hover:underline">{printer.name}</span>
          <span className="shrink-0 rounded-sm border border-current/20 bg-pf-bg-1/65 px-1.5 py-0.5 text-xs font-medium">
            <span aria-hidden="true">{state.glyph} </span>{state.label}
          </span>
        </Link>
        <FailureDetectionMonitoringBadge enabled={!!(printer.obicoEnabled || printer.printGuardEnabled)} status={effectiveMonitoring} isPrinting={activelyPrinting}
          printerId={printer.id} printerName={printer.name} recentEvents={recentEvents} alwaysVisible size="touch" detailsOpen={review} onDetailsOpenChange={setReview} />
        <PrinterOverflowMenu printerId={printer.id} printerName={printer.name} items={menu.items} />
      </header>
      {camera ? (
        <PrinterCameraPreview printerId={printer.id} printerName={printer.name} density="compact" className="h-full min-h-0"
          cameraStreamUrl={cameraAvailable ? printer.cameraStreamUrl : undefined} cameraSnapshotUrl={cameraAvailable ? printer.cameraSnapshotUrl : undefined}
          cameraAccessMode={printer.cameraAccessMode} cameraStreamFormat={printer.cameraStreamFormat} cameraSnapshotStrategy={printer.cameraSnapshotStrategy}
          isPrinting={printing} overlay={cameraReadout ? <span className="rounded bg-black/80 px-2 py-1 text-xs font-semibold text-white">{cameraReadout}</span> : undefined} />
      ) : (
        <div className="grid min-h-0 grid-rows-[80px_1fr] gap-1 px-3 pt-2 pb-1">
          <div className="flex min-w-0 items-center gap-3">
            <div className="size-20 shrink-0 rounded-md bg-pf-bg-2" data-testid="compact-printer-image">
              {printing || complete ? <PrinterJobThumbnail printer={printer} /> :
                <PrinterImage key={`${printer.manufacturerName}|${printer.modelName}`} manufacturerName={printer.manufacturerName} modelName={printer.modelName} motionType={printer.motionType} alt="" className="size-full object-contain p-1.5" />}
            </div>
            <div className="min-w-0 flex-1 leading-tight">
              <p className="truncate text-sm font-semibold" title={title}>{title}</p>
              {subtitle && <p className="truncate text-xs" title={subtitle}>{subtitle}</p>}
              {left && <span className="mr-2 text-[13px] font-semibold tabular-nums">{left}</span>}
              {eta && <span className="inline-block text-xs text-pf-text-secondary">{eta}</span>}
              {detail && <p className="truncate text-xs text-pf-text-secondary" title={detail}>{detail}</p>}
              {queueCount > 1 && !complete && <p className="text-xs text-pf-text-secondary">{queue?.printingPosition ?? 1} of {queueCount}</p>}
              <div data-pf-progress-track className="mt-1 h-1 overflow-hidden rounded-full bg-pf-bg-2">
                {progress !== null && <div role="progressbar" aria-label="Print progress" aria-valuenow={progress} aria-valuemin={0} aria-valuemax={100}
                  className="h-full bg-pf-accent" style={{ width: `${progress}%` }} />}
              </div>
            </div>
          </div>
          <div className="flex min-w-0 flex-col justify-center border-t border-pf-border">
            <div className="grid auto-cols-fr grid-flow-col items-center">
              {gauges.map(g => <TemperatureArcGauge key={g.id} telemetry={g} now={now} size={otherNozzles.length ? 'dense' : 'card'} unavailableLabel={disabled ? 'not monitored' : undefined} />)}
              {!gauges.length && <span className="text-center text-xs text-pf-text-secondary">No temperature data reported</span>}
            </div>
            {otherNozzles.length > 0 && (
              <ul aria-label="Additional nozzle readings" className="mt-0.5 flex min-w-0 gap-1 overflow-x-auto [scrollbar-width:thin]">
                {otherNozzles.map(g => <TemperatureArcGauge key={g.id} telemetry={g} now={now} size="chip" />)}
              </ul>
            )}
          </div>
        </div>
      )}
      <footer className="flex min-w-0 items-center gap-1 border-t border-pf-border px-2">
        <div ref={footer} className="min-w-0 flex-1" role="group" tabIndex={-1} data-start-check-focus aria-label={`${printer.name} next action`}
          onPointerEnter={() => hold('pointer', true)} onPointerLeave={() => hold('pointer', false)}
          onFocusCapture={() => hold('focus', true)} onBlurCapture={e => { if (!e.currentTarget.contains(e.relatedTarget)) hold('focus', false); }}>
          <DispatchRecoveryControl printerId={printer.id} printerName={printer.name} claim={claim} variant="slot" showAction={shown === 'resolve'} frozenReason={shown === 'resolve' ? frozen : undefined} />
          {shown === 'bed' && check ? <StartCheckStatus printerName={printer.name} compact {...check} />
            : shown === 'filament' ? <PrinterFilamentSummary printer={printer} /> : shown !== 'resolve' && (
            <Button size="sm" variant={shown === 'bed' ? 'success' : 'secondary'} className="min-h-11 max-w-full" explainedDisabled
              disabled={!!frozen || (shown === 'service' && (!menu.toggleService || menu.servicePending)) ||
                (shown === 'bed' && (!canConfirmBed || !dispatch || ready.confirmation.isPending || ready.markBedClear.isPending))}
              title={frozen ?? (shown === 'service' && !menu.toggleService ? 'Printer administrator permission required'
                : shown === 'bed' && !canConfirmBed ? 'Bed-clear acknowledgement and start permissions required' : undefined)}
              aria-haspopup={shown === 'troubleshoot' || shown === 'review' ? 'dialog' : undefined}
              aria-expanded={shown === 'troubleshoot' ? troubleshoot : shown === 'review' ? review : undefined}
              aria-describedby={frozen ? `${printer.id}-slot-status` : undefined} onClick={invokeAction}>{actionLabels[shown]}</Button>
          )}
          <span className="sr-only" role="status" id={`${printer.id}-slot-status`}>{frozen}</span>
        </div>
        <Button size="sm" variant="ghost" className="size-11 shrink-0 p-0" disabled={!camera && !cameraAvailable} explainedDisabled
          title={camera || cameraAvailable ? undefined : !live ? 'No live camera while printer is unavailable' : 'No linked camera configured'}
          onClick={() => setCamera(v => !v)} aria-label={camera ? 'Hide camera preview' : 'Show camera preview'} aria-pressed={camera}
          iconCenter={<Camera className="size-4" />} />
        <Button size="sm" variant="ghost" className={clsx('size-11 shrink-0 p-0', live && dispatch?.enabled && 'text-pf-accent')}
          onClick={toggleDispatch} disabled={!live || !canChangeDispatch || setDispatch.isPending || !dispatch?.dispatchStateETag || !dispatch.printerETag} explainedDisabled
          title={!live ? `Auto-dispatch unavailable while ${offline ? 'offline' : 'out of service'}` : !canChangeDispatch ? 'Dispatch settings permission required' : !dispatch?.dispatchStateETag || !dispatch.printerETag ? 'Waiting for auto-dispatch status' : undefined}
          aria-label={`Toggle auto-dispatch for ${printer.name}`} aria-pressed={dispatch?.enabled ?? false} iconCenter={<Zap className="size-4" fill={live && dispatch?.enabled ? 'currentColor' : 'none'} />} />
      </footer>
      {menu.dialogs}
      <PrinterTroubleshootingModal printer={printer} isOpen={troubleshoot} onClose={() => setTroubleshoot(false)} />
      <FilamentOverrideModal isOpen={consentOpen} filamentCheck={ready.challenge?.result.filamentCheck ?? null}
        isPending={ready.confirmation.isPending} onCancel={ready.cancelFilamentOverride}
        onConfirm={() => { if (canConfirmBed) void ready.confirmFilamentOverride().catch(() => { /* Mutation reports the typed error. */ }); }} />
    </article>
  );
}, areCompactPrinterCardPropsEqual);
