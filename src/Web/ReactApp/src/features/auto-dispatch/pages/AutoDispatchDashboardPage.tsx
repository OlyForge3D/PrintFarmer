import { useState, useMemo, useEffect, useEffectEvent, useId, useRef } from 'react';
import { PageTemplate } from '@/common/components/PageTemplate';
import { getErrorMessage } from '@/common/utils/apiErrors';
import { Spinner, Button, Toggle, Tooltip, Select, Toolbar } from '@/common/components/ui';
import { PlayIcon, CheckIcon, SkipForwardIcon, StopIcon, CheckCircleIcon } from '@/common/components/icons/MdiIcons';
import { Zap, Activity, AlertTriangle, Power, Pause, Layers, Check, X } from 'lucide-react';
import {
  GLOBAL_STATUS_STALE_TIME_MS,
  useAutoDispatchGlobalStatus,
  useAutoDispatchReadyFlow,
  useSkipNextJob,
  useCancelAutoDispatch,
  useSetAutoDispatchEnabled,
  useSetAllAutoDispatchEnabled,
  usePreClearBed,
} from '@/features/printers/hooks/useAutoDispatch';
import type { AutoDispatchDetailedStatus, AutoDispatchStatus } from '@/types/api';
import clsx from 'clsx';
import { FilamentOverrideModal } from '@/features/printers/components/FilamentOverrideModal';
import { StartCheckStatus, type StartCheckState } from '@/features/queue/components/StartCheckStatus';
import { useAdminHubParent } from '@/features/admin/utils/adminHubParentState';
import { useAuth } from '@/features/auth/hooks/useAuth';

/* ── Dashboard styles ───────────────────────────────────────────────── */
const COMMAND_CENTER_STYLES = `
.ad-positive {
  color: color-mix(in srgb, var(--pf-success) 80%, var(--pf-text-primary));
}
.ad-mark-ready {
  --pf-button-success-bg: var(--pf-success);
  --pf-button-success-border: var(--pf-success);
  --pf-button-success-text: var(--pf-bg-1);
  --pf-button-success-hover: color-mix(in srgb, var(--pf-success) 85%, var(--pf-text-primary));
}
.ad-action[data-pf-variant="secondary"], .ad-sort {
  border-color: var(--pf-text-tertiary);
}
.ad-action:is(:disabled, [aria-disabled="true"]) {
  opacity: 1;
  background: var(--pf-bg-2);
  color: var(--pf-text-secondary);
  border: 1px dashed currentColor;
}
@keyframes ad-pulse-glow {
  0%, 100% { opacity: 0.6; }
  50% { opacity: 1; }
}
@keyframes ad-scan-line {
  0% { transform: translateX(-100%); }
  100% { transform: translateX(200%); }
}
@keyframes ad-gate-fill {
  from { transform: scaleX(0); }
  to { transform: scaleX(1); }
}
@keyframes ad-beacon {
  0%, 100% { box-shadow: 0 0 0 0 currentColor; }
  50% { box-shadow: 0 0 8px 2px currentColor; }
}
@keyframes ad-float-in {
  from { opacity: 0; transform: translateY(6px); }
  to { opacity: 1; transform: translateY(0); }
}
.ad-animate-in { animation: ad-float-in 0.35s ease-out both; }
.ad-pulse-glow { animation: ad-pulse-glow 2s ease-in-out infinite; }
.ad-scan-line { animation: ad-scan-line 3s ease-in-out infinite; }
.ad-gate-fill { animation: ad-gate-fill 0.6s ease-out both; transform-origin: left; }
.ad-beacon { animation: ad-beacon 2s ease-in-out infinite; }
`;

type AutoDispatchStateFilter = 'all' | 'queued' | 'pendingReady' | 'printing' | 'ready' | 'disabled' | 'idle';
type AutoDispatchSortMode = 'state' | 'name';

function isDispatchReady(printer: AutoDispatchStatus): boolean {
  return !!printer.isReady || !!printer.bedPreConfirmed;
}

function matchesFilter(p: AutoDispatchStatus, stateFilter: AutoDispatchStateFilter) {
  const isPrinting = !!p.currentJobName;
  const isPendingReady = p.state === 'PendingReady';
  const isReady = isDispatchReady(p);
  if (stateFilter === 'queued') return p.queueDepth > 0;
  if (stateFilter === 'disabled') return !p.enabled;
  if (stateFilter === 'printing') return p.enabled && isPrinting;
  if (stateFilter === 'pendingReady') return p.enabled && isPendingReady;
  if (stateFilter === 'ready') return p.enabled && isReady && !isPrinting;
  if (stateFilter === 'idle') return p.enabled && !isPrinting && !isPendingReady && !isReady;
  return true;
}

function offersReady(printer: AutoDispatchStatus, canConfirmCalibration: boolean) {
  return (printer.nextJobKind !== 'FilamentCalibration' || canConfirmCalibration) &&
    printer.state === 'PendingReady' && !printer.currentJobName && printer.enabled && !printer.isReady;
}

