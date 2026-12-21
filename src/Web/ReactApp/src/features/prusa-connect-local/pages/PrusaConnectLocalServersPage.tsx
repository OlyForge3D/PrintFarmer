import { useRef, useState } from 'react';
import { toast } from 'sonner';
import { PageTemplate } from '@/common/components/PageTemplate';
import type { EmbeddablePageProps } from '@/common/components/EmbeddablePageProps';
import { Alert, Badge, Button, EmptyState, InfoTooltip } from '@/common/components/ui';
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeaderCell,
  TableRow,
} from '@/common/components/ui/Table';
import { EditIcon, LoadingIcon, PlusIcon, RefreshIcon, ServerIcon } from '@/common/components/icons/MdiIcons';
import { useTableSort } from '@/common/hooks/useTableSort';
import { parseApiDateTime } from '@/common/utils/datetime';
import { getErrorMessage } from '@/common/utils/apiErrors';
import { DevicePrinterLink, DeviceStatusCell } from '@/features/prusa-connect-local/components/DeviceStatusCell';
import { PrusaConnectLocalServerModal } from '@/features/prusa-connect-local/components/PrusaConnectLocalServerModal';
import { ResolveDeviceModal, UndoResolutionModal } from '@/features/prusa-connect-local/components/ResolveDeviceModal';
import {
  usePrusaConnectLocalDevices,
  usePrusaConnectLocalServers,
  useRetryPrusaConnectLocalDevice,
  useSyncPrusaConnectLocalServer,
} from '@/features/prusa-connect-local/hooks/usePrusaConnectLocalServers';
import type { PrusaConnectLocalDevice, PrusaConnectLocalServer } from '@/types/api';

