import { expect, test, type Page, type TestInfo } from '@playwright/test';
import type { PrintJobObjectDto, PrintJobObjectListDto } from '../src/types/api';
import { compactFleet, mountCompactFleet } from './fixtures/compact-fleet';
import { installPrintersHub } from './fixtures/printers-hub';

const printer = compactFleet[0];
const entry = { name: 'Skip object…', exact: true };
const box = (x: number, y: number, w: number, h: number) => [
  { x, y }, { x: x + w, y }, { x: x + w, y: y + h }, { x, y: y + h },
];
const objects: PrintJobObjectDto[] = [
  'base_left', 'base_right', 'front_bracket', 'rear_bracket', 'bearing_holder',
  'spacer', 'locking_clip', 'mounting_plate_M3_revision_2_copy_1',
].map((name, i) => {
  const x = 55 + (i % 3) * 95;
  const y = 245 - Math.floor(i / 3) * 95;
  const w = [64, 64, 38, 38, 62, 12, 32, 76][i];
  const h = [44, 44, 60, 60, 62, 12, 16, 36][i];
  return { name, isCurrent: i === 0, isExcluded: i === 3, center: { x, y }, polygon: box(x - w / 2, y - h / 2, w, h) };
});
const plate: PrintJobObjectListDto = {
  printerId: printer.id, jobName: printer.fileName, objects,
  printableArea: { source: 'PrintableArea', polygon: box(0, 0, 300, 300) },
};

async function mount(page: Page, data: PrintJobObjectListDto) {
  let hub!: Awaited<ReturnType<typeof installPrintersHub>>;
  const requests = await mountCompactFleet(page, async () => {
    hub = await installPrintersHub(page);
    const capabilities = { printerId: printer.id, supportsObjectExclusion: true, supportsControlOperations: true };
    await page.route('**/api/printers/backend-capabilities', route => route.fulfill({ json: [capabilities] }));
    await page.route(`**/api/printers/${printer.id}/backend-capabilities`, route => route.fulfill({ json: capabilities }));
    await page.route(`**/api/printers/${printer.id}/printjob/objects`, route => route.fulfill({ json: data }));
  });
  await expect.poll(hub.isConnected).toBe(true);
  return { hub, requests };
}

async function capture(page: Page, info: TestInfo, name: string) {
  await page.screenshot({ path: info.outputPath(`${name}-${page.viewportSize()?.width}.png`), animations: 'disabled' });
}

test('confirmed skip posts the full name once and reflects the accepted skip on reopen', async ({ page }) => {
  const data = { ...plate, objects: objects.map(object => ({ ...object })) };
  await mount(page, data);
  const target = data.objects[7];
  const writes: unknown[] = [];
  await page.route(`**/api/printers/${printer.id}/printjob/objects/exclude`, async route => {
    writes.push(route.request().postDataJSON());
    target.isExcluded = true;
    await route.fulfill({ json: { success: true } });
  });
  await page.goto('/printers?view=detailed');
  const open = page.getByRole('button', entry);
  await open.click();
  const row = page.getByRole('option', { name: new RegExp(target.name) });
  await row.press('Enter');
  expect(writes).toEqual([]);
  await page.getByRole('button', { name: 'Skip object', exact: true }).click();
  await expect(page.getByTestId('skip-object-counts')).toHaveText('8 objects · 2 skipped');
  await open.click();
  await expect(row).toHaveAttribute('aria-disabled', 'true');
  expect(writes).toEqual([{ name: target.name }]);
});

