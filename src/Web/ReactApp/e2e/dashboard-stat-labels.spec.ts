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

// The fixture blocks web fonts, so labels render in a fallback font. Assert a font-independent
// budget instead: the widest production theme renders "MAINTENANCE" at 108.4px (default theme,
// Inter, measured with every theme font loaded), so each label area must be at least 109px.
const WIDEST_THEME_LABEL_PX = 109;

async function labelLayout(page: Page) {
  return page.locator('[data-tour="stats-cards"]').evaluate(grid => {
    const cards = [...grid.children].map(card => {
      const dt = card.querySelector('dt')!;
      const range = document.createRange();
      range.selectNodeContents(dt);
      const text = range.getBoundingClientRect();
      const labelArea = dt.parentElement!.getBoundingClientRect();
      return {
        title: dt.textContent,
        top: Math.round(card.getBoundingClientRect().top),
        labelAreaPx: labelArea.width,
        overflowPx: text.right - labelArea.right,
      };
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
    expect(card.overflowPx, `${card.title} label overflows its label area`).toBeLessThanOrEqual(0);
    expect(card.labelAreaPx, `${card.title} label area is narrower than the widest theme label`)
      .toBeGreaterThanOrEqual(WIDEST_THEME_LABEL_PX);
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
    { width: 1440, expanded: 3, collapsed: 3 },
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

  test('every column step keeps the widest theme label inside its card at the exact boundary', async ({ page }) => {
    await mountDashboard(page, 1920);
    const container = page.locator('[data-tour="stats-cards"]').locator('..');
    for (const { containerPx, columns } of [
      { containerPx: 463, columns: 1 },
      { containerPx: 464, columns: 2 },
      { containerPx: 703, columns: 2 },
      { containerPx: 704, columns: 3 },
      { containerPx: 1423, columns: 3 },
      { containerPx: 1424, columns: 6 },
    ]) {
      await container.evaluate((element, px) => { (element as HTMLElement).style.width = `${px}px`; }, containerPx);
      await expectNoClippedLabels(page, columns);
    }
  });
});
