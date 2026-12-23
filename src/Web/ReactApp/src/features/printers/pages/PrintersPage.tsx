import React, { Suspense, useCallback, useDeferredValue, useMemo, useState, useOptimistic, useTransition, useEffect, useRef, useLayoutEffect } from 'react';
import { useLocation, useMatch, useNavigate, useParams, useSearchParams } from 'react-router';
import { usePrinters, useDeletePrinter, usePrinterBackendCapabilities, usePrinterCameraUrls } from '@/common/hooks/useApi';
import { usePrinterDisplays } from '@/common/hooks/usePrinterDisplay';
import { useQueryClient } from '@tanstack/react-query';
import { useKeyboardShortcuts } from '@/common/hooks/useKeyboardShortcuts';
import { useAuth } from '@/features/auth/hooks/useAuth';
import { useAllAutoDispatchStatuses } from '@/features/printers/hooks/useAutoDispatch';
import type { AutoDispatchStatus } from '@/types/api';
import { apiClient } from '@/services/api';
import {
  mutationErrorMessage,
  mutationErrorStatus,
} from '@/common/utils/mutationError';
import { toast } from 'sonner';
import { CompactPrinterCard } from '@/features/printers/components/CompactPrinterCard';
import { PrinterCardGrid, type FleetReturnPoint } from '@/features/printers/components/PrinterCardGrid';
import { usePrinterTemperatureHistory } from '@/features/printers/hooks/usePrinterTemperatureHistory';
import { PrinterDetailsSidebar } from '@/features/printers/components/PrinterDetailsSidebar';
import { PrinterTableView } from '@/features/printers/components/PrinterTableView';
import { AddPrinterButton } from '@/features/printers/components/AddPrinterButton';
import { DeleteConfirmationModal } from '@/common/components/modals/DeleteConfirmationModal';
import { PrinterCardSkeleton } from '@/common/components/skeletons/PrinterCardSkeleton';
import { PageTemplate } from '@/common/components/PageTemplate';
import { Button } from '@/common/components/ui/Button';
import { Select } from '@/common/components/ui/Select';
import { FiltersDisclosure, Toolbar, HeaderActions, SortDirectionButton } from '@/common/components/ui/toolbar';
import { nextTableSort, type SortDirection } from '@/common/hooks/useTableSort';
import { ViewModeToggle, type ViewMode } from '@/common/components/ViewModeToggle';
import type { Printer, PrinterBackendCapabilitiesDto } from '@/types/api';
import { requiresBedClearConfirmation } from '@/common/utils/printerStateDisplay';
import { lazyWithPreload } from '@/common/utils/lazyWithPreload';
import { sortPrintersForDisplay, getBackendName, type PrinterSortMode } from '@/features/printers/utils/printerDisplaySort';
import { computeIsSidebarOpen } from '@/features/printers/utils/printerSidebarVisibility';
import { useIsLgBreakpoint } from '@/common/hooks/useMediaQuery';

import { PrinterIcon, PrinterSearchIcon, ClearFiltersIcon } from '@/common/components/icons/MdiIcons';
import PrinterImportExportControls from '@/features/printers/components/admin/PrinterImportExportControls';
import PrinterBulkControls from '@/features/printers/components/admin/PrinterBulkControls';
import { usePageTour } from '@/common/hooks/usePageTour';
import { printersTour } from '@/features/printers/tours/printers.tour';
import { HelpButton } from '@/common/components/HelpButton';
import { useFleetFilamentCoverage } from '@/features/filament-coverage/hooks';
import { useFleetPrinterTags } from '@/features/printers/hooks/usePrinterTagsFleet';
import { useFleetQueueSummaries } from '@/features/printers/hooks/useQueueSummariesFleet';
import { useRefreshUnknownCapabilitiesOnReconnect } from '@/features/printers/hooks/useRefreshUnknownCapabilitiesOnReconnect';
import { useDiscoveryAvailable } from '@/features/printers/hooks/useDiscoveryAvailability';
import { FailureDetectionPollingProvider } from '@/features/printers/hooks/FailureDetectionPollingProvider';
import { hasFailureDetectionEnabledPrinter } from '@/features/printers/hooks/useFailureDetectionPolling';
import type { DetailedPrinterCardProps } from '@/features/printers/components/DetailedPrinterCard';
import type { EditPrinterModalProps } from '@/features/printers/components/EditPrinterModal';
import type { PrinterDiscoveryModalProps } from '@/features/printers/components/PrinterDiscoveryModal';
import { useAdminHubParent } from '@/features/admin/utils/adminHubParentState';

// Interaction-only surfaces: not needed for the initial grid paint, so they're
// lazy-loaded out of the PrintersPage chunk (#1146 item 10). `DetailedPrinterCard`
// only renders in the "detailed" view mode; the modals only render once a user
// opens them. Each keeps its existing behavior — only the import timing changes.
const DetailedPrinterCard = lazyWithPreload<DetailedPrinterCardProps, React.FC<DetailedPrinterCardProps>>(
  () => import('@/features/printers/components/DetailedPrinterCard').then(m => ({ default: m.DetailedPrinterCard }))
);
const EditPrinterModal = lazyWithPreload<EditPrinterModalProps, React.FC<EditPrinterModalProps>>(
  () => import('@/features/printers/components/EditPrinterModal').then(m => ({ default: m.EditPrinterModal }))
);
const PrinterFocusView = React.lazy(() => import('@/features/printers/components/PrinterFocusView').then(m => ({ default: m.PrinterFocusView })));
const PrinterDiscoveryModal = lazyWithPreload<PrinterDiscoveryModalProps, React.FC<PrinterDiscoveryModalProps>>(
  () => import('@/features/printers/components/PrinterDiscoveryModal').then(m => ({ default: m.PrinterDiscoveryModal }))
);



