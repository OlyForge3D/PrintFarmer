import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, it, expect, vi, beforeEach } from 'vitest';
import { EditPrinterModal } from '../EditPrinterModal';
import { PrinterBackend } from '@/types/api';
import { usePrinterControlsMode } from '@/features/printers/hooks/use-printer-controls-mode';

vi.mock('@/features/printers/hooks/use-printer-controls-mode', () => ({ usePrinterControlsMode: vi.fn() }));

const mockUsePrinterDetails = vi.fn();
const mockUseUpdatePrinter = vi.fn();
const mockUsePrinterCameras = vi.fn();
const mockUseModels = vi.fn<(manufacturerId?: string) => { data: unknown[] }>(() => ({ data: [] }));
const testConnection = vi.fn();

const { mockToast } = vi.hoisted(() => ({
  mockToast: { success: vi.fn(), error: vi.fn(), dismiss: vi.fn() },
}));

vi.mock('sonner', () => ({ toast: mockToast }));

vi.mock('@/services/api', () => ({
  apiClient: {
    testConnection: (...args: unknown[]) => testConnection(...args),
  },
}));

vi.mock('@/common/hooks/useApi', () => ({
  usePrinterDetails: (...args: unknown[]) => mockUsePrinterDetails(...args),
  useUpdatePrinter: (...args: unknown[]) => mockUseUpdatePrinter(...args),
  useManufacturers: () => ({ data: [] }),
  useModels: (manufacturerId?: string) => mockUseModels(manufacturerId),
  useFilamentTypes: () => ({ data: [] }),
  useModelDefaultCapabilities: () => ({ data: undefined, isLoading: false }),
  useHotendModels: () => ({ data: [] }),
  useExtruderModels: () => ({ data: [] }),
  useToolheadModels: () => ({ data: [] }),
  useNozzleModels: () => ({ data: [] }),
}));

vi.mock('@/hooks/useSlicer', () => ({
  useSlicer: () => ({ isSlicerAvailable: false }),
}));

vi.mock('@/features/printers/components/PrinterCamerasSection', () => ({
  PrinterCamerasSection: () => null,
}));

// Discovery controls fetch on their own; covered by PrinterFileDiscoverySection.test.tsx.
// The stand-in only records where (and for which printer) the modal mounts it.
vi.mock('@/features/printers/components/PrinterFileDiscoverySection', () => ({
  PrinterFileDiscoverySection: ({ printerId }: { printerId: string }) => (
    <div data-testid="file-discovery-section" data-printer-id={printerId} />
  ),
}));

vi.mock('@/features/cameras/hooks/usePrinterCameras', () => ({
  usePrinterCameras: (...args: unknown[]) => mockUsePrinterCameras(...args),
}));

vi.mock('@/common/components/modals/Modal', () => ({
  Modal: ({ isOpen, title, footer, children }: { isOpen: boolean; title: string; footer?: React.ReactNode; children: React.ReactNode }) => (
    isOpen ? (
      <div>
        <h1>{title}</h1>
        {children}
        {footer}
      </div>
    ) : null
  ),
}));

vi.mock('@/features/slicer/components/CloneProfilesModal', () => ({
  CloneProfilesModal: () => null,
}));

