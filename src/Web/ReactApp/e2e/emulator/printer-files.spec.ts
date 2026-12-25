import { writeFile } from 'node:fs/promises';
import type { APIRequestContext, APIResponse, Locator, Page, TestInfo } from '@playwright/test';
import { API_BASE_URL, dismissTourIfVisible, getStoredAuthToken } from '../fixtures/emulator-setup';
import {
  test,
  expect,
  MOONRAKER_PRINTERS,
  MOONRAKER_FILES,
  getPrinterCardByName,
  openPrinterFiles,
  getPrinterFileRow,
  createMoonrakerControl,
  uploadScratchGcodeFile,
  deleteScratchGcodeFile,
  getMoonrakerEmulatorUrl,
} from '../fixtures/moonraker';

const SORT_SCRATCH_FILE = 'aaa-e2e-sort-scratch.gcode';
const DELETE_SCRATCH_FILE = 'e2e-delete-scratch.gcode';
const CONFIRMED_IDLE_REFUSAL = 'waiting_for_confirmed_idle';
// Upper bound for the DELETE counter rule; real runs send zero or one delete.
const DELETE_COUNTER_USES = 1000;
// Every diagnostic request and wait is bounded so evidence collection cannot hang the test.
const PROBE_TIMEOUT_MS = 5_000;
// Added to the test timeout before collecting evidence, so a slow capture cannot turn the
// original assertion failure into a test timeout.
const CAPTURE_BUDGET_MS = 60_000;
// The capture itself must finish well inside that extension; it is abandoned after this.
const CAPTURE_LIMIT_MS = 45_000;
// Playwright colors assertion messages; strip the escapes before they reach JSON evidence.
const ANSI_ESCAPE = new RegExp(`${String.fromCharCode(27)}\\[[0-9;]*m`, 'g');

// Set by beforeEach so a failure capture can report how long after the emulator reset it happened.
let emulatorResetAt: number | undefined;

function errorText(error: unknown): string {
  return (error instanceof Error ? error.message : String(error)).replace(ANSI_ESCAPE, '').split('\n')[0];
}

function delay(ms: number) {
  return new Promise<void>(resolve => setTimeout(resolve, ms));
}

const TIMED_OUT = Symbol('timed out');

/**
 * Settles with `work`'s outcome (including its rejection), or with TIMED_OUT after `ms`. The
 * timer is always cleared. Timed-out work is abandoned, not cancelled: it may still log or
 * attach after the race, and its later rejection stays handled by the race.
 */
async function raceTimeout<T>(work: Promise<T>, ms: number): Promise<T | typeof TIMED_OUT> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const timeout = new Promise<typeof TIMED_OUT>(resolve => {
    timer = setTimeout(() => resolve(TIMED_OUT), ms);
  });
  try {
    return await Promise.race([work, timeout]);
  } finally {
    clearTimeout(timer);
  }
}

/** Resolves to `fallback` if `work` rejects or has not settled within `ms`; never rejects. */
async function within<T>(work: Promise<T>, ms: number, fallback: T): Promise<T> {
  const result = await raceTimeout(work.catch(() => fallback), ms);
  return result === TIMED_OUT ? fallback : result;
}

/**
 * Failure-only diagnostics for #3911 and #4345. The capture is written under the test's output
 * directory and attached by path, so the daily validation reporter records it and retains it
 * with the private browser evidence; the same JSON is logged so the phase log carries it too.
 * Captures never contain the bearer token, the delete confirmation binding or unselected
 * printer fields.
 */
async function recordDiagnostic(testInfo: TestInfo, name: string, capture: Record<string, unknown>) {
  try {
    console.warn(`[${name}] ${JSON.stringify(capture)}`);
    const file = testInfo.outputPath(`${name}.json`);
    const attached = await raceTimeout((async () => {
      await writeFile(file, JSON.stringify(capture, undefined, 2), 'utf8');
      await testInfo.attach(name, { path: file, contentType: 'application/json' });
    })(), PROBE_TIMEOUT_MS);
    if (attached === TIMED_OUT) {
      console.warn(`[${name}] attachment did not complete within ${PROBE_TIMEOUT_MS} ms`);
    }
  } catch (error) {
    console.warn(`[${name}] capture could not be recorded: ${errorText(error)}`);
  }
}

