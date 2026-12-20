import { useId, useState, type FormEvent } from 'react';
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

export function PrusaConnectLocalServerModal({ server, onClose, onSaved, onSync, isSyncing = false }: PrusaConnectLocalServerModalProps) {
  const isEdit = !!server;
  const formId = useId();
  const [name, setName] = useState(server?.name ?? '');
  const [baseUrl, setBaseUrl] = useState(server?.baseUrl ?? '');
  const [apiKey, setApiKey] = useState('');
  const [isEnabled, setIsEnabled] = useState(server?.isEnabled ?? true);
  const [autoEnrollEnabled, setAutoEnrollEnabled] = useState(server?.autoEnrollEnabled ?? false);
  const [formError, setFormError] = useState('');
  const [testResult, setTestResult] = useState<PrusaConnectLocalConnectionTestResult | null>(null);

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

  const resetTest = () => setTestResult(null);

  const validate = (): boolean => {
    if (!name.trim()) {
      setFormError('Name is required.');
      return false;
    }
    if (!baseUrl.trim()) {
      setFormError('URL is required.');
      return false;
    }
    setFormError('');
    return true;
  };

  const handleTest = async () => {
    if (!baseUrl.trim()) {
      setFormError('URL is required.');
      return;
    }
    setFormError('');
    setTestResult(null);
    try {
      setTestResult(await testMutation.mutateAsync({
        serverId: server?.id,
        baseUrl: baseUrl.trim(),
        apiKey: apiKey.trim() || undefined,
      }));
    } catch (error) {
      setTestResult({ succeeded: false, error: getErrorMessage(error, 'The connection test failed.'), devicesFound: 0 });
    }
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
      <div className="flex flex-wrap gap-2">
        <Button variant="secondary" type="button" onClick={handleTest} loading={testMutation.isPending}>
          Test connection
        </Button>
        {isEdit && onSync && (
          <Button variant="secondary" type="button" onClick={onSync} loading={isSyncing} disabled={isDirty}>
            Sync now
          </Button>
        )}
      </div>
      <div className="flex flex-wrap gap-2">
        <Button variant="secondary" type="button" onClick={onClose}>Cancel</Button>
        <Button variant="primary" type="submit" form={formId} loading={isSaving}>Save</Button>
      </div>
    </div>
  );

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
        <FormField label="Name" htmlFor={`${formId}-name`} required>
          <Input
            id={`${formId}-name`}
            value={name}
            onChange={(e) => setName(e.target.value)}
            placeholder="Server name"
            autoComplete="off"
          />
        </FormField>
        <FormField label="URL" htmlFor={`${formId}-url`} required>
          <Input
            id={`${formId}-url`}
            type="url"
            value={baseUrl}
            onChange={(e) => { setBaseUrl(e.target.value); resetTest(); }}
            placeholder="https://server.example.invalid"
            autoComplete="off"
          />
        </FormField>
        <FormField
          label="API key"
          htmlFor={`${formId}-key`}
          helper={isEdit ? 'Leave blank to keep the saved key.' : 'Write-only; the saved key is never displayed.'}
        >
          <Input
            id={`${formId}-key`}
            type="password"
            value={apiKey}
            onChange={(e) => { setApiKey(e.target.value); resetTest(); }}
            placeholder={isEdit ? 'Enter a replacement key' : 'Enter API key'}
            autoComplete="new-password"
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
