import { useId, useRef, useState, type FormEvent } from 'react';
import { Alert, Button, Checkbox, FormField, Input } from '@/common/components/ui';
import { Modal } from '@/common/components/modals/Modal';
import { getErrorMessage } from '@/common/utils/apiErrors';
import {
  useCreatePrusaConnectLocalServer,
  useTestPrusaConnectLocalConnection,
  useUpdatePrusaConnectLocalServer,
} from '@/features/prusa-connect-local/hooks/usePrusaConnectLocalServers';
import type { PrusaConnectLocalConnectionTestResult, PrusaConnectLocalServer } from '@/types/api';

interface PrusaConnectLocalServerModalProps {
  /** The server to edit; omit to add a new server. */
  server?: PrusaConnectLocalServer;
  onClose: () => void;
  onSaved: (server: PrusaConnectLocalServer) => void;
  /** Edit only: synchronizes the saved server. */
  onSync?: () => void;
  isSyncing?: boolean;
}

type FieldErrors = Partial<Record<'name' | 'url' | 'key', string>>;

const KEY_REQUIRED_FOR_NEW_URL = 'Enter the API key to use a different URL.';

/**
 * Mirrors the server's origin normalization (scheme, host and non-default port, lowercased), so
 * case, a trailing slash or an explicit default port does not demand the key again. Unparseable
 * input is left to the server, which rejects it with its own URL error.
 */
function sameOrigin(a: string, b: string): boolean {
  const origin = (value: string) => {
    try {
      return new URL(value.trim()).origin.toLowerCase();
    } catch {
      return null;
    }
  };
  const left = origin(a);
  const right = origin(b);
  return left === null || right === null || left === right;
}

