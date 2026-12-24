import { test, expect } from '../fixtures/emulator-setup';
import {
  addModelFromPicker,
  deleteModel,
  getOnlinePrinters,
  modelIdFromUrl,
  openSlicer,
  selectCompatibleProfiles,
  submitSlice,
  uploadSyntheticModel,
  waitForSliceJobStatus,
  withCleanup,
} from './slicer-helpers';

test.describe('Slicer workspace tools — deployed stack', () => {
  test('slices only the active plate after adding a model to a second plate', async ({ page }) => {
    test.setTimeout(300_000);
    const [printer] = await getOnlinePrinters(page);
    const cleanups: Array<() => Promise<void>> = [];

    await withCleanup(cleanups, async () => {
      const first = await uploadSyntheticModel(page, 'plate-one', 20);
      cleanups.push(() => deleteModel(page, first.id));
      const second = await uploadSyntheticModel(page, 'plate-two', 12);
      cleanups.push(() => deleteModel(page, second.id));
      const third = await uploadSyntheticModel(page, 'plate-two-b', 8);
      cleanups.push(() => deleteModel(page, third.id));

      const sidebar = await openSlicer(page, printer.id, '/slicer');
      await selectCompatibleProfiles(page, sidebar);
      await addModelFromPicker(page, first);
      await expect(page.getByRole('button', { name: 'Slice Plate 1 (1 model)', exact: true }))
        .toBeEnabled({ timeout: 60_000 });

      await page.getByRole('button', { name: 'Add Plate', exact: true }).click();
      await expect(
        page.getByRole('button', { name: 'Slice Plate 2 (0 models)', exact: true }),
        'Adding a plate must activate the new empty plate',
      ).toBeDisabled();

      await addModelFromPicker(page, second);
      await addModelFromPicker(page, third);
      const { body, jobId } = await submitSlice(page, page.getByRole('button', { name: 'Slice Plate 2 (2 models)', exact: true }));
      expect((body.modelFileUrls ?? []).map(modelIdFromUrl).sort(), 'Only the active plate models may be sent to OrcaSlicer')
        .toEqual([second.id, third.id].sort());
      expect(body.modelFileTransforms).toHaveLength(2);
      expect(modelIdFromUrl(body.modelFileUrl ?? ''), 'The primary model must belong to the active plate').not.toBe(first.id);
      expect(body.printerId).toBe(printer.id);
      await waitForSliceJobStatus(page, jobId, ['Completed']);
    });
  });
});
