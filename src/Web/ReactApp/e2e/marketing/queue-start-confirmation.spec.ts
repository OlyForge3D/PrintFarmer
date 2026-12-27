import { expect, test, type Route } from '@playwright/test';
import { captureTime, isolateCapture, printers } from './fixtures';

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

    const confirm = page.getByRole('button', { name: 'It’s this print: confirm Cedar is printing this queued job' });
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

  test(`a refused confirmation stays in place with focus on Check again at ${viewport.width}px`, async ({ page, context }, testInfo) => {
    const isolation = await isolateCapture(context, { printQueue: true });
    const owner = { printerId: 'demo-3', printerName: 'Cedar', jobId: 'first-plate', dispatchAttemptId: 'first-attempt' };
    const printer = { id: 'demo-3', name: 'Cedar', modelName: 'Voron Trident 300', status: 'Printing', isOnline: true };
    await context.route(/\/api\/job-queue-analytics(?:\?|$)/, route => route.fulfill({ json: [{
      job: { id: 'first-plate', name: 'Enclosure bracket', status: 'Starting', fileName: 'Enclosure bracket.gcode',
        assignedPrinterId: printer.id, priority: 'Normal', queuePosition: 1, rowVersion: 'AAAAAAAAAAE=', copies: 1,
        completedCopies: 0, remainingCopies: 1, createdAtUtc: captureTime, updatedAtUtc: captureTime, queuedAtUtc: captureTime,
        dispatchResult: { attemptId: owner.dispatchAttemptId, outcome: 'Unknown', requiresReconciliation: true } },
      assignedPrinter: printer,
    }] }));
    await context.route('**/api/dispatch/demo-3/reconciliation', route => route.fulfill({
      headers: { etag: '"state-7"' },
      json: { ...owner, jobName: 'Enclosure bracket', hasIndeterminateClaim: true, claimRevision: 7, senderSettled: true,
        recoveryPermission: true, canMarkFinished: true, printingMatchFileName: 'Enclosure bracket.gcode' },
    }));
    const refusal = holdRefusal();
    await context.route('**/api/dispatch/demo-3/reconciliation/confirm-started', refusal.handle);
    await page.setViewportSize(viewport);
    await page.goto('/printQueue');

    const confirm = page.getByRole('button', { name: 'It’s this print: confirm Cedar is printing this queued job' });
    await confirm.click();
    // While pending, the accessible name is the visible label.
    const pending = page.getByRole('button', { name: 'Confirming…' });
    await expect(pending).toBeDisabled();
    await expect(page.getByRole('button', { name: 'Resolve Cedar' })).toBeDisabled();
    await page.screenshot({ path: testInfo.outputPath(`queue-row-pending-${viewport.width}.png`) });
    refusal.release();
    const checkAgain = page.getByRole('button', { name: 'Check again for Cedar' });
    await expect(checkAgain).toBeFocused();
    await expect(page.getByText("Cedar isn't printing this file now.")).toBeVisible();
    await page.screenshot({ path: testInfo.outputPath(`queue-row-refused-${viewport.width}.png`) });
    // Check again re-offers the confirmation and keeps keyboard focus in the row.
    await checkAgain.press('Enter');
    await expect(confirm).toBeFocused();

    await page.getByRole('button', { name: 'Resolve Cedar' }).click();
    const dialog = page.getByRole('dialog');
    await dialog.getByRole('button', { name: 'It’s this print: confirm Cedar is printing this queued job' }).click();
    // The dialog can't be dismissed while the confirmation is in flight.
    await expect(dialog.getByRole('button', { name: 'Confirming…' })).toBeDisabled();
    await expect(dialog.getByRole('button', { name: 'Keep waiting' })).toBeDisabled();
    await page.screenshot({ path: testInfo.outputPath(`dialog-pending-${viewport.width}.png`) });
    refusal.release();
    await expect(dialog.getByText("Cedar isn't printing this file now.")).toBeVisible();
    await expect(dialog.getByRole('button', { name: 'Check again for Cedar' })).toBeFocused();
    await page.screenshot({ path: testInfo.outputPath(`dialog-refused-${viewport.width}.png`) });
    expect(isolation.violations).toEqual([]);
  });

  test(`the printer card and Focus view offer the confirmation at ${viewport.width}px`, async ({ page, context }, testInfo) => {
    const isolation = await isolateCapture(context);
    const owner = { printerId: 'demo-1', printerName: 'Atlas', jobId: 'first-plate', dispatchAttemptId: 'first-attempt' };
    await context.route('**/api/auto-dispatch/status', route => route.fulfill({ json: { globalEnabled: true, printers: [{
      printerId: 'demo-1', printerName: 'Atlas', enabled: true, state: 'Starting', queueDepth: 1, isReady: false, readyGateChecks: [],
    }] } }));
    // The detailed view loads details for every printer; the shared capture fixture only covers demo-1.
    await context.route(/\/api\/printers\/demo-[2-9]\/details(?:\?.*)?$/, route => {
      const printer = printers.find(candidate => route.request().url().includes(`/${candidate.id}/`));
      return route.fulfill({ json: { id: printer?.id, name: printer?.name, modelName: printer?.modelName,
        backend: printer?.backend, toolheads: [], supportsPerToolAttribution: false } });
    });
    await context.route('**/api/dispatch/demo-1/reconciliation', route => route.fulfill({
      headers: { etag: '"state-7"' },
      json: { ...owner, jobName: 'Enclosure bracket', hasIndeterminateClaim: true, claimRevision: 7, senderSettled: true,
        recoveryPermission: true, canMarkFinished: true, printingMatchFileName: 'Enclosure bracket.gcode' },
    }));
    const refusal = holdRefusal();
    await context.route('**/api/dispatch/demo-1/reconciliation/confirm-started', refusal.handle);
    await context.route('**/api/printers/demo-1/temperature-history', route => route.fulfill({
      json: { latestSampleAtUtc: null, sampleIntervalMilliseconds: 1000, series: [] },
    }));
    await context.addInitScript(() => localStorage.setItem('printerViewMode', 'detailed'));
    await page.setViewportSize(viewport);
    await page.goto('/printers');

    const card = page.locator('article[data-pf-card]').filter({ hasText: 'Atlas' }).first();
    const confirm = card.getByRole('button', { name: 'It’s this print: confirm Atlas is printing this queued job' });
    await confirm.scrollIntoViewIfNeeded();
    await expect(card.getByText('Atlas is printing this file.')).toBeVisible();
    for (const target of [confirm, card.getByRole('button', { name: 'Resolve Atlas' })]) {
      expect((await target.boundingBox())?.height).toBeGreaterThanOrEqual(44);
    }
    await card.screenshot({ path: testInfo.outputPath(`card-banner-${viewport.width}.png`) });
    // Keyboard focus moved onto the card and onto the banner shows the focus ring.
    await page.keyboard.press('Shift');
    await card.focus();
    await expect(card).toBeFocused();
    await card.screenshot({ path: testInfo.outputPath(`card-focus-visible-${viewport.width}.png`) });
    await card.locator('[data-recovery-banner]').focus();
    await card.screenshot({ path: testInfo.outputPath(`card-banner-focus-visible-${viewport.width}.png`) });
    await confirm.click();
    await expect(card.getByRole('button', { name: 'Confirming…' })).toBeDisabled();
    await card.screenshot({ path: testInfo.outputPath(`card-banner-pending-${viewport.width}.png`) });
    refusal.release();
    const checkAgain = card.getByRole('button', { name: 'Check again for Atlas' });
    await expect(checkAgain).toBeFocused();
    expect((await checkAgain.boundingBox())?.height).toBeGreaterThanOrEqual(44);
    await card.screenshot({ path: testInfo.outputPath(`card-banner-refused-${viewport.width}.png`) });

    await page.goto('/printers/demo-1/focus');
    const controls = page.getByRole('group', { name: 'Primary printer controls' });
    await expect(controls.getByText('Atlas is printing this file.')).toBeVisible();
    await page.screenshot({ path: testInfo.outputPath(`focus-banner-${viewport.width}.png`) });
    await page.keyboard.press('Shift');
    await controls.focus();
    await expect(controls).toBeFocused();
    await page.screenshot({ path: testInfo.outputPath(`focus-group-focus-visible-${viewport.width}.png`) });
    refusal.release();
    await controls.getByRole('button', { name: 'It’s this print: confirm Atlas is printing this queued job' }).click();
    await expect(controls.getByRole('button', { name: 'Check again for Atlas' })).toBeFocused();
    // The banner takes its own row in the mobile dock instead of overlapping the printer controls.
    const banner = await controls.locator('[data-recovery-banner]').boundingBox();
    const pause = await controls.getByRole('button', { name: /^Pause/ }).boundingBox();
    expect(banner && pause && (banner.y + banner.height <= pause.y || pause.y + pause.height <= banner.y)).toBe(true);
    await page.screenshot({ path: testInfo.outputPath(`focus-banner-refused-${viewport.width}.png`) });
    expect(isolation.violations).toEqual([]);
  });

  test(`Queue & Start Now confirms an unconfirmed start in place at ${viewport.width}px`, async ({ page, context }, testInfo) => {
    test.setTimeout(60_000);
    const isolation = await isolateCapture(context, { printQueue: true, filesLibrary: true, filesLibraryGcode: true });
    const owner = { printerId: 'demo-3', printerName: 'Cedar', jobId: 'new-plate', dispatchAttemptId: 'new-attempt' };
    let confirmations = 0;
    let started = false;
    await context.route('**/api/job-queue', route => route.request().method() === 'POST'
      ? route.fulfill({ json: { id: 'new-plate', rowVersion: 'AAAAAAAAAAE=', assignedPrinterId: 'demo-3', assignedPrinterName: 'Cedar' } })
      : route.fallback());
    // The start reply never arrives, so the modal checks the job instead.
    await context.route('**/api/job-queue/new-plate/dispatch', () => { started = true; });
    await context.route('**/api/job-queue/new-plate', route => route.fulfill({ json: {
      id: 'new-plate', assignedPrinterId: 'demo-3', status: confirmations ? 'Printing' : 'Starting',
      rowVersion: confirmations ? 'AAAAAAAAAAM=' : 'AAAAAAAAAAI=', hasPendingBedClear: false,
      dispatchResult: confirmations
        ? { attemptId: owner.dispatchAttemptId, outcome: 'Accepted', requiresReconciliation: false }
        : { attemptId: owner.dispatchAttemptId, outcome: 'Unknown', requiresReconciliation: true },
    } }));
    await context.route('**/api/dispatch/demo-3/reconciliation', route => route.fulfill({
      headers: { etag: '"state-7"' },
      json: { ...owner, jobName: 'Synthetic calibration bracket', hasIndeterminateClaim: !confirmations, claimRevision: 7,
        senderSettled: true, recoveryPermission: true, canMarkFinished: true,
        printingMatchFileName: confirmations ? null : 'calibration-bracket.gcode' },
    }));
    await context.route('**/api/dispatch/demo-3/reconciliation/confirm-started', route => {
      confirmations++;
      return route.fulfill({ json: { hasIndeterminateClaim: false } });
    });
    await page.setViewportSize(viewport);
    await page.goto('/files');

    await page.getByRole('button', { name: 'Queue for printing', exact: true }).click();
    const dialog = page.getByRole('dialog', { name: 'Queue G-code for Printing' });
    await dialog.getByRole('button', { name: 'Queue & Start Now', exact: true }).click();
    const queued = page.getByRole('dialog', { name: 'Job Queued Successfully!' });
    const confirm = queued.getByRole('button', { name: 'It’s this print: confirm Cedar is printing this queued job' });
    await expect(confirm).toBeVisible({ timeout: 20_000 });
    expect(started).toBe(true);
    await expect(queued.getByText('Cedar is printing this file.')).toBeVisible();
    await expect(queued.getByRole('button', { name: 'Resolve Cedar' })).toBeVisible();
    await page.screenshot({ path: testInfo.outputPath(`queue-gcode-modal-${viewport.width}.png`) });

    await confirm.click();
    await expect(page.getByRole('dialog', { name: 'Print Started!' }).getByText('Print job dispatched to printer')).toBeVisible();
    expect(confirmations).toBe(1);
    await page.screenshot({ path: testInfo.outputPath(`queue-gcode-modal-confirmed-${viewport.width}.png`) });
    expect(isolation.violations).toEqual([]);
  });
}

/** Refuses each confirmation as not printing, holding the reply until released so the pending state can be seen. */
function holdRefusal() {
  let release: () => void = () => {};
  let released = new Promise<void>(resolve => { release = resolve; });
  return {
    release: () => release(),
    handle: async (route: Route) => {
      await released;
      released = new Promise<void>(resolve => { release = resolve; });
      return route.fulfill({ status: 409, json: { error: 'rejected_not_printing_match' } });
    },
  };
}