/**
 * Runs a capture without ever replacing the caller's original failure: the test timeout is
 * extended first, the whole capture is bounded well inside that extension, and any capture
 * error is logged instead of thrown.
 */
async function captureSafely(testInfo: TestInfo, name: string, capture: () => Promise<void>) {
  try {
    if (testInfo.timeout > 0) {
      testInfo.setTimeout(testInfo.timeout + CAPTURE_BUDGET_MS);
    }
    const finished = await raceTimeout(capture(), CAPTURE_LIMIT_MS);
    if (finished === TIMED_OUT) {
      console.warn(`[${name}] capture did not finish within ${CAPTURE_LIMIT_MS} ms`);
    }
  } catch (error) {
    console.warn(`[${name}] capture failed: ${errorText(error)}`);
  }
}

/** Never lets a diagnostic probe throw over the original failure. */
async function probe(read: () => Promise<APIResponse>): Promise<Record<string, unknown>> {
  try {
    const response = await read();
    const text = await response.text();
    let body: unknown = text;
    try {
      body = JSON.parse(text);
    } catch {
      // Keep the raw text when the body is not JSON.
    }
    return { status: response.status(), body };
  } catch (error) {
    return { error: errorText(error) };
  }
}

function reasonCodeOf(body: unknown): string | undefined {
  if (body && typeof body === 'object') {
    const value = body as { reasonCode?: unknown; code?: unknown };
    const reason = value.reasonCode ?? value.code;
    return typeof reason === 'string' ? reason : undefined;
  }
  return undefined;
}

function pick(value: unknown, keys: readonly string[]): Record<string, unknown> | null {
  if (!value || typeof value !== 'object') {
    return null;
  }
  const source = value as Record<string, unknown>;
  return Object.fromEntries(keys.filter(key => key in source).map(key => [key, source[key]]));
}

/** Selected fields of one printer from GET /api/printers; never the full rows. */
function printerRowEvidence(printers: Record<string, unknown>, printerId: string) {
  if (!Array.isArray(printers.body)) {
    return { status: printers.status ?? null, error: printers.error ?? 'response was not a printer list' };
  }
  const rows = printers.body as Array<{ id?: string }>;
  const row = rows.find(printer => printer.id === printerId);
  return row
    ? { found: true, ...pick(row, ['isOnline', 'state', 'lastDisconnectedUtc', 'isEnabled', 'inMaintenance']) }
    : { found: false, count: rows.length };
}

/**
 * #4345: the scan policy's inputs (the cached RawActivityState, UpdatedAtUtc and online flag,
 * and the Moonraker subscription's _klippyReadyState) are server-internal and not serialized by
 * any API, so a test cannot read them. This records the nearest external evidence at refusal
 * time: the API's printer row and live status, the emulator's own Klippy/print state as
 * Moonraker reports it, the time since the emulator reset, and whether a second forced scan 3 s
 * later is still refused (transient readiness race vs. persistent gate state). If that follow-up
 * succeeds it publishes a fresh listing, so a retry starts from a scanned catalog; the test
 * still fails on the original refusal.
 */
