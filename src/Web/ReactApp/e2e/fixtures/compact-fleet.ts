import type { Page } from '@playwright/test';
import { mountRoutedToolbarPage } from './toolbar-routed';

const states = ['Printing', 'Idle', 'Complete', 'Offline', 'Offline', 'Starting', 'Paused', 'Idle'];
export const compactFleet = states.map((state, index) => {
  const active = ['Printing', 'Paused'].includes(state);
  const id = `00000000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`;
  const current = active ? 209.6 : 25.1;
  return {
    id, name: `Rack A-${String(index + 1).padStart(2, '0')}`, backend: 'Moonraker', isEnabled: index !== 4, hasCatalogUpdate: index === 0,
    isOnline: state !== 'Offline', state, modelName: 'Prusa CORE One', manufacturerName: 'Prusa', ipAddress: `192.0.2.${index + 10}`,
    fileName: state === 'Idle' ? undefined : 'calibration-cube.gcode', currentLayer: active ? 118 : undefined, totalLayers: active ? 281 : undefined,
    progress: active ? 42 : undefined, printTimeLeftSeconds: active ? 4980 : undefined,
    currentJobThumbnailUrl: `/api/printers/${id}/current-job/thumbnail?v=0011223344556677`,
    lastDisconnectedUtc: state === 'Offline' ? '2026-10-30T12:31:00Z' : undefined,
    cameraSnapshotUrl: '/compact-fixture-camera.svg', cameraAccessMode: 'SnapshotOnly', cameraSnapshotStrategy: 'DirectUrl',
    hotendTemp: current, hotendTarget: active ? 210 : 0, bedTemp: active ? 59.8 : 24.7, bedTarget: active ? 60 : 0,
    activeExtruderId: 'Nozzle',
    sensors: [
      ['Nozzle', current, active ? 210 : 0], ['Bed', active ? 59.8 : 24.7, active ? 60 : 0], ...(!index ? [['Chamber', 38.2, 0]] : []),
    ].map(([kind, value, target]) => ({ id: kind, displayName: kind, kind, available: true, lastUpdated: '2026-10-30T14:00:00Z',
      readings: [{ quantity: 'Temperature', value, unit: 'Celsius' }, { quantity: 'TargetTemperature', value: target, unit: 'Celsius' }] })).concat(
        index === 0 ? [{ id: 'tool-1', displayName: 'Tool 1', kind: 'Nozzle', available: true, lastUpdated: '2026-10-30T14:00:00Z',
          readings: [{ quantity: 'Temperature', value: 31.7, unit: 'Celsius' }, { quantity: 'TargetTemperature', value: 0, unit: 'Celsius' }] }] : []),
    spoolInfo: { hasActiveSpool: true, material: 'PLA', colorHex: '#fb923c', remainingWeightG: 781, initialWeightG: 1000 },
    rowVersion: 'Zml4dHVyZQ==',
  };
});

const cube = '<path fill="#fcb871" d="M50 14 84 32 50 51 16 32Z"/><path fill="#d77b36" d="M16 32 50 51 50 89 16 69Z"/><path fill="#ab5727" d="M50 51 84 32 84 69 50 89Z"/>';
const model = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100">${cube}</svg>`;
const camera = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 480 270"><defs><pattern id="grid" width="24" height="24" patternUnits="userSpaceOnUse"><path d="M24 0H0V24" fill="none" stroke="#445363"/></pattern></defs><rect width="480" height="270" fill="#19232c"/><path d="M20 200 245 90 458 184 231 269Z" fill="url(#grid)" stroke="#8195a2"/><g transform="translate(165 64) scale(1.5)">${cube}</g><text x="16" y="24" fill="#b9c9d1" font-size="12" font-family="sans-serif">SIMULATED CAMERA</text></svg>`;

export async function mountCompactFleet(page: Page, beforeNavigate?: () => Promise<void>) {
  const requests = await mountRoutedToolbarPage(page, '/printers?view=collapsed', {
    '/api/printers': compactFleet, '/api/printers/summary': compactFleet, '/api/printers/camera-urls': [],
    '/api/printers/backend-capabilities': compactFleet.map(p => ({ printerId: p.id, supportsControlOperations: true, supportsHistory: true, supportsFileList: true })),
    '/api/auto-dispatch/status': { globalEnabled: true, printers: compactFleet.map((p, i) => ({
      printerId: p.id, printerName: p.name, enabled: true, state: i === 2 ? 'PendingReady' : i === 5 ? 'Starting' : 'Idle', queueDepth: i === 2 ? 2 : 0,
      isReady: i !== 2, readyGateChecks: [], dispatchStateETag: 'fixture-dispatch', printerETag: p.rowVersion,
    })) },
    '/api/locations': [], '/api/tags': [], '/api/settings/OperatorFeatures': { enabled: false },
    [`/api/printers/${compactFleet[0].id}/template-differences`]: { canManage: true, rowVersion: 'Zml4dHVyZQ==',
      differences: [{ field: 'maxBedTemp', label: 'Maximum bed temperature', currentValue: 110, templateValue: 120 }] },
    [`/api/dispatch/${compactFleet[5].id}/reconciliation`]: { printerId: compactFleet[5].id, printerName: compactFleet[5].name,
      hasIndeterminateClaim: true, recoveryPermission: true, dispatchAttemptId: 'fixture-start', claimRevision: 1, senderSettled: true },
    ...Object.fromEntries(compactFleet.flatMap(p => [[`/api/printers/${p.id}`, p], [`/api/printers/${p.id}/details`, p]])),
  }, async () => {
    await beforeNavigate?.();
    await page.route('**/current-job/thumbnail?*', route => route.fulfill({ contentType: 'image/svg+xml', body: model }));
    await page.route('**/compact-fixture-camera.svg*', route => route.fulfill({ contentType: 'image/svg+xml', body: camera }));
  });
  return requests;
}
