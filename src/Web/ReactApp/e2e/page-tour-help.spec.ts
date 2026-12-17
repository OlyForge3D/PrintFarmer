import { expect, test } from '@playwright/test';
import { compactFleet } from './fixtures/compact-fleet';
import { toolbarAdminSeeds } from './fixtures/toolbar-routes-admin';
import { mountRoutedToolbarPage } from './fixtures/toolbar-routed';

const helpName = 'Take a tour of this page';
const seeds = {
  ...toolbarAdminSeeds,
  '/api/printers': compactFleet,
  '/api/printers/summary': compactFleet,
  '/api/locations': [],
  '/api/tags': [],
};

test.use({ isMobile: false, reducedMotion: 'reduce' });

test.describe('page-tour help with a fine pointer', () => {
  test.use({ viewport: { width: 1440, height: 960 }, hasTouch: false });

  test('replays the tour from the keyboard and leaves headings readable at 320px', async ({ page }) => {
    const requests = await mountRoutedToolbarPage(page, '/printers', seeds);
    const help = page.getByRole('button', { name: helpName, exact: true });
    const tourTitle = page.locator('.driver-popover-title');
    await expect(help.getByText('Take a tour', { exact: true })).toBeVisible();
    expect((await help.boundingBox())?.height).toBe(28);

    await expect(tourTitle).toBeHidden();
    await help.press('Enter');
    await expect(tourTitle).toHaveText('Add & Discover Printers');
    await page.keyboard.press('Escape');
    await expect(tourTitle).toBeHidden();
    await help.press('Space');
    await expect(tourTitle).toHaveText('Add & Discover Printers');

    await page.setViewportSize({ width: 320, height: 844 });
    for (const [route, title] of [
      ['/printers', 'Printers'],
      ['/dashboard', 'Printer Dashboard'],
      ['/printQueue', 'Print Queue Dashboard'],
      ['/admin/settings?scope=system&tab=system', 'System'],
    ]) {
      await page.goto(route);
      const heading = page.getByRole('heading', { name: title, level: 1, exact: true });
      await expect(heading, route).toBeInViewport({ ratio: 1 });
      expect(await heading.evaluate(el => el.scrollWidth <= el.clientWidth), route).toBe(true);
      expect(await heading.evaluate(el => {
        const text = el.firstChild;
        if (!(text instanceof Text)) return false;
        const range = document.createRange();
        return [...text.data.matchAll(/\S+/g)].every(word => {
          range.setStart(text, word.index);
          range.setEnd(text, word.index + word[0].length);
          return range.getClientRects().length === 1;
        });
      }), `${route}: the title wraps between words`).toBe(true);
      await expect(help.getByText('Take a tour', { exact: true }), route).toBeVisible();
      await expect(help, route).toBeInViewport({ ratio: 1 });
      const bounds = await help.boundingBox();
      expect(bounds?.width, route).toBeGreaterThanOrEqual(44);
      expect(bounds?.height, route).toBeGreaterThanOrEqual(44);
    }
    expect(requests.writes).toEqual([]);
    expect(requests.errors).toEqual([]);
    expect(requests.external).toEqual([]);
  });
});

test.describe('page-tour help with a coarse pointer', () => {
  test.use({ viewport: { width: 1024, height: 844 }, hasTouch: true });

  test('has a touch-sized target even at desktop widths and launches on the first tap', async ({ page }) => {
    const requests = await mountRoutedToolbarPage(page, '/printers', seeds);
    const help = page.getByRole('button', { name: helpName, exact: true });
    const tourTitle = page.locator('.driver-popover-title');
    await expect(help.getByText('Take a tour', { exact: true })).toBeVisible();
    const bounds = await help.boundingBox();
    expect(bounds?.width).toBeGreaterThanOrEqual(44);
    expect(bounds?.height).toBeGreaterThanOrEqual(44);
    await expect(tourTitle).toBeHidden();
    await help.tap();
    await expect(tourTitle).toHaveText('Add & Discover Printers');
    expect(requests.writes).toEqual([]);
  });
});