async function captureConfirmedIdleRefusal(
  page: Page, request: APIRequestContext, testInfo: TestInfo, printerId: string,
  token: string, refusedAt: number, refusalBody: unknown,
) {
  const name = 'issue-4345-confirmed-idle-refusal';
  const refusal = {
    status: 409,
    reasonCode: reasonCodeOf(refusalBody) ?? null,
    refusedAtUtc: new Date(refusedAt).toISOString(),
    msSinceEmulatorReset: emulatorResetAt === undefined ? null : refusedAt - emulatorResetAt,
  };
  console.warn(`[${name}] refusal ${JSON.stringify(refusal)}`);
  const headers = { Authorization: `Bearer ${token}` };
  const timeout = PROBE_TIMEOUT_MS;
  const emulator = getMoonrakerEmulatorUrl('ready');
  const capturedAt = Date.now();
  const printers = await probe(() => page.request.get(`${API_BASE_URL}/api/printers`, { headers, timeout }));
  const apiStatus = await probe(() =>
    page.request.get(`${API_BASE_URL}/api/printers/${printerId}/status`, { headers, timeout }));
  const emulatorPrinters = await probe(() => request.get(`${emulator}/__emulator/printers`, { timeout }));
  const serverInfo = await probe(() => request.get(`${emulator}/server/info`, { timeout }));
  const printerInfo = await probe(() => request.get(`${emulator}/printer/info`, { timeout }));
  await delay(3_000);
  const followUpAt = Date.now();
  const followUp = await probe(() => page.request.post(
    `${API_BASE_URL}/api/printer-files/printers/${printerId}/refresh?force=true`,
    { headers, timeout: 2 * PROBE_TIMEOUT_MS }));
  await recordDiagnostic(testInfo, name, {
    issue: 4345,
    printerId,
    refusal: { ...refusal, body: refusalBody },
    notObservable: [
      'cached RawActivityState (JsonIgnore on PrinterStatusDto)',
      'cache UpdatedAtUtc age (no API exposes the status-cache snapshot)',
      'cache IsOnline as seen by PrinterFileIndexPolicy',
      'MoonrakerSubscriptionService._klippyReadyState (private field)',
    ],
    capturedAtUtc: new Date(capturedAt).toISOString(),
    apiPrinterRow: printerRowEvidence(printers, printerId),
    apiPrinterStatus: {
      status: apiStatus.status ?? null,
      error: apiStatus.error ?? null,
      body: pick(apiStatus.body, ['isOnline', 'state', 'jobName', 'progress', 'lastDisconnectedUtc']),
    },
    emulatorControlPrinters: emulatorPrinters,
    moonrakerServerInfo: {
      status: serverInfo.status ?? null,
      error: serverInfo.error ?? null,
      result: pick((serverInfo.body as { result?: unknown } | undefined)?.result,
        ['klippy_connected', 'klippy_state', 'websocket_count']),
    },
    moonrakerPrinterInfo: {
      status: printerInfo.status ?? null,
      error: printerInfo.error ?? null,
      result: pick((printerInfo.body as { result?: unknown } | undefined)?.result, ['state', 'state_message']),
    },
    followUpForcedRefresh: {
      atUtc: new Date(followUpAt).toISOString(),
      msAfterRefusal: followUpAt - refusedAt,
      status: followUp.status ?? null,
      reasonCode: reasonCodeOf(followUp.body) ?? null,
      error: followUp.error ?? null,
    },
  });
}

interface DeleteOperationTraffic {
  event: 'request' | 'response' | 'requestfailed';
  method: string;
  path: string;
  atUtc: string;
  status?: number;
  errorText?: string;
  operationId?: string;
  state?: unknown;
  outcome?: unknown;
  reasonCode?: string;
  deleteSentAtUtc?: unknown;
}

const DELETE_OPERATION_PATH = /^\/api\/printer-file-index\/(?:[^/]+\/delete|delete-operations\/)/;

/**
 * Records the UI's delete-operation traffic: confirm requests as they are sent, failed requests
 * with their network error, and every response's selected fields (never the confirmation
 * binding). Distinguishes "no confirm sent", "confirm failed in transport" and "HTTP error".
 */
function recordDeleteOperationTraffic(page: Page) {
  const entries: DeleteOperationTraffic[] = [];
  const pending: Promise<void>[] = [];
  const matches = (url: string) => DELETE_OPERATION_PATH.test(new URL(url).pathname);
  page.on('request', sent => {
    const path = new URL(sent.url()).pathname;
    if (matches(sent.url()) && sent.method() === 'POST') {
      entries.push({ event: 'request', method: sent.method(), path, atUtc: new Date().toISOString() });
    }
  });
  page.on('requestfailed', failed => {
    if (matches(failed.url())) {
      entries.push({
        event: 'requestfailed', method: failed.method(), path: new URL(failed.url()).pathname,
        atUtc: new Date().toISOString(), errorText: failed.failure()?.errorText ?? 'unknown',
      });
    }
  });
  page.on('response', response => {
    if (!matches(response.url())) {
      return;
    }
    const entry: DeleteOperationTraffic = {
      event: 'response', method: response.request().method(), path: new URL(response.url()).pathname,
      status: response.status(), atUtc: new Date().toISOString(),
    };
    entries.push(entry);
    pending.push(response.json().then((body: Record<string, unknown>) => {
      entry.operationId = typeof body.id === 'string' ? body.id : undefined;
      entry.state = body.state;
      entry.outcome = body.outcome;
      entry.reasonCode = reasonCodeOf(body);
      entry.deleteSentAtUtc = body.deleteSentAtUtc;
    }, () => undefined));
  });
  return {
    entries,
    settled: () => Promise.race([Promise.allSettled(pending), delay(2_000)]),
  };
}