function getAutoDispatchStatePriority(printer: AutoDispatchDetailedStatus): number {
  if (!printer.enabled) return 4;
  if (printer.state === 'PendingReady') return 0;
  if (printer.currentJobName) return 1;
  if (isDispatchReady(printer)) return 2;
  return 3;
}

/* ── Farm Status Summary ─────────────────────────────────────────────── */

interface FarmStats {
  total: number;
  printing: number;
  ready: number;
  pending: number;
  idle: number;
  disabled: number;
  totalQueued: number;
}

function computeFarmStats(printers: AutoDispatchDetailedStatus[]): FarmStats {
  const stats: FarmStats = { total: printers.length, printing: 0, ready: 0, pending: 0, idle: 0, disabled: 0, totalQueued: 0 };
  for (const p of printers) {
    stats.totalQueued += p.queueDepth;
    if (!p.enabled) { stats.disabled++; continue; }
    if (p.currentJobName) { stats.printing++; continue; }
    if (p.state === 'PendingReady') { stats.pending++; continue; }
    if (isDispatchReady(p)) { stats.ready++; continue; }
    stats.idle++;
  }
  return stats;
}

function FarmStatusBar({ stats, globalEnabled }: { stats: FarmStats; globalEnabled: boolean }) {
  const statCells: { label: string; value: number; color: string; icon: React.ReactNode }[] = [
    { label: 'Printing', value: stats.printing, color: 'text-pf-accent', icon: <Activity className="w-4 h-4" /> },
    { label: 'Ready', value: stats.ready, color: 'ad-positive', icon: <CheckCircleIcon className="w-4 h-4" /> },
    { label: 'Attention', value: stats.pending, color: 'text-pf-warning', icon: <AlertTriangle className="w-4 h-4" /> },
    { label: 'Idle', value: stats.idle, color: 'text-pf-text-secondary', icon: <Pause className="w-4 h-4" /> },
    { label: 'Dispatch off', value: stats.disabled, color: 'text-pf-text-secondary', icon: <Power className="w-4 h-4" /> },
    { label: 'Queued', value: stats.totalQueued, color: 'text-pf-accent-2', icon: <Layers className="w-4 h-4" /> },
  ];

  return (
    <div className="relative mb-6 rounded-lg border border-pf-border bg-pf-bg-1/40 backdrop-blur-sm overflow-hidden">
      {/* Subtle animated scan line across the top */}
      <div className="absolute top-0 left-0 right-0 h-[1px] overflow-hidden">
        <div className={clsx('h-full w-1/3 bg-gradient-to-r from-transparent via-pf-accent/40 to-transparent', globalEnabled && 'ad-scan-line')} />
      </div>

      <div className="px-5 py-4">
        {/* System status indicator */}
        <div className="flex items-center gap-2 mb-3">
          <div className={clsx(
            'w-2 h-2 rounded-full shrink-0',
            globalEnabled ? 'bg-pf-success ad-beacon' : 'bg-pf-text-secondary',
          )} aria-hidden="true" />
          <span className="text-[10px] font-bold uppercase tracking-[0.2em] text-pf-text-secondary">
            {globalEnabled ? 'Dispatch Active' : 'Dispatch Inactive'}
          </span>
          <span className="text-[10px] text-pf-text-secondary ml-auto tabular-nums">
            {stats.total} unit{stats.total !== 1 ? 's' : ''} registered
          </span>
        </div>

        {/* Stat cells grid */}
        <div className="grid grid-cols-3 sm:grid-cols-6 gap-3">
          {statCells.map((cell) => (
            <div key={cell.label} className="text-center">
              <div className={clsx('flex items-center justify-center gap-1.5 mb-1', cell.color)}>
                {cell.icon}
                <span className="text-2xl font-bebas leading-none tabular-nums tracking-wide">{cell.value}</span>
              </div>
              <span className="text-[10px] uppercase tracking-[0.1em] font-semibold text-pf-text-secondary">
                {cell.label}
              </span>
            </div>
          ))}
        </div>
      </div>
    </div>
  );
}

/* ── Main Dashboard Page ─────────────────────────────────────────────── */

