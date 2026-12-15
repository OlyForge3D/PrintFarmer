import { expect, test, type Page, type TestInfo } from '@playwright/test';
import { compactFleet } from './fixtures/compact-fleet';
import { mountRoutedToolbarPage, toolbarRouteUser } from './fixtures/toolbar-routed';

test.use({ serviceWorkers: 'block' });

const printer = {
  ...compactFleet[0], name: 'Workshop', isEnabled: false, hasCatalogUpdate: false,
  cameraSnapshotUrl: undefined, currentJobThumbnailUrl: undefined,
};
const time = '2026-10-30T14:00:00Z';
const job = {
  id: 'sample', name: printer.fileName, fileName: printer.fileName, status: 'Printing',
  assignedPrinterId: printer.id, priority: 'Normal', queuePosition: 1,
  copies: 1, completedCopies: 0, remainingCopies: 1, createdAtUtc: time, updatedAtUtc: time, queuedAtUtc: time,
};
const routes = {
  focus: `/printers/${printer.id}/focus`,
  sidebar: `/printers/${printer.id}?view=collapsed`,
  card: '/printers?view=detailed',
  queue: '/printQueue/print-queue',
};
const seeds = {
  '/api/auth/me': { ...toolbarRouteUser, roles: [], permissions: ['printers:read'] },
  '/api/printers': [printer], '/api/printers/summary': [printer], '/api/printers/camera-urls': [],
  '/api/printers/backend-capabilities': [{ printerId: printer.id, supportsControlOperations: true }],
  [`/api/printers/${printer.id}`]: printer, [`/api/printers/${printer.id}/details`]: printer,
  '/api/locations': [], '/api/tags': [], '/api/settings/OperatorFeatures': { enabled: false },
  '/api/job-queue-analytics': [{ job, assignedPrinter: { ...printer, status: 'Printing' } }],
  '/api/job-queue-analytics/stats': { totalQueued: 0, totalPrinting: 1, totalPaused: 0, averageWaitTimeMinutes: 0 },
};

async function captureControls(page: Page, info: TestInfo, filename: string) {
  await page.evaluate(() => document.fonts.ready.then(() => undefined));
  await page.screenshot({
    path: info.outputPath(filename),
    animations: 'disabled', style: '.tsqd-parent-container { visibility: hidden !important; }',
  });
}

