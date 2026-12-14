import { expect, test } from '@playwright/test';
import { compactFleet, mountCompactFleet } from './fixtures/compact-fleet';

const hideDevelopmentChrome = '.tsqd-parent-container { visibility: hidden !important; }';

for (const viewport of [{ width: 1712, height: 1008 }, { width: 390, height: 844 }]) {
  test(`compact fleet and Focus at ${viewport.width}px`, async ({ page }, info) => {
    await page.setViewportSize(viewport);
    const requests = await mountCompactFleet(page);
    const cards = page.locator('article[data-card-state]');
    await expect(cards).toHaveCount(compactFleet.length);
    await expect(cards.filter({ hasText: 'Rack A-03' })).toHaveAttribute('data-card-state', 'pending-ready');
    expect(await cards.evaluateAll(elements => [...new Set(elements.map(el => el.getBoundingClientRect().height))])).toEqual([292]);
    const card = cards.filter({ hasText: compactFleet[0].name });
    await expect(card.getByRole('img', { name: /Model preview for/ })).toBeVisible();
    await expect(card).toContainText('Layer 118/281 · 42%');
    await page.screenshot({ path: info.outputPath(`fleet-${viewport.width}.png`), style: hideDevelopmentChrome });
    await card.getByRole('button', { name: 'Show camera preview' }).click();
    await expect(card).toContainText('Layer 118/281 · 42%');
    await expect(card.getByRole('button', { name: 'Maximize camera' })).toBeVisible();
    expect((await card.boundingBox())!.height).toBe(292);
    await card.getByRole('button', { name: 'Hide camera preview' }).click();
    const link = card.getByRole('link', { name: /Open printer/ });
    await link.focus();
    await page.keyboard.press('Enter');
    await expect(page).toHaveURL(new RegExp(`/printers/${compactFleet[0].id}/focus$`));
    await expect(page.getByRole('heading', { name: compactFleet[0].name, exact: true })).toBeVisible();
    await expect(page.getByText('Layer 118/281', { exact: false }).first()).toBeVisible();
    await expect(page.getByRole('complementary', { name: /printer details/i })).toHaveCount(0);
    expect(await page.locator('main[data-main-content]').evaluate(main => main.scrollWidth <= main.clientWidth + 1)).toBe(true);
    await page.screenshot({ path: info.outputPath(`focus-${viewport.width}.png`), style: hideDevelopmentChrome });
    await page.goBack();
    await expect(link).toBeFocused();
    expect(requests.errors).toEqual([]);
    expect(requests.external).toEqual([]);
  });
}