const PAGE_TITLE = 'Prusa Connect Local servers';
const EM_DASH = '\u2014';
const syncTimeFormat = new Intl.DateTimeFormat(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' });

function formatSyncTime(value: string): string {
  return syncTimeFormat.format(parseApiDateTime(value));
}

function syncTime(value: string | null): number | null {
  return value ? parseApiDateTime(value).getTime() : null;
}

type ModalState = { mode: 'add' } | { mode: 'edit'; server: PrusaConnectLocalServer } | null;
type DeviceDialogState = { kind: 'resolve' | 'undo'; device: PrusaConnectLocalDevice } | null;

export function PrusaConnectLocalServersPage({ embedded = false }: EmbeddablePageProps) {
  const { data: servers = [], isLoading, error } = usePrusaConnectLocalServers();
  const syncMutation = useSyncPrusaConnectLocalServer();
  // The mutation only remembers its latest variables, so concurrent per-row syncs are tracked here.
  const [syncingIds, setSyncingIds] = useState<ReadonlySet<string>>(() => new Set());
  // Guards duplicate starts synchronously, before the state update re-renders.
  const syncingRef = useRef(new Set<string>());
  const [requestedServerId, setRequestedServerId] = useState<string | null>(null);
  const [modal, setModal] = useState<ModalState>(null);
  const { headerProps, sortDataByValues } = useTableSort<'name' | 'url' | 'lastSync'>('name');

  const sortedServers = sortDataByValues(servers, {
    name: (s) => s.name.toLowerCase(),
    url: (s) => s.baseUrl,
    lastSync: (s) => syncTime(s.lastSyncAttemptAtUtc),
  });
  // The API lists servers by name; the default stays on that server whatever the table sort.
  const selectedServer = servers.find((s) => s.id === requestedServerId) ?? servers[0] ?? null;

  const handleSync = async (server: PrusaConnectLocalServer) => {
    if (syncingRef.current.has(server.id)) return;
    syncingRef.current.add(server.id);
    setSyncingIds((ids) => new Set(ids).add(server.id));
    try {
      const result = await syncMutation.mutateAsync(server.id);
      // A partial listing succeeds with a warning; the persistent Warning cell reports it, so no toast.
      if (result.succeeded && !result.error) {
        toast.success(`Synced ${server.name}: ${result.devicesSeen} devices, ${result.enrolled} added.`);
      } else if (!result.succeeded) {
        toast.error(`Failed to sync ${server.name}: ${result.error ?? 'Unknown error'}`);
      }
    } catch (err) {
      toast.error(`Failed to sync ${server.name}: ${getErrorMessage(err, 'Unknown error')}`);
    } finally {
      syncingRef.current.delete(server.id);
      setSyncingIds((ids) => {
        const next = new Set(ids);
        next.delete(server.id);
        return next;
      });
    }
  };

  const addButton = (
    <Button variant="primary" onClick={() => setModal({ mode: 'add' })} iconLeft={<PlusIcon className="h-4 w-4" />}>
      Add server
    </Button>
  );

  if (isLoading) {
    return (
      <PageTemplate title={PAGE_TITLE} icon={ServerIcon} embedded={embedded}>
        <div className="flex items-center justify-center py-12" role="status" aria-label="Loading Prusa Connect Local servers">
          <LoadingIcon className="h-6 w-6 pf-animate-spin text-pf-accent" />
        </div>
      </PageTemplate>
    );
  }

  if (error) {
    return (
      <PageTemplate title={PAGE_TITLE} icon={ServerIcon} embedded={embedded}>
        <Alert variant="error">{getErrorMessage(error, 'Failed to load Prusa Connect Local servers.')}</Alert>
      </PageTemplate>
    );
  }

  return (
    <PageTemplate title={PAGE_TITLE} icon={ServerIcon} actions={addButton} embedded={embedded}>
      {servers.length === 0 ? (
        <EmptyState
          icon={<ServerIcon className="h-12 w-12" />}
          title="No Prusa Connect Local servers"
          description="Add a server to list its printers and add them to PrintFarmer."
          action={addButton}
        />
      ) : (
        <div className="space-y-4">
          <Table aria-label="Servers">
            <TableHead>
              <tr>
                <TableHeaderCell {...headerProps('name')}>Name</TableHeaderCell>
                <TableHeaderCell className="px-1"><span className="sr-only">Actions</span></TableHeaderCell>
                <TableHeaderCell {...headerProps('url')}>URL</TableHeaderCell>
                <TableHeaderCell>Enabled</TableHeaderCell>
                <TableHeaderCell>Auto-add</TableHeaderCell>
                <TableHeaderCell {...headerProps('lastSync')}>Last sync</TableHeaderCell>
                <TableHeaderCell>Added</TableHeaderCell>
                <TableHeaderCell>Conflicts</TableHeaderCell>
                <TableHeaderCell>Missing</TableHeaderCell>
              </tr>
            </TableHead>
            <TableBody>
              {sortedServers.map((server) => {
                const isSelected = server.id === selectedServer?.id;
                return (
                  <TableRow key={server.id} isSelected={isSelected} className={isSelected ? 'shadow-[inset_3px_0_0_var(--color-pf-accent)]' : ''}>
                    <TableCell>
                      <Button
                        variant="unstyled"
                        className="text-left font-semibold text-pf-text-primary"
                        aria-pressed={isSelected}
                        aria-label={`Show devices for ${server.name}`}
                        onClick={() => setRequestedServerId(server.id)}
                      >
                        {server.name}
                      </Button>
                    </TableCell>
                    <TableCell className="px-1 py-1">
                      <ServerRowActions
                        server={server}
                        onEdit={() => setModal({ mode: 'edit', server })}
                        onSync={() => handleSync(server)}
                        isSyncing={syncingIds.has(server.id)}
                      />
                    </TableCell>
                    <TableCell className="whitespace-nowrap font-mono text-xs">{server.baseUrl}</TableCell>
                    <TableCell>
                      <Badge variant={server.isEnabled ? 'success' : 'default'}>{server.isEnabled ? 'On' : 'Off'}</Badge>
                    </TableCell>
                    <TableCell>{server.autoEnrollEnabled ? 'On' : 'Off'}</TableCell>
                    <TableCell><LastSyncCell server={server} /></TableCell>
                    <TableCell>{server.enrolledCount}</TableCell>
                    <TableCell>{server.attentionCount}</TableCell>
                    <TableCell>{server.missingCount}</TableCell>
                  </TableRow>
                );
              })}
            </TableBody>
          </Table>

          {selectedServer && <ServerDevicesSection server={selectedServer} />}
        </div>
      )}

      {modal && (
        <PrusaConnectLocalServerModal
          key={modal.mode === 'edit' ? modal.server.id : 'add'}
          server={modal.mode === 'edit' ? modal.server : undefined}
          onClose={() => setModal(null)}
          onSaved={(saved) => {
            toast.success(modal.mode === 'edit' ? `Saved ${saved.name}` : `Added ${saved.name}`);
            setRequestedServerId(saved.id);
            setModal(null);
          }}
          onSync={modal.mode === 'edit' ? () => handleSync(modal.server) : undefined}
          isSyncing={modal.mode === 'edit' && syncingIds.has(modal.server.id)}
        />
      )}
    </PageTemplate>
  );
}

interface ServerRowActionsProps {
  server: PrusaConnectLocalServer;
  onEdit: () => void;
  onSync: () => void;
  isSyncing: boolean;
}

function ServerRowActions({ server, onEdit, onSync, isSyncing }: ServerRowActionsProps) {
  const editLabel = `Edit ${server.name}`;
  const syncLabel = isSyncing ? `Syncing ${server.name}` : `Sync ${server.name}`;
  return (
    <div className="flex gap-1">
      <Button
        type="button"
        variant="subtle"
        size="sm"
        className="h-11 w-11 p-0!"
        title={editLabel}
        aria-label={editLabel}
        onClick={onEdit}
        iconCenter={<EditIcon className="h-4 w-4" />}
      />
      <Button
        type="button"
        variant="subtle"
        size="sm"
        className="h-11 w-11 p-0!"
        title={syncLabel}
        aria-label={syncLabel}
        aria-busy={isSyncing || undefined}
        disabled={isSyncing}
        explainedDisabled
        onClick={onSync}
        iconCenter={isSyncing ? <LoadingIcon className="h-4 w-4 pf-animate-spin" /> : <RefreshIcon className="h-4 w-4" />}
      />
    </div>
  );
}

function LastSyncCell({ server }: { server: PrusaConnectLocalServer }) {
  if (!server.lastSyncAttemptAtUtc) {
    return <span className="text-pf-text-secondary">Never</span>;
  }

  const failed = server.lastSyncStatus === 'Failed';
  const warning = server.lastSyncStatus === 'Warning';
  const message = server.lastSyncError ?? 'Unknown error';
  return (
    <div>
      <span className="inline-flex items-center gap-1">
        <strong className={failed ? 'text-pf-error' : warning ? 'text-pf-warning-text' : undefined}>
          {failed ? 'Failed' : warning ? 'Warning' : 'Completed'}
        </strong>
        {failed && <InfoTooltip activation="press" content={message} label={`Sync failed: ${message}`} />}
        {warning && <InfoTooltip activation="press" content={message} label={`Sync warning: ${message}`} />}
      </span>
      <span className="block text-xs text-pf-text-secondary">{formatSyncTime(server.lastSyncAttemptAtUtc)}</span>
    </div>
  );
}

/** A device the last sync did not list keeps an old connection state, which must not read as current. */
function DeviceConnectedCell({ device }: { device: PrusaConnectLocalDevice }) {
  if (!device.presentOnServer) {
    return <>{EM_DASH}</>;
  }
  if (device.listedByLastSync) {
    return <>{device.connected ? 'Yes' : 'No'}</>;
  }

  const detail = `Not listed by the last sync. Last seen ${formatSyncTime(device.lastSeenAtUtc)}, ${device.connected ? 'connected' : 'not connected'}.`;
  return (
    <span className="inline-flex items-center gap-1">
      <span className="text-pf-text-secondary">Unknown</span>
      <InfoTooltip activation="press" content={detail} label={`Connection unknown: ${detail}`} />
    </span>
  );
}

function ServerDevicesSection({ server }: { server: PrusaConnectLocalServer }) {
  const { data: devices = [], isLoading, error } = usePrusaConnectLocalDevices(server.id);
  const retryMutation = useRetryPrusaConnectLocalDevice();
  const [dialog, setDialog] = useState<DeviceDialogState>(null);
  const { headerProps, sortDataByValues } = useTableSort<'name' | 'model'>('name');
  const sortedDevices = sortDataByValues(devices, {
    name: (d) => d.name?.toLowerCase(),
    model: (d) => d.model?.toLowerCase(),
  });
  const headingId = `pcl-devices-${server.id}`;

  const handleRetry = async (device: PrusaConnectLocalDevice) => {
    try {
      await retryMutation.mutateAsync({ serverId: server.id, deviceRowId: device.id });
      toast.success(`${device.name ?? 'Device'} will be re-evaluated on the next sync.`);
    } catch (err) {
      toast.error(`Failed to retry ${device.name ?? 'device'}: ${getErrorMessage(err, 'Unknown error')}`);
    }
  };

  return (
    <section aria-labelledby={headingId} className="rounded-lg border border-pf-border bg-pf-bg-0">
      <div className="px-4 py-3">
        <h3 id={headingId} className="text-base font-semibold text-pf-text-primary">{server.name} &middot; Devices</h3>
        <p className="text-sm text-pf-text-secondary">{devices.length} {devices.length === 1 ? 'device' : 'devices'}</p>
      </div>

      {isLoading ? (
        <div className="flex justify-center py-8" role="status" aria-label="Loading devices">
          <LoadingIcon className="h-6 w-6 pf-animate-spin text-pf-accent" />
        </div>
      ) : error ? (
        <div className="px-4 pb-4"><Alert variant="error">{getErrorMessage(error, 'Failed to load devices.')}</Alert></div>
      ) : devices.length === 0 ? (
        <p className="border-t border-pf-border px-4 py-6 text-sm text-pf-text-secondary">
          No devices yet. Sync the server to list its printers.
        </p>
      ) : (
        <div className="px-4 pb-2">
          <Table aria-label={`Devices from ${server.name}`}>
            <TableHead>
              <tr>
                <TableHeaderCell {...headerProps('name')}>Name</TableHeaderCell>
                <TableHeaderCell {...headerProps('model')}>Model</TableHeaderCell>
                <TableHeaderCell>Serial</TableHeaderCell>
                <TableHeaderCell>Connected</TableHeaderCell>
                <TableHeaderCell>Present</TableHeaderCell>
                <TableHeaderCell>Status</TableHeaderCell>
                <TableHeaderCell>PrintFarmer printer</TableHeaderCell>
              </tr>
            </TableHead>
            <TableBody>
              {sortedDevices.map((device) => (
                <TableRow key={device.id}>
                  <TableCell className="whitespace-nowrap font-semibold">{device.name ?? EM_DASH}</TableCell>
                  <TableCell>{device.model ?? EM_DASH}</TableCell>
                  <TableCell className={device.serial ? 'whitespace-nowrap font-mono text-xs' : undefined}>{device.serial ?? EM_DASH}</TableCell>
                  <TableCell><DeviceConnectedCell device={device} /></TableCell>
                  <TableCell>{device.presentOnServer ? 'Yes' : 'No'}</TableCell>
                  <TableCell>
                    <DeviceStatusCell
                      device={device}
                      onRetry={handleRetry}
                      isRetrying={retryMutation.isPending && retryMutation.variables?.deviceRowId === device.id}
                      onResolve={(d) => setDialog({ kind: 'resolve', device: d })}
                      onUndo={(d) => setDialog({ kind: 'undo', device: d })}
                    />
                  </TableCell>
                  <TableCell><DevicePrinterLink device={device} /></TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </div>
      )}
      <p className="border-t border-pf-border px-4 py-2 text-xs text-pf-text-secondary">
        Newly added printers start with auto-dispatch off.
      </p>
      {dialog?.kind === 'resolve' && (
        <ResolveDeviceModal key={dialog.device.id} server={server} device={dialog.device} onClose={() => setDialog(null)} />
      )}
      {dialog?.kind === 'undo' && (
        <UndoResolutionModal key={dialog.device.id} server={server} device={dialog.device} onClose={() => setDialog(null)} />
      )}
    </section>
  );
}