for (const viewport of [{ width: 1440, height: 960 }, { width: 390, height: 844 }]) {
  test.describe(`Skip object at ${viewport.width}px`, () => {
    test.use({ viewport });
    test('the plate and list share one choice while live updates move the head', async ({ page }, info) => {
      const { hub, requests } = await mount(page, plate);
      await page.getByRole('link', { name: `${printer.name}, Printing. Open printer` }).click();
      const open = page.getByRole('button', entry);
      await expect(open).toBeEnabled();
      await open.scrollIntoViewIfNeeded();
      await capture(page, info, 'focus');
      await open.click();
      const dialog = page.getByRole('dialog', { name: 'Skip object' });
      const confirm = dialog.getByRole('button', { name: 'Skip object', exact: true });
      const map = dialog.getByTestId('skip-object-plate');
      await expect(dialog.getByText('Live', { exact: true })).toBeVisible();
      await expect(confirm).toBeDisabled();
      await expect(confirm).toBeInViewport();
      await expect(dialog.getByRole('option', { name: /rear_bracket/ })).toHaveAttribute('aria-disabled', 'true');
      expect(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
      await capture(page, info, 'plate');
      await map.locator('[data-object="2"]').click();
      const choice = dialog.getByRole('option', { name: /base_right/ });
      await expect(choice).toHaveAttribute('aria-selected', 'true');
      await expect(dialog.getByTestId('skip-object-confirmation')).toContainText('Skip “base_right”?');
      await expect(confirm).toBeInViewport();
      await capture(page, info, 'selected');
      const move = (currentObject: string, excludedObjects = ['rear_bracket']) =>
        hub.emit('printobjectsupdated', { printerId: printer.id, jobName: plate.jobName, currentObject, excludedObjects });
      move('front_bracket');
      await expect(dialog.getByRole('option', { name: /front_bracket, printing now/ })).toBeVisible();
      await expect(choice).toHaveAttribute('aria-selected', 'true');
      await capture(page, info, 'moved');
      move('base_right');
      await expect(dialog.getByText('Just changed')).toBeVisible();
      await expect(dialog.getByRole('status')).toHaveText('base_right is now printing.');
      await capture(page, info, 'now-printing');
      hub.emit('printerupdated', { id: printer.id, isOnline: true, fileName: printer.fileName, state: 'Paused' });
      await expect(dialog.getByText(/Printing is paused here/)).toBeVisible();
      await capture(page, info, 'paused');
      move('front_bracket', ['rear_bracket', 'base_right']);
      await expect(confirm).toBeDisabled();
      await expect(dialog.getByText('Nothing was sent. Choose another object.', { exact: true })).toBeVisible();
      await capture(page, info, 'skipped-elsewhere');
      await dialog.getByRole('option', { name: /base_left/ }).click();
      await hub.disconnect();
      await expect(dialog.getByText('Reconnecting…')).toBeVisible();
      await expect(dialog.getByText(/Live updates are paused/)).toBeVisible();
      await capture(page, info, 'interrupted');
      await page.keyboard.press('Escape');
      await expect(dialog).toBeHidden();
      await expect(open).toBeFocused();
      expect(requests.writes).toEqual([]);
      expect(requests.errors).toEqual([]);
      expect(requests.external).toEqual([]);
    });

    for (const mode of ['dots', 'fitted', 'names', 'empty', 'all-skipped'] as const) {
      test(`presents ${mode} metadata without guessing positions`, async ({ page }, info) => {
        const data = { ...plate };
        if (mode === 'empty') data.objects = [];
        if (mode === 'all-skipped') data.objects = objects.map(o => ({ ...o, isExcluded: true, isCurrent: false }));
        if (mode === 'dots') data.objects = objects.map(o => ({ ...o, polygon: null }));
        if (mode === 'names') data.objects = objects.map(o => ({ ...o, polygon: null, center: null }));
        if (mode === 'fitted') data.printableArea = null;
        const { requests } = await mount(page, data);
        await page.getByRole('link', { name: `${printer.name}, Printing. Open printer` }).click();
        const open = page.getByRole('button', entry);
        await open.scrollIntoViewIfNeeded();
        if (mode === 'empty' || mode === 'all-skipped') {
          await expect(open).toBeDisabled();
          await expect(open).toHaveAccessibleDescription(mode === 'empty'
            ? 'This file has no labelled objects.' : 'All reported objects have been skipped.');
        } else {
          await open.click();
          const map = page.getByTestId('skip-object-plate');
          if (mode === 'names') {
            await expect(map).toHaveCount(0);
            await expect(page.getByText('No positions in this file')).toBeVisible();
          } else if (mode === 'dots') {
            await expect(map.locator('circle.shp')).toHaveCount(objects.length);
          } else {
            await expect(page.getByText('Fitted to objects')).toBeVisible();
            await expect(page.getByTestId('skip-object-scale-bar')).toBeVisible();
          }
          await page.getByRole('option', { name: /base_left/ }).click();
          await expect(page.getByTestId('skip-object-confirmation')).toContainText('It is printing now.');
        }
        await capture(page, info, mode);
        expect(requests.writes).toEqual([]);
        expect(requests.errors).toEqual([]);
      });
    }

    test('the detailed card and sidebar open the same map', async ({ page }, info) => {
      const { requests } = await mount(page, plate);
      for (const view of ['detailed', 'table']) {
        await page.goto(`/printers?view=${view}`);
        if (view === 'table') await page.getByRole('button', { name: `Open details for ${printer.name}` }).click();
        const open = page.getByRole('button', entry);
        await expect(open).toBeEnabled();
        await expect(page.getByTestId('skip-object-counts')).toHaveText('8 objects · 1 skipped');
        await open.scrollIntoViewIfNeeded();
        await capture(page, info, view);
        await open.click();
        await expect(page.getByTestId('skip-object-plate')).toBeVisible();
        await page.getByRole('button', { name: 'Keep printing' }).click();
        await expect(open).toBeFocused();
      }
      expect(requests.writes).toEqual([]);
    });
  });
}
