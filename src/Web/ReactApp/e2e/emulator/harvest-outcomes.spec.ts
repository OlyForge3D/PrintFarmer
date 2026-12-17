import { fileURLToPath } from 'node:url';
import { expect, test, type Page } from '@playwright/test';
import { build } from 'vite';

const operationKeyPattern =
  /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const fixturePath = '/__e2e/harvest';
const harvestPath = '/api/job-queue/synthetic-job-1/harvest';
type HarvestRequestBody = Record<string, unknown>;
type ApiRequestEvidence = { method: string; path: string };
type HarvestResponse = { status?: number; json: unknown };

const successResponse = (operationKey: string, alreadyHarvested = false) => ({
  printJobId: 'synthetic-job-1',
  harvestedAt: '2026-11-16T17:00:00Z',
  alreadyHarvested,
  adjustments: [],
  outputs: [],
  operationKey,
});

async function buildHarvestHarness() {
  const appRoot = new URL('../../', import.meta.url);
  const result = await build({
    root: fileURLToPath(appRoot),
    configFile: false,
    envDir: false,
    envPrefix: [],
    publicDir: false,
    resolve: { alias: { '@': fileURLToPath(new URL('src', appRoot)) } },
    define: {
      'process.env.NODE_ENV': JSON.stringify('production'),
      'import.meta.env.VITE_API_BASE_URL': JSON.stringify('/api'),
    },
    oxc: { jsx: { runtime: 'automatic' } },
    build: {
      write: false,
      // The fixture only runs in a browser; dependency "use client" directives have no effect here.
      rolldownOptions: { checks: { moduleLevelDirective: false } },
      lib: {
        entry: fileURLToPath(new URL('src/test/fixtures/harvest-dialog-harness.tsx', appRoot)),
        name: 'SyntheticHarvest',
        formats: ['iife'],
        fileName: () => 'harvest.js',
        cssFileName: 'harvest',
      },
    },
  });
  const bundles = Array.isArray(result) ? result : [result];
  const outputs = bundles.flatMap(bundle => {
    if (!('output' in bundle)) throw new Error('Expected a one-shot synthetic harvest build.');
    return bundle.output;
  });
  const script = outputs.find(file => file.fileName === 'harvest.js');
  const stylesheet = outputs.find(file => file.fileName === 'harvest.css');
  if (script?.type !== 'chunk' || stylesheet?.type !== 'asset' || typeof stylesheet.source !== 'string') {
    throw new Error('The synthetic harvest build must produce browser JavaScript and CSS.');
  }
  return { script: script.code, stylesheet: stylesheet.source };
}

async function openSyntheticHarvest(
  page: Page,
  baseURL: string | undefined,
  harness: Awaited<ReturnType<typeof buildHarvestHarness>>,
  responses: readonly [HarvestResponse, ...HarvestResponse[]],
) {
  if (!baseURL) throw new Error('Synthetic harvest tests require a Playwright baseURL.');
  const origin = new URL(baseURL).origin;
  const bodies: HarvestRequestBody[] = [];
  const mutationRequests: ApiRequestEvidence[] = [];
  const unexpectedMutations: ApiRequestEvidence[] = [];

  await page.route('**/*', async route => {
    const request = route.request();
    const { origin: requestOrigin, pathname: path } = new URL(request.url());
    const method = request.method();
    if (path.startsWith('/api/') && method !== 'GET') {
      const evidence = { method, path };
      mutationRequests.push(evidence);
      if (requestOrigin !== origin || path !== harvestPath || method !== 'POST') {
        unexpectedMutations.push(evidence);
        await route.abort('blockedbyclient');
        return;
      }
      const response = responses[Math.min(bodies.length, responses.length - 1)];
      bodies.push(request.postDataJSON() as HarvestRequestBody);
      await route.fulfill({
        status: response.status ?? 200,
        contentType: response.status && response.status >= 400
          ? 'application/problem+json'
          : 'application/json',
        json: response.json,
      });
      return;
    }
    if (requestOrigin !== origin || method !== 'GET') {
      await route.abort('blockedbyclient');
    } else if (path === fixturePath) {
      await route.fulfill({
        contentType: 'text/html',
        body: `<!doctype html>
          <html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <link rel="stylesheet" href="${fixturePath}/harvest.css">
          </head><body><div id="harvest-dialog-root"></div>
            <script src="${fixturePath}/harvest.js"></script>
          </body></html>`,
      });
    } else if (path === `${fixturePath}/harvest.js`) {
      await route.fulfill({ contentType: 'text/javascript', body: harness.script });
    } else if (path === `${fixturePath}/harvest.css`) {
      await route.fulfill({ contentType: 'text/css', body: harness.stylesheet });
    } else if (path === '/api/parts-inventory') {
      await route.fulfill({ json: [] });
    } else {
      await route.abort('blockedbyclient');
    }
  });

  await page.goto(fixturePath);
  await expect(page.getByRole('dialog')).toBeVisible();
  return { bodies, mutationRequests, unexpectedMutations };
}

