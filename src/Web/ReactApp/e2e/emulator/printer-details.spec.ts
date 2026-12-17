import { randomUUID } from 'node:crypto';
import type { PrintJobObjectListDto } from '../../src/types/api';
import { API_BASE_URL, dismissTourIfVisible, getStoredAuthToken } from '../fixtures/emulator-setup';
import {
  test,
  expect,
  createMoonrakerControl,
  expectPrinterStatus,
  getMoonrakerEmulatorUrl,
  MOONRAKER_PRINTERS,
  getPrinterCardByName,
  getInlinePrinterDetails,
  openTablePrinterDetailsSidebar,
} from '../fixtures/moonraker';

/**
 * Printer Details & Metadata E2E Tests — Moonraker emulator-backed.
 *
 * Covers the detailed card's inline real-time telemetry, printer metadata
 * (statistics/version), and the Edit Printer configuration flow — all hard
 * assertions against actual rendered content, never a "some button exists"
 * placeholder.
 */

test.describe('Printer Details — Moonraker', () => {
  test.describe.configure({ mode: 'serial' });

  test.beforeEach(async ({ page, request }) => {
    await createMoonrakerControl(request).resetAll();
    await page.goto('/printers');
    await expect(getPrinterCardByName(page, MOONRAKER_PRINTERS.ready)).toBeVisible({ timeout: 15_000 });
    await dismissTourIfVisible(page);
  });

  test('the detailed card exposes telemetry inline and keeps metadata in the sidebar', async ({ page }) => {
    const details = await getInlinePrinterDetails(page, MOONRAKER_PRINTERS.ready);
    await expect(details).toContainText(MOONRAKER_PRINTERS.ready);
    await expect(details.getByRole('group', { name: 'Coordinate movement mode' })).toBeVisible();
    await expect(details.getByRole('button', { name: 'Statistics' })).toHaveCount(0);
    await expect(details.getByRole('button', { name: 'Version', exact: true })).toHaveCount(0);
    await expect(page.getByRole('complementary', { name: `${MOONRAKER_PRINTERS.ready} details` })).toHaveCount(0);
  });

  test('the sidebar Version section reports real Moonraker metadata, not the unavailable fallback', async ({ page }) => {
    const details = await openTablePrinterDetailsSidebar(page, MOONRAKER_PRINTERS.ready);

    await expect(details.getByRole('button', { name: 'Collapse Version', exact: true })).toHaveAttribute('aria-expanded', 'true');
    await expect(details.getByText('Firmware', { exact: true }).locator('..')).toContainText('v0.9.2-emulator');
    await expect(details.getByText('Backend', { exact: true }).locator('..')).toContainText('v0.9.2-emulator');
    await expect(details.getByText('API', { exact: true }).locator('..')).toContainText('1.5.0');
    await expect(details.getByText('Supported', { exact: true }).locator('..')).toContainText('Yes');
    await expect(details.getByText('Version unavailable.')).toHaveCount(0);
  });

  test('expanding Statistics shows real print totals, not the unavailable fallback', async ({ page }) => {
    const details = await openTablePrinterDetailsSidebar(page, MOONRAKER_PRINTERS.ready);

    await details.getByRole('button', { name: /^Expand Statistics/ }).click();
    const statistics = details.locator('dl').filter({ hasText: 'Print time' });
    await expect(statistics.getByText('Print time', { exact: true }).locator('..')).toContainText('1.0h');
    await expect(statistics.getByText('Filament', { exact: true }).locator('..')).toContainText('0g');
    await expect(statistics.getByText('Completed', { exact: true }).locator('..')).toContainText('1');
    await expect(statistics.getByText('Failed', { exact: true }).locator('..')).toContainText('0');
    await expect(details.getByText('Statistics unavailable.')).toHaveCount(0);
  });

  test('telemetry values and movement/temperature controls mutate the emulator through the real backend', async ({ page, request }) => {
    const details = await getInlinePrinterDetails(page, MOONRAKER_PRINTERS.ready);

    const temperatures = details.getByRole('table', { name: 'Temperature readings' });
    await expect(temperatures.getByRole('row').filter({
      has: page.getByRole('rowheader', { name: 'Extruder', exact: true }),
    })).toContainText('23.4°C', { timeout: 15_000 });
    await expect(temperatures.getByRole('row').filter({
      has: page.getByRole('rowheader', { name: 'Heater Bed', exact: true }),
    })).toContainText('22.1°C');
    await details.getByRole('button', { name: 'Relative', exact: true }).click();
    await expect(details.getByLabel('X movement amount').locator('..')).toContainText('[ 120.0 ]');
    await expect(details.getByLabel('Y movement amount').locator('..')).toContainText('[ 120.0 ]');
    await expect(details.getByLabel('Z movement amount').locator('..')).toContainText('[ 5.0 ]');

    await details.getByLabel('X movement amount').fill('15');
    await details.getByLabel('X movement amount').press('Enter');
    await expect(details.getByLabel('X movement amount').locator('..')).toContainText('[ 135.0 ]', { timeout: 15_000 });

    await details.getByLabel('Extruder target temperature').fill('205');
    await details.getByLabel('Extruder target temperature').press('Enter');
    await details.getByLabel('Heater Bed target temperature').fill('60');
    await details.getByLabel('Heater Bed target temperature').press('Enter');

    await expect.poll(async () => {
      const response = await request.get(
        `${getMoonrakerEmulatorUrl('ready')}/printer/objects/query?gcode_move&extruder&heater_bed`
      );
      const payload = await response.json() as {
        result: {
          status: {
            gcode_move: { position: number[] };
            extruder: { target: number };
            heater_bed: { target: number };
          };
        };
      };
      return payload.result.status;
    }).toMatchObject({
      gcode_move: { position: [135, 120, 5, 0] },
      extruder: { target: 205 },
      heater_bed: { target: 60 },
    });
  });

  test('emergency stop and firmware restart are observable state transitions', async ({ page }) => {
    const card = getPrinterCardByName(page, MOONRAKER_PRINTERS.ready);
    const details = await getInlinePrinterDetails(page, MOONRAKER_PRINTERS.ready);

    await details.getByRole('button', { name: 'Emergency Stop' }).click();
    await expectPrinterStatus(card, 'Shutdown');
    await expect(details.getByRole('button', { name: 'Firmware Restart' })).toBeEnabled();

    await details.getByRole('button', { name: 'Firmware Restart' }).click();
    await expectPrinterStatus(card, 'Idle');
    await expect(details.getByRole('button', { name: 'Emergency Stop' })).toBeEnabled();
  });

  test('object exclusion rejects a stale run and skips only the confirmed object on the active run', async ({
    page, request, moonrakerSeedReady,
  }) => {
    const printer = moonrakerSeedReady.get(MOONRAKER_PRINTERS.printing)!;
    const objectsUrl = `${API_BASE_URL}/api/printers/${printer.id}/printjob/objects`;
    const token = await getStoredAuthToken(page);
    expect(token).toBeTruthy();
    const headers = { Authorization: `Bearer ${token}` };
    const snapshotResponse = await request.get(objectsUrl, { headers });
    expect(snapshotResponse.status()).toBe(200);
    const { jobName, jobStartTime, runId } = await snapshotResponse.json() as PrintJobObjectListDto;
    expect(jobName).toBe('benchy.gcode');
    expect(runId, 'The printing fixture must have an active PrintFarmer job').toBeTruthy();

    const name = 'benchy_hull';
    const readEmulatorExclusions = async (): Promise<string[]> => {
      const state = await request.get(`${getMoonrakerEmulatorUrl('printing')}/printer/objects/query?exclude_object`);
      expect(state.status()).toBe(200);
      const payload = await state.json() as {
        result: { status: { exclude_object: { excluded_objects: string[] } } };
      };
      return payload.result.status.exclude_object.excluded_objects;
    };

    expect(await readEmulatorExclusions()).toEqual([]);
    const staleResponse = await request.post(`${objectsUrl}/exclude`, {
      headers,
      data: { name, jobName, jobStartTime, runId: randomUUID() },
    });
    expect(staleResponse.status()).toBe(409);
    expect(await staleResponse.json()).toMatchObject({ success: false, message: 'The print changed. Nothing was skipped.' });
    expect(await readEmulatorExclusions()).toEqual([]);

    const details = await getInlinePrinterDetails(page, MOONRAKER_PRINTERS.printing);
    const skipObject = details.getByRole('button', { name: 'Skip object…', exact: true });
    await expect(skipObject).toBeEnabled();
    await skipObject.press('Enter');

    const dialog = page.getByRole('dialog', { name: 'Skip object' });
    await expect(dialog.getByTestId('skip-object-plate')).toBeVisible();
    const hull = dialog.getByRole('option', { name: /benchy_hull/ });
    const confirm = dialog.getByRole('button', { name: 'Skip object', exact: true });
    await expect(confirm).toBeDisabled();
    await hull.press('Enter');
    await expect(hull).toHaveAttribute('aria-selected', 'true');
    await expect(dialog.getByTestId('skip-object-confirmation')).toContainText('Skip “benchy_hull”?');
    const exclusion = page.waitForResponse(response =>
      response.request().method() === 'POST' && response.url().endsWith(`/api/printers/${printer.id}/printjob/objects/exclude`)
    );
    await confirm.click();
    await expect(dialog).toBeHidden();
    const response = await exclusion;
    expect(response.request().postDataJSON()).toMatchObject({ name, jobName, runId });
    expect(response.status()).toBe(200);
    expect(await response.json()).toMatchObject({ success: true });
    expect(await readEmulatorExclusions()).toEqual([name]);
    await expect(details.getByTestId('skip-object-counts')).toHaveText('2 objects · 1 skipped');
    await skipObject.click();
    await expect(hull).toHaveAttribute('aria-disabled', 'true');
    await expect(dialog.getByRole('option', { name: /benchy_cabin/ })).toBeEnabled();
    await expect(confirm).toBeDisabled();
    await page.keyboard.press('Escape');
  });

  test('object exclusion by another operator clears the open selection through the real backend', async ({ page, request }) => {
    const details = await getInlinePrinterDetails(page, MOONRAKER_PRINTERS.printing);
    await details.getByRole('button', { name: 'Skip object…', exact: true }).click();
    const dialog = page.getByRole('dialog', { name: 'Skip object' });
    const hull = dialog.getByRole('option', { name: /benchy_hull/ });
    await expect(dialog.getByText('Live', { exact: true })).toBeVisible();
    await hull.click();
    await expect(hull).toHaveAttribute('aria-selected', 'true');

    const change = await request.post(`${getMoonrakerEmulatorUrl('printing')}/printer/gcode/script`, {
      data: { script: 'EXCLUDE_OBJECT NAME=benchy_hull' },
    });
    expect(change.status()).toBe(200);
    await expect(dialog.getByText('Nothing was sent. Choose another object.', { exact: true })).toBeVisible({ timeout: 15_000 });
    await expect(dialog.getByRole('button', { name: 'Skip object', exact: true })).toBeDisabled();
    await expect(hull).toHaveAttribute('aria-disabled', 'true');
    await expect(hull).toContainText('Skipped');
    await page.keyboard.press('Escape');
    await expect(details.getByTestId('skip-object-counts')).toContainText('1 skipped');
  });

  test('the Edit Printer modal opens pre-filled with the printer\'s real name', async ({ page }) => {
    const printerName = MOONRAKER_PRINTERS.paused;
    const card = getPrinterCardByName(page, printerName);
    await expect(card).toBeVisible();
    await card.getByRole('button', { name: 'Edit details' }).click();

    const modal = page.getByRole('dialog', { name: 'Edit Printer' });
    await expect(modal).toBeVisible();
    // The toolhead "Name" field shares the same accessible label, so target the
    // printer-name input by its unique id rather than the ambiguous label text.
    await expect(modal.locator('#edit-printer-name')).toHaveValue(printerName);

    // Close without saving so the shared seeded printer is left untouched.
    await page.keyboard.press('Escape');
    await expect(modal).toBeHidden();
  });

  test('closing the collapsed-card sidebar removes its landmark from the page', async ({ page }) => {
    const sidebar = await openTablePrinterDetailsSidebar(page, MOONRAKER_PRINTERS.shutdown);
    await sidebar.getByRole('button', { name: 'Close sidebar' }).click();
    await expect(page.getByRole('complementary', { name: `${MOONRAKER_PRINTERS.shutdown} details` })).toHaveCount(0);
  });

  test('the table details action opens the named sidebar landmark', async ({ page }) => {
    const sidebar = await openTablePrinterDetailsSidebar(page, MOONRAKER_PRINTERS.ready);
    await expect(sidebar).toContainText(MOONRAKER_PRINTERS.ready);
    await sidebar.getByRole('button', { name: 'Close sidebar' }).click();
    await expect(page.getByRole('complementary', { name: `${MOONRAKER_PRINTERS.ready} details` })).toHaveCount(0);
  });
});
