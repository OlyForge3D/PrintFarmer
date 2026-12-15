import { useEffect, useMemo, useRef, useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { toast } from 'sonner';
import { Modal } from '@/common/components/modals/Modal';
import { Alert, Button, Checkbox, FormField, Input, Select, Textarea, Toggle } from '@/common/components/ui';
import { PrinterSearchIcon } from '@/common/components/icons/MdiIcons';
import { usePrinters } from '@/common/hooks/useApi';
import { isApiError } from '@/common/utils/apiErrors';
import { cameraService } from '@/services/cameraService';
import { locationService } from '@/services/locationService';
import type { CameraConfigDto, DisplayCameraDto, UpdateCameraDto } from '@/types/api';

interface EditCameraModalProps {
  camera: DisplayCameraDto | null;
  isOpen: boolean;
  onClose: () => void;
  onSuccess: () => void | Promise<void>;
  /** Printer whose link cannot be removed here, e.g. when opened from that printer's Edit Printer dialog. */
  lockPrinterId?: string;
}

interface EditCameraFormData {
  name: string;
  description: string;
  streamUrl: string;
  snapshotUrl: string;
  sortOrder: number;
  isEnabled: boolean;
  /** Linked printers; the primary printer is always first. */
  printerIds: string[];
  /** Explicit location, only used when the camera is not linked to exactly one printer. */
  locationId: string;
}

const emptyFormData: EditCameraFormData = {
  name: '',
  description: '',
  streamUrl: '',
  snapshotUrl: '',
  sortOrder: 0,
  isEnabled: true,
  printerIds: [],
  locationId: '',
};

function getInitialPrinterIds(camera: DisplayCameraDto): string[] {
  const linkedIds = camera.printerIds ?? [];
  if (linkedIds.length > 0) return [...linkedIds];
  return camera.printerId ? [camera.printerId] : [];
}

function getInitialLocationId(camera: DisplayCameraDto): string {
  return camera.locationId ?? camera.effectiveLocationId ?? '';
}

const sameIds = (a: readonly string[], b: readonly string[]) =>
  a.length === b.length && a.every((id, index) => id === b[index]);

const fieldDetails = {
  name: { id: 'edit-camera-name', message: 'Enter a camera name between 1 and 256 characters.' },
  streamUrl: { id: 'edit-camera-stream-url', message: 'Enter a valid HTTP, HTTPS, or RTSP stream URL of at most 2048 characters.' },
  snapshotUrl: { id: 'edit-camera-snapshot-url', message: 'Enter a valid HTTP or HTTPS snapshot URL of at most 2048 characters.' },
  description: { id: 'edit-camera-description', message: 'Enter a description of at most 1024 characters.' },
  sortOrder: { id: 'edit-camera-sort-order', message: 'Enter a valid whole number for sort order.' },
} as const;
type ErrorField = keyof typeof fieldDetails;

const missingEndpointMessage = 'Add a stream URL or snapshot URL.';
const relayNotEnabledMessage = 'RTSP streams need the go2rtc relay, which is not enabled. Enable the relay or use an HTTP or HTTPS stream URL.';
const relayUnavailableMessage = 'The go2rtc relay could not register this RTSP stream. Check that the relay is running and the camera is reachable, or use an HTTP or HTTPS stream URL.';

/** Static copy only: server text can echo URLs, which may carry camera credentials. */
function getSaveFailureMessage(err: unknown): string {
  const status = isApiError(err) ? err.statusCode : undefined;
  if (status === 403) return 'You do not have permission to change this camera.';
  if (status === 404) return 'This camera no longer exists. Close this dialog and reload the camera list.';
  if (status === 400 || status === 409 || status === 422) {
    return 'The camera could not be saved because some of its details are not valid. Check the printers and location, then try again.';
  }
  if (status !== undefined && status >= 500) return 'The server could not save the camera. Try again in a moment.';
  return 'The camera could not be saved. Check your connection and try again.';
}

function getServerFieldErrors(err: unknown): { fields: Partial<Record<ErrorField, string>>; hasUnattributed: boolean } {
  const fields: Partial<Record<ErrorField, string>> = {};
  if (!isApiError(err) || (err.statusCode !== 400 && err.statusCode !== 422) ||
      !err.data || typeof err.data !== 'object') return { fields, hasUnattributed: true };
  const body = err.data as Record<string, unknown>;
  if (body.code === 'camera_name_conflict') {
    return { fields: { name: 'Choose a camera name that is not already in use.' }, hasUnattributed: false };
  }
  const source = body.errors && typeof body.errors === 'object'
    ? body.errors as Record<string, unknown> : body;
  let hasUnattributed = false;
  for (const [key, value] of Object.entries(source)) {
    if (!Array.isArray(value) || !value.some((item) => typeof item === 'string' && item.length > 0)) continue;
    const field = key.replace(/^\$\./, '').toLowerCase();
    const match = (Object.keys(fieldDetails) as ErrorField[]).find((candidate) => candidate.toLowerCase() === field);
    if (match) {
      const relayMessage = match === 'streamUrl'
        ? value.find((item): item is string => typeof item === 'string' && /relay/i.test(item))
        : undefined;
      // The two relay failures need different advice; the server wording tells them apart.
      fields[match] = relayMessage === undefined
        ? fieldDetails[match].message
        : /not enabled/i.test(relayMessage) ? relayNotEnabledMessage : relayUnavailableMessage;
    } else hasUnattributed = true;
  }
  return { fields, hasUnattributed: hasUnattributed || Object.keys(fields).length === 0 };
}

export function EditCameraModal({ camera, isOpen, onClose, onSuccess, lockPrinterId }: EditCameraModalProps) {
  const { data: printers = [] } = usePrinters({ enabled: isOpen });
  const { data: locations = [] } = useQuery({
    queryKey: ['locations', 'all'],
    queryFn: () => locationService.getAllLocations(),
    enabled: isOpen,
    staleTime: 300_000,
  });
  const [formData, setFormData] = useState<EditCameraFormData>(emptyFormData);
  const [validationErrors, setValidationErrors] = useState<Record<string, string>>({});
  const [error, setError] = useState<string | null>(null);
  const [isSaving, setIsSaving] = useState(false);
  const [focusErrors, setFocusErrors] = useState(false);
  const [config, setConfig] = useState<CameraConfigDto | null>(null);
  const [configError, setConfigError] = useState(false);

  const missingEndpoint = validationErrors.streamUrl === missingEndpointMessage;
  const saveErrorRef = useRef<HTMLDivElement>(null);

  // Declared before the focus effect so a field error, when there is one, keeps the final scroll position.
  useEffect(() => {
    // The alert sits at the top of the scrolling body, out of sight once the form is scrolled down.
    if (error) saveErrorRef.current?.scrollIntoView?.({ block: 'nearest' });
  }, [error]);

  useEffect(() => {
    if (!focusErrors || isSaving) return;
    const first = (Object.keys(fieldDetails) as ErrorField[]).find((field) => validationErrors[field]);
    const input = first ? document.getElementById(fieldDetails[first].id) : null;
    // Centre the field so its error text is not left behind the sticky footer on short screens.
    input?.focus({ preventScroll: true });
    input?.scrollIntoView?.({ block: 'center' });
    setFocusErrors(false);
  }, [focusErrors, isSaving, validationErrors]);

  const detectEndpointsMutation = useMutation({
    mutationFn: (printerId: string) => cameraService.detectCameraEndpoints({ printerId }),
    onSuccess: (result) => {
      setFormData((previous) => ({
        ...previous,
        streamUrl: result.streamUrl ?? previous.streamUrl,
        snapshotUrl: result.snapshotUrl ?? previous.snapshotUrl,
      }));
      setValidationErrors((previous) => {
        const next = { ...previous };
        delete next.streamUrl;
        delete next.snapshotUrl;
        return next;
      });
      toast.success('Camera endpoints detected');
    },
    onError: (err) => {
      const message = err instanceof Error ? err.message : 'Failed to detect camera endpoints';
      toast.error(`Failed to detect camera endpoints: ${message}`);
    },
  });

  useEffect(() => {
    setConfig(null);
    setConfigError(false);
    if (!isOpen || !camera) return;
    let cancelled = false;
    setFormData({
      name: camera.name,
      description: camera.description ?? '',
      streamUrl: '',
      snapshotUrl: '',
      sortOrder: camera.sortOrder,
      isEnabled: camera.isEnabled,
      printerIds: getInitialPrinterIds(camera),
      locationId: getInitialLocationId(camera),
    });
    setValidationErrors({});
    setError(null);
    void cameraService.getCameraConfig(camera.id).then((loadedConfig) => {
      if (cancelled) return;
      setConfig(loadedConfig);
      setFormData((previous) => ({
        ...previous,
        streamUrl: loadedConfig.streamUrl ?? '',
        snapshotUrl: loadedConfig.snapshotUrl ?? '',
      }));
    }).catch(() => {
      if (!cancelled) setConfigError(true);
    });
    return () => { cancelled = true; };
  }, [camera, isOpen]);

  const hasChanges = useMemo(() => {
    if (!camera || !config) return false;

    return (
      formData.name !== camera.name ||
      formData.description !== (camera.description ?? '') ||
      formData.streamUrl.trim() !== (config.streamUrl ?? '') ||
      formData.snapshotUrl.trim() !== (config.snapshotUrl ?? '') ||
      formData.sortOrder !== camera.sortOrder ||
      formData.isEnabled !== camera.isEnabled ||
      !sameIds(formData.printerIds, getInitialPrinterIds(camera)) ||
      (formData.printerIds.length !== 1 && formData.locationId !== getInitialLocationId(camera))
    );
  }, [camera, config, formData]);

  const setField = <K extends keyof EditCameraFormData>(field: K, value: EditCameraFormData[K]) => {
    setFormData((previous) => ({ ...previous, [field]: value }));
    setValidationErrors((previous) => {
      const sharedError = (field === 'streamUrl' || field === 'snapshotUrl') && previous.streamUrl === missingEndpointMessage;
      if (!sharedError && !previous[field]) return previous;
      if (sharedError && (typeof value !== 'string' || !value.trim())) return previous;
      const next = { ...previous };
      delete next[sharedError ? 'streamUrl' : field];
      return next;
    });
    setError(null);
  };

  const printerOptions = useMemo(() => {
    const options = printers.map((printer) => ({
      id: printer.id,
      name: printer.name,
      locationName: printer.location?.name ?? null,
    }));
    for (const linked of camera?.printers ?? []) {
      if (!options.some((option) => option.id === linked.id)) {
        options.push({ id: linked.id, name: linked.name, locationName: null });
      }
    }
    return options;
  }, [camera?.printers, printers]);

  const primaryPrinterId = formData.printerIds[0] ?? '';
  const getPrinterName = (printerId: string) =>
    printerOptions.find((option) => option.id === printerId)?.name ?? 'Unknown printer';

  // Location follows the printer when exactly one is linked, or while the server still reports a derived location.
  const derivedLocation = useMemo(() => {
    const unchangedDerived = !!camera?.isLocationDerived && sameIds(getInitialPrinterIds(camera), formData.printerIds);
    if (formData.printerIds.length !== 1 && !unchangedDerived) return null;
    const [printerId] = formData.printerIds;
    const option = printerOptions.find((printerOption) => printerOption.id === printerId);
    return {
      printerName: option?.name ?? 'the linked printer',
      locationName: (unchangedDerived ? camera?.effectiveLocationName : option?.locationName) ?? 'No location assigned',
    };
  }, [camera, formData.printerIds, printerOptions]);

  const togglePrinter = (printerId: string, checked: boolean) => {
    if (!checked && printerId === lockPrinterId) return;
    setField(
      'printerIds',
      checked
        ? [...formData.printerIds.filter((id) => id !== printerId), printerId]
        : formData.printerIds.filter((id) => id !== printerId),
    );
  };

  const setPrimaryPrinter = (printerId: string) => {
    setField('printerIds', [printerId, ...formData.printerIds.filter((id) => id !== printerId)]);
  };

  const validateForm = (): boolean => {
    const errors: Record<string, string> = {};

    if (!formData.name.trim()) {
      errors.name = 'Camera name is required.';
    }

    const streamConfigured = !!formData.streamUrl.trim()
      || (config?.streamUrlHasCredentials && formData.streamUrl === (config.streamUrl ?? ''));
    const snapshotConfigured = !!formData.snapshotUrl.trim()
      || (config?.snapshotUrlHasCredentials && formData.snapshotUrl === (config.snapshotUrl ?? ''));
    if (!streamConfigured && !snapshotConfigured) {
      errors.streamUrl = missingEndpointMessage;
    }

    setValidationErrors(errors);
    if (Object.keys(errors).length > 0) setFocusErrors(true);
    return Object.keys(errors).length === 0;
  };

  const handleSubmit = async () => {
    if (!camera || !config || configError || !validateForm()) return;

    const request: UpdateCameraDto = {
      name: formData.name.trim(),
      description: formData.description.trim(),
      sortOrder: formData.sortOrder,
      isEnabled: formData.isEnabled,
    };
    if (!sameIds(formData.printerIds, getInitialPrinterIds(camera))) {
      request.printerIds = formData.printerIds;
    }
    // Unchanged links are omitted so the backend keeps every linked printer and the primary ordering.
    // A camera linked to exactly one printer always follows that printer's location.
    if (!derivedLocation) {
      if (formData.locationId) {
        request.locationId = formData.locationId;
      } else if (camera.locationId || camera.effectiveLocationId) {
        request.clearLocationId = true;
      }
    }
    if (formData.streamUrl.trim() !== (config.streamUrl ?? '')) {
      request.streamUrl = formData.streamUrl.trim();
    }
    if (formData.snapshotUrl.trim() !== (config.snapshotUrl ?? '')) {
      request.snapshotUrl = formData.snapshotUrl.trim();
    }

    try {
      setIsSaving(true);
      setError(null);
      await cameraService.updateCamera(camera.id, request);
      await onSuccess();
      toast.success(`Camera "${request.name}" updated`);
      onClose();
    } catch (err) {
      const { fields, hasUnattributed } = getServerFieldErrors(err);
      if (Object.keys(fields).length > 0) {
        setValidationErrors(fields);
        setFocusErrors(true);
      }
      if (hasUnattributed) {
        // No toast: the alert below is persistent, scrolled into view and announced, so a toast would repeat it.
        setError(getSaveFailureMessage(err));
      }
    } finally {
      setIsSaving(false);
    }
  };

  const handleDetectEndpoints = () => {
    if (!primaryPrinterId) {
      toast.error('Select a printer before detecting camera endpoints.');
      return;
    }

    detectEndpointsMutation.mutate(primaryPrinterId);
  };

  const handleClose = () => {
    if (isSaving) return;
    onClose();
  };

  return (
    <Modal
      isOpen={isOpen}
      onClose={handleClose}
      title="Edit Camera"
      size="lg"
      isDisabled={isSaving}
      footer={
        <>
          <Button type="button" variant="secondary" onClick={handleClose} disabled={isSaving}>
            Cancel
          </Button>
          <Button type="button" onClick={handleSubmit} loading={isSaving} disabled={!config || configError || !hasChanges}>
            Save Camera
          </Button>
        </>
      }
    >
      <fieldset disabled={!config || configError || isSaving} className="space-y-4">
        <legend className="sr-only">Camera configuration</legend>
        {configError ? (
          <Alert type="error" title="Could not load camera configuration">
            Close and reopen this dialog to retry. No camera changes can be saved until configuration loads.
          </Alert>
        ) : !config && (
          <p role="status">Loading camera configuration…</p>
        )}
        {error && (
          <div ref={saveErrorRef} className="scroll-mt-4">
            <Alert type="error" title="Could not save camera">
              {error}
            </Alert>
          </div>
        )}

        <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
          <FormField label="Camera Name" htmlFor={fieldDetails.name.id} required error={validationErrors.name} errorId="edit-camera-name-error">
            <Input
              id={fieldDetails.name.id}
              value={formData.name}
              onChange={(event) => setField('name', event.target.value)}
              invalid={Boolean(validationErrors.name)}
              aria-invalid={validationErrors.name ? true : undefined}
              aria-describedby={validationErrors.name ? 'edit-camera-name-error' : undefined}
              aria-required="true"
              placeholder="Workshop Camera 1"
            />
          </FormField>

          {derivedLocation ? (
            <FormField
              label="Location"
              htmlFor="edit-camera-location"
              helper={`Location follows ${derivedLocation.printerName}`}
            >
              <Input id="edit-camera-location" value={derivedLocation.locationName} disabled readOnly />
            </FormField>
          ) : (
            <FormField
              label="Location"
              htmlFor="edit-camera-location"
              helper="Where this camera is installed. Cameras linked to a single printer follow that printer's location."
            >
              <Select
                id="edit-camera-location"
                value={formData.locationId}
                onChange={(event) => setField('locationId', event.target.value)}
              >
                <option value="">No location</option>
                {locations.map((location) => (
                  <option key={location.id} value={location.id}>
                    {location.path || location.name}
                  </option>
                ))}
                {formData.locationId && !locations.some((location) => location.id === formData.locationId) && (
                  <option value={formData.locationId}>{camera?.effectiveLocationName ?? 'Current location'}</option>
                )}
              </Select>
            </FormField>
          )}
        </div>

        <fieldset className="space-y-3 rounded-sm border border-pf-border p-3" aria-describedby="edit-camera-printers-help">
          <legend className="px-1 text-sm font-medium text-pf-text-primary">Linked Printers</legend>
          <p id="edit-camera-printers-help" className="text-sm text-pf-text-secondary">
            Link this camera to any number of printers. With no printers or several printers, choose the location below.
          </p>
          {lockPrinterId && formData.printerIds.includes(lockPrinterId) ? (
            <p id="edit-camera-locked-printer-help" className="text-sm text-pf-text-tertiary">
              {getPrinterName(lockPrinterId)} stays linked while editing from that printer; remove the camera from its camera list instead.
            </p>
          ) : null}
          {printerOptions.length === 0 ? (
            <p className="text-sm text-pf-text-tertiary">No printers available.</p>
          ) : (
            <div className="grid grid-cols-1 gap-2 sm:grid-cols-2">
              {printerOptions.map((printer) => (
                <Checkbox
                  key={printer.id}
                  id={`edit-camera-printer-${printer.id}`}
                  label={printer.name}
                  checked={formData.printerIds.includes(printer.id)}
                  disabled={printer.id === lockPrinterId && formData.printerIds.includes(printer.id)}
                  aria-describedby={printer.id === lockPrinterId ? 'edit-camera-locked-printer-help' : undefined}
                  onChange={(event) => togglePrinter(printer.id, event.target.checked)}
                />
              ))}
            </div>
          )}

          <div className="grid grid-cols-1 gap-4 md:grid-cols-[1fr_auto] md:items-end">
            {formData.printerIds.length > 1 ? (
              <FormField
                label="Primary Printer"
                htmlFor="edit-camera-primary-printer"
                helper="Used for endpoint detection and as the camera's representative printer."
              >
                <Select
                  id="edit-camera-primary-printer"
                  value={primaryPrinterId}
                  onChange={(event) => setPrimaryPrinter(event.target.value)}
                >
                  {formData.printerIds.map((printerId) => (
                    <option key={printerId} value={printerId}>
                      {getPrinterName(printerId)}
                    </option>
                  ))}
                </Select>
              </FormField>
            ) : (
              <p className="text-sm text-pf-text-secondary">
                {primaryPrinterId ? `Linked to ${getPrinterName(primaryPrinterId)}` : 'Not linked to a printer'}
              </p>
            )}

            <Button
              type="button"
              variant="secondary"
              onClick={handleDetectEndpoints}
              loading={detectEndpointsMutation.isPending}
              disabled={!primaryPrinterId || isSaving}
              iconLeft={<PrinterSearchIcon className="w-4 h-4" />}
              className="md:mb-0"
            >
              Detect Endpoints
            </Button>
          </div>
        </fieldset>

        <FormField
          label="Stream URL"
          htmlFor={fieldDetails.streamUrl.id}
          helper={config?.streamUrlHasCredentials
            ? 'Stored credentials are hidden. Leave this URL unchanged to preserve them; replacing it overwrites the saved URL and credentials.'
            : 'HTTP, HTTPS, or RTSP stream URL. RTSP requires a configured relay.'}
          helperId="edit-camera-stream-url-help"
          error={validationErrors.streamUrl}
          errorId="edit-camera-stream-url-error"
        >
          <Input
            id={fieldDetails.streamUrl.id}
            type="url"
            value={formData.streamUrl}
            onChange={(event) => setField('streamUrl', event.target.value)}
            invalid={Boolean(validationErrors.streamUrl)}
            aria-invalid={validationErrors.streamUrl ? true : undefined}
            aria-describedby={validationErrors.streamUrl ? 'edit-camera-stream-url-error' : 'edit-camera-stream-url-help'}
            placeholder="http://192.168.1.100:8080/stream"
          />
        </FormField>

        <FormField
          label="Snapshot URL"
          htmlFor={fieldDetails.snapshotUrl.id}
          error={validationErrors.snapshotUrl}
          errorId="edit-camera-snapshot-url-error"
          helperId="edit-camera-snapshot-url-help"
          helper={config?.snapshotUrlHasCredentials
            ? 'Stored credentials are hidden. Leave this URL unchanged to preserve them; replacing it overwrites the saved URL and credentials.'
            : undefined}
        >
          <Input
            id={fieldDetails.snapshotUrl.id}
            type="url"
            value={formData.snapshotUrl}
            onChange={(event) => setField('snapshotUrl', event.target.value)}
            invalid={missingEndpoint || Boolean(validationErrors.snapshotUrl)}
            aria-invalid={missingEndpoint || validationErrors.snapshotUrl ? true : undefined}
            aria-describedby={missingEndpoint ? 'edit-camera-stream-url-error'
              : validationErrors.snapshotUrl ? 'edit-camera-snapshot-url-error' : config?.snapshotUrlHasCredentials ? 'edit-camera-snapshot-url-help' : undefined}
            placeholder="http://192.168.1.100:8080/snapshot"
          />
        </FormField>

        <FormField label="Description" htmlFor={fieldDetails.description.id} error={validationErrors.description} errorId="edit-camera-description-error">
          <Textarea
            id={fieldDetails.description.id}
            value={formData.description}
            onChange={(event) => setField('description', event.target.value)}
            placeholder="Optional description"
            rows={3}
            invalid={Boolean(validationErrors.description)}
            aria-invalid={validationErrors.description ? true : undefined}
            aria-describedby={validationErrors.description ? 'edit-camera-description-error' : undefined}
          />
        </FormField>

        <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
          <FormField
            label="Sort Order"
            htmlFor={fieldDetails.sortOrder.id}
            helper="Lower numbers appear first."
            helperId="edit-camera-sort-order-help"
            error={validationErrors.sortOrder}
            errorId="edit-camera-sort-order-error"
          >
            <Input
              id={fieldDetails.sortOrder.id}
              type="number"
              value={formData.sortOrder}
              onChange={(event) => setField('sortOrder', Number.parseInt(event.target.value, 10) || 0)}
              className="md:max-w-32"
              invalid={Boolean(validationErrors.sortOrder)}
              aria-invalid={validationErrors.sortOrder ? true : undefined}
              aria-describedby={validationErrors.sortOrder ? 'edit-camera-sort-order-error' : 'edit-camera-sort-order-help'}
            />
          </FormField>

          <FormField label="Camera Status" htmlFor="edit-camera-enabled">
            <Toggle
              id="edit-camera-enabled"
              checked={formData.isEnabled}
              onChange={(event) => setField('isEnabled', event.target.checked)}
              label={formData.isEnabled ? 'Enabled' : 'Disabled'}
            />
          </FormField>
        </div>
      </fieldset>
    </Modal>
  );
}