for (const viewport of [{ width: 1440, height: 1000 }, { width: 390, height: 844 }]) {
  for (const surface of ['focus', 'sidebar', 'card', 'queue'] as const) {
    const queue = surface === 'queue';
    test(`${surface} signed-in controls at ${viewport.width}px`, async ({ page }, info) => {
      await page.setViewportSize(viewport);
      const requests = await mountRoutedToolbarPage(page, routes[surface], seeds);
      const capture = (state: string) => captureControls(page, info, `${surface}-${viewport.width}-${state}.png`);
      const commands: string[] = [];
      let releasePause!: () => void;
      const pending = new Promise<void>(resolve => { releasePause = resolve; });
      for (const action of ['pause', 'cancel'] as const) {
        const path = queue
          ? action === 'pause' ? `job-queue-analytics/jobs/${job.id}/pause` : `job-queue/${job.id}/cancel`
          : `printers/${printer.id}/${action}`;
        await page.route(`**/api/${path}`, async route => {
          expect(route.request().method()).toBe('POST');
          expect(route.request().headers()['if-match']).toBeUndefined();
          commands.push(action);
          if (action === 'pause') {
            await pending;
            const json = queue ? { success: true, message: 'Accepted', jobId: job.id, status: 'accepted' } : { success: true };
            await route.fulfill({ status: 200, json });
          } else {
            await route.fulfill({ status: queue ? 502 : 503, json: {
              success: false, message: `Backend error for ${printer.id}`,
              ...(queue && { jobId: job.id, printerName: 'North', status: 'rejected', code: 'rejected' }),
            } });
          }
        });
      }
      const pause = page.getByRole('button', { name: /^Pause\b/ });
      const abort = page.getByRole('button', { name: /^Abort\b/ });
      const cancel = page.getByRole('button', { name: queue ? /^Cancel\b/ : /^Cancel( print…?)?$/ });
      const queueBounds = () => Promise.all([pause, abort, cancel].map(button => button.boundingBox()));
      if (queue) {
        await expect(pause).toBeInViewport();
        await expect(abort).toBeInViewport();
        await expect(cancel).toBeInViewport();
        await capture('idle');
      }
      const idleBounds = queue ? await queueBounds() : undefined;
      const failure = queue ? 'Cancel request rejected for North.' : 'Couldn’t confirm cancellation on Workshop.';
      const failureNotice = page.getByText(`${failure} Check the printer before retrying.`, { exact: true });
      try {
        await pause.click();
        await expect.poll(() => commands).toEqual(['pause']);
        await expect(pause).toBeDisabled();
        await expect(cancel).toBeEnabled();
        await expect(cancel).toBeInViewport();
        if (queue) {
          await expect(pause).toHaveAttribute('aria-busy', 'true');
          await expect(abort).toBeEnabled();
          expect(await queueBounds()).toEqual(idleBounds);
        } else {
          await expect(page.getByRole('button', { name: 'Emergency Stop', exact: true })).toBeEnabled();
        }
        await capture('pause-pending');
        await cancel.click();
        const dialog = page.getByRole('dialog', { name: queue ? 'Cancel Print Job' : 'Cancel print?' });
        await expect(dialog).toBeVisible();
        expect(commands).toEqual(['pause']);
        if (surface === 'focus') await capture('confirmation');
        await dialog.getByRole('button', { name: queue ? 'Cancel Job' : 'Cancel print', exact: true }).click();
        await expect(failureNotice).toBeInViewport();
        await expect(cancel).toBeEnabled();
        await capture(queue ? 'rejected' : 'unknown');
      } finally {
        releasePause();
      }
      await expect(pause).toBeEnabled();
      if (queue) {
        await expect(pause).not.toHaveAttribute('aria-busy', 'true');
        expect(await queueBounds()).toEqual(idleBounds);
      }
      await expect(page.getByText('Pause request accepted for Workshop.', { exact: true })).toHaveCount(0);
      await expect(failureNotice).toBeInViewport();
      if (surface === 'focus' || queue) await capture('pause-settled');
      expect(commands).toEqual(['pause', 'cancel']);
      expect(requests.writes).toEqual([]);
      expect(requests.errors).toEqual([]);
      expect(requests.external).toEqual([]);
    });

    if (queue) {
      test(`queue Abort with no response at ${viewport.width}px`, async ({ page }, info) => {
        await page.setViewportSize(viewport);
        const requests = await mountRoutedToolbarPage(page, routes.queue, seeds);
        const commands: string[] = [];
        await page.route(`**/api/job-queue/${job.id}/abort-print`, async route => {
          commands.push(route.request().method());
          await route.abort('timedout');
        });
        await page.getByRole('button', { name: /^Abort\b/ }).click();
        await expect(page.getByText('Couldn’t confirm abort on the printer. Check the printer before retrying.', { exact: true })).toBeInViewport();
        await captureControls(page, info, `queue-${viewport.width}-abort-no-response.png`);
        expect(commands).toEqual(['POST']);
        expect(requests.writes).toEqual([]);
        expect(requests.external).toEqual([]);
      });
    }

    for (const action of queue ? ['Cancel', 'Abort'] : ['Cancel']) {
      test(`${surface} ${action} accepted during Start at ${viewport.width}px`, async ({ page }, info) => {
        await page.setViewportSize(viewport);
        const requests = await mountRoutedToolbarPage(page, routes[surface], queue ? {
          ...seeds,
          '/api/job-queue-analytics': [{ job: { ...job, status: 'Starting' }, assignedPrinter: printer }],
        } : seeds);
        const path = queue
          ? `job-queue/${job.id}/${action === 'Abort' ? 'abort-print' : 'cancel'}`
          : `printers/${printer.id}/cancel`;
        const printerName = queue ? 'North' : 'Workshop';
        const message = `${printerName} accepted ${action}, but a print may still start. Check the printer.`;
        const commands: string[] = [];
        await page.route(`**/api/${path}`, async route => {
          const request = route.request();
          expect(request.method()).toBe('POST');
          expect(request.headers()['if-match']).toBeUndefined();
          expect(request.headers()['x-queue-only']).toBeUndefined();
          commands.push(action);
          await route.fulfill({ status: 200, json: {
            success: true, warningCode: 'start_in_progress', printerName, message,
            ...(queue && { jobId: job.id, status: 'accepted', code: 'accepted' }),
          } });
        });
        const name = action === 'Abort' ? /^Abort\b/ : queue ? /^Cancel\b/ : /^Cancel( print…?)?$/;
        const control = page.getByRole('button', { name });
        await control.click();
        if (action === 'Cancel') {
          const dialog = page.getByRole('dialog', { name: queue ? 'Cancel Print Job' : 'Cancel print?' });
          await expect(dialog).toBeVisible();
          expect(commands).toEqual([]);
          await dialog.getByRole('button', { name: queue ? 'Cancel Job' : 'Cancel print', exact: true }).click();
        }
        const warning = page.locator('[data-sonner-toast][data-type="warning"]').getByText(message, { exact: true });
        await expect(warning).toBeInViewport();
        await expect(control).toBeEnabled();
        await expect(page.locator('[data-sonner-toast][data-type="success"], [data-sonner-toast][data-type="error"]')).toHaveCount(0);
        await captureControls(page, info, `${surface}-${viewport.width}-${action.toLowerCase()}-start-in-progress.png`);
        expect(commands).toEqual([action]);
        expect(requests.writes).toEqual([]);
        expect(requests.errors).toEqual([]);
        expect(requests.external).toEqual([]);
      });
    }
  }
}