export function AutoDispatchDashboardPage() {
  const adminHubParent = useAdminHubParent();
  const { data: status, dataUpdatedAt, isLoading, isFetching, error } = useAutoDispatchGlobalStatus();
  const { hasPermission } = useAuth();
  const canConfirmCalibration = hasPermission('queue', 'acknowledge-bed-clear') && hasPermission('queue', 'start');
  const canCancelDispatch = hasPermission('queue', 'cancel');
  const skipMutation = useSkipNextJob();
  const cancelMutation = useCancelAutoDispatch();
  const setEnabledMutation = useSetAutoDispatchEnabled();
  const setGlobalEnabledMutation = useSetAllAutoDispatchEnabled();
  const preClearMutation = usePreClearBed();

  const [stateFilter, setStateFilter] = useState<AutoDispatchStateFilter>('all');
  const [sortMode, setSortMode] = useState<AutoDispatchSortMode>(() => {
    const saved = localStorage.getItem('autoDispatchSortMode');
    if (saved === 'state' || saved === 'name') return saved;
    return 'state';
  });

  useEffect(() => {
    localStorage.setItem('autoDispatchSortMode', sortMode);
  }, [sortMode]);

  const filteredPrinters = useMemo(() => {
    let list = status?.printers ?? [];

    if (stateFilter !== 'all') {
      list = list.filter(p => matchesFilter(p, stateFilter));
    }

    const sorted = [...list];
    sorted.sort((a, b) => {
      if (sortMode === 'state') {
        const diff = getAutoDispatchStatePriority(a) - getAutoDispatchStatePriority(b);
        if (diff !== 0) return diff;
        const queueDepthDiff = b.queueDepth - a.queueDepth;
        if (queueDepthDiff !== 0) return queueDepthDiff;
        return (a.printerName ?? '').localeCompare(b.printerName ?? '');
      }
      return (a.printerName ?? '').localeCompare(b.printerName ?? '');
    });
    return sorted;
  }, [status?.printers, stateFilter, sortMode]);
  // Rows whose Mark Ready is offered; filament consent can only belong to one of them.
  const readyRows = useMemo(() => filteredPrinters.filter(printer => offersReady(printer, canConfirmCalibration)),
    [filteredPrinters, canConfirmCalibration]);
  const readyFlow = useAutoDispatchReadyFlow(
    undefined, !isLoading && !error ? readyRows : undefined,
    canConfirmCalibration,
    row => matchesFilter(row, stateFilter) && offersReady(row, canConfirmCalibration),
  );

  // Consent that closes because its printer's ready action went away also removes the control
  // that opened it; keep keyboard focus on that printer's actions, on the printers region when a
  // filter or removal took the row (or every printer) too, or on the error when a failed refresh
  // replaced the dashboard, rather than the page.
  const consentPrinterId = readyFlow.challenge?.status.printerId;
  const consentShownFor = useRef<string | undefined>(undefined);
  const pendingConsentFocus = useRef<{ printerId: string; dataUpdatedAt: number; expiresAt?: number } | null>(null);
  const printersRegion = useRef<HTMLElement>(null);
  const statusError = useRef<HTMLDivElement>(null);
  // Read when consent closes; a later status update must not cancel that close's focus frame.
  const statusRevision = useEffectEvent(() => dataUpdatedAt);
  // Only a refused or failed override leaves recovery to a later read; any other close ends with its frame.
  const failedOverrideFor = useRef<string | undefined>(undefined);
  useEffect(() => {
    const closedFor = consentShownFor.current;
    consentShownFor.current = consentPrinterId;
    if (consentPrinterId) failedOverrideFor.current = undefined;
    if (!closedFor || consentPrinterId) return;
    const pending = { printerId: closedFor, dataUpdatedAt: statusRevision() };
    pendingConsentFocus.current = pending;
    const frame = requestAnimationFrame(() => {
      if (failedOverrideFor.current !== closedFor && pendingConsentFocus.current === pending) {
        pendingConsentFocus.current = null;
      }
      const active = document.activeElement;
      if (active && active !== document.body && !active.matches(':disabled')) return;
      const actions = Array.from(document.querySelectorAll<HTMLElement>('[data-ready-actions]'))
        .find(group => group.dataset.readyActions === closedFor);
      (actions ?? printersRegion.current ?? statusError.current)?.focus({ preventScroll: true });
    });
    return () => cancelAnimationFrame(frame);
  }, [consentPrinterId]);

  useEffect(() => {
    const pending = pendingConsentFocus.current;
    if (!pending) return;
    // Let the refusal refresh finish, including read retries. An enabled answer may precede a
    // prompt correction, but later polls must not inherit focus recovery or extend its window.
    if (!isFetching) pending.expiresAt ??= Date.now() + GLOBAL_STATUS_STALE_TIME_MS;
    if (pending.expiresAt !== undefined && Date.now() >= pending.expiresAt) {
      pendingConsentFocus.current = null;
      return;
    }
    if (error) {
      pendingConsentFocus.current = null;
      if (document.activeElement === document.body || document.activeElement?.matches(':disabled')) {
        statusError.current?.focus({ preventScroll: true });
      }
      return;
    }
    if (dataUpdatedAt <= pending.dataUpdatedAt) return;
    const printer = status?.printers.find(row => row.printerId === pending.printerId);
    if (printer?.enabled) return;
    pendingConsentFocus.current = null;

    const actions = Array.from(document.querySelectorAll<HTMLElement>('[data-ready-actions]'))
      .find(group => group.dataset.readyActions === pending.printerId);
    if (!actions) {
      if (document.activeElement === document.body || document.activeElement?.matches(':disabled')) {
        (printersRegion.current ?? statusError.current)?.focus({ preventScroll: true });
      }
      return;
    }

    const active = document.activeElement;
    const activeActions = active instanceof HTMLElement ? active.closest<HTMLElement>('[data-ready-actions]') : null;
    if (active === document.body || active?.matches(':disabled') && activeActions === actions) {
      actions.focus({ preventScroll: true });
    }
  }, [consentPrinterId, dataUpdatedAt, status?.printers, isFetching, error]);

  useEffect(() => {
    const preserveOnlyForPrinterActions = (event: FocusEvent) => {
      const pending = pendingConsentFocus.current;
      if (!pending || !(event.target instanceof HTMLElement) || event.target === document.body) return;
      const actions = event.target.closest<HTMLElement>('[data-ready-actions]');
      const remainsInPrinterActions = actions?.dataset.readyActions === pending.printerId;
      if (!remainsInPrinterActions) pendingConsentFocus.current = null;
    };
    document.addEventListener('focusin', preserveOnlyForPrinterActions);
    return () => document.removeEventListener('focusin', preserveOnlyForPrinterActions);
  }, []);

  const farmStats = useMemo(() => computeFarmStats(status?.printers ?? []), [status?.printers]);
  const queuedPrinterCount = useMemo(
    () => (status?.printers ?? []).filter((printer) => printer.queueDepth > 0).length,
    [status?.printers],
  );

  const handleGlobalToggle = (enabled: boolean) => {
    setGlobalEnabledMutation.mutate({
      enabled,
      statuses: status?.printers ?? [],
    });
  };

  const handlePrinterToggle = (printerId: string) => {
    const printer = status?.printers.find(p => p.printerId === printerId);
    const newEnabled = !(printer?.enabled ?? false);
    if (!printer?.dispatchStateETag || !printer.printerETag) return;
    setEnabledMutation.mutate({
      printerId,
      enabled: newEnabled,
      dispatchStateETag: printer.dispatchStateETag,
      printerETag: printer.printerETag,
    });
  };

  const handleMarkReady = (printerId: string) => {
    const printer = status?.printers.find(p => p.printerId === printerId);
    if (printer && (printer.nextJobKind !== 'FilamentCalibration' || canConfirmCalibration)) {
      void readyFlow.confirmReady(printer, printer.printerName).catch(() => {
        // The mutation's onError handler displays the typed server failure.
      });
    }
  };

  const handleSkip = (printerId: string) => {
    if (!canCancelDispatch) return;
    const printer = status?.printers.find(p => p.printerId === printerId);
    if (printer) skipMutation.mutate(printer);
  };

  const handleCancel = (printerId: string) => {
    if (!canCancelDispatch) return;
    const printer = status?.printers.find(p => p.printerId === printerId);
    if (printer) cancelMutation.mutate(printer);
  };

  const handlePreClear = (printerId: string) => {
    const printer = status?.printers.find(p => p.printerId === printerId);
    if (printer) preClearMutation.mutate(printer);
  };

  if (isLoading) {
    return (
      <PageTemplate title="Auto-Dispatch" icon={PlayIcon} parent={adminHubParent}>
        <div className="flex justify-center py-12"><Spinner size="lg" /></div>
      </PageTemplate>
    );
  }

  if (error) {
    return (
      <PageTemplate title="Auto-Dispatch" icon={PlayIcon} parent={adminHubParent}>
        <div ref={statusError} tabIndex={-1} className="rounded-lg p-4 text-pf-error">Failed to load auto-dispatch status: {getErrorMessage(error, 'An unexpected error occurred')}</div>
      </PageTemplate>
    );
  }

  const globalEnabled = status?.globalEnabled ?? false;

  return (
    <>
      <PageTemplate
      title="Auto-Dispatch"
      subtitle="Farm queue control and ready-gate monitoring"
      icon={PlayIcon}
      parent={adminHubParent}
      actions={
        <div className="flex items-center gap-3">
          <span className={clsx(
            'text-xs font-bold uppercase tracking-[0.15em]',
            globalEnabled ? 'ad-positive' : 'text-pf-text-secondary',
          )}>
            {globalEnabled ? 'Auto-dispatch on' : 'Auto-dispatch off'}
          </span>
          <Toggle
            className="peer-not-checked:bg-pf-text-secondary"
            checked={globalEnabled}
            onChange={event => handleGlobalToggle(event.target.checked)}
            disabled={setGlobalEnabledMutation.isPending}
            aria-label="Global auto-dispatch toggle"
          />
        </div>
      }
    >
      <style>{COMMAND_CENTER_STYLES}</style>

      {!status?.printers || status.printers.length === 0 ? (
        <section ref={printersRegion} tabIndex={-1} aria-label="Printers" className="rounded-lg">
          <div className="rounded-lg border border-pf-border bg-pf-bg-1/50 p-12 text-center">
            <PlayIcon className="w-14 h-14 mx-auto mb-4 text-pf-text-muted opacity-30" />
            <p className="text-lg font-semibold text-pf-text-primary mb-1">No Printers Configured</p>
            <p className="text-sm text-pf-text-secondary">Configure printers to enable auto-dispatch queue management.</p>
          </div>
        </section>
      ) : (
        <>
          {/* Farm status summary */}
          <FarmStatusBar stats={farmStats} globalEnabled={globalEnabled} />

          {/* Filter/Sort toolbar — integrated command bar */}
          <Toolbar aria-label="Auto-dispatch controls">
            {/* Filter chips */}
            <div className="pf-toolbar__group" role="radiogroup" aria-label="Filter printers by state">
              {([
                ['all', 'All', undefined],
                ['queued', 'Queued Jobs', queuedPrinterCount],
                ['pendingReady', 'Attention', farmStats.pending],
                ['printing', 'Printing', farmStats.printing],
                ['ready', 'Ready', farmStats.ready],
                ['idle', 'Idle', farmStats.idle],
                ['disabled', 'Dispatch off', farmStats.disabled],
              ] as [AutoDispatchStateFilter, string, number | undefined][]).map(([key, label, count]) => (
                <Button
                  key={key}
                  type="button"
                  variant="unstyled"
                  role="radio"
                  aria-checked={stateFilter === key}
                  tabIndex={stateFilter === key ? 0 : -1}
                  data-role="button"
                  onClick={() => setStateFilter(key)}
                  onKeyDown={event => {
                    if (!['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown'].includes(event.key)) return;
                    event.preventDefault();
                    const radios = Array.from(
                      event.currentTarget.parentElement?.querySelectorAll<HTMLButtonElement>('[role="radio"]') ?? [],
                    );
                    const currentIndex = radios.indexOf(event.currentTarget);
                    const offset = event.key === 'ArrowRight' || event.key === 'ArrowDown' ? 1 : -1;
                    const nextRadio = radios[(currentIndex + offset + radios.length) % radios.length];
                    if (nextRadio) {
                      nextRadio.focus();
                      nextRadio.click();
                    }
                  }}
                  className={clsx(
                    'pf-control text-sm font-bold transition-all border',
                    stateFilter === key
                      ? 'bg-pf-accent/15 border-pf-accent-text text-pf-accent-text'
                      : 'bg-pf-bg-2/50 border-pf-text-secondary/70 text-pf-text-secondary hover:text-pf-text-primary hover:border-pf-text-secondary',
                  )}
                >
                  {label}
                  {count !== undefined && count > 0 && (
                    <span className="ml-1.5 tabular-nums">{count}</span>
                  )}
                </Button>
              ))}
            </div>

            {/* Sort control — right-aligned */}
            <div className="flex items-center gap-2 sm:ml-auto shrink-0">
              <label htmlFor="ad-sort-mode" className="pf-toolbar__inline-label text-sm">Sort</label>
              <Select
                id="ad-sort-mode"
                value={sortMode}
                onChange={e => setSortMode(e.target.value as AutoDispatchSortMode)}
                aria-label="Sort by"
                className="ad-sort pf-control min-w-0 py-0"
                data-role="field"
              >
                <option value="state">By State</option>
                <option value="name">By Name</option>
              </Select>
            </div>
          </Toolbar>

          <section ref={printersRegion} tabIndex={-1} aria-label="Printers" className="rounded-lg">
            {filteredPrinters.length === 0 ? (
              <div className="rounded-lg border border-pf-border bg-pf-bg-1/50 p-8 text-center">
                <p className="text-sm text-pf-text-secondary">No printers match the current filter.</p>
              </div>
            ) : (
              <div className="grid gap-4 md:grid-cols-2 xl:grid-cols-3">
                {filteredPrinters.map((printer, idx) => (
                  <PrinterStatusCard
                    key={printer.printerId}
                    printer={printer}
                    index={idx}
                    onToggle={handlePrinterToggle}
                    onMarkReady={handleMarkReady}
                    canMarkReady={printer.nextJobKind !== 'FilamentCalibration' || canConfirmCalibration}
                    check={readyFlow.checkFor?.(printer)}
                    canCancelDispatch={canCancelDispatch}
                    onSkip={handleSkip}
                    onCancel={handleCancel}
                    onPreClear={handlePreClear}
                    isPending={
                      readyFlow.confirmation.isPending ||
                      readyFlow.markBedClear.isPending ||
                      skipMutation.isPending ||
                      cancelMutation.isPending ||
                      setEnabledMutation.isPending ||
                      preClearMutation.isPending
                    }
                  />
                ))}
              </div>
            )}
          </section>
        </>
      )}
      </PageTemplate>
      <FilamentOverrideModal
        isOpen={readyFlow.challenge !== null}
        filamentCheck={readyFlow.challenge?.result.filamentCheck ?? null}
        isPending={readyFlow.confirmation.isPending}
        onCancel={readyFlow.cancelFilamentOverride}
        onConfirm={() => {
          const printerId = consentPrinterId;
          void readyFlow.confirmFilamentOverride().catch(() => {
            // The mutation's onError handler displays the typed server failure.
            failedOverrideFor.current = printerId;
          });
        }}
      />
    </>
  );
}

