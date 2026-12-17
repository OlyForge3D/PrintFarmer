import { expect, test } from '@playwright/test';
import { mountRoutedToolbarPage } from './fixtures/toolbar-routed';
import { tracerRouteSeeds } from './fixtures/toolbar-routes-tracer';

test.use({ serviceWorkers: 'block' });

test('History reuses an ambiguous intent after reload, then allows a separately confirmed copy', async ({ page }, testInfo) => {
  const path = '/api/job-queue/history-1/rerun-from-history';
  const historyPath = '/api/job-queue-analytics/history';
  const completedJob = {
    id: 'history-1', jobName: 'Completed bracket', printerName: 'Printer Alpha',
    status: 'Completed', completionPercentage: 100, actualPrintTimeSeconds: 3600,
    startedAtUtc: '2026-10-30T12:00:00Z', completedAtUtc: '2026-10-30T13:00:00Z',
  };
  const selection = { fileVersion: 'reviewed-file', printerVersion: 'reviewed-printer' };
  const payloads: Array<typeof selection & { intentId: string; actorId: string }> = [];
  const copies = new Map<string, string>();
  const requests = await mountRoutedToolbarPage(page, '/printQueue/history', tracerRouteSeeds, async () => {
    await page.route(`**${historyPath}?*`, route => route.fulfill({
      json: {
        totalCount: 1,
        entries: [{
          ...completedJob,
          rerunIdentity: { ...selection, printerVersion: payloads.length ? 'refreshed-token' : selection.printerVersion },
        }],
      },
    }));
    await page.route(`**${path}`, async route => {
      expect(route.request().method()).toBe('POST');
      const request = route.request().postDataJSON();
      payloads.push(request);
      const replayed = copies.has(request.intentId);
      if (!replayed) copies.set(request.intentId, `copy-${copies.size + 1}`);
      if (payloads.length === 1) {
        await route.abort();
      } else {
        await route.fulfill({ json: { id: copies.get(request.intentId), ...(replayed ? { replayedExistingCopy: true } : {}) } });
      }
    });
  });

  const rerun = page.getByRole('button', { name: /^(Rerun|Rerun Completed bracket)$/ });
  const confirm = async (capture = false) => {
    await rerun.click();
    const dialog = page.getByRole('dialog');
    await expect(dialog).toBeVisible();
    if (capture) {
      await page.screenshot({ path: testInfo.outputPath('history-rerun-confirmation.png'), animations: 'disabled' });
    }
    await dialog.getByRole('button', { name: 'Rerun Job', exact: true }).click();
  };
  const confirmAndWaitForRefresh = () => Promise.all([
    page.waitForRequest(request => new URL(request.url()).pathname === '/api/job-queue-analytics/stats'),
    confirm(),
  ]);
  await Promise.all([page.waitForEvent('requestfailed', { predicate: request =>
    new URL(request.url()).pathname === path,
  }), confirm(true)]);
  await page.reload();
  await expect(rerun).toBeVisible();
  await confirmAndWaitForRefresh();
  expect(payloads).toEqual([
    { ...selection, actorId: expect.any(String), intentId: expect.stringMatching(/^[0-9a-f-]{36}$/) },
    payloads[0],
  ]);
  expect(copies.size).toBe(1);
  await expect(page.getByText('This rerun was already queued by an earlier attempt. No new copy was added.')).toBeVisible();
  await page.screenshot({ path: testInfo.outputPath('history-rerun-recovered.png'), animations: 'disabled' });

  // The fixture freezes time; a later confirmation begins after the earlier answer settled.
  await page.clock.setFixedTime(new Date('2026-10-30T14:01:00Z'));
  await confirmAndWaitForRefresh();
  expect(payloads[2]).toEqual({
    ...selection,
    printerVersion: 'refreshed-token',
    actorId: payloads[0].actorId,
    intentId: expect.stringMatching(/^[0-9a-f-]{36}$/),
  });
  expect(payloads[2].intentId).not.toBe(payloads[0].intentId);
  expect(copies.size).toBe(2);
  expect(requests.writes).toEqual([]);
  expect(requests.external).toEqual([]);
});

test('Concurrent History confirmations in two tabs share one intent', async ({ context }) => {
  const path = '/api/job-queue/history-1/rerun-from-history';
  const selection = { fileVersion: 'reviewed-file', printerVersion: 'reviewed-printer' };
  const payloads: Array<typeof selection & { intentId: string; actorId: string }> = [];
  let release!: () => void;
  const held = new Promise<void>(resolve => { release = resolve; });
  const open = async () => {
    const tab = await context.newPage();
    const requests = await mountRoutedToolbarPage(tab, '/printQueue/history', tracerRouteSeeds, async () => {
      await tab.route('**/api/job-queue-analytics/history?*', route => route.fulfill({
        json: {
          totalCount: 1,
          entries: [{
            id: 'history-1', jobName: 'Completed bracket', printerName: 'Printer Alpha',
            status: 'Completed', completionPercentage: 100, actualPrintTimeSeconds: 3600,
            startedAtUtc: '2026-10-30T12:00:00Z', completedAtUtc: '2026-10-30T13:00:00Z',
            rerunIdentity: selection,
          }],
        },
      }));
      await tab.route(`**${path}`, async route => {
        payloads.push(route.request().postDataJSON());
        // Hold both responses until each tab has sent its request.
        await held;
        await route.fulfill({ json: { id: 'copy-1' } });
      });
    });
    return { tab, requests };
  };
  const tabs = [await open(), await open()];

  await Promise.all(tabs.map(async ({ tab }) => {
    await tab.getByRole('button', { name: /^(Rerun|Rerun Completed bracket)$/ }).click();
    await tab.getByRole('dialog').getByRole('button', { name: 'Rerun Job', exact: true }).click();
  }));
  await expect.poll(() => payloads.length).toBe(2);
  release();

  expect(payloads[1]).toEqual(payloads[0]);
  expect(payloads[0]).toEqual({
    ...selection, actorId: expect.any(String), intentId: expect.stringMatching(/^[0-9a-f-]{36}$/),
  });
  for (const { requests } of tabs) {
    expect(requests.writes).toEqual([]);
    expect(requests.external).toEqual([]);
  }
});
