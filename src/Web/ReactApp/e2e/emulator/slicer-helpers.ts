import { randomUUID } from 'node:crypto';
import type { Locator, Page, Request } from '@playwright/test';
import { expect, test, API_BASE_URL, BASE_URL, getStoredAuthToken } from '../fixtures/emulator-setup';

export interface PrinterSummary {
  id: string;
  name: string;
  isOnline?: boolean;
}

export interface UploadedModel {
  id: string;
  fileName: string;
}

export interface SliceRequestBody {
  printerId?: string;
  modelFileUrl?: string;
  model3DId?: string;
  modelFileName?: string;
  modelFileUrls?: string[];
  modelFileTransforms?: string[];
  slicerProfileJson?: string;
  profileSelections?: unknown;
}

/** Synthetic closed cube as binary STL; `size` controls the edge length in millimetres. */
export function cubeStl(modelKey: string, size = 20): Buffer {
  const faces = [
    [0, 2, 1], [0, 3, 2], [4, 5, 6], [4, 6, 7],
    [0, 1, 5], [0, 5, 4], [1, 2, 6], [1, 6, 5],
    [2, 3, 7], [2, 7, 6], [3, 0, 4], [3, 4, 7],
  ];
  const vertices = [
    [0, 0, 0], [size, 0, 0], [size, size, 0], [0, size, 0],
    [0, 0, size], [size, 0, size], [size, size, size], [0, size, size],
  ];
  const buffer = Buffer.alloc(84 + faces.length * 50);
  buffer.write(`e2e cube ${modelKey}`.slice(0, 80), 0, 'ascii');
  buffer.writeUInt32LE(faces.length, 80);
  faces.forEach((face, index) => {
    // OrcaSlicer rejects binary STL facets with zero normals, so write unit normals.
    const [a, b, c] = face.map((vertex) => vertices[vertex]);
    const u = [b[0] - a[0], b[1] - a[1], b[2] - a[2]];
    const v = [c[0] - a[0], c[1] - a[1], c[2] - a[2]];
    const normal = [u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0]];
    const length = Math.hypot(...normal);
    normal.forEach((component, axis) => buffer.writeFloatLE(component / length, 84 + index * 50 + axis * 4));
    let offset = 84 + index * 50 + 12;
    for (const vertex of face) {
      for (const coordinate of vertices[vertex]) {
        buffer.writeFloatLE(coordinate, offset);
        offset += 4;
      }
    }
  });
  return buffer;
}
export async function authHeaders(page: Page): Promise<Record<string, string>> {
  const token = await getStoredAuthToken(page);
  expect(token, 'The authenticated emulator fixture must provide an API token').toBeTruthy();
  return { Authorization: `Bearer ${token}` };
}

/**
 * Returns an online seeded printer. Seeded printer names differ between stacks,
 * so tests select by live connectivity rather than by a fixed name.
 */
export async function getOnlinePrinters(page: Page): Promise<PrinterSummary[]> {
  const response = await page.request.get(`${API_BASE_URL}/api/printers`, { headers: await authHeaders(page) });
  expect(response.ok(), `GET /api/printers returned HTTP ${response.status()}`).toBeTruthy();
  const printers = await response.json() as PrinterSummary[];
  const online = printers.filter((printer) => printer.isOnline === true);
  expect(online.length, 'The validation stack must seed at least one online emulator printer').toBeGreaterThan(0);
  return online;
}

/** Uploads a synthetic STL through the slicer-host model API (routed by BASE_URL). */
export async function uploadSyntheticModel(page: Page, label: string, size = 20): Promise<UploadedModel> {
  const modelKey = randomUUID();
  const fileName = `e2e-${label}-${modelKey}.stl`;
  const response = await page.request.post(`${BASE_URL}/api/3d-models/upload`, {
    headers: await authHeaders(page),
    multipart: {
      modelFile: { name: fileName, mimeType: 'model/stl', buffer: cubeStl(modelKey, size) },
    },
  });
  expect(response.status(), `Model upload returned HTTP ${response.status()}`).toBe(201);
  const body = await response.json() as { id: string };
  expect(body.id).toMatch(/^[a-f\d-]{36}$/i);
  return { id: body.id, fileName };
}

export async function deleteModel(page: Page, modelId: string): Promise<void> {
  const response = await page.request.delete(`${BASE_URL}/api/3d-models/${modelId}`, { headers: await authHeaders(page) });
  expect([204, 404], `Deleting test model ${modelId} returned HTTP ${response.status()}`).toContain(response.status());
}

/**
 * Runs `body`, then always runs every cleanup in reverse order. A body failure
 * wins; cleanup failures are attached, or rethrown when the body passed.
 */
export async function withCleanup(cleanups: Array<() => Promise<void>>, body: () => Promise<void>): Promise<void> {
  let bodyError: unknown;
  try {
    await body();
  } catch (error) {
    bodyError = error;
  }
  const cleanupErrors: unknown[] = [];
  for (const cleanup of [...cleanups].reverse()) {
    try {
      await cleanup();
    } catch (error) {
      cleanupErrors.push(error);
    }
  }
  if (bodyError) {
    if (cleanupErrors.length > 0) {
      await test.info().attach('cleanup-errors.txt', { body: cleanupErrors.map(String).join('\n'), contentType: 'text/plain' });
    }
    throw bodyError;
  }
  if (cleanupErrors.length > 0) throw cleanupErrors[0];
}