test.describe('Synthetic harvest outcomes', () => {
  test.use({ serviceWorkers: 'block' });
  let harness: Awaited<ReturnType<typeof buildHarvestHarness>>;
  test.beforeAll(async () => {
    harness = await buildHarvestHarness();
  });

  test('wrong-bin override sends only the exact override request', async ({ page, baseURL }) => {
    const { bodies, mutationRequests, unexpectedMutations } = await openSyntheticHarvest(page, baseURL, harness, [
      {
        status: 409,
        json: {
          code: 'wrongBin',
          detail: 'Wrong bin scanned.',
          mismatches: [{ partSku: 'SKU-A', expectedBinCode: 'BIN-1', scannedBinCode: 'BIN-9' }],
        },
      },
      { json: successResponse('synthetic-operation-key') },
    ]);

    await page.getByRole('button', { name: /confirm harvest/i }).click();
    await expect(page.getByTestId('harvest-wrong-bin')).toBeVisible();
    await page.getByLabel(/override reason/i).fill('Bin relabeled after audit');
    await page.getByRole('button', { name: /override & harvest/i }).click();
    await expect(page.getByTestId('harvest-success')).toBeVisible();

    expect(bodies).toHaveLength(2);
    expect(bodies[0]).toEqual({ operationKey: expect.stringMatching(operationKeyPattern) });
    expect(bodies[1]).toEqual({
      operationKey: bodies[0].operationKey,
      allowWrongBin: true,
      overrideReason: 'Bin relabeled after audit',
    });
    expect(mutationRequests).toEqual([
      { method: 'POST', path: '/api/job-queue/synthetic-job-1/harvest' },
      { method: 'POST', path: '/api/job-queue/synthetic-job-1/harvest' },
    ]);
    expect(unexpectedMutations).toEqual([]);
  });

  test('manual mapping sends explicit outputs with one idempotency key', async ({ page, baseURL }) => {
    const { bodies, mutationRequests, unexpectedMutations } = await openSyntheticHarvest(page, baseURL, harness, [
      {
        status: 409,
        json: {
          code: 'partMappingRequired',
          detail: 'Map the project output.',
          jobId: 'synthetic-job-1',
          projectFileId: null,
          gcodeFileId: null,
          guidance: 'Enter outputs manually.',
        },
      },
      { json: successResponse('synthetic-operation-key') },
    ]);

    await page.getByRole('button', { name: /confirm harvest/i }).click();
    await expect(page.getByTestId('harvest-mapping-required')).toBeVisible();
    await page.getByLabel('SKU #1').fill('SKU-MANUAL');
    await page.getByLabel(/audit reason for manual outputs/i).fill('Verified manual count');
    await page.getByRole('button', { name: /confirm manual harvest/i }).click();
    await expect(page.getByTestId('harvest-success')).toBeVisible();

    expect(bodies[1]).toEqual({
      operationKey: bodies[0].operationKey,
      outputs: [{ sku: 'SKU-MANUAL', quantity: 1 }],
      overrideReason: 'Verified manual count',
    });
    expect(mutationRequests).toEqual([
      { method: 'POST', path: '/api/job-queue/synthetic-job-1/harvest' },
      { method: 'POST', path: '/api/job-queue/synthetic-job-1/harvest' },
    ]);
    expect(unexpectedMutations).toEqual([]);
  });

  test('feature-disabled response performs no retry or ledger mutation', async ({ page, baseURL }) => {
    const { bodies, mutationRequests, unexpectedMutations } = await openSyntheticHarvest(page, baseURL, harness, [{
      status: 404,
      json: { code: 'featureDisabled', detail: 'Printed-parts inventory is not enabled.' },
    }]);

    await page.getByRole('button', { name: /confirm harvest/i }).click();
    await expect(page.getByTestId('harvest-feature-disabled')).toBeVisible();
    await expect(page.getByRole('button', { name: /retry/i })).toHaveCount(0);
    expect(bodies).toEqual([{ operationKey: expect.stringMatching(operationKeyPattern) }]);
    expect(mutationRequests).toEqual([
      { method: 'POST', path: '/api/job-queue/synthetic-job-1/harvest' },
    ]);
    expect(unexpectedMutations).toEqual([]);
  });

  test('transient failure retries the exact same request', async ({ page, baseURL }) => {
    const { bodies, mutationRequests, unexpectedMutations } = await openSyntheticHarvest(page, baseURL, harness, [
      { status: 503, json: { message: 'Synthetic transient failure.' } },
      { json: successResponse('synthetic-operation-key') },
    ]);

    await page.getByRole('button', { name: /confirm harvest/i }).click();
    await expect(page.getByTestId('harvest-error')).toBeVisible();
    await page.getByRole('button', { name: /retry/i }).click();
    await expect(page.getByTestId('harvest-success')).toBeVisible();
    expect(bodies).toHaveLength(2);
    expect(bodies[1]).toEqual(bodies[0]);
    expect(mutationRequests).toEqual([
      { method: 'POST', path: '/api/job-queue/synthetic-job-1/harvest' },
      { method: 'POST', path: '/api/job-queue/synthetic-job-1/harvest' },
    ]);
    expect(unexpectedMutations).toEqual([]);
  });

  test('idempotent replay returns already-harvested without duplicate adjustments', async ({ page, baseURL }) => {
    const { bodies, mutationRequests, unexpectedMutations } = await openSyntheticHarvest(page, baseURL, harness, [
      { status: 503, json: { message: 'Synthetic response lost after commit.' } },
      { json: successResponse('synthetic-operation-key', true) },
    ]);

    await page.getByRole('button', { name: /confirm harvest/i }).click();
    await expect(page.getByTestId('harvest-error')).toBeVisible();
    await page.getByRole('button', { name: /retry/i }).click();
    await expect(page.getByTestId('harvest-success')).toBeVisible();
    await expect(
      page.getByTestId('harvest-success').getByText(/^This job was already harvested/),
    ).toBeVisible();

    expect(bodies).toHaveLength(2);
    expect(bodies[1]).toEqual(bodies[0]);
    expect(await page.getByText(/ledger adjustments/i).count()).toBe(0);
    expect(mutationRequests).toEqual([
      { method: 'POST', path: '/api/job-queue/synthetic-job-1/harvest' },
      { method: 'POST', path: '/api/job-queue/synthetic-job-1/harvest' },
    ]);
    expect(unexpectedMutations).toEqual([]);
  });
});
