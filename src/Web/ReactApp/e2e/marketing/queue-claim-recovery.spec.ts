import { expect, test } from '@playwright/test';
import { captureTime, isolateCapture } from './fixtures';

for (const viewport of [{ width: 1440, height: 1000 }, { width: 390, height: 844 }]) {
  test(`a blocked start only recovers its previous owner at ${viewport.width}px`, async ({ page, context }, testInfo) => {
    const isolation = await isolateCapture(context, { printQueue: true });
    const owner = { printerId: 'demo-3', printerName: 'Cedar', jobId: 'first-plate', dispatchAttemptId: 'first-attempt' };
    const printer = { id: 'demo-3', name: 'Cedar', modelName: 'Voron Trident 300', status: 'Idle', isOnline: true };
    let starts = 0;
    let recoveries = 0;
    await context.route(/\/api\/job-queue-analytics(?:\?|$)/, route => route.fulfill({ json: [
      { id: 'first-plate', name: 'Enclosure bracket', status: recoveries ? 'Completed' : 'Starting' },
      { id: 'next-plate', name: 'Sensor mount', status: 'Queued' },
    ].map((job, i) => ({
      job: { ...job, fileName: `${job.name}.gcode`, assignedPrinterId: printer.id, priority: 'Normal',
        queuePosition: i + 1, rowVersion: 'AAAAAAAAAAE=', copies: 1, completedCopies: 0, remainingCopies: 1,
        createdAtUtc: captureTime, updatedAtUtc: captureTime, queuedAtUtc: captureTime },
      assignedPrinter: printer,
    })) }));
    await context.route('**/api/job-queue/next-plate/dispatch', route => {
      starts++;
      return route.fulfill({ status: 409, json: { ...owner, error: 'dispatch_reconciliation_required', detail: 'Previous start unconfirmed.' } });
    });
    await context.route('**/api/dispatch/demo-3/reconciliation', route => route.fulfill({
      headers: { etag: '"state-7"' },
      json: { ...owner, jobName: 'Enclosure bracket', hasIndeterminateClaim: !recoveries, claimRevision: 7,
        senderSettled: false, recoveryPermission: true, canMarkFinished: true },
    }));
    await context.route('**/api/dispatch/demo-3/reconciliation/recover', route => {
      expect(route.request().postDataJSON()).toMatchObject({
        dispatchAttemptId: owner.dispatchAttemptId, physicalCheckConfirmed: true,
        senderIsolationConfirmed: true, completedPrintConfirmed: true, claimRevision: 7,
      });
      recoveries++;
      return route.fulfill({ json: { hasIndeterminateClaim: false } });
    });
    await page.setViewportSize(viewport);
    await page.goto('/printQueue');
    await page.getByRole('button', { name: /^Start print/i }).first().click();
    const dialog = page.getByRole('dialog');
    await expect(dialog).toHaveAccessibleName('Resolve the previous print on Cedar');
    await expect(dialog).toContainText('Sensor mount was not started');
    await expect(dialog).toContainText('Previous job: Enclosure bracket');
    await expect(dialog.getByText('Enclosure bracket', { exact: true })).toBeVisible();
    const finish = dialog.getByRole('button', { name: 'Mark finished' });
    await expect(finish).toBeDisabled();
    await expect(finish).toBeInViewport();
    const targets = await dialog.locator('label, button').evaluateAll(elements => elements
      .filter(el => el.tagName === 'LABEL' || el.textContent?.trim())
      .map(el => {
        const { width, height } = el.getBoundingClientRect();
        return { label: el.textContent?.trim(), width, height };
      }));
    expect(targets.length).toBe(5);
    for (const target of targets) {
      expect(target.width, target.label).toBeGreaterThanOrEqual(44);
      expect(target.height, target.label).toBeGreaterThanOrEqual(44);
    }
    await testInfo.attach('recovery-target-sizes', { body: JSON.stringify(targets), contentType: 'application/json' });
    await page.screenshot({ path: testInfo.outputPath(`recovery-${viewport.width}.png`) });
    await dialog.getByLabel('I checked Cedar and it is idle').check();
    await expect(finish).toBeDisabled();
    await dialog.getByLabel('I verified the original sender can no longer deliver this start').check();
    await finish.click();
    await expect(dialog).toHaveCount(0);
    await expect(page.getByRole('button', { name: /^Start print/i }).first()).toBeVisible();
    expect([starts, recoveries]).toEqual([1, 1]);
    expect(isolation.violations).toEqual([]);
  });
}
