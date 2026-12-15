import { expect, test } from '@playwright/test';
import { captureTime, isolateCapture } from './fixtures';

for (const width of [1440, 390]) {
  test.describe(`queue table action glyphs at ${width}px`, () => {
    test.use({ viewport: { width, height: width === 390 ? 844 : 1000 }, hasTouch: width === 390 });

    test('keeps named actions, tooltips and keyboard activation', async ({ page, context }, testInfo) => {
      const isolation = await isolateCapture(context, { printQueue: true });
      await context.addInitScript(() => localStorage.setItem('printfarmer-queue-view-mode', 'table'));
      const jobs = [
        { id: 'starting', status: 'Starting', printerId: 'demo-3', printerName: 'Cedar' },
        { id: 'printing', status: 'Printing', printerId: 'demo-1', printerName: 'Atlas' },
        { id: 'paused', status: 'Paused', printerId: 'demo-4', printerName: 'Delta' },
      ];
      await context.route(/\/api\/job-queue-analytics(?:\?|$)/, route => route.fulfill({ json: jobs.map((job, i) => ({
        job: {
          id: job.id, name: `${job.id}-sample.gcode`, fileName: `${job.id}-sample.gcode`,
          status: job.status, assignedPrinterId: job.printerId, priority: 'Normal',
          queuePosition: i + 1, rowVersion: 'AAAAAAAAAAE=', copies: 1, completedCopies: 0, remainingCopies: 1,
          createdAtUtc: captureTime, updatedAtUtc: captureTime, queuedAtUtc: captureTime,
        },
        assignedPrinter: { id: job.printerId, name: job.printerName, modelName: 'Demo printer', status: 'online', isOnline: true },
      })) }));
      const commands: string[] = [];
      await context.route(/\/api\/job-queue-analytics\/jobs\/(?:printing\/pause|paused\/resume)$/, route => {
        expect(route.request().method()).toBe('POST');
        expect(route.request().headers()['if-match']).toBeUndefined();
        const path = new URL(route.request().url()).pathname;
        commands.push(path);
        return route.fulfill({ json: { success: true, message: 'Accepted', jobId: path.split('/').at(-2), status: 'accepted' } });
      });
      await context.route('**/api/job-queue/starting/abort-print', route => {
        expect(route.request().method()).toBe('POST');
        expect(route.request().headers()['if-match']).toBeUndefined();
        commands.push(new URL(route.request().url()).pathname);
        return route.fulfill({ json: { success: true, message: 'Accepted', jobId: 'starting', status: 'accepted' } });
      });
      await page.goto('/printQueue');
      const table = page.getByRole('table', { name: 'Print job queue' });
      await expect(table).toBeVisible();
      const pause = table.getByRole('button', { name: 'Pause printing-sample.gcode on Atlas Printing', exact: true });
      const resume = table.getByRole('button', { name: 'Resume paused-sample.gcode on Delta Paused', exact: true });
      const abort = table.getByRole('button', { name: 'Abort starting-sample.gcode on Cedar Starting', exact: true });
      const cancel = table.getByRole('button', { name: 'Cancel starting-sample.gcode on Cedar Starting', exact: true });
      for (const button of [pause, resume, abort, cancel]) {
        await expect(button).toHaveText('');
        const box = await button.boundingBox();
        expect(box!.width).toBeGreaterThanOrEqual(width === 390 ? 44 : 36);
        expect(box!.height).toBeGreaterThanOrEqual(width === 390 ? 44 : 36);
      }
      await page.screenshot({ path: testInfo.outputPath(`queue-${width}.png`) });
      await abort.scrollIntoViewIfNeeded();
      if (width === 1440) await abort.hover();
      await abort.focus();
      await expect(abort).toHaveAccessibleDescription('Abort current print attempt, keep job in queue');
      await expect(page.getByRole('tooltip')).toBeInViewport();
      await page.screenshot({ path: testInfo.outputPath(`queue-${width}-abort-tooltip.png`) });
      await page.mouse.move(0, 0);
      await cancel.focus();
      await expect(cancel).toHaveAccessibleDescription('Cancel job and remove from queue');
      await pause.focus();
      await expect(page.getByText('Pause print', { exact: true })).toBeVisible();
      await pause.press('Enter');
      await expect.poll(() => commands.length).toBe(1);
      await resume.focus();
      await expect(page.getByText('Resume print', { exact: true })).toBeVisible();
      await resume.press('Space');
      await expect.poll(() => commands.length).toBe(2);
      await abort.press('Enter');
      await expect.poll(() => commands.length).toBe(3);
      expect(commands).toEqual([
        '/api/job-queue-analytics/jobs/printing/pause',
        '/api/job-queue-analytics/jobs/paused/resume',
        '/api/job-queue/starting/abort-print',
      ]);
      await expect(page.getByRole('dialog')).toHaveCount(0);
      expect(isolation.violations).toEqual([]);
    });
  });
}