describe('EditPrinterModal', () => {
  const mutateAsync = vi.fn().mockResolvedValue({ name: 'qp4-1' });

  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(usePrinterControlsMode).mockReturnValue({ mode: 'guided' });
    mockUseModels.mockReturnValue({ data: [] });

    mockUsePrinterCameras.mockReturnValue({
      data: [
        {
          id: 'camera-1',
          streamConfigured: false,
          snapshotConfigured: true,
          isEnabled: true,
        },
      ],
    });

    mockUsePrinterDetails.mockReturnValue({
      data: {
        rowVersion: 'printer-v1',
        name: 'qp4-1',
        serverUrl: 'http://qp4-1.local',
        originalServerUrl: 'http://qp4-1.local',
        notes: '',
        manufacturerId: 'manufacturer-1',
        modelId: 'model-1',
        backend: 'Moonraker',
        apiKey: '',
        username: '',
        password: '',
        cameraStreamUrl: 'http://qp4-1.local/webcam/?action=stream',
        cameraSnapshotUrl: 'http://qp4-1.local/webcam/?action=snapshot',
        capabilities: {},
        backendPort: 7125,
        frontendPort: 80,
        obicoEnabled: false,
        printGuardEnabled: false,
        toolheads: [],
      },
    });

    mockUseUpdatePrinter.mockReturnValue({
      status: 'idle',
      mutateAsync,
    });
  });

  it('enables save when only Obico monitoring is toggled', async () => {
    const user = userEvent.setup();

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const saveButton = await screen.findByRole('button', { name: /save changes/i });
    expect(saveButton).toBeDisabled();

    await user.click(screen.getByLabelText(/enable obico monitoring for this printer/i));

    await waitFor(() => {
      expect(saveButton).toBeEnabled();
    });
  });

  it('mounts per-printer file discovery inside the edit form immediately before Cameras', async () => {
    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const files = await screen.findByTestId('file-discovery-section');
    expect(files).toHaveAttribute('data-printer-id', 'printer-1');
    expect(files.closest('form')).toHaveAttribute('id', 'edit-printer-form');
    const camerasSection = screen.getByRole('heading', { name: 'Cameras' }).closest('div.border-t');
    expect(files.nextElementSibling).toBe(camerasSection);
  });

  it.each([
    [' 192.0.2.1 ', 'rtsp://192.0.2.1:554/live'],
    ['camera.example', 'rtsp://camera.example:554/live'],
    ['2001:db8::1', 'rtsp://[2001:db8::1]:554/live'],
    ['[2001:db8::1]', 'rtsp://[2001:db8::1]:554/live'],
    ['camera.example:554', null],
    ['rtsp://camera.example/live', null],
  ])('previews only a plain Buddy camera host (%s)', async (buddyCameraIp, expected) => {
    mockUsePrinterDetails.mockReturnValue({
      data: { name: 'Bench', backend: 'PrusaLink', buddyCameraIp, capabilities: {}, toolheads: [] },
    });
    render(<EditPrinterModal printerId="printer-1" isOpen onClose={vi.fn()} />);
    expect(await screen.findByLabelText('Buddy Camera IP')).toHaveValue(buddyCameraIp);
    if (expected) expect(screen.getByText(expected)).toBeInTheDocument();
    else expect(screen.queryByText(/RTSP URL:/)).not.toBeInTheDocument();
  });

  it('previews a Buddy camera host in browsers without URL.canParse', async () => {
    const canParse = Object.getOwnPropertyDescriptor(URL, 'canParse');
    Object.defineProperty(URL, 'canParse', { configurable: true, value: undefined });
    try {
      mockUsePrinterDetails.mockReturnValue({
        data: { name: 'Bench', backend: 'PrusaLink', buddyCameraIp: '192.0.2.1', capabilities: {}, toolheads: [] },
      });
      render(<EditPrinterModal printerId="printer-1" isOpen onClose={vi.fn()} />);
      expect(await screen.findByText('rtsp://192.0.2.1:554/live')).toBeInTheDocument();
    } finally {
      if (canParse) Object.defineProperty(URL, 'canParse', canParse);
      else Reflect.deleteProperty(URL, 'canParse');
    }
  });

  it('displays the configured server URL', async () => {
    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    expect(await screen.findByDisplayValue('http://qp4-1.local')).toBeInTheDocument();
  });

  it('exposes a unique id for the printer-name input when a toolhead shares the "Name" label', async () => {
    mockUsePrinterDetails.mockReturnValue({
      data: {
        rowVersion: 'printer-v1',
        name: 'qp4-1',
        serverUrl: 'http://qp4-1.local',
        originalServerUrl: 'http://qp4-1.local',
        notes: '',
        manufacturerId: 'manufacturer-1',
        modelId: 'model-1',
        backend: 'Moonraker',
        apiKey: '',
        username: '',
        password: '',
        capabilities: {},
        backendPort: 7125,
        frontendPort: 80,
        obicoEnabled: false,
        toolheads: [
          { id: 'th-0', index: 0, name: 'Toolhead 1', isPrimary: true },
        ],
      },
    });

    const { container } = render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    // The primary toolhead auto-expands, so its own "Name" field (id
    // `toolhead-name-0`) renders alongside the printer's "Name" field —
    // both labels start with "Name", so a substring lookup like Playwright's
    // default `getByLabel('Name')` is ambiguous. The printer-name input must
    // remain uniquely addressable by its own id regardless of how many
    // toolhead "Name" fields exist.
    await screen.findByDisplayValue('http://qp4-1.local');
    expect(screen.getAllByLabelText('Name', { exact: false })).toHaveLength(2);
    expect(container.querySelector<HTMLInputElement>('#edit-printer-name')?.value).toBe('qp4-1');
  });

  it('reveals the stored PrusaLink password when the eye button is activated', async () => {
    const user = userEvent.setup();
    mockUsePrinterDetails.mockReturnValue({
      data: {
        rowVersion: 'printer-v1',
        name: 'prusalink-1',
        serverUrl: 'http://prusalink-1.local',
        originalServerUrl: 'http://prusalink-1.local',
        notes: '',
        manufacturerId: 'manufacturer-1',
        modelId: 'model-1',
        backend: 'PrusaLink',
        apiKey: '',
        username: 'maker',
        password: 'stored-printer-password',
        capabilities: {},
        backendPort: 80,
        frontendPort: 80,
        obicoEnabled: false,
        toolheads: [],
      },
    });

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const passwordInput = await screen.findByTitle('PrusaLink password from printer settings');
    expect(passwordInput).toHaveAttribute('type', 'password');
    expect(passwordInput).toHaveValue('stored-printer-password');

    await user.click(screen.getByRole('button', { name: 'Show password' }));

    expect(passwordInput).toHaveAttribute('type', 'text');
    expect(passwordInput).toHaveValue('stored-printer-password');
  });

  it('rejects a non-HTTP server URL', async () => {
    const user = userEvent.setup();

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const serverUrl = await screen.findByDisplayValue('http://qp4-1.local');
    await user.clear(serverUrl);
    await user.type(serverUrl, 'javascript:alert(1)');
    await user.click(screen.getByRole('button', { name: /save changes/i }));

    expect(screen.getByText('Please enter a valid HTTP/HTTPS URL')).toBeInTheDocument();
    expect(mutateAsync).not.toHaveBeenCalled();
  });

  it('preserves a stored toolhead nozzle diameter when the printer model changes', async () => {
    const user = userEvent.setup();
    mockUseModels.mockReturnValue({
      data: [
        { id: 'model-1', name: 'Original Model', toolheads: [] },
        {
          id: 'model-2',
          name: 'Replacement Model',
          toolheads: [
            { index: 0, name: 'Primary', isPrimary: true, nozzleDiameter: 0.4, nozzleModelId: 'nozzle-model-2' },
          ],
        },
      ],
    });
    mockUsePrinterDetails.mockReturnValue({
      data: {
        rowVersion: 'printer-v1',
        name: 'qp4-1',
        serverUrl: 'http://qp4-1.local',
        originalServerUrl: 'http://qp4-1.local',
        notes: '',
        manufacturerId: 'manufacturer-1',
        modelId: 'model-1',
        backend: 'Moonraker',
        apiKey: '',
        username: '',
        password: '',
        capabilities: {},
        backendPort: 7125,
        frontendPort: 80,
        obicoEnabled: false,
        toolheads: [
          { id: 'th-0', index: 0, name: 'Primary', isPrimary: true, nozzleDiameter: 0.6 },
        ],
      },
    });

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const nozzleInput = await screen.findByLabelText('Nozzle Diameter (mm)');
    expect(nozzleInput).toHaveValue(0.6);

    await user.selectOptions(screen.getByLabelText('Model'), 'model-2');
    await user.click(screen.getByRole('button', { name: /save changes/i }));

    await waitFor(() => {
      expect(mutateAsync).toHaveBeenCalledWith(expect.objectContaining({
        printer: expect.objectContaining({
          modelId: 'model-2',
          toolheads: [expect.objectContaining({ id: 'th-0', nozzleDiameter: 0.6 })],
        }),
      }));
    });
    expect(screen.getByLabelText('Nozzle Diameter (mm)')).toHaveValue(0.6);
  });

  it('submits obicoEnabled when saving after toggle', async () => {
    const user = userEvent.setup();

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    await user.click(await screen.findByLabelText(/enable obico monitoring for this printer/i));
    await user.click(screen.getByRole('button', { name: /save changes/i }));

    await waitFor(() => {
      expect(mutateAsync).toHaveBeenCalledWith({
        id: 'printer-1',
        reviewedRowVersion: 'printer-v1',
        printer: expect.objectContaining({
          backend: PrinterBackend.Moonraker,
          obicoEnabled: true,
        }),
      });
    });
  });

  it('enables save when only PrintGuard monitoring is toggled and submits it independently', async () => {
    const user = userEvent.setup();

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const saveButton = await screen.findByRole('button', { name: /save changes/i });
    expect(saveButton).toBeDisabled();
    await user.click(screen.getByLabelText(/enable printguard monitoring for this printer/i));
    await waitFor(() => expect(saveButton).toBeEnabled());
    await user.click(saveButton);

    await waitFor(() => {
      expect(mutateAsync).toHaveBeenCalledWith(expect.objectContaining({
        id: 'printer-1',
        reviewedRowVersion: 'printer-v1',
        printer: expect.objectContaining({
          obicoEnabled: false,
          printGuardEnabled: true,
        }),
      }));
    });
  });

  it('keeps a Prusa Connect Local connection read-only and never submits it', async () => {
    const user = userEvent.setup();
    mockUsePrinterDetails.mockReturnValue({
      data: {
        rowVersion: 'printer-v1',
        name: 'col1',
        serverUrl: 'http://10.0.0.70:8080/api/v1/devices/3f2504e0-4f89-11d3-9a0c-0305e82c3301',
        originalServerUrl: 'http://10.0.0.70:8080/api/v1/devices/3f2504e0-4f89-11d3-9a0c-0305e82c3301',
        notes: '',
        manufacturerId: 'manufacturer-1',
        modelId: 'model-1',
        backend: 'PrusaConnectLocal',
        apiKey: 'pcl_server-key',
        capabilities: {},
        backendPort: 8080,
        obicoEnabled: false,
        printGuardEnabled: false,
        toolheads: [],
      },
    });

    render(<EditPrinterModal printerId="printer-1" isOpen onClose={vi.fn()} onSuccess={vi.fn()} />);

    expect(await screen.findByLabelText('Backend')).toHaveValue('Prusa Connect Local');
    expect(screen.queryByRole('combobox', { name: 'Printer backend' })).not.toBeInTheDocument();
    expect(screen.getByLabelText(/server url/i)).toHaveAttribute('readonly');
    expect(screen.getByRole('button', { name: 'Test' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Test' })).toHaveAccessibleDescription(/managed from Admin > Prusa Connect Local/);

    await user.click(screen.getByLabelText(/enable obico monitoring for this printer/i));
    await user.click(screen.getByLabelText(/enable printguard monitoring for this printer/i));
    await user.click(screen.getByRole('button', { name: /save changes/i }));

    await waitFor(() => expect(mutateAsync).toHaveBeenCalledTimes(1));
    const sent = mutateAsync.mock.calls[0][0].printer;
    expect(sent).toMatchObject({ backend: PrinterBackend.PrusaConnectLocal, obicoEnabled: true, printGuardEnabled: true });
    for (const field of ['serverUrl', 'originalServerUrl', 'apiKey', 'username', 'password', 'backendPort', 'frontendPort']) {
      expect(sent).not.toHaveProperty(field);
    }
  });

  describe('Show external spool (QidiBox Rack)', () => {
    const qidiDetails = (overrides: Record<string, unknown> = {}) => ({
      rowVersion: 'printer-v1',
      name: 'qp4-1',
      serverUrl: 'http://qp4-1.local',
      originalServerUrl: 'http://qp4-1.local',
      notes: '',
      manufacturerId: 'manufacturer-1',
      manufacturerName: 'Qidi',
      modelId: 'model-1',
      modelName: 'Plus 4',
      backend: 'Moonraker',
      apiKey: '',
      username: '',
      password: '',
      capabilities: {},
      backendPort: 7125,
      frontendPort: 80,
      obicoEnabled: false,
      toolheads: [
        { id: 't0', index: 0, name: 'Toolhead 0', toolheadType: 'Physical', isPrimary: true },
        { id: 't1', index: 1, name: 'Gate 1', toolheadType: 'MmuGate', isPrimary: false },
        { id: 't2', index: 2, name: 'Gate 2', toolheadType: 'MmuGate', isPrimary: false },
      ],
      ...overrides,
    });
    const renderModal = () => render(
      <EditPrinterModal printerId="printer-1" isOpen onClose={vi.fn()} onSuccess={vi.fn()} />,
    );

    it.each(['guided', 'expert'] as const)('shows explanatory hints only in Guided (%s)', async mode => {
      vi.mocked(usePrinterControlsMode).mockReturnValue({ mode });
      mockUsePrinterDetails.mockReturnValue({ data: qidiDetails() });
      renderModal();
      expect(await screen.findByLabelText('Show external spool')).toBeEnabled();
      for (const [control, hint] of [
        ['Wattage (W)', /^Power consumption in watts/], ['Machine Hourly Rate ($)', /^Hourly operating cost/],
        ['Use model dispatch defaults', /^When enabled, this printer inherits/], ['Show external spool', /^Adds the external spool holder/],
        [/enable obico monitoring for this printer/i, /^Enable Obico failure detection/],
        [/enable printguard monitoring for this printer/i, /^Enable PrintGuard failure detection/],
      ] as const) {
        const input = screen.getByLabelText(control);
        if (mode === 'guided') expect(input).toHaveAccessibleDescription(hint);
        else {
          expect(input).not.toHaveAttribute('aria-describedby');
          expect(screen.queryByText(hint)).not.toBeInTheDocument();
        }
      }
    });

    it('defaults off when the printer has never set it, and saves it via the update flow', async () => {
      const user = userEvent.setup();
      mockUsePrinterDetails.mockReturnValue({ data: qidiDetails() });
      renderModal();

      const toggle = await screen.findByLabelText('Show external spool');
      expect(toggle).not.toBeChecked();
      const saveButton = screen.getByRole('button', { name: /save changes/i });
      expect(saveButton).toBeDisabled();

      await user.click(toggle);
      await waitFor(() => expect(saveButton).toBeEnabled());
      await user.click(saveButton);

      await waitFor(() => expect(mutateAsync).toHaveBeenCalledWith(expect.objectContaining({
        id: 'printer-1',
        reviewedRowVersion: 'printer-v1',
        printer: expect.objectContaining({ showExternalSpool: true }),
      })));
    });

    it('reflects a saved true value', async () => {
      mockUsePrinterDetails.mockReturnValue({ data: qidiDetails({ showExternalSpool: true }) });
      renderModal();
      expect(await screen.findByLabelText('Show external spool')).toBeChecked();
    });

    it('is not offered for printers without an external spool holder', async () => {
      renderModal();
      await screen.findByRole('button', { name: /save changes/i });
      expect(screen.queryByLabelText('Show external spool')).not.toBeInTheDocument();
    });
  });

  it('disables Obico checkbox when no linked cameras are configured', async () => {
    vi.mocked(usePrinterControlsMode).mockReturnValue({ mode: 'expert' });
    mockUsePrinterCameras.mockReturnValue({
      data: [],
    });

    mockUsePrinterDetails.mockReturnValue({
      data: {
        name: 'qp4-1',
        serverUrl: 'http://qp4-1.local',
        originalServerUrl: 'http://qp4-1.local',
        notes: '',
        manufacturerId: 'manufacturer-1',
        modelId: 'model-1',
        backend: 'Moonraker',
        apiKey: '',
        username: '',
        password: '',
        cameraStreamUrl: '',
        cameraSnapshotUrl: '',
        capabilities: {},
        backendPort: 7125,
        frontendPort: 80,
        obicoEnabled: false,
        toolheads: [],
      },
    });

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const checkbox = await screen.findByLabelText(/enable obico monitoring for this printer/i);
    expect(checkbox).toBeDisabled();
    expect(checkbox).toHaveAccessibleDescription(/configure and enable a linked camera.*obico/i);
    expect(screen.getByLabelText(/enable printguard monitoring for this printer/i))
      .toHaveAccessibleDescription(/configure and enable a linked camera.*printguard/i);
  });

  it('enables both monitoring checkboxes for a snapshot-only linked camera', async () => {
    mockUsePrinterDetails.mockReturnValue({
      data: {
        name: 'qp4-1',
        serverUrl: 'http://qp4-1.local',
        originalServerUrl: 'http://qp4-1.local',
        notes: '',
        manufacturerId: 'manufacturer-1',
        modelId: 'model-1',
        backend: 'Moonraker',
        apiKey: '',
        username: '',
        password: '',
        cameraStreamUrl: 'http://qp4-1.local/webcam/?action=stream',
        cameraSnapshotUrl: '',
        capabilities: {},
        backendPort: 7125,
        frontendPort: 80,
        obicoEnabled: false,
        toolheads: [],
      },
    });

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const checkbox = await screen.findByLabelText(/enable obico monitoring for this printer/i);
    expect(checkbox).not.toBeDisabled();
    expect(checkbox).toHaveAccessibleDescription(/^Enable Obico failure detection/);
    const printGuard = screen.getByLabelText(/enable printguard monitoring for this printer/i);
    expect(printGuard).toBeEnabled();
    expect(printGuard).toHaveAccessibleDescription(/^Enable PrintGuard failure detection/);
  });

  it.each([
    { isEnabled: false, streamConfigured: true, snapshotConfigured: true },
    { isEnabled: true, streamConfigured: false, snapshotConfigured: false },
    { isEnabled: true, streamConfigured: true, snapshotConfigured: false },
  ])('locks both opt-ins for an ineligible linked camera: %o', async (camera) => {
    mockUsePrinterCameras.mockReturnValue({
      data: [{ id: 'camera-1', ...camera }],
    });

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const checkbox = await screen.findByLabelText(/enable obico monitoring for this printer/i);
    expect(checkbox).toBeDisabled();
    expect(checkbox).toHaveAccessibleDescription(/configure and enable a linked camera.*obico/i);
    const printGuard = screen.getByLabelText(/enable printguard monitoring for this printer/i);
    expect(printGuard).toBeDisabled();
    expect(printGuard).toHaveAccessibleDescription(/configure and enable a linked camera.*printguard/i);
  });

  it('enables Obico checkbox when linked camera exists even without populated legacy camera fields', async () => {
    mockUsePrinterDetails.mockReturnValue({
      data: {
        name: 'arco',
        serverUrl: 'http://arco.local',
        originalServerUrl: 'http://arco.local',
        notes: '',
        manufacturerId: 'manufacturer-1',
        modelId: 'model-1',
        backend: 'Moonraker',
        apiKey: '',
        username: '',
        password: '',
        cameraStreamUrl: '',
        cameraSnapshotUrl: '',
        capabilities: {},
        backendPort: 7125,
        frontendPort: 80,
        obicoEnabled: false,
        toolheads: [],
      },
    });

    mockUsePrinterCameras.mockReturnValue({
      data: [
        {
          id: 'camera-1',
          streamConfigured: true,
          snapshotConfigured: true,
          isEnabled: true,
          healthStatus: 'Unhealthy',
        },
      ],
    });

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const checkbox = await screen.findByLabelText(/enable obico monitoring for this printer/i);
    expect(checkbox).not.toBeDisabled();
  });

  it('can enable PrintGuard without disabling Obico for a snapshot-only linked camera', async () => {
    const user = userEvent.setup();
    mockUsePrinterDetails.mockReturnValue({
      data: {
        name: 'qp4-1',
        serverUrl: 'http://qp4-1.local',
        originalServerUrl: 'http://qp4-1.local',
        notes: '',
        manufacturerId: 'manufacturer-1',
        modelId: 'model-1',
        backend: 'Moonraker',
        apiKey: '',
        username: '',
        password: '',
        cameraStreamUrl: '',
        cameraSnapshotUrl: '',
        capabilities: {},
        backendPort: 7125,
        frontendPort: 80,
        obicoEnabled: true,
        toolheads: [],
      },
    });

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const checkbox = await screen.findByLabelText(/enable obico monitoring for this printer/i);
    expect(checkbox).not.toBeDisabled();
    expect(checkbox).toBeChecked();
    const printGuard = screen.getByLabelText(/enable printguard monitoring for this printer/i);
    expect(printGuard).toBeEnabled();
    await user.click(printGuard);
    expect(printGuard).toBeChecked();
    expect(checkbox).toBeChecked();
  });

  it.each(['Obico', 'PrintGuard'])('permits disabling %s without an eligible camera', async (provider) => {
    const user = userEvent.setup();
    mockUsePrinterCameras.mockReturnValue({ data: [] });
    mockUsePrinterDetails.mockReturnValue({
      data: {
        name: 'qp4-1',
        serverUrl: 'http://qp4-1.local',
        originalServerUrl: 'http://qp4-1.local',
        backend: 'Moonraker',
        printGuardEnabled: provider === 'PrintGuard',
        obicoEnabled: provider === 'Obico',
        toolheads: [],
      },
    });

    render(
      <EditPrinterModal
        printerId="printer-1"
        isOpen
        onClose={vi.fn()}
        onSuccess={vi.fn()}
      />
    );

    const checkbox = await screen.findByLabelText(new RegExp(`enable ${provider} monitoring for this printer`, 'i'));
    expect(checkbox).toBeEnabled();
    expect(checkbox).toBeChecked();
    await user.click(checkbox);
    expect(checkbox).not.toBeChecked();
    expect(checkbox).toBeDisabled();
  });

  // #1865: a failed connection test (e.g. an unreachable/rejected Moonraker URL) must
  // surface the backend's actual rejection reason to the user, and must keep doing so
  // on every retry rather than silently no-op'ing or collapsing to a generic message.
  describe('Test connection feedback (#1865)', () => {
    it('surfaces the backend rejection message via an error toast on test failure, repeatedly', async () => {
      const user = userEvent.setup();
      // apiClient rejects with the shared ApiError shape built by the Axios response
      // interceptor (see src/services/api.ts) — not a raw Error instance.
      testConnection.mockRejectedValue({
        message: 'The requested server address is not allowed.',
        statusCode: 400,
        data: { success: false, message: 'The requested server address is not allowed.' },
        isAxiosError: true,
      });

      render(
        <EditPrinterModal
          printerId="printer-1"
          isOpen
          onClose={vi.fn()}
          onSuccess={vi.fn()}
        />
      );

      const testButton = await screen.findByRole('button', { name: /test/i });

      await user.click(testButton);
      await waitFor(() => {
        expect(mockToast.error).toHaveBeenCalledWith(
          'The requested server address is not allowed.',
          expect.objectContaining({ duration: 8000 })
        );
      });

      // Retrying the test must keep surfacing feedback, not silently no-op.
      await user.click(testButton);
      await waitFor(() => expect(mockToast.error).toHaveBeenCalledTimes(2));
      expect(mockToast.error).toHaveBeenNthCalledWith(
        2,
        'The requested server address is not allowed.',
        expect.objectContaining({ duration: 8000 })
      );
    });
  });
});
