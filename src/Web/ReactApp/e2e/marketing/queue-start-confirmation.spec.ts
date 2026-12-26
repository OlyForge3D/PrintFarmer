import { expect, test } from '@playwright/test';
import { captureTime, isolateCapture } from './fixtures';

for (const viewport of [{ width: 1440, height: 1000 }, { width: 390, height: 844 }]) {
  test(`an unconfirmed start is confirmed in one click when the printer runs its file at ${viewport.width}px`, async ({ page, context }, testInfo) => {
    const isolation = await isolateCapture(context, { printQueue: true });
    const owner = { printerId: 'demo-3', printerName: 'Cedar', jobId: 'first-plate', dispatchAttemptId: 'first-attempt' };
    const printer = { id: 'demo-3', name: 'Cedar', modelName: 'Voron Trident 300', status: 'Printing', isOnline: true };
    let confirmations = 0;
    await context.route(/\/api\/job-queue-analytics(?:\?|$)/, route => route.fulfill({ json: [
      { id: 'first-plate', name: 'Enclosure bracket', status: confirmations ? 'Printing' : 'Starting' },
      { id: 'next-plate', name: 'Sensor mount', status: 'Queued' },
    ].map((job, i) => ({
      job: { ...job, fileName: `${job.name}.gcode`, assignedPrinterId: printer.id, priority: 'Normal',
        queuePosition: i + 1, rowVersion: 'AAAAAAAAAAE=', copies: 1, completedCopies: 0, remainingCopies: 1,
        createdAtUtc: captureTime, updatedAtUtc: captureTime, queuedAtUtc: captureTime,
        ...(job.id === 'first-plate' && { dispatchResult: confirmations
          ? { attemptId: owner.dispatchAttemptId, outcome: 'Accepted', requiresReconciliation: false }
          : { attemptId: owner.dispatchAttemptId, outcome: 'Unknown', requiresReconciliation: true } }) },
      assignedPrinter: printer,
    })) }));
    await context.route('**/api/dispatch/demo-3/reconciliation', route => route.fulfill({
      headers: { etag: '"state-7"' },
      json: { ...owner, jobName: 'Enclosure bracket', hasIndeterminateClaim: !confirmations, claimRevision: 7,
        senderSettled: true, recoveryPermission: true, canMarkFinished: true,
        printingMatchFileName: confirmations ? null : 'Enclosure bracket.gcode' },
    }));
    await context.route('**/api/dispatch/demo-3/reconciliation/confirm-started', route => {
      expect(route.request().headers()['if-match']).toBe('"state-7"');
      expect(route.request().postDataJSON()).toEqual({ dispatchAttemptId: owner.dispatchAttemptId, claimRevision: 7 });
      confirmations++;
      return route.fulfill({ json: { hasIndeterminateClaim: false } });
    });
    await page.setViewportSize(viewport);
    await page.goto('/printQueue');

    const confirm = page.getByRole('button', { name: 'Confirm Cedar is printing this queued job' });
    await expect(confirm).toBeVisible();
    await expect(page.getByText('Cedar is printing this file.')).toBeVisible();
    await expect(page.getByRole('button', { name: 'Resolve Cedar' })).toBeVisible();
    for (const target of [confirm, page.getByRole('button', { name: 'Resolve Cedar' })]) {
      const box = await target.boundingBox();
      expect(box?.height).toBeGreaterThanOrEqual(44);
    }
    await page.screenshot({ path: testInfo.outputPath(`queue-row-${viewport.width}.png`) });

    await page.getByRole('button', { name: 'Resolve Cedar' }).click();
    const dialog = page.getByRole('dialog');
    await expect(dialog.getByText('Cedar is printing this file.')).toBeVisible();
    await page.screenshot({ path: testInfo.outputPath(`dialog-${viewport.width}.png`) });
    await dialog.getByRole('button', { name: 'Keep waiting' }).click();
    await expect(dialog).toHaveCount(0);

    await confirm.click();
    await expect(page.getByText('Cedar is printing this file.')).toHaveCount(0);
    await expect(confirm).toHaveCount(0);
    expect(confirmations).toBe(1);
    expect(isolation.violations).toEqual([]);
    await page.screenshot({ path: testInfo.outputPath(`queue-row-confirmed-${viewport.width}.png`) });
  });
}
