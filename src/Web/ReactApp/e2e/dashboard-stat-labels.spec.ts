import { expect, test, type Page } from '@playwright/test';
import { mountRoutedToolbarPage } from './fixtures/toolbar-routed';

// Issue #4189: the stat grid used viewport breakpoints, so the expanded sidebar squeezed
// six cards below the width of the unbreakable "MAINTENANCE" label and clipped it.
const fleet = Array.from({ length: 6 }, (_, i) => ({
  id: `00000000-0000-4000-8000-${String(i + 1).padStart(12, '0')}`,
  name: `Rack ${i + 1}`,
  backend: 'Moonraker',
  isOnline: i !== 5,
  state: ['Printing', 'Paused', 'Idle', 'Idle', 'Printing', 'Offline'][i],
  inMaintenance: i === 3,
}));

async function labelLayout(page: Page) {
  return page.locator('[data-tour="stats-cards"]').evaluate(grid => {
    const cards = [...grid.children].map(card => {
      const dt = card.querySelector('dt')!;
      const range = document.createRange();
      range.selectNodeContents(dt);
      const text = range.getBoundingClientRect();
      const box = card.getBoundingClientRect();
      return { title: dt.textContent, top: Math.round(box.top), overflowPx: text.right - box.right };
    });
    return { cards, columns: cards.filter(card => card.top === cards[0].top).length };
  });
}

async function expectNoClippedLabels(page: Page, expectedColumns: number) {
  await page.evaluate(() => document.fonts.ready);
  await expect.poll(async () => (await labelLayout(page)).columns).toBe(expectedColumns);
  const { cards } = await labelLayout(page);
  expect(cards.map(card => card.title)).toEqual(
    ['Total Printers', 'Online', 'Printing', 'Paused', 'Offline', 'In Maintenance']);
  for (const card of cards) {
    expect(card.overflowPx, `${card.title} label overflows its card`).toBeLessThanOrEqual(0);
  }
}

async function mountDashboard(page: Page, width: number) {
  await page.setViewportSize({ width, height: 1000 });
  await mountRoutedToolbarPage(page, '/dashboard', { '/api/printers/summary': fleet, '/api/printers': fleet });
  await expect(page.locator('[data-tour="stats-cards"] dt').first()).toBeAttached();
}

test.describe('dashboard stat labels (#4189)', () => {
  test('mobile stacks cards in one column without clipping', async ({ page }) => {
    await mountDashboard(page, 390);
    await expectNoClippedLabels(page, 1);
  });

  for (const { width, expanded, collapsed } of [
    { width: 1024, expanded: 3, collapsed: 3 },
    { width: 1280, expanded: 3, collapsed: 3 },
    { width: 1440, expanded: 3, collapsed: 6 },
    { width: 1920, expanded: 6, collapsed: 6 },
  ]) {
    test(`${width}px keeps every label inside its card with the sidebar expanded and collapsed`, async ({ page }) => {
      await mountDashboard(page, width);
      await expectNoClippedLabels(page, expanded);

      const main = page.locator('main');
      const expandedWidth = (await main.boundingBox())!.width;
      await page.getByRole('link', { name: 'Overview', exact: true }).first().click();
      await expect.poll(async () => (await main.boundingBox())!.width).toBeGreaterThan(expandedWidth);
      await expectNoClippedLabels(page, collapsed);
    });
  }
});
