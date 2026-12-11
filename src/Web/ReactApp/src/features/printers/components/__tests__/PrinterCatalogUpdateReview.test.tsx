import '@testing-library/jest-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { PrinterCatalogUpdateReview } from '@/features/printers/components/PrinterCatalogUpdateReview';
import type { PrinterModelTemplateReview } from '@/types/api';
import { toast } from 'sonner';

const api = vi.hoisted(() => ({
  getPrinterModelTemplateReview: vi.fn(),
  applyModelTemplateReview: vi.fn(),
}));
const auth = vi.hoisted(() => ({ hasPermission: vi.fn() }));
vi.mock('@/features/auth/hooks/useAuth', () => ({ useAuth: () => auth }));

vi.mock('@/services/api', () => ({
  apiClient: api,
}));

vi.mock('sonner', () => ({
  toast: { success: vi.fn(), error: vi.fn() },
}));

function mountReview() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const view = render(
    <PrinterCatalogUpdateReview printerId="printer-1" printerName="Printer One" />,
    { wrapper: ({ children }) => <QueryClientProvider client={client}>{children}</QueryClientProvider> }
  );
  return { ...view, client };
}

describe('PrinterCatalogUpdateReview', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    auth.hasPermission.mockReturnValue(true);
    const review: PrinterModelTemplateReview = {
      printerId: 'printer-1',
      printerName: 'Printer One',
      modelName: 'Model One',
      rowVersion: 'AAAAAQ==',
      modelUpdatedAt: '2026-12-09T12:00:00Z',
      reviewFingerprint: 'review-one',
      canManage: true,
      differences: [
        { field: 'maxBuildVolumeX', label: 'Build volume X', currentValue: 250, templateValue: 300 },
        { field: 'hasEnclosure', label: 'Enclosure', currentValue: false, templateValue: true },
      ],
    };
    api.getPrinterModelTemplateReview.mockResolvedValue(review);
    api.applyModelTemplateReview.mockResolvedValue(undefined);
  });

  afterEach(() => {
    cleanup();
  });

  it('renders the update indicator as an accessible button that opens the review', async () => {
    mountReview();

    const button = screen.getByRole('button', { name: 'Review catalog update for Printer One' });
    fireEvent.focus(button);
    expect(await screen.findByRole('tooltip')).toHaveTextContent('saved configuration only');
    fireEvent.click(button);

    expect(await screen.findByRole('dialog', { name: 'Review catalog update' })).toBeInTheDocument();
    expect(api.getPrinterModelTemplateReview).toHaveBeenCalledWith('printer-1');
    expect(await screen.findByText('250')).toBeInTheDocument();
    expect(screen.getByText('300')).toBeInTheDocument();
  });

  it('submits the selected accept and keep choice for each differing value', async () => {
    mountReview();
    fireEvent.click(screen.getByRole('button', { name: 'Review catalog update for Printer One' }));

    const volumeChoice = await screen.findByRole('group', { name: 'Choose Build volume X' });
    expect(screen.getByRole('button', { name: 'Save choices' })).toBeDisabled();
    fireEvent.click(within(volumeChoice).getByRole('button', { name: 'Use template' }));
    expect(screen.getByRole('button', { name: 'Save choices' })).toBeDisabled();
    const enclosureChoice = screen.getByRole('group', { name: 'Choose Enclosure' });
    fireEvent.click(within(enclosureChoice).getByRole('button', { name: 'Keep current' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save choices' }));

    await waitFor(() => {
      expect(api.applyModelTemplateReview).toHaveBeenCalledWith(
        'printer-1',
        ['maxBuildVolumeX'],
        ['hasEnclosure'],
        'AAAAAQ==',
        '2026-12-09T12:00:00Z',
        'review-one'
      );
    });
  });

  it('requires fresh choices when a refetch changes the reviewed values', async () => {
    const { client } = mountReview();
    fireEvent.click(screen.getByRole('button', { name: 'Review catalog update for Printer One' }));
    const volumeChoice = await screen.findByRole('group', { name: 'Choose Build volume X' });
    fireEvent.click(within(volumeChoice).getByRole('button', { name: 'Use template' }));
    fireEvent.click(within(screen.getByRole('group', { name: 'Choose Enclosure' })).getByRole('button', { name: 'Keep current' }));
    expect(screen.getByRole('button', { name: 'Save choices' })).toBeEnabled();

    const review = client.getQueryData<PrinterModelTemplateReview>(['printers', 'printer-1', 'template-differences'])!;
    api.getPrinterModelTemplateReview.mockResolvedValue({
      ...review,
      modelUpdatedAt: '2026-12-10T12:00:00Z',
      differences: [{ ...review.differences[0], templateValue: 350 }, review.differences[1]],
    });
    await act(async () => {
      await client.invalidateQueries({ queryKey: ['printers'] });
    });

    expect(await screen.findByText('350')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Save choices' })).toBeDisabled();
    expect(within(volumeChoice).getByRole('button', { name: 'Use template' })).toHaveAttribute('aria-pressed', 'false');
    expect(api.applyModelTemplateReview).not.toHaveBeenCalled();
  });

  it('keeps the dialog open and clears choices after a rejected save', async () => {
    api.applyModelTemplateReview.mockRejectedValue({ statusCode: 409, message: 'The review is stale' });
    mountReview();
    fireEvent.click(screen.getByRole('button', { name: 'Review catalog update for Printer One' }));
    const volumeChoice = await screen.findByRole('group', { name: 'Choose Build volume X' });
    fireEvent.click(within(volumeChoice).getByRole('button', { name: 'Use template' }));
    fireEvent.click(within(screen.getByRole('group', { name: 'Choose Enclosure' })).getByRole('button', { name: 'Keep current' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save choices' }));

    await waitFor(() => expect(toast.error).toHaveBeenCalled());
    expect(screen.getByRole('dialog')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Save choices' })).toBeDisabled();
    await waitFor(() => expect(api.getPrinterModelTemplateReview).toHaveBeenCalledTimes(2));
  });

  it('lets viewers read values without offering writable choices', async () => {
    auth.hasPermission.mockReturnValue(false);
    mountReview();
    fireEvent.click(screen.getByRole('button', { name: 'Review catalog update for Printer One' }));
    expect(await screen.findByText('250')).toBeInTheDocument();
    for (const button of screen.getAllByRole('button', { name: 'Use template' })) {
      expect(button).toBeDisabled();
    }
    const save = screen.getByRole('button', { name: /Save choices/ });
    expect(save).toHaveAttribute('aria-disabled', 'true');
    expect(save).toHaveAccessibleName(expect.stringContaining('Printer administration permission and printer-group Manage access are required'));
    fireEvent.click(save);
    expect(api.applyModelTemplateReview).not.toHaveBeenCalled();
  });

  it('disables editing for a delegated printer admin with group View access only', async () => {
    const review = await api.getPrinterModelTemplateReview();
    api.getPrinterModelTemplateReview.mockResolvedValue({ ...review, canManage: false });
    mountReview();
    fireEvent.click(screen.getByRole('button', { name: 'Review catalog update for Printer One' }));
    expect(await screen.findByText('250')).toBeInTheDocument();
    for (const button of screen.getAllByRole('button', { name: /Use template|Keep current/ })) {
      expect(button).toBeDisabled();
    }
    const save = screen.getByRole('button', { name: /Save choices/ });
    expect(save).toHaveAttribute('aria-disabled', 'true');
    expect(save).toHaveAccessibleName(expect.stringContaining('printer-group Manage access'));
    fireEvent.click(save);
    expect(api.applyModelTemplateReview).not.toHaveBeenCalled();
  });

  it('closes an unavailable review without suggesting another save attempt', async () => {
    api.applyModelTemplateReview.mockRejectedValue({ statusCode: 404, message: 'Not found' });
    mountReview();
    fireEvent.click(screen.getByRole('button', { name: 'Review catalog update for Printer One' }));
    const volumeChoice = await screen.findByRole('group', { name: 'Choose Build volume X' });
    fireEvent.click(within(volumeChoice).getByRole('button', { name: 'Use template' }));
    fireEvent.click(within(screen.getByRole('group', { name: 'Choose Enclosure' })).getByRole('button', { name: 'Keep current' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save choices' }));
    await waitFor(() => expect(toast.error).toHaveBeenCalledWith(
      'This printer is no longer available or you no longer have permission to change it.'
    ));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(api.applyModelTemplateReview).toHaveBeenCalledTimes(1);
  });

  it('explains a permission failure without discarding decisions', async () => {
    api.applyModelTemplateReview.mockRejectedValue({ statusCode: 403, message: 'Forbidden' });
    mountReview();
    fireEvent.click(screen.getByRole('button', { name: 'Review catalog update for Printer One' }));
    const volumeChoice = await screen.findByRole('group', { name: 'Choose Build volume X' });
    fireEvent.click(within(volumeChoice).getByRole('button', { name: 'Use template' }));
    fireEvent.click(within(screen.getByRole('group', { name: 'Choose Enclosure' })).getByRole('button', { name: 'Keep current' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save choices' }));
    await waitFor(() => expect(toast.error).toHaveBeenCalledWith('You do not have permission to change this printer.'));
    expect(within(volumeChoice).getByRole('button', { name: 'Use template' })).toHaveAttribute('aria-pressed', 'true');
    expect(api.getPrinterModelTemplateReview).toHaveBeenCalledTimes(1);
  });

  it('shows readable nozzle names instead of opaque identifiers', async () => {
    api.getPrinterModelTemplateReview.mockResolvedValue({
      differences: [{
        field: 'toolhead.0.nozzleModelId', label: 'Primary nozzle model',
        currentValue: 'old-id', templateValue: 'new-id',
        currentDisplayValue: 'Brass 0.6 mm', templateDisplayValue: 'Hardened 0.4 mm',
      }],
    });
    mountReview();
    fireEvent.click(screen.getByRole('button', { name: 'Review catalog update for Printer One' }));
    expect(await screen.findByText('Brass 0.6 mm')).toBeInTheDocument();
    expect(screen.getByText('Hardened 0.4 mm')).toBeInTheDocument();
    expect(screen.queryByText('old-id')).not.toBeInTheDocument();
    expect(screen.queryByText('new-id')).not.toBeInTheDocument();
  });
});