type PrinterStateFilter = 'all' | 'online' | 'printing' | 'paused' | 'shutdown' | 'offline';
type BackendFilter = 'all' | 'Moonraker' | 'PrusaLink' | 'SDCP' | 'OctoPrint' | 'FlashForge';
type AvailabilityFilter = 'all' | '1' | '2' | '4' | '8' | '12' | '24';

export function PrintersPage() {
  const adminHubParent = useAdminHubParent();
  const { hasPermission } = useAuth();
  // Prime the fleet filament coverage cache for all compact-card slots so
  // per-printer hooks dedupe via the fleet snapshot instead of each issuing
  // a separate request (N+1 guard, issue #717).
  useFleetFilamentCoverage();
  // Prime the batched printer-tags and queue-summary fleet caches the same
  // way, so CompactPrinterCard's per-printer selectors dedupe onto these
  // single requests instead of one tag/queue request per card (#1146 items
  // 1 and 9).
  useFleetPrinterTags();
  useFleetQueueSummaries();
  const queryClient = useQueryClient();
  const canChangeServiceStatus = hasPermission('printers', 'admin');
  const handleToggleEnabled = useCallback(async (printer: Printer) => {
    try {
      const updated = { backend: printer.backend, isEnabled: printer.isEnabled === false };
      if (!printer.rowVersion) {
        throw new Error('Printer revision unavailable; refresh and review again.');
      }
      await apiClient.updatePrinter(printer.id, updated, printer.rowVersion);
      toast.success(`${printer.name || 'Printer'} is now ${updated.isEnabled ? 'In Service' : 'Out of Service'}`);
      await queryClient.invalidateQueries({ queryKey: ['printers'] });
    } catch (err) {
      console.error('Failed to change printer service status', err);
      if ([412, 428].includes(mutationErrorStatus(err) ?? 0)) {
        await queryClient.refetchQueries({ queryKey: ['printers'] });
      }
      toast.error(mutationErrorMessage(err, 'Failed to change service status'));
    }
  }, [queryClient]);
  const onToggleEnabled = canChangeServiceStatus ? handleToggleEnabled : undefined;

  const {
    data: printers,
    isLoading,
    isError: isPrintersError,
    error: printersError,
    refetch: refetchPrinters,
  } = usePrinters();

  // The printers query never reaches a "successful" state while every attempt
  // 503s, so `dataUpdatedAt` never advances. Any refetch of that still-empty
  // query — a manual Retry click, or QueueRealtimeBridge's
  // `invalidateQueries(['printers'])` on SignalR reconnect/queue events —
  // resets React Query's `status` back to `pending`, which flips `isLoading`
  // true again and would otherwise replace the error alert (and its Retry
  // button) with the full-page skeleton (#1581). Persist the last-seen error
  // across those transient pending windows so the alert stays put until
  // printers data actually arrives (including a genuinely empty `[]` fleet,
  // which is distinct from `undefined` and must still render normally).
  const [stalePrintersError, setStalePrintersError] = useState<unknown>(null);
  useEffect(() => {
    if (isPrintersError) {
      setStalePrintersError(printersError);
    } else if (printers) {
      setStalePrintersError(null);
    }
  }, [isPrintersError, printersError, printers]);
  const showPrintersError = isPrintersError || (!!stalePrintersError && !printers);
  const displayedPrintersError = isPrintersError ? printersError : stalePrintersError;
  const { data: cameraUrls = [] } = usePrinterCameraUrls();

  const printersWithCameraUrls = useMemo(() => {
    const cameraUrlsByPrinterId = new Map(
      cameraUrls.map((camera) => [camera.id, camera])
    );

    return (printers || []).map((printer) => {
      const camera = cameraUrlsByPrinterId.get(printer.id);
      return camera
        ? {
            ...printer,
            cameraStreamUrl: camera.cameraStreamUrl,
            cameraSnapshotUrl: camera.cameraSnapshotUrl,
            cameraAccessMode: camera.cameraAccessMode,
            cameraStreamFormat: camera.cameraStreamFormat,
            cameraSnapshotStrategy: camera.cameraSnapshotStrategy,
          }
        : printer;
    });
  }, [cameraUrls, printers]);

  // Merge with realtime SignalR updates for display
  const displayPrinters = usePrinterDisplays(printersWithCameraUrls);

  // Whether ANY printer in the fleet has a failure-detection provider enabled,
  // computed once here (not per-card) and shared via context so the
  // failure-detection status poll is controlled at the page level instead of
  // depending on which mix of cards happens to be mounted (#1146 item 3).
  const anyFailureDetectionEnabled = useMemo(
    () => hasFailureDetectionEnabledPrinter(displayPrinters),
    [displayPrinters]
  );

  const printerBackendCapabilitiesQuery = usePrinterBackendCapabilities();
  const backendCapabilitiesByPrinterId = useMemo(() => {
    const map: Record<string, PrinterBackendCapabilitiesDto> = {};
    const capabilitiesFailed = printerBackendCapabilitiesQuery.isError;
    (printerBackendCapabilitiesQuery.data ?? []).forEach((caps) => {
      // Stale data survives a failed refetch; never let it hide the safety stop.
      map[caps.printerId] = capabilitiesFailed && caps.supportsEmergencyStop === false
        ? { ...caps, supportsEmergencyStop: undefined }
        : caps;
    });
    return map;
  }, [printerBackendCapabilitiesQuery.data, printerBackendCapabilitiesQuery.isError]);
  useRefreshUnknownCapabilitiesOnReconnect(displayPrinters, backendCapabilitiesByPrinterId);

  // React 19: useTransition for async delete operations
  const [,startTransition] = useTransition();

  // React 19: useOptimistic for optimistic printer deletion
  const [optimisticPrinters, addOptimisticDelete] = useOptimistic<Printer[], string>(
    displayPrinters,
    (state, deletedPrinterId) => state.filter(p => p.id !== deletedPrinterId)
  );

  const deletePrinterMutation = useDeletePrinter();
  const { data: allAutoDispatchStatuses } = useAllAutoDispatchStatuses();
  const displayPrinterStateById = useMemo(
    () => new Map(displayPrinters.map((printer) => [printer.id, printer.state])),
    [displayPrinters],
  );
  const pendingPrinterIds = useMemo(
    () => new Set(
      ((allAutoDispatchStatuses ?? []) as AutoDispatchStatus[])
        .filter((status) => requiresBedClearConfirmation(
          status,
          displayPrinterStateById.get(status.printerId),
        ))
        .map((status) => status.printerId)
    ),
    [allAutoDispatchStatuses, displayPrinterStateById]
  );
  // #1702 (follow-up): the sidebar renders differently depending on viewport
  // width — inline between the toolbar and the grid on small screens, or as
  // a sticky column beside the grid on large screens. Previously both
  // layouts were rendered unconditionally and CSS (`lg:hidden` /
  // `hidden lg:block`) hid whichever one didn't apply. That still mounts
  // *two* PrinterDetailsSidebar (and therefore two MmuControlBox/
  // MaterialLoadout) component trees any time the sidebar is open, in every
  // view mode — the same class of hazard #1702 describes, just gated by
  // viewport width instead of route/view-mode. A hidden copy can't be
  // clicked by a real user (display:none is inert), but it's still a live,
  // unnecessary second mount. Use a JS breakpoint check (matching this
  // component's existing `lg:` usage) so only one PrinterDetailsSidebar is
  // ever mounted. Declared here, before any early return below, so the
  // Rules of Hooks aren't violated by the loading/error early-return paths.
  const isLgUp = useIsLgBreakpoint();
  const [searchParams] = useSearchParams();
  const [viewMode, setViewMode] = useState<ViewMode>(() => {
    const fromUrl = searchParams.get('view');
    if (fromUrl === 'collapsed' || fromUrl === 'detailed' || fromUrl === 'table') {
      return fromUrl;
    }
    const saved = localStorage.getItem('printerViewMode');

    // Migrate legacy value (pre-rename) to the new name.
    if (saved === 'expandable') {
      return 'detailed';
    }

    if (saved === 'collapsed' || saved === 'detailed' || saved === 'table') {
      return saved;
    }

    return 'collapsed';
  });
  const [editPrinterId, setEditPrinterId] = useState<string | null>(null);
  const [showEditModal, setShowEditModal] = useState(false);
  const [deleteConfirmation, setDeleteConfirmation] = useState<{
    isOpen: boolean;
    printers: Printer[];
  }>({ isOpen: false, printers: [] });

  const navigate = useNavigate();
  const { startTour, stopTour } = usePageTour({ tourId: 'printers', steps: printersTour });

  // Page-level discovery modal state (header button opens modal)
  const [showDiscovery, setShowDiscovery] = useState(false);
  const openDiscovery = (trigger?: HTMLButtonElement) => {
    stopTour();
    trigger?.focus({ preventScroll: true });
    setShowDiscovery(true);
  };

  // Discovery availability: one shared TanStack Query hook (admin-gated,
  // visibility/backoff handled by local convention defaults) replacing the
  // previous raw setInterval + local state (#1146 item 7).
  const discoveryAvailable = useDiscoveryAvailable();

  // Save view mode preference to localStorage
  useEffect(() => {
    localStorage.setItem('printerViewMode', viewMode);
  }, [viewMode]);

  // Filter state
  const [stateFilter, setStateFilter] = useState<PrinterStateFilter>('all');
  const [backendFilter, setBackendFilter] = useState<BackendFilter>('all');
  const [availabilityFilter, setAvailabilityFilter] = useState<AvailabilityFilter>('all');
  const [filtersExpanded, setFiltersExpanded] = useState(false);
  const [sortMode, setSortMode] = useState<PrinterSortMode>(() => {
    const saved = localStorage.getItem('printerSortMode');
    if (saved === 'state' || saved === 'name' || saved === 'backend') return saved;
    return 'state';
  });
  const [sortDirection, setSortDirection] = useState<SortDirection>(() => {
    const saved = localStorage.getItem('printerSortDirection');
    return saved === 'none' ? null : saved === 'desc' ? 'desc' : 'asc';
  });

  // Save sort mode preference to localStorage
  useEffect(() => {
    localStorage.setItem('printerSortMode', sortMode);
    localStorage.setItem('printerSortDirection', sortDirection ?? 'none');
  }, [sortMode, sortDirection]);

  const handleTableSort = useCallback((column: PrinterSortMode) => {
    const next = nextTableSort({ column: sortDirection === null ? null : sortMode, direction: sortDirection }, column);
    if (next.column) setSortMode(next.column);
    setSortDirection(next.direction);
  }, [sortMode, sortDirection]);

  // Tabs removed — admin controls are now inline and permission-gated
  const [selectedPrinterIds, setSelectedPrinterIds] = useState<string[]>([]);
  const { printerId: routePrinterId } = useParams<{ printerId?: string }>();
  const inFocus = !!useMatch('/printers/:printerId/focus');
  const location = useLocation();
  const history = usePrinterTemperatureHistory(displayPrinters, inFocus ? routePrinterId : undefined);
  const focusPrinter = inFocus ? displayPrinters.find(p => p.id === routePrinterId) : undefined;
  const headingRef = useRef<HTMLHeadingElement>(null);
  const origin = useRef<FleetReturnPoint | null>(null);
  const [returnPoint, setReturnPoint] = useState<FleetReturnPoint | null>(null);
  const [announcement, setAnnouncement] = useState('');
  const saveFleetOrigin = useCallback((printerId: string) => {
    origin.current = { printerId, scrollTop: document.querySelector<HTMLElement>('[data-main-content]')?.scrollTop ?? 0 };
    setAnnouncement('');
  }, []);
  const restored = useCallback(() => setReturnPoint(null), []);
  const backToFleet = useCallback(() => {
    if (location.state?.fromFleet) void navigate(-1);
    else void navigate('/printers', { replace: true });
  }, [location.state, navigate]);
  useLayoutEffect(() => {
    if (!inFocus) return;
    setReturnPoint(origin.current);
    const main = document.querySelector<HTMLElement>('[data-main-content]');
    if (main) main.scrollTop = 0;
  }, [inFocus]);
  const printersById = useMemo(() => {
    const map: Record<string, Printer> = {};
    (printers || []).forEach(p => { map[p.id] = p; });
    return map;
  }, [printers]);
  const expandedPrinterId = routePrinterId && printersById[routePrinterId] ? routePrinterId : null;

  // Hours value for availability filter — cutoff is derived dynamically so it never goes stale
  const availabilityHours = availabilityFilter === 'all' ? null : Number(availabilityFilter);

  // Ticking now value for availability filter — updates every 30s so filter stays fresh
  const [filterNow, setFilterNow] = useState(Date.now);
  useEffect(() => {
    if (availabilityHours === null) return;
    const id = setInterval(() => setFilterNow(Date.now()), 30_000);
    return () => clearInterval(id);
  }, [availabilityHours]);

  // React 19: Filter printers using optimisticPrinters for optimistic deletion feedback
  const userPrinters = useMemo(() => {
    // Copy before sort (#1146 item 5): when every filter below is a no-op,
    // `filtered` would otherwise stay aliased to `optimisticPrinters` (and
    // transitively to `displayPrinters`/the query cache); `filtered` is only
    // ever read from below (never sorted in place — see
    // `sortPrintersForDisplay`), so this copy exists purely so nothing
    // downstream can be surprised by a shared reference.
    let filtered = [...(optimisticPrinters ?? [])];
    // State filter
    if (stateFilter !== 'all') {
      filtered = filtered.filter(p => {
        const state = (p.state || '').toLowerCase();
        if (stateFilter === 'online') return p.isOnline;
        if (stateFilter === 'printing') return state.includes('printing');
        if (stateFilter === 'paused') return state.includes('paused');
        if (stateFilter === 'shutdown') return state.includes('shutdown');
        if (stateFilter === 'offline') return !p.isOnline;
        return true;
      });
    }
    // Backend filter
    if (backendFilter !== 'all') {
      filtered = filtered.filter(p => getBackendName(p.backend) === backendFilter);
    }
    // Availability filter — show printers available within N hours (idle printers are always available)
    if (availabilityHours !== null) {
      const cutoffMs = filterNow + availabilityHours * 60 * 60 * 1000;
      filtered = filtered.filter(p => {
        if (!p.estimatedCompletionTimeUtc) return true; // idle = already available
        return new Date(p.estimatedCompletionTimeUtc).getTime() <= cutoffMs;
      });
    }
    return sortPrintersForDisplay(filtered, sortMode, pendingPrinterIds, sortDirection);
  }, [optimisticPrinters, stateFilter, backendFilter, availabilityHours, filterNow, sortMode, sortDirection, pendingPrinterIds]);

  const deferredUserPrinters = useDeferredValue(userPrinters);
  useLayoutEffect(() => {
    if (inFocus || !returnPoint || isLoading || showPrintersError ||
        (viewMode === 'collapsed' && userPrinters.some(p => p.id === returnPoint.printerId))) return;
    headingRef.current?.focus();
    setAnnouncement(printersById[returnPoint.printerId] ? 'The printer is no longer visible in this fleet view.' : 'The printer is no longer in the fleet.');
    restored();
  }, [inFocus, returnPoint, isLoading, showPrintersError, viewMode, userPrinters, printersById, restored]);

  // Whether any filter is narrowing the printer list. Used to distinguish the
  // genuine "no printers in the farm" onboarding state from a "filters matched
  // nothing" state (#1713) — the two need different empty-state messaging.
  const activeFilterCount =
    (stateFilter !== 'all' ? 1 : 0) +
    (backendFilter !== 'all' ? 1 : 0) +
    (availabilityFilter !== 'all' ? 1 : 0);
  const hasActiveFilters = activeFilterCount > 0;

  const handleClearFilters = useCallback(() => {
    setStateFilter('all');
    setBackendFilter('all');
    setAvailabilityFilter('all');
  }, []);

  // Keyboard shortcuts for printer management
  useKeyboardShortcuts([
    {
      key: 'n',
      handler: () => {
        // Open add printer dialog
        const addButton = document.querySelector('[data-testid="add-printer-button"]') as HTMLButtonElement;
        addButton?.click();
      },
      description: 'Add new printer'
    },
    {
      key: 'd',
      handler: () => openDiscovery(),
      description: 'Discover printers on network'
    },
    {
      key: 'v',
      handler: () => {
        const modes: ViewMode[] = ['collapsed', 'detailed', 'table'];
        const currentIdx = modes.indexOf(viewMode);
        const nextMode = modes[(currentIdx + 1) % modes.length];
        setViewMode(nextMode);
      },
      description: 'Cycle view mode'
    }
  ], { enabled: !inFocus });



  const handleDeleteClick = (printers: Printer[]) => {
    setDeleteConfirmation({ isOpen: true, printers });
  };

  const handleDeleteConfirm = async () => {
    // React 19: Use startTransition for async operations
    startTransition(async () => {
      try {
        // React 19: Optimistic delete - remove each printer immediately
        for (const printer of deleteConfirmation.printers) {
          addOptimisticDelete(printer.id);
        }

        // Execute deletions in background
        await Promise.all(deleteConfirmation.printers.map(printer =>
          deletePrinterMutation.mutateAsync(printer.id)
        ));
        setDeleteConfirmation({ isOpen: false, printers: [] });
      } catch (error) {
        // State rolls back automatically via useOptimistic on error
        if (window.PrintFarmerDebug?.printers) {
          console.error('Failed to delete printers:', error);
        }
      }
    });
  };

  const handleDeleteCancel = () => {
    setDeleteConfirmation({ isOpen: false, printers: [] });
  };

  // Import is handled by the admin PrinterImportControls component.

  // Stable identity so memoized printer cards don't re-render when the page does
  const handleEditPrinter = useCallback((printer: Printer) => {
    setEditPrinterId(printer.id);
    setShowEditModal(true);
  }, []);

  const handleOpenMaintenance = (printer: Printer) => {
    navigate(`/printers/${printer.id}/maintenance`);
  };

  const handleOpenPrinterDetails = useCallback((printerId: string) => {
    navigate(`/printers/${printerId}`);
  }, [navigate]);

  const handleClosePrinterDetails = useCallback(() => {
    navigate('/printers');
  }, [navigate]);

  useEffect(() => {
    if (!isLoading && !showPrintersError && routePrinterId && !printersById[routePrinterId]) {
      if (inFocus) backToFleet();
      else navigate('/printers', { replace: true });
    }
  }, [isLoading, showPrintersError, navigate, printersById, routePrinterId, inFocus, backToFleet]);

  // #1702: the detailed grid already includes MaterialLoadout and controls inline,
  // so keep the details sidebar closed in that view. Statistics and Version
  // remain in the sidebar, accessible from compact view. Otherwise PrinterDetailsSidebar
  // and the grid's DetailedPrinterCard can both mount for the same printer at
  // once, and each independently renders its own MaterialLoadout (and, in the
  // sidebar, MmuControlBox) with no shared lock — letting two mounts issue
  // conflicting AMS/MMU hardware mutations (spool assignment, gate
  // load/unload/eject/home/recover) for the same physical unit. Preserve the
  // existing query string (e.g. `?view=detailed`) so this redirect only drops
  // the printer id, not the user's view-mode choice.
  useEffect(() => {
    if (!inFocus && viewMode === 'detailed' && expandedPrinterId) {
      const search = searchParams.toString();
      navigate({ pathname: '/printers', search: search ? `?${search}` : undefined }, { replace: true });
    }
  }, [inFocus, viewMode, expandedPrinterId, navigate, searchParams]);

  const handleBulkSetMaintenance = async (printers: Printer[], inMaintenance: boolean) => {
    try {
      if (window.PrintFarmerDebug?.printers) {
        console.log(`Starting maintenance update for ${printers.length} printer(s), inMaintenance=${inMaintenance}`);
      }

      await Promise.all(printers.map(async (printer) => {
        if (window.PrintFarmerDebug?.printers) {
          console.log(`Updating printer ${printer.id} (${printer.name}) to inMaintenance=${inMaintenance}`);
        }
        if (!printer.rowVersion) {
          throw new Error(
            `Printer ${printer.name} has no reviewed revision. Refresh and review again.`
          );
        }
        await apiClient.setPrinterMaintenance(
          printer.id,
          inMaintenance,
          printer.rowVersion
        );
      }));


      if (window.PrintFarmerDebug?.printers) {
        console.log('Maintenance status updated successfully');
        console.log('Refetching printer queries...');
      }
      await queryClient.refetchQueries({ queryKey: ['printers'] });
      if (window.PrintFarmerDebug?.printers) {
        console.log('Printers refetched, UI should update now');
      }
    } catch (error) {
      if (window.PrintFarmerDebug?.printers) {
        console.error('Failed to update maintenance status:', error);
      }
      if ([412, 428].includes(mutationErrorStatus(error) ?? 0)) {
        await queryClient.refetchQueries({ queryKey: ['printers'] });
      }
      toast.error(
        mutationErrorMessage(error, 'Failed to update maintenance status')
      );
    }
  };

  if (isLoading && !showPrintersError) {
    return (
      <PageTemplate
        title="Printers"
        subtitle="Monitor and manage your 3D printer farm"
        icon={PrinterIcon}
        titleActions={<HelpButton onClick={startTour} />}
        parent={adminHubParent}
      >
        <div role="status" aria-busy="true">
          <div className="pf-skeleton pf-animate-skeleton mb-6 h-8 w-48 rounded-sm" />
          <div className="mb-8 grid grid-cols-1 gap-4 md:grid-cols-2 lg:grid-cols-5">
            {Array.from({ length: 5 }).map((_, i) => (
              <div key={i} className="pf-skeleton pf-animate-skeleton h-24 rounded-lg" />
            ))}
          </div>
          <div className="grid grid-cols-1 gap-6 lg:grid-cols-2 xl:grid-cols-3">
            {Array.from({ length: 6 }).map((_, i) => (
              <PrinterCardSkeleton key={i} />
            ))}
          </div>
        </div>
      </PageTemplate>
    );
  }

  if (showPrintersError) {
    return (
      <PageTemplate
        title="Printers"
        subtitle="Monitor and manage your 3D printer farm"
        icon={PrinterIcon}
        titleActions={<HelpButton onClick={startTour} />}
        parent={adminHubParent}
      >
        <div
          role="alert"
          className="flex min-h-72 flex-col items-center justify-center rounded-lg border border-pf-error/40 bg-pf-error/5 p-8 text-center"
        >
          <PrinterIcon className="mb-4 h-14 w-14 text-pf-error" />
          <h2 className="mb-2 text-xl font-semibold text-pf-text-primary">Unable to Load Printers</h2>
          <p className="mb-6 max-w-md text-pf-text-secondary">
            {displayedPrintersError instanceof Error
              ? displayedPrintersError.message
              : 'PrintFarmer could not retrieve the printer list. Try again.'}
          </p>
          <Button type="button" variant="primary" onClick={() => void refetchPrinters()}>
            Retry
          </Button>
        </div>
      </PageTemplate>
    );
  }

  // #1702: gate this at render time, not only via the redirect effect below —
  // an effect runs after commit/paint, so relying on it alone would still let
  // the sidebar and the detailed grid's DetailedPrinterCard mount together
  // (each with their own MmuControlBox) for one commit whenever `viewMode`
  // flips to 'detailed' while a printer is already expanded via route (e.g.
  // via ViewModeToggle, or a warm DetailedPrinterCard lazy chunk resolving
  // synchronously on a deep link). See computeIsSidebarOpen for why this is
  // a pure, directly-unit-tested function rather than an inline expression.
  const isSidebarOpen = computeIsSidebarOpen(expandedPrinterId, viewMode);
  const editModal = showEditModal && (
    <Suspense fallback={null}>
      <EditPrinterModal printerId={editPrinterId} isOpen onClose={() => setShowEditModal(false)}
        onSuccess={() => { setShowEditModal(false); refetchPrinters(); }} />
    </Suspense>
  );
  if (inFocus) return focusPrinter ? (
    <FailureDetectionPollingProvider value={anyFailureDetectionEnabled}>
      <Suspense fallback={<div role="status">Loading printer…</div>}>
        <PrinterFocusView printer={focusPrinter} history={history} backendCapabilities={backendCapabilitiesByPrinterId[focusPrinter.id]}
          onBack={backToFleet} onEdit={handleEditPrinter} onToggleEnabled={onToggleEnabled} />
      </Suspense>
      {editModal}
    </FailureDetectionPollingProvider>
  ) : null;

  return (
    <PageTemplate
      title="Printers"
      headingRef={headingRef}
      subtitle="Monitor and manage your 3D printer farm"
      icon={PrinterIcon}
      titleActions={<HelpButton onClick={startTour} />}
      parent={adminHubParent}
      actions={
        <HeaderActions data-tour="printers-actions">
          {hasPermission('printers', 'create') && <AddPrinterButton onSuccess={refetchPrinters} />}
          {hasPermission('printers', 'admin') && discoveryAvailable && (
            <Button control variant="secondary" aria-label="Discover Printers on the local network"
              onClick={(event) => openDiscovery(event.currentTarget)}
              onMouseEnter={() => PrinterDiscoveryModal.preload()}
              onFocus={() => PrinterDiscoveryModal.preload()}
              iconLeft={<PrinterSearchIcon className="w-4 h-4" ariaLabel="Discover" />}>
              Discover Printers
            </Button>
          )}
          {hasPermission('printers', 'admin') && <PrinterImportExportControls />}
        </HeaderActions>
      }
    >
      <FailureDetectionPollingProvider value={anyFailureDetectionEnabled}>
      <span className="sr-only" role="status">{announcement}</span>
      <div className={isSidebarOpen ? 'min-w-0 lg:grid lg:grid-cols-[minmax(0,1fr)_24rem] lg:items-start lg:gap-6' : 'min-w-0'}>
        <div className="min-w-0">
          {/* Actions, sort and view remain available while filters are collapsed.
              The full-width strip cannot be spotlit without the actions row, so the
              tour anchor widens only while the strip is open. */}
          <div data-tour={filtersExpanded ? 'printers-filters' : undefined} className="flex flex-col gap-4 mb-6">
              <Toolbar aria-label="Printer controls" data-tour={filtersExpanded ? undefined : 'printers-filters'}>
                <FiltersDisclosure
                activeCount={activeFilterCount}
                expanded={filtersExpanded}
                onReset={handleClearFilters}
                onExpandedChange={setFiltersExpanded}
                  controls={trigger => (
                    <Toolbar.Controls>
                      {trigger}
                      {/* Sort Order */}
                      {viewMode !== 'table' && <div className="flex min-w-[8.5rem] flex-1 items-center gap-2 sm:flex-none">
                        <label htmlFor="sort-mode" className="sr-only text-sm text-pf-text-secondary sm:not-sr-only">Sort:</label>
                        <Select
                          id="sort-mode"
                          data-role="field"
                          value={sortDirection === null ? '' : sortMode}
                          onChange={e => {
                            if (e.target.value === '') {
                              setSortDirection(null);
                            } else {
                              setSortMode(e.target.value as PrinterSortMode);
                              setSortDirection('asc');
                            }
                          }}
                          aria-label="Sort by"
                          className="pf-control min-w-0 py-0"
                          containerClassName="sm:w-40"
                        >
                          <option value="">Default order</option>
                          <option value="state">State</option>
                          <option value="name">Name</option>
                          <option value="backend">Backend</option>
                        </Select>
                        <SortDirectionButton direction={sortDirection ?? 'asc'} disabled={sortDirection === null}
                          onClick={() => setSortDirection(sortDirection === 'asc' ? 'desc' : 'asc')} />
                      </div>}

                      <Toolbar.Spacer />
                      <ViewModeToggle viewMode={viewMode} onChange={setViewMode} />
                    </Toolbar.Controls>
                  )}
                >
                  <div
                    role="group"
                    aria-label="Printer filters"
                    className="min-w-0"
                  >
                    <div className="grid min-w-0 grid-cols-1 gap-3 sm:grid-cols-3 sm:w-[32rem] sm:max-w-full">
                      <div className="pf-toolbar-field">
                        <label htmlFor="state-filter" className="pf-toolbar-field__label">State</label>
                        <Select
                          id="state-filter"
                          data-role="field"
                          value={stateFilter}
                          onChange={e => setStateFilter(e.target.value as PrinterStateFilter)}
                          aria-label="Filter by printer state"
                          className="pf-control min-w-0 py-0"
                        >
                          <option value="all">All States</option>
                          <option value="online">Online</option>
                          <option value="printing">Printing</option>
                          <option value="paused">Paused</option>
                          <option value="shutdown">Shutdown</option>
                          <option value="offline">Offline</option>
                        </Select>
                      </div>

                      <div className="pf-toolbar-field">
                        <label htmlFor="backend-filter" className="pf-toolbar-field__label">Backend</label>
                        <Select
                          id="backend-filter"
                          data-role="field"
                          value={backendFilter}
                          onChange={e => setBackendFilter(e.target.value as BackendFilter)}
                          aria-label="Filter by backend"
                          className="pf-control min-w-0 py-0"
                        >
                          <option value="all">All Backends</option>
                          <option value="Moonraker">Moonraker</option>
                          <option value="PrusaLink">PrusaLink</option>
                          <option value="SDCP">SDCP</option>
                          <option value="OctoPrint">OctoPrint</option>
                          <option value="FlashForge">FlashForge</option>
                        </Select>
                      </div>

                      <div className="pf-toolbar-field">
                        <label htmlFor="availability-filter" className="pf-toolbar-field__label">Done in</label>
                        <Select
                          id="availability-filter"
                          data-role="field"
                          value={availabilityFilter}
                          onChange={e => setAvailabilityFilter(e.target.value as AvailabilityFilter)}
                          aria-label="Done in (estimated completion time)"
                          className="pf-control min-w-0 py-0"
                        >
                          <option value="all">Any Time</option>
                          <option value="1">≤ 1 hour</option>
                          <option value="2">≤ 2 hours</option>
                          <option value="4">≤ 4 hours</option>
                          <option value="8">≤ 8 hours</option>
                          <option value="12">≤ 12 hours</option>
                          <option value="24">≤ 24 hours</option>
                        </Select>
                      </div>
                    </div>
                  </div>
                </FiltersDisclosure>
              </Toolbar>
          </div>

          {/* Printer details sidebar on small screens: between toolbar and grid.
              Only mounted when isLgUp is false — see isLgUp above for why this
              must be a single JS-gated mount rather than a second, CSS-hidden
              copy of PrinterDetailsSidebar. */}
          {isSidebarOpen && !isLgUp && (
            <div className="mb-6 min-w-0">
              <PrinterDetailsSidebar
                printerId={expandedPrinterId}
                printer={expandedPrinterId ? printersById[expandedPrinterId] : undefined}
                backendCapabilities={expandedPrinterId ? backendCapabilitiesByPrinterId[expandedPrinterId] : undefined}
                onClose={handleClosePrinterDetails}
                layout="content"
              />
            </div>
          )}

          {/* Content Area */}
          <div data-tour="printers-grid" className="space-y-6">
            {(
              (deferredUserPrinters.length === 0 && (optimisticPrinters?.length ?? 0) === 0) ? (
                <div className="text-center py-12">
                  <PrinterIcon className="h-12 w-12 text-pf-text-tertiary mx-auto mb-4" />
                  <h3 className="text-xl font-semibold text-pf-text-primary mb-2">No Printers Found</h3>
                  <p className="text-pf-text-secondary mb-6">Get started by adding your first 3D printer using the "Add Printer" button above.</p>
                </div>
              ) : (deferredUserPrinters.length === 0 && hasActiveFilters) ? (
                <div className="text-center py-12">
                  <span aria-hidden="true">
                    <ClearFiltersIcon className="h-12 w-12 text-pf-text-tertiary mx-auto mb-4" />
                  </span>
                  <h3 className="text-xl font-semibold text-pf-text-primary mb-2">No printers match these filters</h3>
                  <p className="text-pf-text-secondary mb-6">Try adjusting or clearing your filters to see more printers.</p>
                  <Button variant="secondary" size="sm" onClick={handleClearFilters}>
                    Clear filters
                  </Button>
                </div>
              ) : viewMode === 'collapsed' ? (
                <PrinterCardGrid
                  printers={deferredUserPrinters}
                  mode="compact"
                  activePrinterId={expandedPrinterId}
                  returnPoint={returnPoint}
                  onRestored={restored}
                  renderPrinter={(printer) => (
                    <CompactPrinterCard
                      printer={printer}
                      backendCapabilities={backendCapabilitiesByPrinterId[printer.id]}
                      onOpenFocus={saveFleetOrigin}
                      onToggleEnabled={onToggleEnabled}
                      onEdit={handleEditPrinter}
                    />
                  )}
                />
              ) : viewMode === 'detailed' ? (
                <Suspense
                  fallback={(
                    <PrinterCardGrid
                      printers={deferredUserPrinters}
                      mode="detailed"
                      activePrinterId={expandedPrinterId}
                      renderPrinter={() => <PrinterCardSkeleton />}
                    />
                  )}
                >
                  <PrinterCardGrid
                    printers={deferredUserPrinters}
                    mode="detailed"
                    activePrinterId={expandedPrinterId}
                    renderPrinter={(printer) => (
                      <DetailedPrinterCard
                        printer={printer}
                        backendCapabilities={backendCapabilitiesByPrinterId[printer.id]}
                        onEdit={handleEditPrinter}
                        onToggleEnabled={onToggleEnabled}
                      />
                    )}
                  />
                </Suspense>
              ) : (
                <>
                  <div className="mb-4">
                    <PrinterBulkControls
                      selectedIds={selectedPrinterIds}
                      printersById={printersById}
                      onDelete={(ps) => handleDeleteClick(ps)}
                      onBulkSetMaintenance={handleBulkSetMaintenance}
                    />
                  </div>

                  <PrinterTableView
                    printers={deferredUserPrinters}
                    sortMode={sortMode}
                    sortDirection={sortDirection}
                    onSort={handleTableSort}
                    onEdit={handleEditPrinter}
                    onDelete={handleDeleteClick}
                    onBulkSetMaintenance={handleBulkSetMaintenance}
                    onOpenDetails={(printer) => handleOpenPrinterDetails(printer.id)}
                    onOpenMaintenance={handleOpenMaintenance}
                    showEnableColumn={canChangeServiceStatus}
                    onSelectionChange={(ids) => setSelectedPrinterIds(ids)}
                    onToggleEnabled={onToggleEnabled}
                  />
                </>
              )
            )}
          </div>
        </div>

        {/* Printer details sidebar on large screens: sticky column beside the
            grid. Only mounted when isLgUp is true — the counterpart of the
            inline mobile mount above; together they guarantee exactly one
            PrinterDetailsSidebar (and one MmuControlBox/MaterialLoadout pair)
            is ever mounted for a given printer, regardless of viewport. */}
        {isSidebarOpen && isLgUp && (
          <div className="lg:self-start lg:sticky lg:top-0 lg:max-h-[calc(100dvh-5rem)]">
            <PrinterDetailsSidebar
              printerId={expandedPrinterId}
              printer={expandedPrinterId ? printersById[expandedPrinterId] : undefined}
              backendCapabilities={expandedPrinterId ? backendCapabilitiesByPrinterId[expandedPrinterId] : undefined}
              onClose={handleClosePrinterDetails}
              layout="content"
            />
          </div>
        )}
      </div>

        {/* Modals */}
        <DeleteConfirmationModal
          isOpen={deleteConfirmation.isOpen}
          printers={deleteConfirmation.printers}
          onConfirm={handleDeleteConfirm}
          onCancel={handleDeleteCancel}
        />

        {editModal}

        {/* Page-level discovery modal: header button opens this and we refetch on success */}
        {showDiscovery && (
          <Suspense fallback={null}>
            <PrinterDiscoveryModal
              isOpen={showDiscovery}
              onClose={() => setShowDiscovery(false)}
              onSuccess={() => { setShowDiscovery(false); refetchPrinters(); }}
            />
          </Suspense>
        )}

      </FailureDetectionPollingProvider>
    </PageTemplate>
  );
}
