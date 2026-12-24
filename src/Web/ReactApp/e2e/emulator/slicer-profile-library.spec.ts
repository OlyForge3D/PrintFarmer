import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { test, expect, BASE_URL } from '../fixtures/emulator-setup';
import { authHeaders, withCleanup } from './slicer-helpers';

interface CustomProfile {
  id: string;
  name: string;
  profileType: string;
  description?: string;
  rawJson?: string;
}

const PROFILES_URL = '/admin/settings?scope=system&tab=slicing&sub=profiles';

async function listCustomProfiles(page: Page): Promise<CustomProfile[]> {
  const response = await page.request.get(`${BASE_URL}/api/slicer/profiles/custom`, { headers: await authHeaders(page) });
  expect(response.ok(), `GET /api/slicer/profiles/custom returned HTTP ${response.status()}`).toBeTruthy();
  return ((await response.json()) as { profiles: CustomProfile[] }).profiles;
}

async function deleteProfiles(page: Page, ids: string[]): Promise<void> {
  if (ids.length === 0) return;
  const response = await page.request.post(`${BASE_URL}/api/slicer/profiles/bulk-delete`, {
    headers: await authHeaders(page),
    data: ids,
  });
  expect(response.ok(), `Profile cleanup returned HTTP ${response.status()}`).toBeTruthy();
}

async function openMyProfiles(page: Page): Promise<void> {
  await page.goto(PROFILES_URL);
  await expect(page.getByRole('heading', { name: 'Slicer Profiles' })).toBeVisible({ timeout: 60_000 });
  await page.getByRole('tab', { name: /^My Profiles/ }).click();
}

async function uploadViaUi(page: Page, name: string, layerHeight: string): Promise<CustomProfile> {
  await page.getByRole('button', { name: 'Upload Custom Profile' }).first().click();
  const dialog = page.getByRole('dialog', { name: 'Upload Custom Profile' });
  await expect(dialog).toBeVisible();
  await dialog.getByLabel('Profile type').selectOption('process');
  const rawJson = JSON.stringify({ type: 'process', name, layer_height: layerHeight, sparse_infill_density: '15%' });
  await dialog.getByPlaceholder(/layer_height/).fill(rawJson);
  await dialog.getByPlaceholder('Custom profile name').fill(name);

  const uploaded = page.waitForResponse((response) =>
    response.request().method() === 'POST' && response.url().endsWith('/api/slicer/profiles/upload'));
  await dialog.getByRole('button', { name: 'Upload Profile' }).click();
  const response = await uploaded;
  expect(response.ok(), `Profile upload returned HTTP ${response.status()}`).toBeTruthy();
  expect(response.request().postDataJSON()).toMatchObject({ rawJson, profileType: 'process', name });
  const created = await response.json() as CustomProfile;
  expect(created).toMatchObject({ name, profileType: 'process' });
  await expect(dialog).toBeHidden();
  return created;
}

