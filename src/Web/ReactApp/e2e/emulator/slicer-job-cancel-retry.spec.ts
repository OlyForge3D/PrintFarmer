import type { APIRequestContext, Page } from '@playwright/test';
import { test, expect, BASE_URL, provisionAdminAndLogin } from '../fixtures/emulator-setup';
import { randomUUID } from 'node:crypto';
import {
  authHeaders,
  cubeStl,
  deleteModel,
  getOnlinePrinters,
  isSliceSubmission,
  waitForSliceJobStatus,
  withCleanup,
  type UploadedModel,
} from './slicer-helpers';

interface WorkerSummary {
  id: string;
  isDisabled: boolean;
}

async function listWorkers(page: Page): Promise<WorkerSummary[]> {
  const response = await page.request.get(`${BASE_URL}/api/workers`, { headers: await authHeaders(page) });
  expect(response.ok(), `GET /api/workers returned HTTP ${response.status()}`).toBeTruthy();
  return await response.json() as WorkerSummary[];
}

async function setWorkerEnabled(page: Page, workerId: string, enabled: boolean): Promise<void> {
  const response = await page.request.post(`${BASE_URL}/api/workers/${workerId}/${enabled ? 'enable' : 'disable'}`, {
    headers: await authHeaders(page),
    data: enabled ? undefined : { reason: 'e2e: hold slice job in queue for cancel/retry coverage' },
  });
  expect(response.status(), `${enabled ? 'Enabling' : 'Disabling'} worker ${workerId} returned HTTP ${response.status()}`).toBe(204);
}

async function sliceStatus(page: Page, jobId: string): Promise<string> {
  const response = await page.request.get(`${BASE_URL}/api/slice/${jobId}`, { headers: await authHeaders(page) });
  expect(response.ok(), `GET /api/slice/${jobId} returned HTTP ${response.status()}`).toBeTruthy();
  return String(((await response.json()) as { status: string }).status);
}

/**
 * OrcaSlicer rejects binary STL facets with zero normals, so this model fails
 * deterministically on every attempt, giving the test a retryable job without timing races.
 */
async function uploadZeroNormalModel(page: Page): Promise<UploadedModel> {
  const modelKey = randomUUID();
  const buffer = cubeStl(modelKey, 12);
  const triangles = buffer.readUInt32LE(80);
  for (let index = 0; index < triangles; index += 1) {
    buffer.fill(0, 84 + index * 50, 84 + index * 50 + 12);
  }
  const fileName = `e2e-cancel-retry-${modelKey}.stl`;
  const response = await page.request.post(`${BASE_URL}/api/3d-models/upload`, {
    headers: await authHeaders(page),
    multipart: { modelFile: { name: fileName, mimeType: 'model/stl', buffer } },
  });
  expect(response.status(), `Model upload returned HTTP ${response.status()}`).toBe(201);
  return { id: ((await response.json()) as { id: string }).id, fileName };
}

/** Workers this test disabled and has not yet re-enabled. */
const workersToRestore = new Set<string>();

/**
 * Re-enables every worker the test left disabled. It runs in afterEach, which has its own
 * timeout budget, and authenticates through a fresh request context, so it does not depend
 * on the test's page surviving a failure or timeout. Each worker is attempted even when an
 * earlier one fails.
 */
async function restoreWorkers(request: APIRequestContext): Promise<string[]> {
  const token = await provisionAdminAndLogin(request);
  if (!token) {
    return [`could not authenticate to restore workers ${[...workersToRestore].join(', ')}`];
  }
  const failures: string[] = [];
  for (const workerId of [...workersToRestore]) {
    try {
      const response = await request.post(`${BASE_URL}/api/workers/${workerId}/enable`, {
        headers: { Authorization: `Bearer ${token}` },
      });
      if (response.status() === 204) {
        workersToRestore.delete(workerId);
      } else {
        failures.push(`worker ${workerId}: HTTP ${response.status()}`);
      }
    } catch (error) {
      failures.push(`worker ${workerId}: ${error instanceof Error ? error.message : String(error)}`);
    }
  }
  return failures;
}

