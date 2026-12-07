import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { BedClearEvidencePage } from '@/features/admin/pages/BedClearEvidencePage';

const { printersQuery } = vi.hoisted(() => ({
  printersQuery: vi.fn(),
}));

vi.mock('@/common/hooks/useApi', () => ({ usePrintersFast: printersQuery }));
vi.mock('@/features/printers/components/BedClearEvidencePanel', () => ({
  BedClearEvidencePanel: ({ printerId }: { printerId: string }) => <div data-testid="evidence-panel">{printerId}</div>,
}));

const printer = (id: string, name: string, camera: boolean) => ({
  id,
  name,
  cameraSnapshotUrl: camera ? `/api/cameras/${id}/snapshot` : undefined,
});

const renderPage = () =>
  render(
    <MemoryRouter>
      <BedClearEvidencePage />
    </MemoryRouter>
  );

describe('BedClearEvidencePage', () => {
  beforeEach(() => {
    printersQuery.mockReset();
  });

  it('lists only printers with cameras and shows evidence for the selected printer', async () => {
    printersQuery.mockReturnValue({
      data: [printer('p-zed', 'Zed', true), printer('p-none', 'No Camera', false), printer('p-alpha', 'Alpha', true)],
      isLoading: false,
      error: null,
      refetch: vi.fn(),
    });
    renderPage();

    // Requesting disabled printers is farm_admin-only and would 403 for queue:read operators.
    expect(printersQuery).toHaveBeenCalledWith();
    const select = screen.getByLabelText('Printer');
    expect(screen.getAllByRole('option').map(option => option.textContent)).toEqual(['Alpha', 'Zed']);
    expect(screen.getByTestId('evidence-panel')).toHaveTextContent('p-alpha');

    await userEvent.selectOptions(select, 'p-zed');
    expect(screen.getByTestId('evidence-panel')).toHaveTextContent('p-zed');
  });

  it('explains that evidence needs a camera when no printer has one', () => {
    printersQuery.mockReturnValue({
      data: [printer('p-none', 'No Camera', false)],
      isLoading: false,
      error: null,
      refetch: vi.fn(),
    });
    renderPage();

    expect(screen.getByText('No enabled printers with cameras')).toBeInTheDocument();
    expect(screen.getByText('Bed-clear evidence is only collected for printers with a linked camera.')).toBeVisible();
    expect(screen.getByRole('link', { name: 'Manage cameras' })).toHaveAttribute('href', '/cameras');
    expect(screen.queryByTestId('evidence-panel')).not.toBeInTheDocument();
  });
});