/* ── Status accent system ────────────────────────────────────────────── */

type AccentKey = 'disabled' | 'printing' | 'ready' | 'pending' | 'idle';

function getAccentKey(printer: AutoDispatchDetailedStatus, isPrinting: boolean, isPendingReady: boolean): AccentKey {
  if (isPendingReady && !isPrinting && !isDispatchReady(printer)) return 'pending';
  if (!printer.enabled) return 'disabled';
  if (isPrinting) return 'printing';
  if (isDispatchReady(printer)) return 'ready';
  return 'idle';
}

const accentConfig: Record<AccentKey, {
  border: string;
  glow: string;
  headerGradient: string;
  indicator: string;
  statusLabel: string;
  statusClass: string;
}> = {
  disabled: {
    border: 'border-pf-text-muted/30',
    glow: '',
    headerGradient: 'from-pf-bg-2/60 to-transparent',
    indicator: 'bg-pf-text-secondary',
    statusLabel: 'Dispatch off',
    statusClass: 'text-pf-text-secondary bg-pf-bg-2/80 border-pf-border/50',
  },
  printing: {
    border: 'border-pf-accent/60',
    glow: 'shadow-[0_0_20px_rgba(88,166,255,0.08),inset_0_1px_0_0_rgba(88,166,255,0.15)]',
    headerGradient: 'from-pf-accent/8 to-transparent',
    indicator: 'bg-pf-accent ad-pulse-glow',
    statusLabel: 'Printing',
    statusClass: 'text-pf-accent-text bg-pf-accent/10 border-pf-accent/30',
  },
  ready: {
    border: 'border-pf-success/60',
    glow: 'shadow-[0_0_20px_rgba(63,185,80,0.08),inset_0_1px_0_0_rgba(63,185,80,0.15)]',
    headerGradient: 'from-pf-success/8 to-transparent',
    indicator: 'bg-pf-success',
    statusLabel: 'Ready',
    statusClass: 'text-pf-success-text bg-pf-success/10 border-pf-success/30',
  },
  pending: {
    border: 'border-pf-warning/60',
    glow: 'shadow-[0_0_20px_rgba(234,179,8,0.08),inset_0_1px_0_0_rgba(234,179,8,0.15)]',
    headerGradient: 'from-pf-warning/8 to-transparent',
    indicator: 'bg-pf-warning',
    statusLabel: 'Awaiting Bed Clear',
    statusClass: 'text-pf-warning-text bg-pf-warning/10 border-pf-warning/30',
  },
  idle: {
    border: 'border-pf-border/60',
    glow: '',
    headerGradient: 'from-pf-bg-2/30 to-transparent',
    indicator: 'bg-pf-text-secondary',
    statusLabel: 'Idle',
    statusClass: 'text-pf-text-secondary bg-pf-bg-2/60 border-pf-border/50',
  },
};

