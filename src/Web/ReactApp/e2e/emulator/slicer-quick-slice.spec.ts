import { test, expect } from '../fixtures/emulator-setup';
import {
  deleteModel,
  getOnlinePrinters,
  isSliceSubmission,
  modelIdFromUrl,
  uploadSyntheticModel,
  waitForSliceJobStatus,
  withCleanup,
  type SliceRequestBody,
} from './slicer-helpers';

test.describe('Slicer Quick Slice — deployed stack', () => {
  test('quick slices a library model with the selected system profiles', async ({ page }) => {
    test.setTimeout(300_000);
    await getOnlinePrinters(page);
    const cleanups: Array<() => Promise<void>> = [];

    await withCleanup(cleanups, async () => {
      const model = await uploadSyntheticModel(page, 'quick-slice', 15);
      cleanups.push(() => deleteModel(page, model.id));

      await page.goto('/files');
      await page.getByRole('searchbox').first().fill(model.fileName);
      const quickSlice = page.getByRole('button', { name: 'Quick slice' }).first();
      await expect(quickSlice).toBeVisible({ timeout: 30_000 });
      await quickSlice.click();

      const dialog = page.getByRole('dialog', { name: 'Quick Slice' });
      await expect(dialog).toBeVisible({ timeout: 30_000 });
      const machine = dialog.locator('#qs-machine');
      const process = dialog.locator('#qs-process');
      const filament = dialog.locator('#qs-filament');
      for (const select of [machine, process, filament]) {
        await expect(select.locator('option:not([value=""])').first(), 'Quick Slice must offer compatible worker profiles')
          .toBeAttached({ timeout: 60_000 });
      }
      const machineName = await machine.inputValue();
      const processName = (await process.inputValue()).replace(/^system:/, '');
      const filamentName = await filament.inputValue();
      expect(machineName && processName && filamentName, 'Every Quick Slice profile must be preselected').toBeTruthy();

      const submitted = page.waitForResponse((response) => isSliceSubmission(response.request()));
      await dialog.getByRole('button', { name: 'Slice', exact: true }).click();
      const response = await submitted;
      expect(response.ok(), `Quick Slice submission returned HTTP ${response.status()}`).toBeTruthy();
      const body = response.request().postDataJSON() as SliceRequestBody & {
        slicerEngine?: number;
        slicerEngineVersion?: string;
        profileSelections?: {
          machine?: { source?: string; name?: string };
          process?: { source?: string; name?: string };
          filaments?: Array<{ source?: string; name?: string }>;
        };
      };
      expect(body.model3DId).toBe(model.id);
      expect(modelIdFromUrl(body.modelFileUrl ?? '')).toBe(model.id);
      expect(body.slicerEngine).toBe(0);
      expect(body.slicerEngineVersion, 'Quick Slice must pin the registered OrcaSlicer version').toBeTruthy();
      expect(body.profileSelections).toEqual({
        machine: { source: 'system', name: machineName },
        process: { source: 'system', name: processName },
        filaments: [{ source: 'system', name: filamentName }],
      });

      const { jobId } = await response.json() as { jobId: string };
      await expect(page).toHaveURL(/\/admin\/workers\?workerTab=jobs/);
      await waitForSliceJobStatus(page, jobId, ['Completed']);
      const jobs = page.getByRole('table', { name: 'Slice jobs' });
      await expect(jobs.getByRole('row').filter({ hasText: jobId.slice(0, 8) })).toContainText('Completed', { timeout: 30_000 });
    });
  });
});