test.describe('Slice job cancel and retry — deployed stack', () => {
  test.afterEach(async ({ playwright }) => {
    if (workersToRestore.size === 0) {
      return;
    }
    const request = await playwright.request.newContext();
    try {
      const failures = await restoreWorkers(request);
      expect(failures, 'Every worker disabled by the test must be re-enabled').toEqual([]);
    } finally {
      await request.dispose();
    }
  });

  test('retries a failed job, cancels the held retry, and requeues it from the jobs table', async ({ page }) => {
    test.setTimeout(420_000);
    // Disabling workers is stack-wide state. Run in one project only, so parallel browser
    // projects never overlap this test's disable window (R4352-V04).
    test.skip(test.info().project.name !== 'chromium', 'Worker-disable window is shared stack state; runs in the chromium project only');
    await getOnlinePrinters(page);
    const cleanups: Array<() => Promise<void>> = [];

    await withCleanup(cleanups, async () => {
      const model = await uploadZeroNormalModel(page);
      cleanups.push(() => deleteModel(page, model.id));

      await page.goto('/files');
      await page.getByRole('searchbox').first().fill(model.fileName);
      const quickSlice = page.getByRole('button', { name: 'Quick slice' }).first();
      await expect(quickSlice).toBeVisible({ timeout: 30_000 });
      await quickSlice.click();
      const dialog = page.getByRole('dialog', { name: 'Quick Slice' });
      await expect(dialog).toBeVisible({ timeout: 30_000 });
      for (const id of ['#qs-machine', '#qs-process', '#qs-filament']) {
        await expect(dialog.locator(`${id} option:not([value=""])`).first(), 'Quick Slice must offer worker profiles')
          .toBeAttached({ timeout: 60_000 });
      }
      const submitted = page.waitForResponse((response) => isSliceSubmission(response.request()));
      await dialog.getByRole('button', { name: 'Slice', exact: true }).click();
      const submission = await submitted;
      expect(submission.ok(), `Quick Slice submission returned HTTP ${submission.status()}`).toBeTruthy();
      const { jobId } = await submission.json() as { jobId: string };
      expect(jobId).toMatch(/^[a-f\d-]{36}$/i);
      await waitForSliceJobStatus(page, jobId, ['Failed']);

      await expect(page).toHaveURL(/\/admin\/workers\?workerTab=jobs/);
      const row = page.getByRole('table', { name: 'Slice jobs' }).getByRole('row').filter({ hasText: jobId.slice(0, 8) });
      await expect(row.getByRole('button', { name: 'Retry job' })).toBeVisible({ timeout: 30_000 });

      // Disabled workers cannot authenticate to claim work, so a retried job stays Queued until they return.
      const enabledWorkers = (await listWorkers(page)).filter((worker) => !worker.isDisabled);
      expect(enabledWorkers.length, 'The stack must register at least one enabled slicer worker').toBeGreaterThan(0);
      for (const worker of enabledWorkers) {
        workersToRestore.add(worker.id);
        await setWorkerEnabled(page, worker.id, false);
      }

      const retry = async () => {
        const retried = page.waitForResponse((response) =>
          response.request().method() === 'POST' && response.url().endsWith(`/api/slice/${jobId}/retry`));
        await row.getByRole('button', { name: 'Retry job' }).click();
        const retryResponse = await retried;
        expect(retryResponse.ok(), `Retry returned HTTP ${retryResponse.status()}`).toBeTruthy();
        expect(await retryResponse.json()).toMatchObject({ id: jobId, status: 'Queued' });
        await expect(row.getByRole('button', { name: 'Cancel job' })).toBeVisible({ timeout: 30_000 });
        expect(await sliceStatus(page, jobId), 'A retried job must be requeued under the same ID').toBe('Queued');
      };

      await retry();
      const cancelled = page.waitForResponse((response) =>
        response.request().method() === 'POST' && response.url().endsWith(`/api/slice/${jobId}/cancel`));
      await row.getByRole('button', { name: 'Cancel job' }).click();
      expect((await cancelled).status(), 'Cancel must be accepted').toBe(204);
      await waitForSliceJobStatus(page, jobId, ['Cancelled'], 30_000);
      await expect(row).toContainText('Cancelled', { timeout: 30_000 });
      await expect(row.getByRole('button', { name: 'Cancel job' })).toHaveCount(0);

      await retry();
      for (const worker of enabledWorkers) {
        await setWorkerEnabled(page, worker.id, true);
        workersToRestore.delete(worker.id);
      }
      // The requeued attempt is claimed and processed again; this model always fails.
      await waitForSliceJobStatus(page, jobId, ['Failed']);
      await expect(row.getByRole('button', { name: 'Retry job' })).toBeVisible({ timeout: 30_000 });
    });
  });
});