type ToastWindow = Window & { __pfE2eToasts?: Array<{ atUtc: string; text: string }> };

/**
 * Sonner toasts disappear within seconds, long before a 15 s assertion fails, so record each
 * distinct toast text as it renders. The confirm error toast carries the client-side cause.
 */
async function recordToasts(page: Page) {
  await page.evaluate(() => {
    const target = window as ToastWindow;
    const seen = new Set<string>();
    target.__pfE2eToasts = [];
    new MutationObserver(() => {
      for (const toast of document.querySelectorAll('[data-sonner-toast]')) {
        const text = (toast.textContent ?? '').trim();
        if (text && !seen.has(text)) {
          seen.add(text);
          target.__pfE2eToasts!.push({ atUtc: new Date().toISOString(), text });
        }
      }
    }).observe(document.body, { childList: true, subtree: true, characterData: true });
  }).catch(() => undefined);
}

/**
 * Counts DELETE requests reaching the Ready emulator's file API. Each matching request consumes one
 * use of a non-repeating 1 ms latency rule with a large budget; the emulator reset in afterEach
 * clears the rule. The 1 ms delay does not change delete semantics.
 */
async function installDeleteCounter(request: APIRequestContext) {
  return probe(() => request.post(`${getMoonrakerEmulatorUrl('ready')}/__emulator/rules`, {
    data: {
      target: 'Http', effect: 'Latency', latencyMs: 1, method: 'DELETE',
      pathContains: '/server/files/gcodes/', repeating: false, remainingUses: DELETE_COUNTER_USES,
    },
    timeout: PROBE_TIMEOUT_MS,
  }));
}

async function readDeleteCount(request: APIRequestContext, counter: Record<string, unknown>) {
  const ruleId = (counter.body as { id?: unknown } | undefined)?.id;
  if (typeof ruleId !== 'string') {
    return { count: null, reason: 'counter rule was not installed', install: counter };
  }
  const rules = await probe(() =>
    request.get(`${getMoonrakerEmulatorUrl('ready')}/__emulator/rules`, { timeout: PROBE_TIMEOUT_MS }));
  const rule = Array.isArray(rules.body)
    ? (rules.body as Array<{ id?: string; remainingUses?: number }>).find(candidate => candidate.id === ruleId)
    : undefined;
  // The emulator applies only the oldest matching rule, so list them all to show whether
  // another rule could have absorbed a DELETE before the counter saw it.
  return rule && typeof rule.remainingUses === 'number'
    ? { count: DELETE_COUNTER_USES - rule.remainingUses, rules: rules.body }
    : { count: null, reason: 'counter rule no longer listed', rules: rules.body ?? rules.error ?? null };
}

/**
 * #3911: on a failed confirm, before fixture cleanup, records the confirm HTTP status and
 * reasonCode, the durable operation (including deleteSentAtUtc) and the emulator DELETE count.
 */
