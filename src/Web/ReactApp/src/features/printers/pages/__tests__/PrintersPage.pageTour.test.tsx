import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Printer } from '@/types/api';
import { __resetPageTourClaimCacheForTests } from '@/common/hooks/usePageTour';
import { PrintersPage } from '../PrintersPage';

// Exercises the real usePageTour on the Printers page: a first-visit claim that is still
// in flight when the user opens Edit Printer must not open the tour over the dialog.

const { mockDrive, mockDestroy, mockPost } = vi.hoisted(() => ({
  mockDrive: vi.fn(),
  mockDestroy: vi.fn(),
  mockPost: vi.fn(),
}));

vi.mock('driver.js', () => ({
  driver: vi.fn(() => ({ drive: mockDrive, destroy: mockDestroy })),
}));

vi.mock('@/services/api', () => ({
  apiClient: {
    getSettings: vi.fn().mockResolvedValue({ enableDiscovery: false, lastHeartbeat: null }),
    setPrinterMaintenance: vi.fn().mockResolvedValue(undefined),
    updatePrinter: vi.fn().mockResolvedValue(undefined),
    post: mockPost,
  },
}));

vi.mock('@/features/settings/hooks/useUserSettings', () => ({
  useUserSettings: () => ({ data: { printerControlMode: 'Guided', userId: 'account-1' } }),
}));

vi.mock('@/features/admin/utils/adminHubParentState', () => ({
  ADMIN_HUB_ROUTE_STATE: { pageParent: 'admin-control-center' },
  useAdminHubParent: () => undefined,
}));

const mockPrinters: Printer[] = [
  {
    id: 'printer-1',
    name: 'Printer Alpha',
    manufacturerName: 'Prusa',
    modelName: 'MK4',
    backend: 'PrusaLink',
    isOnline: true,
    isEnabled: true,
    state: 'Idle',
  },
] as Printer[];

vi.mock('@tanstack/react-query', () => ({
  useQueryClient: () => ({ invalidateQueries: vi.fn(), refetchQueries: vi.fn() }),
}));

vi.mock('@/common/hooks/useApi', () => ({
  usePrinters: () => ({ data: mockPrinters, isLoading: false, isError: false, error: null, refetch: vi.fn() }),
  useDeletePrinter: () => ({ mutateAsync: vi.fn() }),
  usePrinterBackendCapabilities: () => ({ data: [] }),
  usePrinterCameraUrls: () => ({ data: [] }),
  useBedTypes: () => ({ data: [] }),
}));

vi.mock('@/common/hooks/usePrinterDisplay', () => ({
  usePrinterDisplays: (printers: Printer[]) => printers,
}));

vi.mock('@/common/hooks/useKeyboardShortcuts', () => ({
  useKeyboardShortcuts: vi.fn(),
}));

vi.mock('@/features/auth/hooks/useAuth', () => ({
  useAuth: () => ({ hasPermission: () => false }),
}));

vi.mock('@/features/printers/hooks/useAutoDispatch', () => ({
  useAllAutoDispatchStatuses: () => ({ data: [] }),
}));

vi.mock('@/common/components/PageTemplate', () => ({
  PageTemplate: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
}));

vi.mock('@/common/components/ViewModeToggle', () => ({
  ViewModeToggle: () => null,
}));

vi.mock('@/features/printers/components/CompactPrinterCard', () => ({
  CompactPrinterCard: ({ printer, onEdit }: { printer: Printer; onEdit: (printer: Printer) => void }) => (
    <button type="button" onClick={() => onEdit(printer)}>Edit Printer</button>
  ),
}));

vi.mock('@/features/printers/components/DetailedPrinterCard', () => ({
  DetailedPrinterCard: () => null,
}));

vi.mock('@/features/printers/components/PrinterTableView', () => ({
  PrinterTableView: () => null,
}));

vi.mock('@/features/printers/components/PrinterDetailsSidebar', () => ({
  PrinterDetailsSidebar: () => null,
}));

vi.mock('@/features/printers/components/EditPrinterModal', () => ({
  EditPrinterModal: ({ isOpen }: { isOpen: boolean }) => (
    isOpen ? <div role="dialog" aria-label="Edit Printer" /> : null
  ),
}));

vi.mock('@/features/printers/components/AddPrinterButton', () => ({
  AddPrinterButton: () => null,
}));

vi.mock('@/features/printers/components/PrinterDiscoveryModal', () => ({
  PrinterDiscoveryModal: () => null,
}));

vi.mock('@/common/components/modals/DeleteConfirmationModal', () => ({
  DeleteConfirmationModal: () => null,
}));

vi.mock('@/common/components/skeletons/PrinterCardSkeleton', () => ({
  PrinterCardSkeleton: () => null,
}));