/* ── PrinterStatusCard ───────────────────────────────────────────────── */

interface PrinterStatusCardProps {
  printer: AutoDispatchDetailedStatus;
  index: number;
  onToggle: (printerId: string) => void;
  onMarkReady: (printerId: string) => void;
  canMarkReady: boolean;
  check?: StartCheckState;
  canCancelDispatch: boolean;
  onSkip: (printerId: string) => void;
  onCancel: (printerId: string) => void;
  onPreClear: (printerId: string) => void;
  isPending: boolean;
}

function PrinterStatusCard({
  printer,
  index,
  onToggle,
  onMarkReady,
  canMarkReady,
  check,
  canCancelDispatch,
  onSkip,
  onCancel,
  onPreClear,
  isPending,
}: PrinterStatusCardProps) {
  const reasonId = useId();
  const isPrinting = !!printer.currentJobName;
  const isPendingReady = printer.state === 'PendingReady';
  const isIdle = !isPrinting && !isPendingReady;
  const showSkip = isPendingReady && printer.queueDepth > 0;
  // Denied actions stay focusable and say why in visible text, for keyboard and touch alike.
  const cancelReason = canCancelDispatch ? null
    : showSkip && isPrinting ? 'Skip and Cancel need queue cancel permission.'
      : showSkip ? 'Skip needs queue cancel permission.'
        : isPrinting ? 'Cancel needs queue cancel permission.' : null;
  // Calibration Mark Ready is hidden, not disabled, without both permissions; say why where it would be.
  const markReadyReason = !canMarkReady && !check && isPendingReady && !isPrinting
    ? 'Mark Ready needs bed-clear acknowledgement and start permissions.' : null;
  const accent = getAccentKey(printer, isPrinting, isPendingReady);
  const config = accentConfig[accent];

  const passedCount = printer.readyGateChecks.filter((c) => c.passed).length;
  const totalChecks = printer.readyGateChecks.length;
  const allPassed = passedCount === totalChecks && totalChecks > 0;

  return (
    <div
      className={clsx(
        'ad-animate-in relative flex flex-col min-h-[240px] rounded-lg border bg-pf-bg-1/70 backdrop-blur-sm transition-all overflow-hidden group',
        config.border,
        config.glow,
        printer.enabled && 'hover:border-white/20 hover:shadow-lg',
      )}
      style={{ animationDelay: `${index * 50}ms` }}
    >
      {/* Top accent gradient bar */}
      <div className={clsx('absolute inset-x-0 top-0 h-16 bg-gradient-to-b pointer-events-none', config.headerGradient)} />

      {/* Scan line for printing state */}
      {accent === 'printing' && (
        <div className="absolute inset-x-0 top-0 h-[1px] overflow-hidden">
          <div className="h-full w-1/4 bg-gradient-to-r from-transparent via-pf-accent/60 to-transparent ad-scan-line" />
        </div>
      )}

      {/* Header */}
      <div className="relative flex items-start gap-3 px-4 pt-4 pb-3">
        <div className="flex-1 min-w-0">
          {/* Status indicator + printer name */}
          <div className="flex items-center gap-2.5 mb-2">
            <div className={clsx('w-2.5 h-2.5 rounded-full shrink-0 transition-colors', config.indicator)}
              role="img" aria-label={config.statusLabel} />
            <h3 className="text-base font-bold text-pf-text-primary truncate leading-tight font-inter">
              {printer.printerName}
            </h3>
          </div>

          {/* Status badge + meta */}
          <div className="flex items-center gap-2 flex-wrap">
            <span className={clsx(
              'inline-flex items-center px-2 py-0.5 rounded-md text-[10px] font-bold uppercase tracking-[0.12em] border',
              config.statusClass,
            )}>
              {config.statusLabel}
            </span>
            <span className="text-[11px] text-pf-text-secondary tabular-nums">
              {printer.queueDepth} {printer.queueDepth === 1 ? 'job' : 'jobs'} queued
            </span>
            {printer.lastActivity && (
              <span className="text-[11px] text-pf-text-secondary tabular-nums">
                · {formatRelativeTime(printer.lastActivity)}
              </span>
            )}
          </div>
        </div>

        {/* Zap toggle */}
        <Tooltip content={printer.enabled ? 'Auto-dispatch enabled' : 'Auto-dispatch disabled'} position="left">
          <Button
            type="button"
            variant="unstyled"
            onClick={() => onToggle(printer.printerId)}
            disabled={isPending}
            className={clsx(
              'h-9 max-md:h-11 px-2 gap-1 text-xs font-semibold rounded-lg transition-colors inline-flex items-center justify-center shrink-0 border',
              printer.enabled
                ? 'text-pf-accent-text bg-pf-accent/10 border-pf-accent hover:bg-pf-accent/15'
                : 'text-pf-text-secondary bg-pf-bg-2/50 border-pf-text-secondary hover:text-pf-text-primary hover:bg-pf-bg-2',
              'disabled:cursor-not-allowed',
            )}
            aria-label={`Auto-dispatch On/Off for ${printer.printerName}`}
            aria-pressed={printer.enabled}
            iconLeft={<Zap className="w-4 h-4" fill={printer.enabled ? 'currentColor' : 'none'} />}
          >
            {printer.enabled ? 'On' : 'Off'}
          </Button>
        </Tooltip>
      </div>

      {/* Current Job — active print display */}
      {printer.currentJobName && (
        <div className="relative mx-4 mb-3 px-3 py-2.5 rounded-lg bg-pf-accent/5 border border-pf-accent/20 overflow-hidden">
          {/* Subtle animated background */}
          <div className="absolute inset-0 bg-gradient-to-r from-pf-accent/5 via-transparent to-pf-accent/5 opacity-50" />
          <div className="relative">
            <div className="text-[9px] uppercase tracking-[0.2em] text-pf-accent-text font-bold mb-0.5">Active Job</div>
            <div className="text-sm text-pf-text-primary font-semibold truncate">{printer.currentJobName}</div>
          </div>
        </div>
      )}

      {/* Ready-Gate Diagnostics */}
      {totalChecks > 0 && (
        <div className="px-4 mb-3">
          <div className="flex items-center justify-between mb-2">
            <span className="text-[10px] uppercase tracking-[0.15em] font-bold text-pf-text-secondary">
              System Diagnostics
            </span>
            <span className={clsx(
              'text-[10px] font-bold tabular-nums px-1.5 py-0.5 rounded',
              allPassed ? 'text-pf-success-text bg-pf-success/10' : 'text-pf-text-secondary bg-pf-bg-2/50',
            )}>
              {passedCount}/{totalChecks}
            </span>
          </div>

          {/* Segmented diagnostic bar */}
          <div className="flex gap-[3px] mb-2.5">
            {printer.readyGateChecks.map((check, idx) => (
              <Tooltip key={idx} content={`${check.name}: ${check.message}`} position="top" wrapperClassName="flex-1">
                <div className={clsx(
                  'flex-1 h-2 rounded-sm overflow-hidden',
                  check.passed ? 'bg-pf-success/20' : 'bg-pf-error/15',
                )}>
                  <div
                    className={clsx(
                      'h-full rounded-sm ad-gate-fill',
                      check.passed ? 'bg-pf-success' : 'bg-pf-error',
                    )}
                    style={{ animationDelay: `${idx * 100 + 200}ms` }}
                    role="img"
                    aria-label={`${check.name}: ${check.passed ? 'passed' : 'failed'}`}
                  />
                </div>
              </Tooltip>
            ))}
          </div>

          {/* Check items — styled as diagnostic readout */}
          <div className="grid grid-cols-2 gap-x-2 gap-y-1">
            {printer.readyGateChecks.map((check, idx) => (
              <span key={idx} className={clsx(
                'text-xs inline-flex items-center gap-1 font-semibold',
                check.passed ? 'ad-positive' : 'text-pf-status-error-text',
              )}>
                {check.passed
                  ? <Check aria-hidden="true" className="size-3.5 shrink-0" strokeWidth={3} />
                  : <X aria-hidden="true" className="size-3.5 shrink-0" strokeWidth={3} />}
                {check.name}
              </span>
            ))}
          </div>
        </div>
      )}

      {/* Pre-Cleared indicator */}
      {isIdle && printer.bedPreConfirmed && (
        <div className="mx-4 mb-3 flex items-center gap-2 px-2.5 py-1.5 rounded-lg bg-pf-success/5 border border-pf-success/15">
          <CheckCircleIcon className="w-3.5 h-3.5 text-pf-success" />
          <span className="text-[11px] font-semibold text-pf-success-text">Bed pre-cleared — ready for dispatch</span>
        </div>
      )}

      {/* Spacer */}
      <div className="flex-1" />

      {/* Actions bar — dark recessed footer */}
      <div role="group" tabIndex={-1} data-start-check-focus data-ready-actions={printer.printerId}
        aria-label={`${printer.printerName} actions`} className={clsx(
        'relative px-4 pb-4 pt-3 flex gap-2 flex-wrap items-center min-h-[48px]',
        'border-t border-white/[0.04] bg-gradient-to-b from-transparent to-pf-bg-0/30',
      )}>
        {isIdle && printer.enabled && !printer.bedPreConfirmed && (
          <Button
            variant="secondary"
            size="sm"
            className="max-md:min-h-11"
            onClick={() => onPreClear(printer.printerId)}
            disabled={isPending}
            iconLeft={<CheckCircleIcon />}
          >
            Pre-Clear Bed
          </Button>
        )}
        {/* A held calibration check explains itself even while Mark Ready is unavailable. */}
        {check && isPendingReady && !isPrinting && <StartCheckStatus printerName={printer.printerName} {...check} />}
        {canMarkReady && !check && isPendingReady && !isPrinting && (
          <Button
            variant="success"
            size="sm"
            className="ad-action ad-mark-ready max-md:min-h-11"
            onClick={() => onMarkReady(printer.printerId)}
            disabled={!printer.enabled || printer.isReady || isPending}
            iconLeft={<CheckIcon />}
          >
            Mark Ready
          </Button>
        )}
        {showSkip && (
          <Button
            variant="secondary"
            size="sm"
            className="ad-action max-md:min-h-11"
            onClick={() => onSkip(printer.printerId)}
            disabled={!printer.enabled || isPending || !canCancelDispatch}
            explainedDisabled={!canCancelDispatch}
            aria-describedby={cancelReason ? reasonId : undefined}
            title={canCancelDispatch ? undefined : 'Queue cancel permission required'}
            iconLeft={<SkipForwardIcon />}
          >
            Skip
          </Button>
        )}
        {isPrinting && (
          <Button
            variant="danger"
            size="sm"
            className="max-md:min-h-11"
            onClick={() => onCancel(printer.printerId)}
            disabled={!printer.enabled || isPending || !canCancelDispatch}
            explainedDisabled={!canCancelDispatch}
            aria-describedby={cancelReason ? reasonId : undefined}
            title={canCancelDispatch ? undefined : 'Queue cancel permission required'}
            iconLeft={<StopIcon />}
          >
            Cancel
          </Button>
        )}
        {isIdle && (!printer.enabled || printer.bedPreConfirmed) && !isPendingReady && !isPrinting && (
          <span className="text-[11px] text-pf-text-secondary italic">No actions available</span>
        )}
        {(markReadyReason || cancelReason) && (
          <p className="basis-full text-xs text-pf-text-secondary">
            {markReadyReason && <span>{markReadyReason}</span>}
            {markReadyReason && cancelReason && ' '}
            {cancelReason && <span id={reasonId}>{cancelReason}</span>}
          </p>
        )}
      </div>
    </div>
  );
}

/* ── Helpers ──────────────────────────────────────────────────────────── */

function formatRelativeTime(isoDate: string): string {
  const diff = Date.now() - new Date(isoDate).getTime();
  const mins = Math.floor(diff / 60_000);
  if (mins < 1) return 'just now';
  if (mins < 60) return `${mins}m ago`;
  const hrs = Math.floor(mins / 60);
  if (hrs < 24) return `${hrs}h ago`;
  return `${Math.floor(hrs / 24)}d ago`;
}
