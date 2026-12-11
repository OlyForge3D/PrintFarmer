import { expect, test } from '@playwright/test';
import type { PrinterModelTemplateReview } from '../../src/types/api';
import { captureTime, isolateCapture, printers } from './fixtures';
import { toolbarRouteUser } from '../fixtures/toolbar-routed';

for (const viewport of [{ width: 1440, height: 1100 }, { width: 390, height: 844 }]) {
  test.describe(`catalog review at ${viewport.width}px`, () => {
  test.use({ viewport, hasTouch: viewport.width < 500 });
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
      reviewFingerprint: 'review-one',
      canManage: true,
      differences: [
        { field: 'maxBuildVolumeX', label: 'Build volume X (mm)', currentValue: 250, templateValue: 300 },
        { field: 'maxBedTemp', label: 'Maximum bed temperature (°C)', currentValue: 100, templateValue: 120 },
        { field: 'hasEnclosure', label: 'Enclosure', currentValue: false, templateValue: true },
        {
          field: 'toolhead.0.nozzleModelId', label: 'Primary nozzle model',
          currentValue: 'd1a42dd2-bd56-4bd5-b96e-29994f62e302',
          templateValue: 'b725107e-e38d-49a4-9036-93c0a08a2b17',
          currentDisplayValue: 'Brass 0.6 mm', templateDisplayValue: 'Hardened 0.4 mm',
        },
      ],
    };
    await context.route(/\/api\/printers(?:\/summary)?(?:\?|$)/, route => route.fulfill({
      json: printers.map((printer, index) => ({ ...printer, hasCatalogUpdate: index === 0 && hasCatalogUpdate })),
    }));
    for (const printer of printers) {
      await context.route(`**/api/printers/${printer.id}/details`, route => route.fulfill({
        json: { ...printer, toolheads: [], supportsPerToolAttribution: false },
      }));
    }
    await context.route(`**/api/printers/${review.printerId}/template-differences`, route => route.fulfill({ json: review }));
    await context.route(`**/api/printers/${review.printerId}/apply-template`, async route => {
      expect(route.request().method()).toBe('POST');
      expect(route.request().postDataJSON()).toEqual({
        acceptedFields: ['maxBuildVolumeX'],
        keptFields: ['maxBedTemp', 'hasEnclosure', 'toolhead.0.nozzleModelId'],
        expectedRowVersion: review.rowVersion,
        expectedModelUpdatedAt: captureTime,
        expectedReviewFingerprint: review.reviewFingerprint,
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
    const triggerBounds = await update.boundingBox();
    expect(triggerBounds?.width).toBeGreaterThanOrEqual(44);
    expect(triggerBounds?.height).toBeGreaterThanOrEqual(44);
    await page.screenshot({ path: testInfo.outputPath(`catalog-card-${viewport.width}.png`), animations: 'disabled' });
    await update.focus();
    await expect(page.getByRole('tooltip')).toContainText('saved configuration only');
    await page.keyboard.press('Enter');
    const dialog = page.getByRole('dialog', { name: 'Review catalog update' });
    await expect(dialog.getByText('300', { exact: true })).toBeVisible();
    await expect(dialog.getByRole('button', { name: 'Save choices' })).toBeDisabled();
    const about = dialog.getByRole('button', { name: 'About catalog choices' });
    if (viewport.width < 500) {
      await about.tap();
    } else {
      await about.click();
    }
    await expect(dialog.getByRole('tooltip')).toContainText('not the physical printer or firmware');
    await page.screenshot({ path: testInfo.outputPath(`catalog-scope-${viewport.width}.png`), animations: 'disabled' });
    await about.click();
    await dialog.getByRole('group', { name: 'Choose Build volume X (mm)' }).getByRole('button', { name: 'Use template' }).click();
    for (const label of ['Maximum bed temperature (°C)', 'Enclosure', 'Primary nozzle model']) {
      const keep = dialog.getByRole('group', { name: `Choose ${label}` }).getByRole('button', { name: 'Keep current' });
      await keep.click();
      await expect(keep).toHaveAttribute('aria-pressed', 'true');
    }
    await expect(dialog.getByRole('button', { name: 'Save choices' })).toBeEnabled();
    for (const control of [about, ...await dialog.getByRole('button', { name: /Use template|Keep current|Save choices|Cancel/ }).all()]) {
      const bounds = await control.boundingBox();
      expect(bounds?.width).toBeGreaterThanOrEqual(viewport.width < 500 || control !== about ? 44 : 20);
      expect(bounds?.height).toBeGreaterThanOrEqual(viewport.width < 500 || control !== about ? 44 : 20);
    }
    await expect(dialog.getByText('Brass 0.6 mm')).toBeVisible();
    await expect(dialog.getByText('Hardened 0.4 mm')).toBeVisible();
    await expect(dialog.getByText(String(review.differences[3].templateValue))).toHaveCount(0);
    expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    await page.screenshot({ path: testInfo.outputPath(`catalog-review-${viewport.width}.png`), animations: 'disabled' });
    if (viewport.width < 500) {
      await about.scrollIntoViewIfNeeded();
      await page.screenshot({ path: testInfo.outputPath(`catalog-review-top-${viewport.width}.png`), animations: 'disabled' });
    }
    await dialog.getByRole('button', { name: 'Cancel' }).click();
    for (const mode of ['detailed', 'table']) {
      await page.goto(`/printers?view=${mode}`);
      const modeUpdate = page.getByRole('button', { name: `Review catalog update for ${review.printerName}` });
      await expect(modeUpdate).toBeVisible();
      await modeUpdate.scrollIntoViewIfNeeded();
      await page.screenshot({ path: testInfo.outputPath(`catalog-${mode}-${viewport.width}.png`), animations: 'disabled' });
      await modeUpdate.click();
      await expect(dialog.getByText('300', { exact: true })).toBeVisible();
      await dialog.getByRole('button', { name: 'Cancel' }).click();
    }
    await page.goto('/printers?view=collapsed');
    await update.click();
    await dialog.getByRole('group', { name: 'Choose Build volume X (mm)' }).getByRole('button', { name: 'Use template' }).click();
    for (const label of ['Maximum bed temperature (°C)', 'Enclosure', 'Primary nozzle model']) {
      await dialog.getByRole('group', { name: `Choose ${label}` }).getByRole('button', { name: 'Keep current' }).click();
    }
    await dialog.getByRole('button', { name: 'Save choices' }).click();
    await expect(dialog).toHaveCount(0);
    await expect(update).toHaveCount(0);
    await context.route('**/api/auth/me', route => route.fulfill({
      json: { ...toolbarRouteUser, roles: ['catalog-review-delegate'], permissions: ['printers:view', 'printers:admin'] },
    }));
    hasCatalogUpdate = true;
    review.canManage = false;
    await page.goto('/printers?view=collapsed');
    await update.click();
    await expect(dialog.getByText('300', { exact: true })).toBeVisible();
    for (const choice of await dialog.getByRole('button', { name: /Use template|Keep current/ }).all()) {
      await expect(choice).toBeDisabled();
    }
    await expect(dialog.getByRole('button', { name: /Save choices/ })).toBeDisabled();
    await about.click();
    await expect(dialog.getByRole('tooltip')).toContainText('printer-group Manage access');
    await page.screenshot({ path: testInfo.outputPath(`catalog-view-only-${viewport.width}.png`), animations: 'disabled' });
    expect(errors).toEqual([]);
    expect(isolation.violations).toEqual([]);
  });
  });
}
