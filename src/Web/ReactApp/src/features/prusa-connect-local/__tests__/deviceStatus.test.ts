import { describe, expect, it } from 'vitest';
import { describeDeviceStatus } from '@/features/prusa-connect-local/utils/deviceStatus';
import type { PrusaConnectLocalDevice, PrusaConnectLocalDeviceState } from '@/types/api';

function device(overrides: Partial<PrusaConnectLocalDevice>): PrusaConnectLocalDevice {
  return {
    id: 'row',
    deviceId: 'device',
    name: 'Bench',
    model: 'MK4S',
    serial: 'DEMO-1',
    firmware: '6.2.0',
    connected: true,
    presentOnServer: true,
    firstSeenAtUtc: '2026-12-19T16:00:00Z',
    lastSeenAtUtc: '2026-12-19T16:42:00Z',
    state: 'Enrolled',
    stateDetail: null,
    printerId: null,
    conflictPrinterId: null,
    listedByLastSync: true,
    printerName: null,
    conflictPrinterName: null,
    conflictServerName: null,
    canUndoResolution: false,
    ...overrides,
  };
}

describe('describeDeviceStatus', () => {
  it.each<[PrusaConnectLocalDeviceState, string, boolean]>([
    ['Enrolled', 'Added', false],
    ['MigrationCandidate', 'Already in PrintFarmer via PrusaLink', true],
    ['AlreadyEnrolledElsewhere', 'Added via another PCL server', true],
    ['IdentityUnverified', 'Identity unverified', true],
    ['Removed', 'Removed from PrintFarmer', true],
    ['EnrollmentFailed', 'Add failed', true],
    ['Discovered', 'Not added', false],
  ])('labels %s as "%s" with retry=%s', (state, label, canRetry) => {
    const status = describeDeviceStatus(device({ state }));

    expect(status.label).toBe(label);
    expect(status.canRetry).toBe(canRetry);
  });

  it.each<PrusaConnectLocalDeviceState>(['Enrolled', 'EnrollmentFailed', 'AlreadyEnrolledElsewhere'])(
    'reports a %s device the server no longer lists as Missing without retry',
    (state) => {
      const status = describeDeviceStatus(device({ state, presentOnServer: false }));

      expect(status).toMatchObject({ label: 'Missing', canRetry: false });
      expect(status.help).toContain('was not deleted');
    },
  );

  it('marks a migration candidate with its subtext', () => {
    expect(describeDeviceStatus(device({ state: 'MigrationCandidate' })).subtext).toBe('Migration candidate');
  });

  it('names the other server when known and falls back to the detail otherwise', () => {
    const named = describeDeviceStatus(device({ state: 'AlreadyEnrolledElsewhere', conflictServerName: 'Overflow lab', stateDetail: 'detail' }));
    const unnamed = describeDeviceStatus(device({ state: 'AlreadyEnrolledElsewhere', stateDetail: 'Held by another server.' }));

    expect(named).toMatchObject({ subtext: 'Overflow lab', help: null });
    expect(unnamed).toMatchObject({ subtext: null, help: 'Held by another server.' });
  });

  it('surfaces the failure detail for a failed add', () => {
    expect(describeDeviceStatus(device({ state: 'EnrollmentFailed', stateDetail: 'Creating the printer failed.' })).help)
      .toBe('Creating the printer failed.');
  });
});
