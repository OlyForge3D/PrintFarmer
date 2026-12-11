import { expect, test } from '@playwright/test';
import { captureTime, isolateCapture } from './fixtures';

for (const viewport of [{ width: 1440, height: 1000 }, { width: 390, height: 844 }]) {
  test(`Start Print handles a telemetry refusal at ${viewport.width}px`, async ({ page, context }, testInfo) => {
    const isolation = await isolateCapture(context, { printQueue: true });
    const printer = { id: '00000000-0000-4000-8000-000000000003', name: 'Cedar', configurationRevision: 7 };
    const job = {
      id: 'next-plate', name: 'Sensor_mount_v3_PLA_0.2mm_0.4n_2h14m_Voron24_left-bracket_FINAL.gcode', fileName: 'sensor-mount.gcode', status: 'Queued',
      assignedPrinterId: printer.id, priority: 'Normal', queuePosition: 1, rowVersion: 'job-rv',
      copies: 1, completedCopies: 0, remainingCopies: 1, createdAtUtc: captureTime, updatedAtUtc: captureTime,
    };
    let observedPrinterState = 'Printing';
    let dispatches = 0;
    let confirmations = 0;
    await context.route(/\/api\/job-queue-analytics(?:\?|$)/, route => route.fulfill({
      json: [{ job, assignedPrinter: printer }],
    }));
    await context.route(`**/api/printers/${printer.id}`, route => route.fulfill({ json: printer }));
    await context.route(`**/api/job-queue/${job.id}`, route => route.fulfill({
      json: { ...job, rowVersion: 'fresh-job', dispatchStateRowVersion: 'fresh-state' },
    }));
    await context.route(`**/api/job-queue/${job.id}/dispatch`, route => {
      dispatches++;
      return route.fulfill({ status: 400, json: {
        errorCode: 'printer_busy_telemetry', detail: `Printer ${printer.id} is not idle (observed '${observedPrinterState}').`,
        observedPrinterState,
      } });
    });
    await context.route(`**/api/job-queue/${job.id}/acknowledge-bed-clear-and-start`, route => {
      confirmations++;
      expect(route.request().postDataJSON()).toEqual({ printerId: printer.id, expectedPrinterConfigRevision: 7 });
      expect(route.request().headers()).toMatchObject({
        'if-match': '"fresh-job"', 'x-dispatch-state-if-match': '"fresh-state"', 'idempotency-key': expect.any(String),
      });
      return route.fulfill({ status: 202, json: { message: 'Accepted' } });
    });
    await page.setViewportSize(viewport);
    await page.goto('/printQueue');
    const start = page.getByRole('button', { name: /^Start print/i }).first();
    await start.click();
    const error = page.getByText(/printer_busy_telemetry:/);
    await expect(error).toContainText(printer.name);
    await expect(error).toContainText(/check.*idle.*refresh/i);
    await expect(error).not.toContainText(printer.id);
    await expect(error).toBeInViewport({ ratio: 1 });
    await expect(page.getByRole('dialog')).toHaveCount(0);
    await page.screenshot({ path: testInfo.outputPath(`busy-${viewport.width}.png`) });
    observedPrinterState = 'Complete';
    await start.click();
    const dialog = page.getByRole('dialog', { name: 'Confirm bed is clear' });
    await expect(dialog).toContainText(`Remove the finished print from ${printer.name} before starting:`);
    await expect(dialog).toContainText(job.name);
    const overflow = await dialog.evaluate(el => [...el.querySelectorAll('*')].some(
      node => node.scrollWidth > node.clientWidth + 1 && getComputedStyle(node).overflowX !== 'visible',
    ));
    expect(overflow).toBe(false);
    await expect(error).toHaveCount(0);
    expect(confirmations).toBe(0);
    await page.screenshot({ path: testInfo.outputPath(`confirm-${viewport.width}.png`) });
    await dialog.getByRole('button', { name: 'Bed is clear – Start' }).click();
    await expect(dialog).toHaveCount(0);
    expect([dispatches, confirmations]).toEqual([2, 1]);
    expect(isolation.violations).toEqual([]);
  });
}