vi.mock('@/features/printers/components/admin/PrinterImportExportControls', () => ({
  default: () => null,
}));

vi.mock('@/features/printers/components/admin/PrinterBulkControls', () => ({
  default: () => null,
}));

vi.mock('@/common/components/HelpButton', () => ({
  HelpButton: () => null,
}));

vi.mock('@/common/utils/printerStateDisplay', () => ({
  requiresBedClearConfirmation: () => false,
}));

vi.mock('@/features/filament-coverage/hooks', () => ({
  useFleetFilamentCoverage: vi.fn(() => ({ data: null, isLoading: false, isError: false })),
  usePrinterFilamentCoverage: vi.fn(() => ({ data: null, isLoading: false, isError: false })),
  __resetFilamentCoverageSubscriptionForTests: vi.fn(),
}));

vi.mock('@/features/printers/hooks/usePrinterTagsFleet', () => ({
  useFleetPrinterTags: vi.fn(() => ({ data: [], isLoading: false, isError: false })),
  usePrinterTagsFromFleet: vi.fn(() => ({ data: [], isPending: false, isError: false, error: null })),
}));

vi.mock('@/features/printers/hooks/useQueueSummariesFleet', () => ({
  useFleetQueueSummaries: vi.fn(() => ({ data: [], isLoading: false, isError: false })),
  useQueueSummaryFromFleet: vi.fn(() => ({ data: undefined, isPending: false, isError: false, error: null })),
}));

vi.mock('@/features/printers/hooks/useDiscoveryAvailability', () => ({
  useDiscoveryAvailable: vi.fn(() => false),
  useNetworkDiscoverySettings: vi.fn(() => ({ data: undefined, isLoading: false, isError: false })),
}));

vi.mock('@/common/components/ui', () => ({
  Button: ({ children, ...props }: React.ButtonHTMLAttributes<HTMLButtonElement>) => <button {...props}>{children}</button>,
}));

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((res) => {
    resolve = res;
  });
  return { promise, resolve };
}

function claimResponse(claimed: boolean) {
  return { data: { tourId: 'printers', claimed } };
}

function renderPage() {
  return render(
    <MemoryRouter initialEntries={['/printers']}>
      <Routes>
        <Route path="/printers" element={<PrintersPage />} />
      </Routes>
    </MemoryRouter>,
  );
}

async function renderWithPendingClaim() {
  const claim = deferred<ReturnType<typeof claimResponse>>();
  mockPost.mockReturnValue(claim.promise);
  renderPage();
  await waitFor(() => expect(mockPost).toHaveBeenCalledTimes(1), { timeout: 2000 });
  expect(mockPost).toHaveBeenCalledWith('/settings/user/tours/printers/claim');
  return claim;
}

describe('PrintersPage first-visit tour', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    localStorage.clear();
    localStorage.setItem('printerViewMode', 'collapsed');
    __resetPageTourClaimCacheForTests();
    // jsdom has no layout; give tour targets a visible box so the claim is attempted.
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockImplementation(
      () => ({ width: 120, height: 40 }) as DOMRect,
    );
  });

  afterEach(() => {
    vi.restoreAllMocks();
    localStorage.clear();
  });

  it.each([
    ['a click', async (user: ReturnType<typeof userEvent.setup>) => {
      await user.click(screen.getByRole('button', { name: 'Edit Printer' }));
    }],
    ['Enter', async (user: ReturnType<typeof userEvent.setup>) => {
      screen.getByRole('button', { name: 'Edit Printer' }).focus();
      await user.keyboard('{Enter}');
    }],
    // Screen readers and voice control can activate a control with a bare click event.
    ['assistive technology', async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Edit Printer' }));
    }],
  ])('keeps Edit Printer in front when the user opens it with %s while the claim is in flight', async (_label, openEdit) => {
    const user = userEvent.setup();
    const claim = await renderWithPendingClaim();

    await openEdit(user);
    expect(await screen.findByRole('dialog', { name: 'Edit Printer' })).toBeInTheDocument();

    await act(async () => {
      claim.resolve(claimResponse(true));
      await claim.promise;
    });

    expect(mockDrive).not.toHaveBeenCalled();
    expect(screen.getByRole('dialog', { name: 'Edit Printer' })).toBeInTheDocument();
  });

  it('still opens the tour when the late claim succeeds without any interaction', async () => {
    const claim = await renderWithPendingClaim();

    await act(async () => {
      claim.resolve(claimResponse(true));
      await claim.promise;
    });

    await waitFor(() => expect(mockDrive).toHaveBeenCalledTimes(1));
    expect(screen.queryByRole('dialog', { name: 'Edit Printer' })).not.toBeInTheDocument();
  });
});
