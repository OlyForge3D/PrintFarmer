import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { EditCameraModal } from '@/features/cameras/components/EditCameraModal';
import { CameraHealthStatus, CameraSource, CameraType } from '@/types/api';
import type { CameraConfigDto, DisplayCameraDto } from '@/types/api';
import type { ReactNode } from 'react';

const { service, locations, printersState, toastMock } = vi.hoisted(() => ({
  service: { getCameraConfig: vi.fn(), updateCamera: vi.fn(), detectCameraEndpoints: vi.fn() },
  locations: { getAllLocations: vi.fn() },
  printersState: { data: [] as Array<{ id: string; name: string; location?: { id: string; name: string } }> },
  toastMock: { success: vi.fn(), error: vi.fn() },
}));
vi.mock('sonner', () => ({ toast: toastMock }));
vi.mock('@/services/cameraService', () => ({ cameraService: service }));
vi.mock('@/services/locationService', () => ({ locationService: locations }));
vi.mock('@/common/hooks/useApi', () => ({ usePrinters: () => ({ data: printersState.data }) }));
vi.mock('@/common/components/modals/Modal', () => ({
  Modal: ({ isOpen, children, footer }: { isOpen: boolean; children: ReactNode; footer: ReactNode }) =>
    isOpen ? <div>{children}{footer}</div> : null,
}));

const camera: DisplayCameraDto = {
  id: 'camera-1',
  name: 'Workshop',
  streamUrl: '/api/cameras/camera-1/stream',
  snapshotUrl: '/api/cameras/camera-1/snapshot',
  isEnabled: true,
  sortOrder: 0,
  isStandalone: true,
  printerIds: [],
  printers: [],
  isLocationDerived: false,
  source: CameraSource.Standalone,
  cameraType: CameraType.General,
  healthStatus: CameraHealthStatus.Healthy,
};
const config: CameraConfigDto = {
  id: camera.id,
  streamUrl: 'http://camera.local/stream',
  snapshotUrl: 'http://camera.local/snapshot',
  streamUrlHasCredentials: false,
  snapshotUrlHasCredentials: false,
};

beforeEach(() => {
  vi.clearAllMocks();
  service.getCameraConfig.mockResolvedValue(config);
  service.updateCamera.mockResolvedValue({});
  printersState.data = [];
  locations.getAllLocations.mockResolvedValue([
    { id: 'loc-office', name: 'Office', depth: 0, sortOrder: 0, printerCount: 0, totalPrinterCount: 0, createdAt: '' },
    { id: 'loc-shop', name: 'Workshop', depth: 0, sortOrder: 1, printerCount: 0, totalPrinterCount: 0, createdAt: '' },
  ]);
});
afterEach(cleanup);

function renderModal(modalCamera: DisplayCameraDto = camera, lockPrinterId?: string) {
  return render(
    <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <EditCameraModal camera={modalCamera} isOpen onClose={vi.fn()} onSuccess={vi.fn()} lockPrinterId={lockPrinterId} />
    </QueryClientProvider>
  );
}

async function loadModal(modalCamera: DisplayCameraDto = camera, lockPrinterId?: string) {
  renderModal(modalCamera, lockPrinterId);
  await waitFor(() => expect(screen.getByLabelText('Stream URL')).toBeEnabled());
}

