import { expect, test } from '@playwright/test';
import { isolateCapture } from './fixtures';

for (const { activation, width, height } of [
  { activation: 'toolbar', width: 1026, height: 877 },
  { activation: 'shortcut', width: 1026, height: 877 },
  { activation: 'toolbar', width: 390, height: 844 },
]) {
  test(`printer discovery takes over from the page tour via ${activation} at ${width}px`, async ({ context, page }) => {
    const isolation = await isolateCapture(context);
    // Load the real entry point so Driver.js and the app's tour CSS participate in hit testing.
    await context.route('**/src/main.tsx', route => route.continue());
    let scanRequests = 0;
    await context.route('**/api/settings/NetworkDiscovery', route => route.fulfill({
      json: { enableDiscovery: true, lastHeartbeat: new Date().toISOString() },
    }));
    await context.route('**/api/printers/discover/stream', route => {
      scanRequests++;
      return route.fulfill({ json: { sessionId: 'mock-discovery', message: 'Scan started' } });
    });

    await page.setViewportSize({ width, height });
    await page.goto('/printers');
    const discover = page.getByRole('button', { name: 'Discover Printers on the local network', exact: true });
    await expect(discover).toBeVisible();
    const help = page.getByRole('button', { name: 'Take a tour of this page' });
    const tour = page.getByText('Add & Discover Printers', { exact: true });
    await help.click();
    await expect(tour).toBeVisible();

    if (activation === 'toolbar') {
      await discover.click({ timeout: 5000 });
    } else {
      await page.keyboard.press('Control+d');
    }

    const dialog = page.getByRole('dialog', { name: 'Discover Printers', exact: true });
    const scan = dialog.getByRole('button', { name: 'Start Scan', exact: true });
    await expect(dialog).toBeVisible();
    await expect(tour).toHaveCount(0);
    await expect.poll(() => dialog.evaluate(root => root.contains(document.activeElement))).toBe(true);
    expect(scanRequests).toBe(0);
    await scan.click();
    await expect.poll(() => scanRequests).toBe(1);

    await page.keyboard.press('Escape');
    await expect(dialog).toHaveCount(0);
    await expect(tour).toHaveCount(0);
    await expect(activation === 'toolbar' ? discover : help).toBeFocused();

    await help.click();
    await expect(tour).toBeVisible();
    expect(scanRequests).toBe(1);
    expect(isolation.violations).toEqual([]);
  });
}