export function PrusaConnectLocalServerModal({ server, onClose, onSaved, onSync, isSyncing = false }: PrusaConnectLocalServerModalProps) {
  const isEdit = !!server;
  const formId = useId();
  const ids = {
    name: `${formId}-name`,
    url: `${formId}-url`,
    key: `${formId}-key`,
    keyHelp: `${formId}-key-help`,
    syncHint: `${formId}-sync-hint`,
  };
  const [name, setName] = useState(server?.name ?? '');
  const [baseUrl, setBaseUrl] = useState(server?.baseUrl ?? '');
  const [apiKey, setApiKey] = useState('');
  const [isEnabled, setIsEnabled] = useState(server?.isEnabled ?? true);
  const [autoEnrollEnabled, setAutoEnrollEnabled] = useState(server?.autoEnrollEnabled ?? false);
  const [fieldErrors, setFieldErrors] = useState<FieldErrors>({});
  const [formError, setFormError] = useState('');
  const [testResult, setTestResult] = useState<PrusaConnectLocalConnectionTestResult | null>(null);
  // Results of a test started before the URL or key was edited are discarded.
  const testRequestRef = useRef(0);
  const nameRef = useRef<HTMLInputElement>(null);
  const urlRef = useRef<HTMLInputElement>(null);
  const keyRef = useRef<HTMLInputElement>(null);

  const createMutation = useCreatePrusaConnectLocalServer();
  const updateMutation = useUpdatePrusaConnectLocalServer();
  const testMutation = useTestPrusaConnectLocalConnection();
  const isSaving = createMutation.isPending || updateMutation.isPending;

  const isDirty = !server
    || name.trim() !== server.name
    || baseUrl.trim() !== server.baseUrl
    || apiKey.trim() !== ''
    || isEnabled !== server.isEnabled
    || autoEnrollEnabled !== server.autoEnrollEnabled;
  const keyRequiredForUrl = !!server?.hasApiKey && !sameOrigin(baseUrl, server.baseUrl) && !apiKey.trim();

  const invalidateTest = () => {
    testRequestRef.current += 1;
    setTestResult(null);
  };

  const focusFirstError = (errors: FieldErrors) => {
    if (errors.name) nameRef.current?.focus();
    else if (errors.url) urlRef.current?.focus();
    else if (errors.key) keyRef.current?.focus();
  };

  const validate = (): boolean => {
    const errors: FieldErrors = {};
    if (!name.trim()) errors.name = 'Name is required.';
    if (!baseUrl.trim()) errors.url = 'URL is required.';
    else if (keyRequiredForUrl) errors.key = KEY_REQUIRED_FOR_NEW_URL;
    setFieldErrors(errors);
    setFormError('');
    focusFirstError(errors);
    return Object.keys(errors).length === 0;
  };

  const handleTest = async () => {
    if (!baseUrl.trim()) {
      const errors = { url: 'URL is required.' };
      setFieldErrors(errors);
      focusFirstError(errors);
      return;
    }
    setFieldErrors({});
    setFormError('');
    invalidateTest();
    const requestId = testRequestRef.current;
    let result: PrusaConnectLocalConnectionTestResult;
    try {
      result = await testMutation.mutateAsync({
        serverId: server?.id,
        baseUrl: baseUrl.trim(),
        apiKey: apiKey.trim() || undefined,
      });
    } catch (error) {
      result = { succeeded: false, error: getErrorMessage(error, 'The connection test failed.'), devicesFound: 0 };
    }
    if (requestId === testRequestRef.current) setTestResult(result);
  };

  const handleSubmit = async (event: FormEvent) => {
    event.preventDefault();
    if (!validate()) return;
    try {
      const saved = server
        ? await updateMutation.mutateAsync({
            id: server.id,
            request: {
              name: name.trim(),
              baseUrl: baseUrl.trim(),
              apiKey: apiKey.trim() || undefined,
              isEnabled,
              autoEnrollEnabled,
            },
          })
        : await createMutation.mutateAsync({
            name: name.trim(),
            baseUrl: baseUrl.trim(),
            apiKey: apiKey.trim() || undefined,
            isEnabled,
            autoEnrollEnabled,
          });
      onSaved(saved);
    } catch (error) {
      setFormError(getErrorMessage(error, 'Failed to save the server.'));
    }
  };

  const footer = (
    <div className="flex w-full flex-wrap items-center justify-between gap-2">
      <div className="flex flex-wrap items-center gap-2">
        <Button variant="secondary" type="button" onClick={handleTest} loading={testMutation.isPending}>
          Test connection
        </Button>
        {isEdit && onSync && (
          <>
            <Button
              variant="secondary"
              type="button"
              onClick={onSync}
              loading={isSyncing}
              disabled={isDirty}
              aria-describedby={isDirty ? ids.syncHint : undefined}
            >
              Sync now
            </Button>
            {isDirty && <span id={ids.syncHint} className="text-xs text-pf-text-secondary">Save changes before syncing.</span>}
          </>
        )}
      </div>
      <div className="flex flex-wrap gap-2">
        <Button variant="secondary" type="button" onClick={onClose}>Cancel</Button>
        <Button variant="primary" type="submit" form={formId} loading={isSaving}>Save</Button>
      </div>
    </div>
  );

  const keyHelp = isEdit ? 'Leave blank to keep the saved key.' : 'Write-only; the saved key is never displayed.';

  return (
    <Modal
      isOpen
      onClose={onClose}
      title={isEdit ? 'Edit Prusa Connect Local server' : 'Add Prusa Connect Local server'}
      size="md"
      footer={footer}
    >
      <form id={formId} onSubmit={handleSubmit} className="space-y-4" noValidate>
        {formError && <Alert variant="error">{formError}</Alert>}
        <FormField label="Name" htmlFor={ids.name} required error={fieldErrors.name} errorId={`${ids.name}-error`}>
          <Input
            ref={nameRef}
            id={ids.name}
            value={name}
            onChange={(e) => setName(e.target.value)}
            placeholder="Server name"
            autoComplete="off"
            aria-required="true"
            invalid={!!fieldErrors.name}
            aria-invalid={!!fieldErrors.name}
            aria-describedby={fieldErrors.name ? `${ids.name}-error` : undefined}
          />
        </FormField>
        <FormField label="URL" htmlFor={ids.url} required error={fieldErrors.url} errorId={`${ids.url}-error`}>
          <Input
            ref={urlRef}
            id={ids.url}
            type="url"
            value={baseUrl}
            onChange={(e) => { setBaseUrl(e.target.value); invalidateTest(); }}
            placeholder="https://server.example.invalid"
            autoComplete="off"
            aria-required="true"
            invalid={!!fieldErrors.url}
            aria-invalid={!!fieldErrors.url}
            aria-describedby={fieldErrors.url ? `${ids.url}-error` : undefined}
          />
        </FormField>
        <FormField
          label="API key"
          htmlFor={ids.key}
          helper={keyRequiredForUrl ? 'Enter the key for the new URL; the saved key is not sent to a different address.' : keyHelp}
          helperId={ids.keyHelp}
          error={fieldErrors.key}
          errorId={`${ids.key}-error`}
        >
          <Input
            ref={keyRef}
            id={ids.key}
            type="password"
            value={apiKey}
            onChange={(e) => { setApiKey(e.target.value); invalidateTest(); }}
            placeholder={isEdit ? 'Enter a replacement key' : 'Enter API key'}
            autoComplete="new-password"
            invalid={!!fieldErrors.key}
            aria-invalid={!!fieldErrors.key}
            aria-describedby={fieldErrors.key ? `${ids.key}-error` : ids.keyHelp}
          />
        </FormField>
        <div className="flex flex-wrap gap-4">
          <Checkbox label="Enabled" checked={isEnabled} onChange={(e) => setIsEnabled(e.target.checked)} />
          <Checkbox label="Auto-add" checked={autoEnrollEnabled} onChange={(e) => setAutoEnrollEnabled(e.target.checked)} />
        </div>
        <div aria-live="polite">
          {testResult && (
            <Alert variant={testResult.succeeded ? 'success' : 'error'}>
              {testResult.succeeded
                ? `Connected. ${testResult.devicesFound} ${testResult.devicesFound === 1 ? 'device' : 'devices'} found.`
                : testResult.error ?? 'The connection test failed.'}
            </Alert>
          )}
        </div>
      </form>
    </Modal>
  );
}