test.describe('Slicer custom profile library — deployed stack', () => {
  test('uploads, edits, deletes and bulk-deletes custom profiles', async ({ page }) => {
    test.setTimeout(180_000);
    const suffix = randomUUID().slice(0, 8);
    const createdIds: string[] = [];
    const cleanups = [async () => {
      const remaining = new Set((await listCustomProfiles(page)).map((profile) => profile.id));
      await deleteProfiles(page, createdIds.filter((id) => remaining.has(id)));
    }];

    await withCleanup(cleanups, async () => {
      await openMyProfiles(page);
      const names = { edited: `e2e-edit-${suffix}`, a: `e2e-a-${suffix}`, b: `e2e-b-${suffix}`, c: `e2e-c-${suffix}` };

      const a = await uploadViaUi(page, names.a, '0.2');
      createdIds.push(a.id);
      const b = await uploadViaUi(page, names.b, '0.16');
      createdIds.push(b.id);
      const c = await uploadViaUi(page, names.c, '0.28');
      createdIds.push(c.id);

      const stored = await listCustomProfiles(page);
      for (const profile of [a, b, c]) {
        expect(stored.find((row) => row.id === profile.id), `${profile.name} must be persisted`).toBeDefined();
      }
      for (const name of [names.a, names.b, names.c]) {
        await expect(page.getByRole('row').filter({ hasText: name })).toBeVisible({ timeout: 30_000 });
      }

      // Edit: rename and describe profile A.
      await page.getByRole('row').filter({ hasText: names.a }).getByRole('button', { name: 'Edit' }).click();
      const editDialog = page.getByRole('dialog', { name: 'Edit Custom Profile' });
      await expect(editDialog).toBeVisible();
      await editDialog.getByPlaceholder('Profile name').fill(names.edited);
      await editDialog.getByPlaceholder('Optional description').fill('Edited by deployed e2e');
      const updated = page.waitForResponse((response) =>
        response.request().method() === 'PUT' && response.url().endsWith(`/api/slicer/profiles/custom/${a.id}`));
      await editDialog.getByRole('button', { name: 'Save Changes' }).click();
      const updateResponse = await updated;
      expect(updateResponse.ok(), `Profile update returned HTTP ${updateResponse.status()}`).toBeTruthy();
      expect(updateResponse.request().postDataJSON()).toMatchObject({ name: names.edited, description: 'Edited by deployed e2e' });
      await expect(editDialog).toBeHidden();
      await expect(page.getByRole('row').filter({ hasText: names.edited })).toBeVisible({ timeout: 30_000 });
      const afterEdit = (await listCustomProfiles(page)).find((row) => row.id === a.id);
      expect(afterEdit).toMatchObject({ name: names.edited, description: 'Edited by deployed e2e' });

      // Single delete through the row action and its confirmation.
      page.once('dialog', (dialog) => {
        expect(dialog.message()).toBe(`Delete profile "${names.edited}"?`);
        void dialog.accept();
      });
      const singleDelete = page.waitForResponse((response) =>
        response.request().method() === 'POST' && response.url().endsWith('/api/slicer/profiles/bulk-delete'));
      await page.getByRole('row').filter({ hasText: names.edited }).getByRole('button', { name: 'Delete' }).click();
      const singleResponse = await singleDelete;
      expect(singleResponse.ok(), `Single delete returned HTTP ${singleResponse.status()}`).toBeTruthy();
      expect(singleResponse.request().postDataJSON()).toEqual([a.id]);
      await expect(page.getByRole('row').filter({ hasText: names.edited })).toHaveCount(0, { timeout: 30_000 });

      // Bulk delete B and C via selection.
      await page.getByRole('checkbox', { name: `Select ${names.b}` }).check();
      await page.getByRole('checkbox', { name: `Select ${names.c}` }).check();
      await expect(page.getByText('2 profile(s) selected')).toBeVisible();
      page.once('dialog', (dialog) => {
        expect(dialog.message()).toBe('Are you sure you want to delete 2 profile(s)?');
        void dialog.accept();
      });
      const bulkDelete = page.waitForResponse((response) =>
        response.request().method() === 'POST' && response.url().endsWith('/api/slicer/profiles/bulk-delete'));
      await page.getByRole('button', { name: 'Delete Selected' }).click();
      const bulkResponse = await bulkDelete;
      expect(bulkResponse.ok(), `Bulk delete returned HTTP ${bulkResponse.status()}`).toBeTruthy();
      expect([...(bulkResponse.request().postDataJSON() as string[])].sort()).toEqual([b.id, c.id].sort());
      await expect(page.getByRole('row').filter({ hasText: suffix })).toHaveCount(0, { timeout: 30_000 });

      const remaining = new Set((await listCustomProfiles(page)).map((profile) => profile.id));
      expect([a.id, b.id, c.id].filter((id) => remaining.has(id)), 'Deleted profiles must not persist').toEqual([]);
    });
  });
});
