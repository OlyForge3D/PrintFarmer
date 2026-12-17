import { expect, test } from '@playwright/test';
import { mountRoutedToolbarPage } from './fixtures/toolbar-routed';

const modelId = 'fixture-model';
const importPath = `/api/slicer/profiles/import-selected-for-model/${modelId}`;
const seeds = {
  '/api/printers': [],
  '/api/printers/summary': [],
  '/api/maintenance/alerts': [],
  '/api/maintenance/components': [],
  '/api/services/summary': {
    totalServices: 0, runningServices: 0, enabledServices: 0, disabledServices: 0,
    servicesWithErrors: 0, byCategory: {},
  },
  [`/api/catalog/printer-models/${modelId}`]: { id: modelId, name: 'Fixture CoreXY', manufacturerId: 'fixture-maker' },
  '/api/catalog/manufacturers/fixture-maker': { id: 'fixture-maker', name: 'Fixture Maker' },
  [`/api/slicer/profiles/machine/for-model/${modelId}`]: [{ name: 'Fixture Machine', manufacturer: 'Fixture Maker' }],
  [`/api/slicer/profiles/imported-names/${modelId}`]: {
    machineProfileNames: [], processProfileNames: [], filamentProfileNames: [],
  },
  '/api/slicer/profiles/process/for-machines': [{ name: 'Fixture Process' }],
  '/api/slicer/profiles/filament/for-machines': [{ name: 'Fixture PLA', manufacturer: 'Fixture Maker', material: 'PLA' }],
  '/api/slicer/profiles/filament/templates': [],
};

test.use({ serviceWorkers: 'block' });

for (const reducedMotion of ['reduce', 'no-preference'] as const) {
  test(`profile import preserves busy feedback with ${reducedMotion} motion`, async ({ page }) => {
    await page.emulateMedia({ reducedMotion });
    let releaseImport: () => void = () => {};
    const importGate = new Promise<void>(resolve => { releaseImport = resolve; });
    try {
      const requests = await mountRoutedToolbarPage(page, `/profiles/import?modelId=${modelId}`, seeds, async () => {
        await page.route('**/src/main.tsx', route => route.continue());
        await page.route(`**${importPath}`, async route => {
          await importGate;
          await route.fulfill({
            json: { machineProfilesImported: 1, processProfilesImported: 1, filamentProfilesImported: 1, skipped: 0 },
          });
        });
      });

      await page.getByRole('checkbox', { name: /Fixture Machine/ }).check();
      const next = page.getByRole('button', { name: 'Next', exact: true });
      await next.click();
      await page.getByText('Fixture PLA', { exact: true }).click();
      await next.click();
      const requestPromise = page.waitForRequest(request =>
        request.method() === 'POST' && new URL(request.url()).pathname === importPath,
      );
      await page.getByRole('button', { name: 'Import', exact: true }).click();
      expect((await requestPromise).postDataJSON()).toEqual({
        manufacturerName: 'Fixture Maker',
        selectedMachineProfiles: ['Fixture Machine'],
        selectedProcessProfiles: ['Fixture Process'],
        selectedFilamentProfiles: ['Fixture PLA'],
      });

      const dialog = page.getByRole('dialog', { name: 'Importing Profiles' });
      await expect(dialog).toBeVisible();
      await expect(dialog).toHaveAccessibleDescription('Please wait while we import your slicer profiles...');
      await expect(dialog.getByText('Total: 3 profiles')).toBeVisible();
      await expect(dialog.getByText('1', { exact: true })).toHaveCount(3);

      for (const [part, name, duration, delays] of [
        ['ring', 'spin', '1s', ['0s']],
        ['icon', 'pulse', '2s', ['0s']],
        ['dot', 'bounce', '1s', ['0s', '0.15s', '0.3s']],
        ['card-loader', 'spin', '1s', ['0s', '0s', '0s']],
      ] as const) {
        const indicators = dialog.getByTestId(`import-progress-${part}`);
        await expect(indicators).toHaveCount(delays.length);
        for (const [index, delay] of delays.entries()) {
          const indicator = indicators.nth(index);
          await expect(indicator).toBeVisible();
          await expect(indicator).toHaveCSS('animation-name', reducedMotion === 'reduce' ? 'none' : name);
          if (reducedMotion === 'no-preference') {
            await expect(indicator).toHaveCSS('animation-duration', duration);
            await expect(indicator).toHaveCSS('animation-delay', delay);
            await expect(indicator).toHaveCSS('animation-iteration-count', 'infinite');
          }
        }
      }

      const noFixtureErrors = { unhandled: [], external: [], errors: [] };
      expect(requests).toMatchObject(noFixtureErrors);

      releaseImport();
      await expect(dialog).toBeHidden();
      await expect(page).toHaveURL(url => url.pathname === '/');
      await expect(page.getByRole('heading', { name: 'No Printers Found' })).toBeVisible();
      expect(requests).toMatchObject(noFixtureErrors);
    } finally {
      releaseImport();
    }
  });
}