async function captureDeleteConfirmFailure(
  page: Page, request: APIRequestContext, testInfo: TestInfo, operation: Locator,
  traffic: ReturnType<typeof recordDeleteOperationTraffic>, counter: Record<string, unknown>,
  failure: unknown,
) {
  const name = 'issue-3911-delete-confirm-failure';
  const capturedAt = Date.now();
  await traffic.settled();
  const isConfirm = (entry: DeleteOperationTraffic) => entry.method === 'POST' && entry.path.endsWith('/confirm');
  const confirmRequest = traffic.entries.find(entry => entry.event === 'request' && isConfirm(entry));
  const confirmResponse = traffic.entries.find(entry => entry.event === 'response' && isConfirm(entry));
  const confirmFailure = traffic.entries.find(entry => entry.event === 'requestfailed' && isConfirm(entry));
  const confirm = {
    sent: !!confirmRequest,
    sentAtUtc: confirmRequest?.atUtc ?? null,
    status: confirmResponse?.status ?? null,
    reasonCode: confirmResponse?.reasonCode ?? null,
    respondedAtUtc: confirmResponse?.atUtc ?? null,
    transportError: confirmFailure?.errorText ?? null,
  };
  console.warn(`[${name}] confirm ${JSON.stringify({ failure: errorText(failure), confirm })}`);
  const toasts = await within(
    page.evaluate(() => (window as ToastWindow).__pfE2eToasts ?? null), PROBE_TIMEOUT_MS, null);
  console.warn(`[${name}] toasts ${JSON.stringify(toasts)}`);
  const operationId = confirmRequest?.path.split('/').at(-2)
    ?? traffic.entries.find(entry => entry.operationId)?.operationId;
  const token = await within(getStoredAuthToken(page), PROBE_TIMEOUT_MS, undefined);
  const durable = operationId && token
    ? await probe(() => page.request.get(`${API_BASE_URL}/api/printer-file-index/delete-operations/${operationId}`,
      { headers: { Authorization: `Bearer ${token}` }, timeout: PROBE_TIMEOUT_MS }))
    : { error: operationId ? 'no stored auth token' : 'no delete operation id was observed' };
  if (durable.body && typeof durable.body === 'object') {
    delete (durable.body as Record<string, unknown>).confirmationBinding;
  }
  const deleteCount = await readDeleteCount(request, counter);
  const files = await probe(() => request.get(
    `${getMoonrakerEmulatorUrl('ready')}/server/files/list?root=gcodes`, { timeout: PROBE_TIMEOUT_MS }));
  const paths = Array.isArray((files.body as { result?: unknown } | undefined)?.result)
    ? ((files.body as { result: Array<{ path: string }> }).result).map(file => file.path)
    : null;
  await recordDiagnostic(testInfo, name, {
    issue: 3911,
    failure: errorText(failure),
    capturedAtUtc: new Date(capturedAt).toISOString(),
    confirm,
    toasts,
    operationId: operationId ?? null,
    durableOperation: durable,
    emulatorDeleteRequests: deleteCount,
    emulatorGcodePaths: paths ?? { status: files.status ?? null, error: files.error ?? null },
    renderedOperation: await operation.innerText({ timeout: 2_000 }).catch(() => null),
    deleteOperationTraffic: traffic.entries,
  });
}

async function openFileCatalog(page: Page, printerId: string, request?: APIRequestContext, testInfo?: TestInfo) {
  const token = await getStoredAuthToken(page);
  expect(token, 'The printer-file catalog requires an authenticated administrator').toBeTruthy();
  const refresh = await page.request.post(
    `${API_BASE_URL}/api/printer-files/printers/${printerId}/refresh?force=true`,
    { headers: { Authorization: `Bearer ${token}` } },
  );
  if (!refresh.ok()) {
    const refusedAt = Date.now();
    const text = await refresh.text();
    let body: unknown = text;
    try {
      body = JSON.parse(text);
    } catch {
      // Keep the raw text when the body is not JSON.
    }
    if (refresh.status() === 409 && reasonCodeOf(body) === CONFIRMED_IDLE_REFUSAL && request && testInfo) {
      await captureSafely(testInfo, 'issue-4345-confirmed-idle-refusal', () =>
        captureConfirmedIdleRefusal(page, request, testInfo, printerId, token!, refusedAt, body));
    }
    expect(refresh.ok(), `Printer-file scan returned ${refresh.status()}: ${text}`).toBe(true);
  }
  await page.evaluate(() => localStorage.setItem('printfarmer-printer-files-viewmode', 'explorer'));
  await page.goto(`/files?source=printers&printer=${printerId}`);
  const catalog = page.getByRole('region', { name: 'On printers', exact: true });
  await expect(catalog.getByRole('table', { name: 'Files on printers' })).toBeVisible();
  return catalog;
}

/**
 * Printer Files E2E Tests — Moonraker emulator-backed.
 *
 * `benchy.gcode` is confirmed (see `fixtures/moonraker.ts`) to be the one
 * live virtual file seeded on every scenario printer — `calibration_cube.gcode`
 * only appears as a history entry's filename, not a live file, so it is not
 * asserted here. These tests assert the real file list content and the
 * delete flow — a missing file, a missing action button, or a silently
 * accepted empty list all fail the test rather than falling back to "some
 * files or an empty state".
 */