describe('EditCameraModal configuration', () => {
  it('associates client errors with fields and focuses the first invalid input', async () => {
    await loadModal();
    fireEvent.change(screen.getByLabelText(/Camera Name/), { target: { value: '' } });
    fireEvent.change(screen.getByLabelText('Stream URL'), { target: { value: '' } });
    fireEvent.change(screen.getByLabelText('Snapshot URL'), { target: { value: '' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    const name = screen.getByLabelText(/Camera Name/);
    expect(name).toHaveFocus();
    expect(name).toHaveAttribute('aria-invalid', 'true');
    expect(name).toHaveAccessibleDescription('Camera name is required.');
    expect(screen.getByLabelText('Stream URL')).toHaveAccessibleDescription('Add a stream URL or snapshot URL.');
    expect(service.updateCamera).not.toHaveBeenCalled();
  });

  it.each(['Stream URL', 'Snapshot URL'])('clears both missing URL errors when %s is supplied', async (label) => {
    await loadModal();
    const stream = screen.getByLabelText('Stream URL');
    const snapshot = screen.getByLabelText('Snapshot URL');
    fireEvent.change(stream, { target: { value: '' } });
    fireEvent.change(snapshot, { target: { value: '' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    expect(stream).toHaveFocus();
    expect(stream).toHaveAttribute('aria-invalid', 'true');
    expect(snapshot).toHaveAttribute('aria-invalid', 'true');
    expect(snapshot).toHaveAccessibleDescription('Add a stream URL or snapshot URL.');
    expect(screen.getByRole('alert')).toHaveTextContent('Add a stream URL or snapshot URL.');

    fireEvent.change(screen.getByLabelText(label), { target: { value: 'https://camera.example/feed' } });
    expect(stream).not.toHaveAttribute('aria-invalid');
    expect(snapshot).not.toHaveAttribute('aria-invalid');
    expect(screen.queryByText('Add a stream URL or snapshot URL.')).not.toBeInTheDocument();
  });

  it('keeps independent snapshot and sort errors when the stream is corrected', async () => {
    service.updateCamera.mockRejectedValue({
      statusCode: 400,
      data: { errors: { StreamUrl: ['Invalid stream'], SnapshotUrl: ['Invalid snapshot'], SortOrder: ['Invalid order'] } },
      message: 'One or more validation errors occurred.',
    });
    await loadModal();
    const stream = screen.getByLabelText('Stream URL');
    fireEvent.change(stream, { target: { value: 'bad' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(stream).toHaveFocus());
    fireEvent.change(stream, { target: { value: 'https://camera.example/feed' } });
    expect(stream).not.toHaveAttribute('aria-invalid');
    expect(screen.getByLabelText('Snapshot URL')).toHaveAccessibleDescription(
      'Enter a valid HTTP or HTTPS snapshot URL of at most 2048 characters.',
    );
    expect(screen.getByLabelText('Sort Order')).toHaveAccessibleDescription('Enter a valid whole number for sort order.');
  });

  it('associates a structured server error with the stream and focuses it', async () => {
    service.updateCamera.mockRejectedValue({
      statusCode: 400,
      data: { errors: { StreamUrl: ['Invalid URL'] } },
      message: 'Invalid URL',
    });
    await loadModal();
    fireEvent.change(screen.getByLabelText('Stream URL'), { target: { value: 'bad' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    const stream = screen.getByLabelText('Stream URL');
    await waitFor(() => expect(stream).toHaveFocus());
    expect(stream).toHaveAttribute('aria-invalid', 'true');
    expect(stream).toHaveAccessibleDescription('Enter a valid HTTP, HTTPS, or RTSP stream URL of at most 2048 characters.');
    expect(screen.queryByText('Could not save camera')).not.toBeInTheDocument();
    fireEvent.change(stream, { target: { value: 'rtsp://camera.example/live' } });
    expect(stream).not.toHaveAttribute('aria-invalid');
  });

  it('explains on both URL fields when clearing the stream would leave only its relay snapshot', async () => {
    const sourceRequired = 'Add a stream URL or a separate snapshot URL. A snapshot URL generated by the RTSP relay stops working without its stream.';
    service.getCameraConfig.mockResolvedValue({
      ...config,
      streamUrl: 'rtsp://camera.local:554/live',
      snapshotUrl: 'http://go2rtc:1984/api/frame.jpeg?src=camera-1',
    });
    service.updateCamera.mockRejectedValue({
      statusCode: 400,
      data: {
        code: 'camera_source_required',
        errors: { StreamUrl: ['server text'], SnapshotUrl: ['server text'] },
      },
      message: 'One or more validation errors occurred.',
    });
    await loadModal();
    const stream = screen.getByLabelText('Stream URL');
    const snapshot = screen.getByLabelText('Snapshot URL');
    fireEvent.change(stream, { target: { value: '' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));

    await waitFor(() => expect(stream).toHaveFocus());
    expect(service.updateCamera.mock.calls[0][1]).toEqual(expect.not.objectContaining({ snapshotUrl: expect.anything() }));
    expect(stream).toHaveAttribute('aria-invalid', 'true');
    expect(snapshot).toHaveAttribute('aria-invalid', 'true');
    expect(stream).toHaveAccessibleDescription(sourceRequired);
    expect(snapshot).toHaveAccessibleDescription(sourceRequired);
    expect(screen.queryByText('server text')).not.toBeInTheDocument();
    expect(screen.queryByText('Could not save camera')).not.toBeInTheDocument();

    fireEvent.change(snapshot, { target: { value: 'http://camera.local/snapshot.jpg' } });
    expect(stream).not.toHaveAttribute('aria-invalid');
    expect(snapshot).not.toHaveAttribute('aria-invalid');
  });

  it('explains beside the stream field that RTSP needs the relay', async () => {
    service.updateCamera.mockRejectedValue({
      statusCode: 400,
      data: { errors: { StreamUrl: ['RTSP streams require the go2rtc relay, which is not enabled.'] } },
      message: 'One or more validation errors occurred.',
    });
    await loadModal();
    fireEvent.change(screen.getByLabelText('Stream URL'), { target: { value: 'rtsp://camera.example/live' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    const stream = screen.getByLabelText('Stream URL');
    await waitFor(() => expect(stream).toHaveFocus());
    expect(stream).toHaveAccessibleDescription(
      'RTSP streams need the go2rtc relay, which is not enabled. Enable the relay or use an HTTP or HTTPS stream URL.',
    );
  });

  it('explains beside the stream field that the relay could not register the stream, not that it is disabled', async () => {
    service.updateCamera.mockRejectedValue({
      statusCode: 400,
      data: { errors: { StreamUrl: ['The go2rtc relay could not register this RTSP stream.'] } },
      message: 'One or more validation errors occurred.',
    });
    await loadModal();
    fireEvent.change(screen.getByLabelText('Stream URL'), { target: { value: 'rtsp://camera.example/live' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    const stream = screen.getByLabelText('Stream URL');
    await waitFor(() => expect(stream).toHaveFocus());
    expect(stream).toHaveAccessibleDescription(
      'The go2rtc relay could not register this RTSP stream. Check that the relay is running and the camera is reachable, or use an HTTP or HTTPS stream URL.',
    );
    expect(stream).not.toHaveAccessibleDescription(expect.stringContaining('not enabled'));
  });

  it('never renders credentials a server response echoes back', async () => {
    const echoed = 'rtsp://viewer:hunter2@camera.example/live';
    service.updateCamera.mockRejectedValue({
      statusCode: 400,
      data: { errors: { StreamUrl: [`The go2rtc relay could not register ${echoed}`] } },
      message: `Rejected ${echoed}`,
    });
    await loadModal();
    fireEvent.change(screen.getByLabelText('Stream URL'), { target: { value: 'rtsp://camera.example/live' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(screen.getByLabelText('Stream URL')).toHaveFocus());
    expect(document.body.textContent).not.toContain('hunter2');

    service.updateCamera.mockRejectedValue(new Error(`connect failed for ${echoed}`));
    fireEvent.change(screen.getByLabelText('Stream URL'), { target: { value: 'rtsp://camera.example/other' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    expect(await screen.findByText('Could not save camera')).toBeInTheDocument();
    expect(document.body.textContent).not.toContain('hunter2');
  });

  it('marks a description over the limit invalid with the same treatment as the other fields', async () => {
    service.updateCamera.mockRejectedValue({
      statusCode: 400,
      data: { errors: { Description: ['Camera description cannot exceed 1024 characters.'] } },
      message: 'One or more validation errors occurred.',
    });
    await loadModal();
    fireEvent.change(screen.getByLabelText('Description'), { target: { value: 'x'.repeat(1025) } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    const description = screen.getByLabelText('Description');
    await waitFor(() => expect(description).toHaveFocus());
    expect(description).toHaveAttribute('aria-invalid', 'true');
    expect(description).toHaveClass('border-pf-error');
    expect(description).toHaveAccessibleDescription('Enter a description of at most 1024 characters.');
  });

  it('keeps unstructured failures at dialog level without guessing a field', async () => {
    service.updateCamera.mockRejectedValue(new Error('Connection failed'));
    await loadModal();
    fireEvent.change(screen.getByLabelText('Stream URL'), { target: { value: 'rtsp://camera.example/live' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    const title = await screen.findByText('Could not save camera');
    expect(title.closest('[role="alert"]')).toHaveTextContent('Check your connection and try again.');
    expect(screen.getByLabelText('Stream URL')).not.toHaveAttribute('aria-invalid');
    expect(toastMock.error).not.toHaveBeenCalled();
  });

  it('describes a rejected save that names no editable field as invalid details, not a connection problem', async () => {
    service.updateCamera.mockRejectedValue({
      statusCode: 400,
      data: { errors: { PrinterIds: ['Printer with ID was not found'] } },
      message: 'One or more validation errors occurred.',
    });
    await loadModal();
    fireEvent.change(screen.getByLabelText(/Camera Name/), { target: { value: 'Renamed' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    const alert = (await screen.findByText('Could not save camera')).closest('[role="alert"]');
    expect(alert).toHaveTextContent('some of its details are not valid');
    expect(alert).not.toHaveTextContent('connection');
    expect(toastMock.error).not.toHaveBeenCalled();
  });

  it.each([
    [403, 'You do not have permission to change this camera.'],
    [404, 'This camera is no longer available. Close this dialog and reload the camera list.'],
    [503, 'The server could not save the camera. Try again in a moment.'],
  ])('gives a status-appropriate dialog-level message for HTTP %i', async (statusCode, expected) => {
    service.updateCamera.mockRejectedValue({ statusCode, data: { title: 'ignored server text' }, message: 'ignored server text' });
    await loadModal();
    fireEvent.change(screen.getByLabelText(/Camera Name/), { target: { value: 'Renamed' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    const title = await screen.findByText('Could not save camera');
    const alert = title.closest('[role="alert"]');
    expect(alert).toHaveTextContent(expected);
    expect(alert).not.toHaveTextContent('ignored server text');
  });

  it('associates the explicit duplicate-name problem with the name field', async () => {
    service.updateCamera.mockRejectedValue({
      statusCode: 400,
      data: { code: 'camera_name_conflict' },
      message: 'A camera with this name already exists.',
    });
    await loadModal();
    fireEvent.change(screen.getByLabelText(/Camera Name/), { target: { value: 'Duplicate' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    const name = screen.getByLabelText(/Camera Name/);
    await waitFor(() => expect(name).toHaveFocus());
    expect(name).toHaveAccessibleDescription('Choose a camera name that is not already in use.');
  });

  it.each(['', '   '])('sends an explicit empty description when cleared to %j', async (description) => {
    await loadModal({ ...camera, description: 'Camera from vt01 printer' });
    fireEvent.change(screen.getByLabelText('Description'), { target: { value: description } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalledWith(
      camera.id,
      expect.objectContaining({ description: '' }),
    ));
    const request = service.updateCamera.mock.calls[0][1];
    expect(JSON.parse(JSON.stringify(request))).toHaveProperty('description', '');
  });

  it('sends a trimmed replacement description', async () => {
    await loadModal({ ...camera, description: 'Old description' });
    fireEvent.change(screen.getByLabelText('Description'), { target: { value: '  Workshop camera  ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalledWith(
      camera.id,
      expect.objectContaining({ description: 'Workshop camera' }),
    ));
  });

  it.each([
    ['name', /Camera Name/, camera.name],
    ['description', 'Description', 'Existing description'],
  ] as const)('does not enable saving for whitespace-only %s changes', async (_field, label, value) => {
    await loadModal({ ...camera, description: 'Existing description' });
    fireEvent.change(screen.getByLabelText(label), { target: { value: ` ${value} ` } });

    expect(screen.getByRole('button', { name: 'Save Camera' })).toBeDisabled();
    expect(service.updateCamera).not.toHaveBeenCalled();
  });

  it('compares the normalized original and submitted description', async () => {
    await loadModal({ ...camera, description: '   ' });
    fireEvent.change(screen.getByLabelText('Description'), { target: { value: '' } });

    expect(screen.getByRole('button', { name: 'Save Camera' })).toBeDisabled();
    expect(service.updateCamera).not.toHaveBeenCalled();
  });

  it('omits normalized no-op text when another field changes', async () => {
    await loadModal({ ...camera, description: 'Existing description' });
    fireEvent.change(screen.getByLabelText(/Camera Name/), { target: { value: ` ${camera.name} ` } });
    fireEvent.change(screen.getByLabelText('Description'), { target: { value: ' Existing description ' } });
    fireEvent.change(screen.getByLabelText('Sort Order'), { target: { value: String(camera.sortOrder + 1) } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));

    await waitFor(() => expect(service.updateCamera).toHaveBeenCalledWith(camera.id, {
      sortOrder: camera.sortOrder + 1,
    }));
  });

  it('blocks editing and saving while configuration loads, never using display proxy URLs', () => {
    service.getCameraConfig.mockReturnValue(new Promise(() => {}));
    renderModal();
    expect(screen.getByText('Loading camera configuration…')).toBeInTheDocument();
    expect(screen.getByLabelText('Stream URL')).toHaveValue('');
    expect(screen.getByLabelText('Snapshot URL')).toHaveValue('');
    expect(screen.getByLabelText('Stream URL')).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Save Camera' })).toBeDisabled();
  });

  it('loads actual redacted configuration rather than display proxy URLs', async () => {
    await loadModal();
    expect(service.getCameraConfig).toHaveBeenCalledWith(camera.id);
    expect(screen.getByLabelText('Stream URL')).toHaveValue(config.streamUrl);
    expect(screen.getByLabelText('Snapshot URL')).toHaveValue(config.snapshotUrl);
    expect(screen.getByRole('button', { name: 'Save Camera' })).toBeDisabled();
  });

  it('visibly reports a forbidden configuration request and prevents saving without a fallback', async () => {
    service.getCameraConfig.mockRejectedValue(new Error('HTTP 403'));
    renderModal();
    expect(await screen.findByText('Could not load camera configuration')).toBeInTheDocument();
    expect(screen.getByLabelText('Stream URL')).toHaveValue('');
    expect(screen.getByLabelText('Stream URL')).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Save Camera' })).toBeDisabled();
    expect(service.updateCamera).not.toHaveBeenCalled();
  });

  it('omits unchanged URL fields when saving metadata to preserve hidden credentials', async () => {
    service.getCameraConfig.mockResolvedValue({
      ...config, streamUrlHasCredentials: true, snapshotUrlHasCredentials: true,
    });
    await loadModal();
    expect(screen.getAllByText(/Stored credentials are hidden/)).toHaveLength(2);
    fireEvent.change(screen.getByLabelText(/Camera Name/), { target: { value: 'Renamed' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    const request = service.updateCamera.mock.calls[0][1];
    expect(request.name).toBe('Renamed');
    expect(request).not.toHaveProperty('streamUrl');
    expect(request).not.toHaveProperty('snapshotUrl');
  });

  it('sends only deliberately replaced URLs', async () => {
    service.getCameraConfig.mockResolvedValue({ ...config, streamUrlHasCredentials: true });
    await loadModal();
    fireEvent.change(screen.getByLabelText('Stream URL'), { target: { value: 'http://new-camera.local/stream' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    expect(service.updateCamera.mock.calls[0][1]).toMatchObject({ streamUrl: 'http://new-camera.local/stream' });
    expect(service.updateCamera.mock.calls[0][1]).not.toHaveProperty('snapshotUrl');
  });

  it('sends an empty string for a deliberately cleared URL while retaining the other URL', async () => {
    await loadModal();
    fireEvent.change(screen.getByLabelText('Stream URL'), { target: { value: '' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    expect(service.updateCamera.mock.calls[0][1]).toMatchObject({ streamUrl: '' });
    expect(service.updateCamera.mock.calls[0][1]).not.toHaveProperty('snapshotUrl');
  });

  it('preserves an unrenderable credentialed URL when editing metadata', async () => {
    service.getCameraConfig.mockResolvedValue({
      ...config, streamUrl: null, snapshotUrl: null, streamUrlHasCredentials: true,
    });
    await loadModal();
    expect(screen.getByLabelText('Stream URL')).toHaveValue('');
    fireEvent.change(screen.getByLabelText(/Camera Name/), { target: { value: 'Renamed' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    expect(service.updateCamera.mock.calls[0][1]).not.toHaveProperty('streamUrl');
    expect(service.updateCamera.mock.calls[0][1]).not.toHaveProperty('snapshotUrl');
  });
});

describe('EditCameraModal printer links and location', () => {
  const printers = [
    { id: 'p1', name: 'Voron', location: { id: 'loc-shop', name: 'Workshop' } },
    { id: 'p2', name: 'Bambu', location: { id: 'loc-office', name: 'Office' } },
  ];
  const singlePrinterCamera: DisplayCameraDto = {
    ...camera,
    isStandalone: false,
    printerId: 'p1',
    printerIds: ['p1'],
    printers: [{ id: 'p1', name: 'Voron', isPrimary: true }],
    effectiveLocationId: 'loc-shop',
    effectiveLocationName: 'Workshop',
    isLocationDerived: true,
  };

  beforeEach(() => {
    printersState.data = printers;
  });

  const accessGuidance = 'Keep at least one printer you can access linked to this camera, then try again.';
  const invalidDetails = 'The camera could not be saved because some of its details are not valid. Check the printers and location, then try again.';
  const accessProblem = { type: 'https://printfarmer.dev/problems/camera_printer_access_required', code: 'camera_printer_access_required' };
  it.each([
    ['the printer-access code', 400, accessProblem, accessGuidance, invalidDetails],
    ['no code', 400, { type: 'https://tools.ietf.org/html/rfc9110#section-15.5.1' }, invalidDetails, accessGuidance],
    ['the printer-access code on HTTP 422', 422, accessProblem, invalidDetails, accessGuidance],
  ])('gives static guidance when unlinking the last visible printer is rejected with %s', async (_label, statusCode, problemType, expected, other) => {
    const serverMessage = 'Keep at least one printer you can access linked to this camera.';
    // Shape produced by httpClient for the API's ValidationProblemDetails.
    service.updateCamera.mockRejectedValue({
      message: serverMessage,
      statusCode,
      details: serverMessage,
      data: { ...problemType, title: 'One or more validation errors occurred.', status: statusCode, errors: { PrinterIds: [serverMessage] }, traceId: '00-trace-p-hidden' },
      isAxiosError: true,
      isTimeout: false,
    });
    await loadModal(singlePrinterCamera);
    fireEvent.click(screen.getByLabelText('Voron'));
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    const alert = (await screen.findByText('Could not save camera')).closest('[role="alert"]');
    expect(service.updateCamera).toHaveBeenCalledWith('camera-1', { originalPrinterIds: ['p1'], printerIds: [] });
    expect(alert).toHaveTextContent(expected);
    expect(alert).not.toHaveTextContent(other);
    for (const serverText of [serverMessage, 'validation errors', 'printfarmer.dev', 'rfc9110', 'p-hidden']) {
      expect(document.body.textContent).not.toContain(serverText);
    }
    expect(screen.getByLabelText('Voron')).not.toBeChecked();
    expect(toastMock.error).not.toHaveBeenCalled();
  });

  it.each([400, 422])('shows static printer-order guidance only for the coded 400 (HTTP %i)', async (statusCode) => {
    const serverText = 'Private printer details';
    const guidance = 'This printer order cannot be saved. Change the linked printers or ask a farm admin for help.';
    service.updateCamera.mockRejectedValue({
      message: serverText,
      statusCode,
      data: {
        type: 'https://printfarmer.dev/problems/camera_printer_order_conflict',
        code: 'camera_printer_order_conflict',
        status: statusCode,
        title: serverText,
      },
      isAxiosError: true,
      isTimeout: false,
    });
    await loadModal(singlePrinterCamera);
    fireEvent.click(screen.getByLabelText('Bambu'));
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));

    const alert = (await screen.findByText('Could not save camera')).closest('[role="alert"]');
    expect(alert).toHaveTextContent(statusCode === 400 ? guidance : invalidDetails);
    expect(alert).not.toHaveTextContent(statusCode === 400 ? invalidDetails : guidance);
    expect(document.body.textContent).not.toContain(serverText);
    expect(screen.getByLabelText('Bambu')).toBeChecked();
  });

  it('derives and disables the location when exactly one printer is linked', async () => {
    await loadModal(singlePrinterCamera);
    const location = screen.getByLabelText('Location');
    expect(location).toBeDisabled();
    expect(location).toHaveValue('Workshop');
    expect(screen.getByText('Location follows Voron')).toBeInTheDocument();
    expect(screen.getByLabelText('Voron')).toBeChecked();
    expect(screen.getByLabelText('Bambu')).not.toBeChecked();
  });

  it('shows the newly selected printer location when switching the single linked printer', async () => {
    await loadModal(singlePrinterCamera);
    fireEvent.click(screen.getByLabelText('Voron'));
    fireEvent.click(screen.getByLabelText('Bambu'));
    expect(screen.getByLabelText('Location')).toHaveValue('Office');
    expect(screen.getByText('Location follows Bambu')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    const request = service.updateCamera.mock.calls[0][1];
    expect(request.printerIds).toEqual(['p2']);
    expect(request).not.toHaveProperty('locationId');
    expect(request).not.toHaveProperty('clearLocationId');
    expect(request).not.toHaveProperty('printerId');
    expect(request).not.toHaveProperty('location');
  });

  it('makes the location settable for an unlinked camera and sends the chosen locationId', async () => {
    await loadModal();
    const location = await screen.findByRole('combobox', { name: 'Location' });
    expect(location).toBeEnabled();
    await screen.findByRole('option', { name: 'Workshop' });
    fireEvent.change(location, { target: { value: 'loc-shop' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    const request = service.updateCamera.mock.calls[0][1];
    expect(request.locationId).toBe('loc-shop');
    expect(request).not.toHaveProperty('printerIds');
  });

  it('sends clearLocationId when an explicit location is cleared', async () => {
    await loadModal({ ...camera, locationId: 'loc-office', effectiveLocationId: 'loc-office', effectiveLocationName: 'Office' });
    const location = screen.getByRole('combobox', { name: 'Location' });
    await screen.findByRole('option', { name: 'Workshop' });
    expect(location).toHaveValue('loc-office');
    fireEvent.change(location, { target: { value: '' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    const request = service.updateCamera.mock.calls[0][1];
    expect(request.clearLocationId).toBe(true);
    expect(request).not.toHaveProperty('locationId');
  });

  it('links several printers with the chosen primary first and a settable location', async () => {
    await loadModal(singlePrinterCamera);
    fireEvent.click(screen.getByLabelText('Bambu'));

    const location = screen.getByRole('combobox', { name: 'Location' });
    expect(location).toBeEnabled();
    expect(location).toHaveValue('loc-shop');
    fireEvent.change(screen.getByLabelText('Primary Printer'), { target: { value: 'p2' } });
    fireEvent.change(location, { target: { value: 'loc-office' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));

    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    const request = service.updateCamera.mock.calls[0][1];
    expect(request.printerIds).toEqual(['p2', 'p1']);
    expect(request.locationId).toBe('loc-office');
  });

  const multiPrinterCamera: DisplayCameraDto = {
    ...singlePrinterCamera,
    printerIds: ['p2', 'p1'],
    printers: [
      { id: 'p2', name: 'Bambu', isPrimary: true },
      { id: 'p1', name: 'Voron', isPrimary: false },
    ],
    locationId: 'loc-office',
    effectiveLocationId: 'loc-office',
    effectiveLocationName: 'Office',
    isLocationDerived: false,
  };

  it('sends only the rename, not stale scalar, location or link values', async () => {
    await loadModal(multiPrinterCamera);
    expect(screen.getByLabelText('Voron')).toBeChecked();
    expect(screen.getByLabelText('Bambu')).toBeChecked();
    expect(screen.getByLabelText('Primary Printer')).toHaveValue('p2');
    fireEvent.change(screen.getByLabelText(/Camera Name/), { target: { value: 'Renamed' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    const request = service.updateCamera.mock.calls[0][1];
    expect(request).toEqual({ name: 'Renamed' });
  });

  it('sends explicit representative intent when the selected printer is kept and the old one is removed', async () => {
    await loadModal(multiPrinterCamera);
    fireEvent.change(screen.getByLabelText('Primary Printer'), { target: { value: 'p1' } });
    fireEvent.click(screen.getByLabelText('Bambu'));
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));

    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    expect(service.updateCamera.mock.calls[0][1]).toMatchObject({
      printerIds: ['p1'],
      representativePrinterId: 'p1',
    });
  });

  it.each([
    { remove: null, expected: { printerIds: ['p2', 'p1'], representativePrinterId: 'p2' } },
    { remove: 'Voron', expected: { printerIds: ['p2'], representativePrinterId: 'p2' } },
    { remove: 'Bambu', expected: { printerIds: ['p1'] } },
  ])('saves a reselected original representative unless unlinked (remove: $remove)', async ({ remove, expected }) => {
    await loadModal(multiPrinterCamera);
    const primary = screen.getByLabelText('Primary Printer');
    const save = screen.getByRole('button', { name: 'Save Camera' });
    expect(save).toBeDisabled();
    fireEvent.change(primary, { target: { value: 'p1' } });
    fireEvent.change(primary, { target: { value: 'p2' } });
    if (remove) fireEvent.click(screen.getByLabelText(remove));

    expect(save).toBeEnabled();
    fireEvent.click(save);
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalledWith(multiPrinterCamera.id, {
      originalPrinterIds: ['p2', 'p1'],
      ...expected,
    }));
  });

  it('omits the untouched name without dropping it from the success message', async () => {
    await loadModal(multiPrinterCamera);
    fireEvent.change(screen.getByLabelText('Description'), { target: { value: 'Bench' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(toastMock.success).toHaveBeenCalledWith(`Camera "${multiPrinterCamera.name}" updated`));
    expect(service.updateCamera).toHaveBeenCalledWith(multiPrinterCamera.id, { description: 'Bench' });
  });

  it('sends the opening printer list separately from newly selected printers', async () => {
    printersState.data = [...printers, { id: 'p3', name: 'Prusa' }];
    await loadModal(multiPrinterCamera);
    fireEvent.click(screen.getByLabelText('Prusa'));
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    expect(service.updateCamera.mock.calls[0][1]).toEqual({
      originalPrinterIds: ['p2', 'p1'],
      printerIds: ['p2', 'p1', 'p3'],
    });
  });

  it('sends an empty opening list when linking a standalone camera', async () => {
    await loadModal();
    fireEvent.click(screen.getByLabelText('Voron'));
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalledWith(camera.id, {
      originalPrinterIds: [],
      printerIds: ['p1'],
    }));
  });

  function loadThreePrinterCamera() {
    printersState.data = [...printers, { id: 'p3', name: 'Prusa' }];
    return loadModal({
      ...multiPrinterCamera,
      printerIds: ['p2', 'p1', 'p3'],
      printers: [...multiPrinterCamera.printers!, { id: 'p3', name: 'Prusa', isPrimary: false }],
    });
  }

  it.each([
    { edit: 'rename', expected: { name: 'Renamed' } },
    { edit: 'reselect primary', expected: {
      originalPrinterIds: ['p2', 'p1', 'p3'],
      printerIds: ['p2', 'p1', 'p3'],
      representativePrinterId: 'p2',
    } },
  ])('treats a non-primary relink as unchanged until a real edit: $edit', async ({ edit, expected }) => {
    await loadThreePrinterCamera();
    const save = screen.getByRole('button', { name: 'Save Camera' });
    const primary = screen.getByLabelText('Primary Printer');
    const voron = screen.getByLabelText('Voron');
    expect(save).toBeDisabled();
    fireEvent.click(voron);
    expect(save).toBeEnabled();
    fireEvent.click(voron);
    expect(primary).toHaveValue('p2');
    expect(save).toBeDisabled();
    fireEvent.click(save);
    expect(service.updateCamera).not.toHaveBeenCalled();

    if (edit === 'rename') {
      fireEvent.change(screen.getByLabelText(/Camera Name/), { target: { value: 'Renamed' } });
    } else {
      fireEvent.change(primary, { target: { value: 'p1' } });
      fireEvent.change(primary, { target: { value: 'p2' } });
    }
    expect(save).toBeEnabled();
    fireEvent.click(save);
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalledWith(multiPrinterCamera.id, expected));
  });

  it.each([
    { edit: 'choosing a second primary', relink: null, expected: { printerIds: ['p1', 'p2', 'p3'], representativePrinterId: 'p1' } },
    // A relinked printer is listed last, so relinking the primary shows and saves the next printer as primary.
    { edit: 'unlinking and relinking the primary printer', relink: 'Bambu', expected: { printerIds: ['p1', 'p2', 'p3'] } },
  ])('keeps the opening order of links the user did not move after $edit', async ({ relink, expected }) => {
    await loadThreePrinterCamera();
    if (relink) {
      fireEvent.click(screen.getByLabelText(relink));
      fireEvent.click(screen.getByLabelText(relink));
    } else {
      fireEvent.change(screen.getByLabelText('Primary Printer'), { target: { value: 'p3' } });
      fireEvent.change(screen.getByLabelText('Primary Printer'), { target: { value: 'p1' } });
    }

    expect(screen.getByLabelText('Primary Printer')).toHaveValue(expected.printerIds[0]);
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalledWith(multiPrinterCamera.id, {
      originalPrinterIds: ['p2', 'p1', 'p3'],
      ...expected,
    }));
  });

  it('keeps the check order of added printers after temporary primary choices', async () => {
    printersState.data = [...printers, { id: 'p3', name: 'Prusa' }];
    await loadModal(singlePrinterCamera);
    fireEvent.click(screen.getByLabelText('Bambu'));
    fireEvent.click(screen.getByLabelText('Prusa'));
    fireEvent.change(screen.getByLabelText('Primary Printer'), { target: { value: 'p3' } });
    fireEvent.change(screen.getByLabelText('Primary Printer'), { target: { value: 'p1' } });

    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    const request = service.updateCamera.mock.calls[0][1];
    expect(request.printerIds).toEqual(['p1', 'p2', 'p3']);
    expect(request.representativePrinterId).toBe('p1');
    expect(request.originalPrinterIds).toEqual(['p1']);
  });

  it.each([
    { uncheck: 'Prusa', shown: 'p1', expected: { printerIds: ['p1', 'p2'] } },
    { uncheck: null, shown: 'p2', expected: { printerIds: ['p2', 'p1', 'p3'], representativePrinterId: 'p2' } },
  ])('drops earlier primary choices when the chosen primary is unchecked (uncheck: $uncheck)', async ({ uncheck, shown, expected }) => {
    printersState.data = [...printers, { id: 'p3', name: 'Prusa' }];
    await loadModal(singlePrinterCamera);
    fireEvent.click(screen.getByLabelText('Bambu'));
    fireEvent.click(screen.getByLabelText('Prusa'));
    const primary = screen.getByLabelText('Primary Printer');
    fireEvent.change(primary, { target: { value: 'p2' } });
    if (uncheck) {
      fireEvent.change(primary, { target: { value: 'p3' } });
      fireEvent.click(screen.getByLabelText(uncheck));
    }

    expect(primary).toHaveValue(shown);
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalledWith(singlePrinterCamera.id, {
      originalPrinterIds: ['p1'],
      ...expected,
    }));
  });

  it('shows the derived location read-only whenever the server reports it as derived', async () => {
    await loadModal({ ...multiPrinterCamera, isLocationDerived: true, effectiveLocationName: 'Office' });
    expect(screen.getByLabelText('Location')).toBeDisabled();
    expect(screen.getByLabelText('Location')).toHaveValue('Office');
    fireEvent.change(screen.getByLabelText(/Camera Name/), { target: { value: 'Renamed' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    const request = service.updateCamera.mock.calls[0][1];
    expect(request).not.toHaveProperty('locationId');
    expect(request).not.toHaveProperty('clearLocationId');
  });

  it('prevents unlinking the locked printer when opened from Edit Printer', async () => {
    await loadModal(multiPrinterCamera, 'p1');
    const locked = screen.getByLabelText('Voron');
    expect(locked).toBeChecked();
    expect(locked).toBeDisabled();
    expect(screen.getByText(/Voron stays linked while editing from that printer/)).toBeInTheDocument();
    expect(screen.getByLabelText('Bambu')).toBeEnabled();
    fireEvent.click(screen.getByLabelText('Bambu'));
    fireEvent.click(screen.getByRole('button', { name: 'Save Camera' }));
    await waitFor(() => expect(service.updateCamera).toHaveBeenCalled());
    expect(service.updateCamera.mock.calls[0][1].printerIds).toEqual(['p1']);
  });
});