export async function openSlicer(page: Page, printerId: string, url: string): Promise<Locator> {
  await page.evaluate(({ id, storageKey }) => localStorage.setItem(storageKey, id), {
    id: printerId,
    storageKey: 'sliceJob.selectedPrinterId',
  });
  await page.goto(url);
  const sidebar = page.getByTestId('slicer-settings-sidebar');
  await expect(sidebar).toBeVisible({ timeout: 60_000 });
  return sidebar;
}

/** Selects the first compatible machine, a PLA filament and the first system process profile. */
export async function selectCompatibleProfiles(page: Page, sidebar: Locator): Promise<void> {
  const machineProfileButton = sidebar.getByRole('button', { name: /^Machine profile:/ });
  await expect(machineProfileButton).toBeEnabled({ timeout: 60_000 });
  await machineProfileButton.click();
  const machineDialog = page.getByRole('dialog', { name: 'Select machine profile' });
  await expect(machineDialog).toBeVisible();
  const firstMachineGroup = machineDialog.getByRole('region').first();
  await expect(firstMachineGroup.getByRole('button').first()).toBeVisible();
  await firstMachineGroup.getByRole('button').first().click();

  const filamentOptions = sidebar.getByRole('button', { name: 'Filament profile options menu', exact: true });
  await expect(filamentOptions).toBeVisible({ timeout: 60_000 });
  await filamentOptions.locator('../../..').locator('button[aria-haspopup="dialog"]').click();
  const filamentDialog = page.getByRole('dialog', { name: 'Filament selector' });
  await expect(filamentDialog).toBeVisible();
  await filamentDialog.getByPlaceholder('Search filaments...').fill('PLA');
  const filamentProfile = filamentDialog.locator(
    'button[title]:not([title="Configure visible manufacturers & materials"])'
  ).first();
  await expect(filamentProfile, 'The OrcaSlicer worker must provide a PLA filament profile').toBeVisible({ timeout: 30_000 });
  await filamentProfile.click();

  const processSelector = sidebar.locator('select:has(option[value^="system:"])');
  await expect(processSelector).toBeVisible({ timeout: 60_000 });
  const processOptions = await processSelector.locator('option[value^="system:"]').evaluateAll((options) =>
    options.map((option) => (option as HTMLOptionElement).value)
  );
  expect(processOptions.length, 'The OrcaSlicer worker must provide a system process profile').toBeGreaterThan(0);
  await processSelector.selectOption(processOptions[0]);
}

export function isSliceSubmission(request: Request): boolean {
  return request.method() === 'POST' && /\/api\/slice\/?$/.test(new URL(request.url()).pathname);
}

/** Clicks `button` and returns the slice request payload plus the accepted job ID. */
export async function submitSlice(page: Page, button: Locator): Promise<{ body: SliceRequestBody; jobId: string }> {
  await expect(button).toBeEnabled({ timeout: 60_000 });
  const responsePromise = page.waitForResponse((response) => isSliceSubmission(response.request()));
  await button.click();
  const response = await responsePromise;
  expect(response.ok(), `Slice submission returned HTTP ${response.status()}`).toBeTruthy();
  const body = response.request().postDataJSON() as SliceRequestBody;
  const { jobId } = await response.json() as { jobId: string };
  expect(jobId).toMatch(/^[a-f\d-]{36}$/i);
  return { body, jobId };
}

/** Polls the slice status API until the job reaches one of `statuses`; any other terminal status fails fast. */
export async function waitForSliceJobStatus(page: Page, jobId: string, statuses: string[], timeout = 180_000): Promise<string> {
  const terminal = ['completed', 'failed', 'cancelled', 'canceled'];
  const wanted = statuses.map((status) => status.toLowerCase());
  let last: { status?: string | number; errorMessage?: string } = {};
  await expect.poll(async () => {
    const response = await page.request.get(`${BASE_URL}/api/slice/${jobId}`, { headers: await authHeaders(page) });
    if (!response.ok()) return `HTTP ${response.status()}`;
    last = await response.json() as typeof last;
    const status = String(last.status).toLowerCase();
    return wanted.includes(status) || terminal.includes(status);
  }, { timeout, intervals: [1_000, 2_000, 5_000], message: `Slice job ${jobId} did not settle` }).toBe(true);
  expect(wanted, `Slice job ${jobId} ended ${String(last.status)}: ${last.errorMessage ?? ''}`)
    .toContain(String(last.status).toLowerCase());
  return String(last.status);
}
export function modelIdFromUrl(url: string): string | undefined {
  return /\/3d-models\/file\/([a-f\d-]{36})/i.exec(url)?.[1];
}

/** Adds a library model to the active plate through the workspace model picker. */
export async function addModelFromPicker(page: Page, model: UploadedModel): Promise<void> {
  await page.getByRole('button', { name: 'Add Model (Ctrl+O)' }).click();
  const picker = page.getByRole('dialog', { name: 'Select 3D Model' });
  await expect(picker).toBeVisible();
  await picker.getByPlaceholder('Search models by filename...').fill(model.fileName);
  await picker.getByRole('option', { name: model.fileName }).click();
  await picker.getByRole('button', { name: 'Select', exact: true }).click();
  await expect(picker).toBeHidden();
}
