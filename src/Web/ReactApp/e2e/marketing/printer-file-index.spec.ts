import { expect, test } from '@playwright/test';
import { isolateCapture } from './fixtures';
import { toolbarAdminSeeds } from '../fixtures/toolbar-routes-admin';

for (const viewport of [
  { name: 'desktop', width: 1440, height: 1100 },
  { name: 'mobile', width: 390, height: 844 },
]) {
  test.describe(viewport.name, () => {
    test.use({ viewport, isMobile: viewport.name === 'mobile', hasTouch: viewport.name === 'mobile' });
    for (const mode of ['Guided', 'Expert']) {
      test(`printer file index - ${viewport.name} ${mode}`, async ({ page, context }, testInfo) => {
        const { violations } = await isolateCapture(context);
        const errors: string[] = [];
        page.on('pageerror', error => errors.push(error.message));
        await page.clock.setFixedTime(new Date('2026-10-30T14:00:00Z'));
        const settings = toolbarAdminSeeds['/api/settings/user'];
        if (!settings || typeof settings !== 'object') throw new Error('Missing user settings fixture');
        await context.route('**/api/settings/user', route => route.fulfill({
          json: { ...settings, printerControlMode: mode },
        }));
        await context.route('**/api/cameras/by-printer/demo-1', route => route.fulfill({ json: [] }));
        await context.route(/\/api\/cameras(?:\?.*)?$/, route => route.fulfill({ json: [] }));
        await context.route('**/api/printer-file-index/operations*', route => route.fulfill({ json: [] }));
        await context.route('**/api/printer-files?*', route => route.fulfill({
          json: {
            items: [], total: 37, page: 1, pageSize: 1, automaticDiscoveryEnabled: true,
            printers: [{ id: 'demo-1', name: 'Atlas', canManage: true, canCopy: true, canDelete: false, supportsCopy: true }],
            scans: [{
              printerId: 'demo-1', enabled: true, outcome: 'Complete', reasonCode: 'None',
              lastAttemptAtUtc: '2026-10-30T12:00:00Z', lastCompleteScanAtUtc: '2026-10-30T12:00:00Z',
              nextScanAtUtc: '2026-10-30T14:25:00Z', configurationGeneration: 1, isStale: false, isScanning: false,
            }],
          },
        }));

        await page.goto('/printers');
        await page.getByRole('button', { name: 'Edit Printer', exact: true }).first().click();
        const dialog = page.getByRole('dialog', { name: 'Edit Printer', exact: true });
        const section = dialog.getByRole('region', { name: 'Printer file index' });
        await expect(section.getByRole('status')).toHaveText('Complete · 2 hours ago');
        await section.scrollIntoViewIfNeeded();
        await expect(section.getByRole('checkbox', { name: 'Auto-index' })).toBeChecked();
        await expect(section.getByText('Next scan in 25 minutes')).toBeVisible();
        await expect(section.getByText('None', { exact: true })).toHaveCount(0);
        await expect(section.locator('time').first()).toHaveAttribute('datetime', '2026-10-30T12:00:00.000Z');
        const explanation = section.getByText(/Indexes the files on this printer/);
        if (mode === 'Guided') await expect(explanation).toBeVisible();
        else await expect(explanation).toBeHidden();

        const bounds = await section.evaluate(element => ({
          width: element.clientWidth,
          contentWidth: element.scrollWidth,
        }));
        expect(bounds.contentWidth).toBeLessThanOrEqual(bounds.width);
        await page.screenshot({ path: testInfo.outputPath('index.png'), animations: 'disabled' });

        if (mode === 'Expert') {
          const help = section.getByRole('button', { name: 'About the printer file index' });
          if (viewport.name === 'mobile') await help.tap();
          else await help.focus();
          await expect(explanation).toBeVisible();
          const tooltip = section.getByRole('tooltip');
          const box = await tooltip.boundingBox();
          if (!box) throw new Error('Printer file index help is not visible');
          expect(box.x).toBeGreaterThanOrEqual(0);
          expect(box.x + box.width).toBeLessThanOrEqual(viewport.width);
          await page.screenshot({ path: testInfo.outputPath('index-help.png'), animations: 'disabled' });
          await page.keyboard.press('Escape');
          await expect(explanation).toBeHidden();
          await expect(dialog).toBeVisible();
        }

        for (const time of [
          { name: 'Last complete scan: 2 hours ago', exact: 'Last complete scan: 10/30/2026, 12:00:00 PM', capture: 'last-scan', tabs: 1 },
          { name: 'Next scan: in 25 minutes', exact: 'Next scan: 10/30/2026, 2:25:00 PM', capture: 'next-scan', tabs: 3 },
        ]) {
          const trigger = section.getByRole('button', { name: time.name, exact: true });
          if (viewport.name === 'mobile') await trigger.tap();
          else {
            if (time.capture === 'last-scan') await section.getByRole('checkbox', { name: 'Auto-index' }).focus();
            for (let tab = 0; tab < time.tabs; tab++) await page.keyboard.press('Tab');
            await expect(trigger).toBeFocused();
          }
          const tooltip = section.getByRole('tooltip').filter({ hasText: time.exact });
          await expect(tooltip).toBeVisible();
          await expect(trigger).toHaveAccessibleDescription(time.exact);
          await expect(tooltip).toBeInViewport({ ratio: 1 });
          const box = await tooltip.boundingBox();
          if (!box) throw new Error('Exact scan timestamp is not visible');
          expect(box.width).toBeGreaterThan(await trigger.evaluate(element => element.getBoundingClientRect().width));
          expect(box.x).toBeGreaterThanOrEqual(0);
          expect(box.x + box.width).toBeLessThanOrEqual(viewport.width);
          if (mode === 'Expert') {
            await page.screenshot({ path: testInfo.outputPath(`index-${time.capture}.png`), animations: 'disabled' });
          }
          await page.keyboard.press('Escape');
          await expect(tooltip).toHaveCount(0);
          await expect(dialog).toBeVisible();
        }

        await section.getByRole('link', { name: '37 files' }).click();
        await expect(page).toHaveURL(/\/files\?source=printers&printer=demo-1$/);
        await expect(dialog).toHaveCount(0);
        await expect(page.getByRole('tab', { name: 'On printers', exact: true })).toHaveAttribute('aria-selected', 'true');
        await page.getByRole('button', { name: 'Filters (1)', exact: true }).click();
        await expect(page.getByRole('combobox', { name: 'Printer', exact: true })).toHaveValue('demo-1');
        expect(violations, 'Only explicit synthetic API fixtures may be used').toEqual([]);
        expect(errors).toEqual([]);
      });
    }
  });
}
