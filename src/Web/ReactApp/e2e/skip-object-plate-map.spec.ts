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
  printerId: printer.id, jobName: printer.fileName, runId: '49551fba-156e-4d34-bfa0-38fd83fad64e', jobStartTime: 100, objects,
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
  expect(writes).toEqual([{ name: target.name, jobName: data.jobName, runId: data.runId, jobStartTime: 100 }]);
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
        hub.emit('printobjectsupdated', { printerId: printer.id, jobName: plate.jobName, runId: plate.runId, jobStartTime: 100, currentObject, excludedObjects });
      move('front_bracket');
      await expect(dialog.getByRole('option', { name: /front_bracket, printing now/ })).toBeVisible();
      await expect(choice).toHaveAttribute('aria-selected', 'true');
      await capture(page, info, 'moved');
      move('base_right');
      await expect(dialog.getByText('Just changed')).toBeVisible();
      await expect(dialog.getByRole('status')).toContainText('base_right is now printing.');
      await capture(page, info, 'now-printing');
      hub.emit('printerupdated', { id: printer.id, isOnline: true, fileName: printer.fileName, state: 'Paused' });
      await expect(confirm).toHaveAccessibleDescription(/Printing is paused here.*6 other objects remain unskipped/);
      await capture(page, info, 'paused');
      move('front_bracket', ['rear_bracket', 'base_right']);
      await expect(confirm).toBeDisabled();
      await expect(dialog.getByText('Nothing was sent. Choose another object.', { exact: true })).toBeVisible();
      await capture(page, info, 'skipped-elsewhere');
      await dialog.getByRole('option', { name: /base_left/ }).click();
      await hub.disconnect();
      await expect(dialog.getByText('Reconnecting…')).toBeVisible();
      await expect(confirm).toHaveAccessibleDescription(/Live updates are paused/);
      await capture(page, info, 'interrupted');
      await page.keyboard.press('Escape');
      await expect(dialog).toBeHidden();
      await expect(open).toBeFocused();
      expect(requests.writes).toEqual([]);
      expect(requests.errors).toEqual([]);
      expect(requests.external).toEqual([]);
    });

    test('links keyboard focus and plate selection to the scrollable list and recovers plate width', async ({ page }, info) => {
      const extra = Array.from({ length: 14 }, (_, i) => ({ name: `part_${i}`, isExcluded: false, isCurrent: false }));
      const { hub, requests } = await mount(page, { ...plate, objects: [...objects.slice(0, 7), ...extra, objects[7]] });
      await page.getByRole('link', { name: `${printer.name}, Printing. Open printer` }).click();
      await page.getByRole('button', entry).press('Enter');
      const dialog = page.getByRole('dialog', { name: 'Skip object' });
      const map = dialog.getByTestId('skip-object-plate');
      const ring = map.locator('[data-object="1"] .focring');
      await expect(ring).toBeVisible();
      await page.keyboard.press('Tab');
      await expect(ring).toBeHidden();
      await page.keyboard.press('Shift+Tab');
      await expect(ring).toBeVisible();
      await capture(page, info, 'focus-ring');
      const before = await map.boundingBox();
      const last = dialog.getByRole('option').last();
      await expect(last).not.toBeInViewport();
      await map.locator('[data-object="22"]').click();
      await expect(last).toHaveAttribute('aria-selected', 'true');
      await expect(last).toBeInViewport({ ratio: 0.95 });
      expect((await map.boundingBox())?.y).toBe(before?.y);
      await expect(dialog.getByRole('status')).toContainText(objects[7].name);
      await capture(page, info, 'linked-row');
      await page.setViewportSize({ width: 320, height: 844 });
      await expect.poll(async () => (await map.boundingBox())?.width).toBe(288);
      await page.setViewportSize(viewport);
      await expect.poll(async () => (await map.boundingBox())?.width).toBe(before?.width);
      await capture(page, info, 'resized');
      hub.emit('printobjectsupdated', { printerId: printer.id, jobName: plate.jobName, runId: 'restarted', jobStartTime: 100, excludedObjects: [] });
      await expect(dialog).toBeHidden();
      await expect(page.getByText('The print changed. Nothing was skipped.', { exact: true })).toBeVisible();
      expect(requests.writes).toEqual([]);
    });

    test('hides revoked parts after reconnect and returns to Live only after a successful retry', async ({ page }, info) => {
      const { hub, requests } = await mount(page, plate);
      await page.goto('/printers?view=detailed');
      const open = page.getByRole('button', entry);
      const counts = page.getByTestId('skip-object-counts');
      await open.click();
      await page.getByRole('option', { name: /base_left/ }).click();
      let status = 404;
      await page.route(`**/api/printers/${printer.id}/printjob/objects`, route =>
        route.fulfill({ status, json: status === 200 ? plate : { message: 'Request failed' } }));
      await hub.disconnect();
      const retry = page.getByRole('button', { name: 'Retry loading objects' });
      await expect(retry).toBeVisible({ timeout: 15_000 });
      const notice = page.getByText('Could not load the current print objects. Nothing was skipped.', { exact: true });
      await expect(notice).toBeVisible();
      await expect(page.getByText('The print changed. Nothing was skipped.', { exact: true })).toHaveCount(0);
      await expect(page.getByRole('dialog', { name: 'Skip object' })).toBeHidden();
      await expect(counts).toHaveCount(0);
      await expect.poll(hub.isConnected).toBe(true);
      hub.emit('printobjectsupdated', { printerId: printer.id, jobName: plate.jobName, runId: plate.runId,
        jobStartTime: 100, currentObject: 'base_right', excludedObjects: ['rear_bracket'] });
      status = 400;
      const failed = page.waitForResponse(response => response.url().endsWith('/printjob/objects')
        && response.request().method() === 'GET' && response.status() === 400);
      await retry.click();
      await failed;
      await expect(retry).toBeVisible();
      await expect(open).toBeDisabled();
      await expect(counts).toHaveCount(0);
      await retry.scrollIntoViewIfNeeded();
      const needsTouchTarget = viewport.width < 640
        || await page.evaluate(() => matchMedia('(any-pointer: coarse)').matches);
      const retryBounds = await retry.boundingBox();
      if (needsTouchTarget) {
        expect(retryBounds?.width, 'Retry touch target width').toBeGreaterThanOrEqual(44);
        expect(retryBounds?.height, 'Retry touch target height').toBeGreaterThanOrEqual(44);
      } else {
        expect(retryBounds?.height, 'Compact desktop Retry height').toBe(24);
      }
      await capture(page, info, 'denied');
      status = 200;
      await open.focus();
      await page.keyboard.press('Tab');
      await expect(retry).toBeFocused();
      await expect(retry).not.toHaveCSS('box-shadow', 'none');
      await page.keyboard.press('Enter');
      await expect(counts).toHaveText('8 objects · 1 skipped');
      await open.click();
      await expect(notice).toHaveCount(0, { timeout: 2_000 });
      await expect(page.getByText('Live', { exact: true })).toBeVisible();
      await expect(page.getByRole('option', { selected: true })).toHaveCount(0);
      await capture(page, info, 'recovered');
      expect(requests.writes).toEqual([]);
    });

    test('shows the last object without a remaining-count line', async ({ page }, info) => {
      await mount(page, { ...plate, objects: [objects[0]] });
      await page.getByRole('link', { name: `${printer.name}, Printing. Open printer` }).click();
      await page.getByRole('button', entry).click();
      await page.getByRole('option').click();
      const confirmation = page.getByTestId('skip-object-confirmation');
      await expect(confirmation).toContainText('It is printing now.');
      await expect(confirmation).not.toContainText(/remaining|other objects|undone/i);
      await capture(page, info, 'final-object');
    });

    for (const mode of ['dots', 'fitted', 'names', 'empty', 'all-skipped'] as const) {
      test(`presents ${mode} metadata without guessing positions`, async ({ page }, info) => {
        const data = { ...plate };
        if (mode === 'empty') data.objects = [];
        if (mode === 'all-skipped') data.objects = objects.map(o => ({ ...o, isExcluded: true, isCurrent: false }));
        if (mode === 'dots') data.objects = objects.map(o => ({ ...o, polygon: null }));
        if (mode === 'names') data.objects = objects.map(o => ({ ...o, polygon: null, center: null }));
        if (mode === 'fitted') data.printableArea = null;
        const { requests, hub } = await mount(page, data);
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
        if (mode === 'names' || mode === 'fitted') {
          const dialog = page.getByRole('dialog', { name: 'Skip object' });
          const help = dialog.getByRole('button', { name: mode === 'names' ? 'About missing positions' : 'About fitted view' });
          await help.press('Enter');
          await expect(dialog.getByRole('tooltip')).toBeInViewport();
          await page.keyboard.press('Escape');
          await expect(dialog).toBeVisible();
          await expect(dialog.getByRole('tooltip')).toHaveCount(0);
          if (mode === 'names') {
            hub.emit('printerupdated', { id: printer.id, isOnline: true, fileName: printer.fileName, state: 'Paused' });
            await expect(dialog.getByRole('option', { name: /base_left, paused here/ })).toBeVisible();
            await capture(page, info, 'names-paused');
            await hub.disconnect();
            await expect(dialog.getByRole('option', { name: /base_left, last known/ })).toBeVisible();
            await capture(page, info, 'names-lost');
            await dialog.getByRole('button', { name: 'About live updates' }).click();
            await expect(dialog.getByRole('tooltip')).toBeInViewport({ ratio: 0.98 });
            await capture(page, info, 'connection-help');
          }
        }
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