test.describe('Printer Files — Moonraker', () => {
  test.describe.configure({ mode: 'serial' });

  test.beforeEach(async ({ page, request }) => {
    await createMoonrakerControl(request).resetAll();
    emulatorResetAt = Date.now();
    await deleteScratchGcodeFile(request, 'ready', SORT_SCRATCH_FILE, true);
    await deleteScratchGcodeFile(request, 'ready', DELETE_SCRATCH_FILE, true);
    await page.goto('/printers');
    await expect(getPrinterCardByName(page, MOONRAKER_PRINTERS.ready)).toBeVisible({ timeout: 15_000 });
    await dismissTourIfVisible(page);
  });

  test.afterEach(async ({ request }) => {
    await deleteScratchGcodeFile(request, 'ready', SORT_SCRATCH_FILE, true);
    await deleteScratchGcodeFile(request, 'ready', DELETE_SCRATCH_FILE, true);
    await createMoonrakerControl(request).resetAll();
  });

  test('lists benchy.gcode with legacy read actions and catalog-only deletion', async ({ page }) => {
    const filesDialog = await openPrinterFiles(page, MOONRAKER_PRINTERS.ready);

    const row = getPrinterFileRow(filesDialog, MOONRAKER_FILES.benchy);
    await expect(row, `expected seeded file "${MOONRAKER_FILES.benchy}" to be listed`).toBeVisible();
    await expect(row.getByRole('button', { name: 'Queue for printing' })).toBeEnabled();
    await expect(row.getByRole('button', { name: 'Download file' })).toBeEnabled();
    await expect(row.getByRole('button', { name: 'Delete requires the printer-file catalog' })).toBeDisabled();
  });

  test('downloads seeded G-code through both the legacy and authoritative catalog endpoints', async ({ page, request, moonrakerSeedReady }, testInfo) => {
    const filesDialog = await openPrinterFiles(page, MOONRAKER_PRINTERS.ready);
    const row = getPrinterFileRow(filesDialog, MOONRAKER_FILES.benchy);

    const [response, download] = await Promise.all([
      page.waitForResponse((candidate) =>
        candidate.request().method() === 'GET'
        && candidate.url().includes('/files/download?filename=benchy.gcode')),
      page.waitForEvent('download'),
      row.getByRole('button', { name: 'Download file' }).click(),
    ]);

    expect(response.status()).toBe(200);
    expect((await response.body()).toString('utf8')).toContain(
      '; generated by the PrintFarmer Moonraker emulator',
    );
    expect(download.suggestedFilename()).toBe(MOONRAKER_FILES.benchy);

    const printer = moonrakerSeedReady.get(MOONRAKER_PRINTERS.ready)!;
    const catalog = await openFileCatalog(page, printer.id, request, testInfo);
    const catalogRow = catalog.getByRole('row').filter({ hasText: MOONRAKER_FILES.benchy });
    const [catalogResponse, catalogDownload] = await Promise.all([
      page.waitForResponse(candidate =>
        candidate.request().method() === 'GET'
        && new URL(candidate.url()).pathname.startsWith('/api/printer-files/')
        && new URL(candidate.url()).pathname.endsWith('/download')),
      page.waitForEvent('download'),
      catalogRow.getByRole('button', { name: 'Download', exact: true }).click(),
    ]);
    expect(catalogResponse.status()).toBe(200);
    expect((await catalogResponse.body()).toString('utf8')).toContain(
      '; generated by the PrintFarmer Moonraker emulator',
    );
    expect(catalogDownload.suggestedFilename()).toBe(MOONRAKER_FILES.benchy);
  });

  test('sorting toggles the visible file order once a second file exists', async ({ page, request }) => {
    // The seed only guarantees one live file; upload a throwaway second file
    // (never touching the guaranteed benchy.gcode) so sort order is actually
    // observable, then clean it up.
    await uploadScratchGcodeFile(request, 'ready', SORT_SCRATCH_FILE);

    const filesDialog = await openPrinterFiles(page, MOONRAKER_PRINTERS.ready);
    const rowLocator = filesDialog.locator('div.group');
    await expect(rowLocator).toHaveCount(2);

    const initialOrder = await rowLocator.allTextContents();
    await filesDialog.getByRole('button', { name: 'Sort direction: ascending', exact: true }).click();
    await expect(filesDialog.getByRole('button', { name: 'Sort direction: descending', exact: true })).toBeVisible();
    await expect.poll(() => rowLocator.allTextContents()).toEqual([...initialOrder].reverse());

    await deleteScratchGcodeFile(request, 'ready', SORT_SCRATCH_FILE);
  });

  test('copies benchy twice and updates each recent operation without reloading', async ({ page, request, moonrakerSeedReady }, testInfo) => {
    test.setTimeout(60_000);
    const printer = moonrakerSeedReady.get(MOONRAKER_PRINTERS.ready)!;
    const catalog = await openFileCatalog(page, printer.id, request, testInfo);
    const row = catalog.getByRole('row').filter({ hasText: MOONRAKER_FILES.benchy });
    const operation = catalog.getByRole('region', { name: 'Copy operation', exact: true });
    const selector = catalog.getByRole('combobox', { name: 'Resume a recent Copy or Queue operation' });
    const assetLink = operation.getByRole('link');
    let firstCopy: { id: string; asset: string } | undefined;

    for (let attempt = 0; attempt < 2; attempt++) {
      await row.getByRole('button', { name: 'Copy to local library', exact: true }).click();
      const dialog = page.getByRole('dialog', { name: 'Copy into local library' });
      await dialog.getByRole('button', { name: 'Copy locally', exact: true }).click();
      await expect.poll(() => {
        const id = new URL(page.url()).searchParams.get('operation');
        return !!id && id !== firstCopy?.id;
      }).toBe(true);
      const operationId = new URL(page.url()).searchParams.get('operation')!;
      await expect(operation.getByRole('status')).toContainText('LocalReady', { timeout: 15_000 });
      await expect(selector).toHaveValue(operationId);
      await expect(selector.locator('option:checked')).toHaveText(`Copy · LocalReady · ${operationId}`, { timeout: 5_000 });
      const href = await assetLink.getAttribute('href');
      expect(href).toMatch(/^\/files\?type=gcode&file=.+/);
      if (firstCopy) {
        expect(href).toBe(firstCopy.asset);
      } else {
        firstCopy = { id: operationId, asset: href! };
      }
    }
    await selector.scrollIntoViewIfNeeded();
    await testInfo.attach('repeat-copy-selector', { body: await page.screenshot(), contentType: 'image/png' });
  });

  test('can delete an uploaded file without touching the guaranteed benchy.gcode seed file', async ({ page, request, moonrakerSeedReady }, testInfo) => {
    // Delete an uploaded scratch file so the assertion exercises mutation
    // without removing the canonical benchy fixture during the test.
    await uploadScratchGcodeFile(request, 'ready', DELETE_SCRATCH_FILE);

    const printer = moonrakerSeedReady.get(MOONRAKER_PRINTERS.ready)!;
    const catalog = await openFileCatalog(page, printer.id, request, testInfo);
    const deleteTraffic = recordDeleteOperationTraffic(page);
    await recordToasts(page);
    const row = catalog.getByRole('row').filter({ hasText: DELETE_SCRATCH_FILE });
    await expect(row).toBeVisible();
    await row.getByRole('button', { name: 'Delete from printer' }).click();

    const confirmDialog = page.getByRole('dialog', { name: 'Prepare remote delete' });
    await expect(confirmDialog).toBeVisible();
    await expect(confirmDialog).toContainText(DELETE_SCRATCH_FILE);
    await confirmDialog.getByRole('button', { name: 'Review exact delete' }).click();
    const operation = catalog.getByRole('region', { name: 'Remote delete - exact source only' });
    await expect(operation).toContainText(DELETE_SCRATCH_FILE);
    const confirm = operation.getByRole('button', { name: 'Confirm irreversible delete' });
    await expect(confirm).toBeDisabled();
    await operation.getByLabel('I accept irreversible deletion of this exact source without an automatic backup').check();
    await operation.getByLabel('I accept the current-path replacement race for this exact delete').check();
    await expect(confirm).toBeEnabled();
    const deleteCounter = await installDeleteCounter(request);
    try {
      await confirm.click();
      await expect(operation).toContainText('Deleted - Acknowledged', { timeout: 15_000 });
    } catch (failure) {
      await captureSafely(testInfo, 'issue-3911-delete-confirm-failure', () =>
        captureDeleteConfirmFailure(page, request, testInfo, operation, deleteTraffic, deleteCounter, failure));
      throw failure;
    }

    const files = await request.get(`${getMoonrakerEmulatorUrl('ready')}/server/files/list?root=gcodes`);
    expect(files.ok()).toBe(true);
    const payload = await files.json() as { result: Array<{ path: string }> };
    expect(payload.result.map(file => file.path)).not.toContain(DELETE_SCRATCH_FILE);
    expect(payload.result.map(file => file.path)).toContain(MOONRAKER_FILES.benchy);
    await expect(catalog.getByRole('row').filter({ hasText: MOONRAKER_FILES.benchy })).toBeVisible();
  });
});
