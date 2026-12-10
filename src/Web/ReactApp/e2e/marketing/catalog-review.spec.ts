import { expect, test } from '@playwright/test';
import type { PrinterModelTemplateReview } from '../../src/types/api';
import { captureTime, isolateCapture, printers } from './fixtures';

for (const viewport of [{ width: 1440, height: 1100 }, { width: 390, height: 844 }]) {
  test(`catalog review choices at ${viewport.width}px`, async ({ page, context }, testInfo) => {
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    const isolation = await isolateCapture(context, { dashboard: true });
    let hasCatalogUpdate = true;
    const review: PrinterModelTemplateReview = {
      printerId: printers[0].id,
      printerName: printers[0].name,
      modelName: printers[0].modelName,
      rowVersion: 'AAAAAQ==',
      modelUpdatedAt: captureTime,
      differences: [
        { field: 'maxBuildVolumeX', label: 'Build volume X', currentValue: 250, templateValue: 300 },
        { field: 'maxBedTemp', label: 'Maximum bed temperature', currentValue: 100, templateValue: 120 },
        { field: 'hasEnclosure', label: 'Enclosure', currentValue: false, templateValue: true },
      ],
    };
    await context.route(/\/api\/printers(?:\/summary)?(?:\?|$)/, route => route.fulfill({
      json: printers.map((printer, index) => ({ ...printer, hasCatalogUpdate: index === 0 && hasCatalogUpdate })),
    }));
    await context.route(`**/api/printers/${review.printerId}/template-differences`, route => route.fulfill({ json: review }));
    await context.route(`**/api/printers/${review.printerId}/apply-template`, async route => {
      expect(route.request().method()).toBe('POST');
      expect(route.request().postDataJSON()).toEqual({
        acceptedFields: ['maxBuildVolumeX'],
        keptFields: ['maxBedTemp', 'hasEnclosure'],
        expectedRowVersion: review.rowVersion,
        expectedModelUpdatedAt: captureTime,
      });
      hasCatalogUpdate = false;
      await route.fulfill({ json: { ...printers[0], hasCatalogUpdate: false } });
    });
    await page.setViewportSize(viewport);
    await page.goto('/printers?view=collapsed');
    await page.addScriptTag({ url: '/e2e/marketing/ui-coverage-fonts.ts', type: 'module' });
    await page.evaluate(() => document.fonts.ready);
    const update = page.getByRole('button', { name: `Review catalog update for ${review.printerName}` });
    await expect(update).toBeVisible();
    await expect(page.getByRole('button', { name: 'Apply All', exact: true })).toHaveCount(0);
    await update.scrollIntoViewIfNeeded();
    await page.screenshot({ path: testInfo.outputPath(`catalog-card-${viewport.width}.png`), animations: 'disabled' });
    await update.focus();
    await page.keyboard.press('Enter');
    const dialog = page.getByRole('dialog', { name: 'Review catalog update' });
    await expect(dialog.getByText('300', { exact: true })).toBeVisible();
    await expect(dialog.getByRole('button', { name: 'Save choices' })).toBeDisabled();
    await dialog.getByRole('group', { name: 'Choose Build volume X' }).getByRole('button', { name: 'Use template' }).click();
    for (const label of ['Maximum bed temperature', 'Enclosure']) {
      const keep = dialog.getByRole('group', { name: `Choose ${label}` }).getByRole('button', { name: 'Keep current' });
      await keep.click();
      await expect(keep).toHaveAttribute('aria-pressed', 'true');
    }
    await expect(dialog.getByRole('button', { name: 'Save choices' })).toBeEnabled();
    expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    await page.screenshot({ path: testInfo.outputPath(`catalog-review-${viewport.width}.png`), animations: 'disabled' });
    await dialog.getByRole('button', { name: 'Save choices' }).click();
    await expect(dialog).toHaveCount(0);
    await expect(update).toHaveCount(0);
    expect(errors).toEqual([]);
    expect(isolation.violations).toEqual([]);
  });
}
