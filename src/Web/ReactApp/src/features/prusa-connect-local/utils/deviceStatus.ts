import type { BadgeVariant } from '@/common/components/ui';
import type { PrusaConnectLocalDevice } from '@/types/api';

export interface StatusPresentation {
  label: string;
  variant: BadgeVariant;
  subtext?: string | null;
  help?: string | null;
  canRetry: boolean;
}

const MISSING_HELP = 'Not reported by this server on the latest sync. The PrintFarmer printer was not deleted.';
const MIGRATION_HELP = 'This printer can be migrated separately. Sync does not change its existing connection.';
const UNVERIFIED_HELP = 'The device could not be matched safely to a printer.';

const RESOLVABLE_STATES: ReadonlySet<PrusaConnectLocalDevice['state']> = new Set([
  'IdentityUnverified',
  'MigrationCandidate',
  'AlreadyEnrolledElsewhere',
]);

/** Whether an administrator can identify this device manually. */
export function canResolveDevice(device: PrusaConnectLocalDevice): boolean {
  return device.presentOnServer && !device.printerId && RESOLVABLE_STATES.has(device.state);
}

export function describeDeviceStatus(device: PrusaConnectLocalDevice): StatusPresentation {
  if (!device.presentOnServer) {
    return { label: 'Missing', variant: 'default', help: MISSING_HELP, canRetry: false };
  }

  switch (device.state) {
    case 'Enrolled':
      return { label: 'Added', variant: 'success', canRetry: false };
    case 'MigrationCandidate':
      return {
        label: 'Already in PrintFarmer via PrusaLink',
        variant: 'warning',
        subtext: 'Migration candidate',
        help: MIGRATION_HELP,
        canRetry: true,
      };
    case 'AlreadyEnrolledElsewhere':
      return {
        label: 'Added via another PCL server',
        variant: 'warning',
        subtext: device.conflictServerName,
        help: device.conflictServerName ? null : device.stateDetail,
        canRetry: true,
      };
    case 'IdentityUnverified':
      return { label: 'Identity unverified', variant: 'default', help: UNVERIFIED_HELP, canRetry: true };
    case 'Removed':
      return { label: 'Removed from PrintFarmer', variant: 'default', help: device.stateDetail, canRetry: true };
    case 'EnrollmentFailed':
      return { label: 'Add failed', variant: 'error', help: device.stateDetail, canRetry: true };
    case 'Discovered':
    default:
      return { label: 'Not added', variant: 'default', help: device.stateDetail, canRetry: false };
  }
}
