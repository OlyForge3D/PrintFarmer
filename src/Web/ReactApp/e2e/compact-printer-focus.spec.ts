import { expect, test } from '@playwright/test';
import { compactFleet, mountCompactFleet } from './fixtures/compact-fleet';
import { installPrintersHub } from './fixtures/printers-hub';

const hideDevelopmentChrome = '.tsqd-parent-container { visibility: hidden !important; }';

test('Focus keeps adjacent gauge targets clear of the next reading while resizing', async ({ page }) => {
  const printer = compactFleet[0];
  const [nozzle, bed, chamber] = printer.sensors;
  const heaters = [
    ['extruder', 259, 260], ['extruder1', 233, 235], ['extruder2', 213, 215], ['extruder3', 198, 200],
    ['heater_bed', 109.9, 110],
  ] as const;
  const sensors = heaters.map(([id, current, target]) => ({
    ...(id === 'heater_bed' ? bed : nozzle), id, displayName: id,
    readings: [
      { quantity: 'Temperature', value: current, unit: 'Celsius' },
      { quantity: 'TargetTemperature', value: target, unit: 'Celsius' },
    ],
  }));
  let hub!: Awaited<ReturnType<typeof installPrintersHub>>;
  await mountCompactFleet(page, async () => { hub = await installPrintersHub(page); });
  await expect.poll(hub.isConnected).toBe(true);
  await page.getByRole('link', { name: `${printer.name}, Printing. Open printer` }).click();
  const temperatures = page.getByRole('region', { name: 'Temperatures', exact: true });
  await expect(temperatures).toBeVisible();
  hub.emit('printerupdated', {
    id: printer.id, isOnline: true, state: printer.state, activeExtruderId: 'extruder',
    sensors: [...sensors, chamber],
  });
  const readings = temperatures.locator('[data-temperature-state] > svg + span');
  await expect(readings).toHaveCount(6);
  await expect(readings.first()).toHaveText('259.0°/260.0');
  await expect(readings.nth(1)).toHaveText('233.0°/235.0');
  await page.evaluate(() => document.fonts.ready);

  for (const [width, columns] of [[390, 2], [320, 2], [1712, 3]]) {
    await page.setViewportSize({ width, height: 844 });
    expect(await temperatures.evaluate(section => section.scrollWidth <= section.clientWidth)).toBe(true);
    const boxes = await readings.evaluateAll(elements => elements.map(element => {
      const range = document.createRange();
      range.selectNodeContents(element);
      const { top, left, right } = range.getBoundingClientRect();
      return { top, left, right };
    }));
    for (const [index, box] of boxes.entries()) {
      const previous = boxes[index - 1];
      if (index % columns === 0) {
        if (previous) expect(box.top, `new row at ${width}px`).toBeGreaterThan(previous.top);
      } else {
        expect(box.top).toBeCloseTo(previous.top, 0);
        expect(box.left - previous.right, `gap before gauge ${index + 1} at ${width}px`).toBeGreaterThanOrEqual(8);
      }
    }
  }
});

test('a same-file rerun stays separate even when its intermediate frames are batched', async ({ page }) => {
  const printer = compactFleet[0];
  let hub!: Awaited<ReturnType<typeof installPrintersHub>>;
  const requests = await mountCompactFleet(page, async () => { hub = await installPrintersHub(page); });
  await expect.poll(hub.isConnected).toBe(true);
  await page.getByRole('link', { name: `${printer.name}, Printing. Open printer` }).click();
  const job = page.getByRole('region', { name: 'Job', exact: true });
  const model = page.getByRole('region', { name: 'Model preview' });
  await expect(model.getByRole('img', { name: /Model preview for/ })).toBeVisible();
  let previewFetches = 0;
  page.on('request', request => { if (request.url().includes('/current-job/thumbnail')) previewFetches++; });
  const send = (state: string) => hub.emit('printerupdated', { id: printer.id, isOnline: true, fileName: printer.fileName, state });
  send('Paused');
  await expect(page.getByRole('button', { name: 'Resume print', exact: true })).toBeVisible();
  await expect(job).toContainText('Layer 118/281');
  send('Printing');
  await expect(page.getByRole('button', { name: 'Pause print', exact: true })).toBeVisible();
  await expect(job.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '42');

  for (const state of ['Complete', 'Starting', 'Printing']) send(state);
  await expect(job).toContainText('Progress not reported');
  await expect(job).not.toContainText(/Layer|42%|ETA|left/);
  await expect(model.getByRole('img', { name: 'No model preview' })).toBeVisible();
  expect(previewFetches).toBe(0);
  expect(requests.writes).toEqual([]);
  expect(requests.external).toEqual([]);
  expect(requests.errors).toEqual([]);
});

for (const viewport of [{ width: 1712, height: 1008 }, { width: 390, height: 844 }]) {
  test(`Focus shows live PCL heaters and irregular history at ${viewport.width}px`, async ({ page }, info) => {
    await page.setViewportSize(viewport);
    const printer = compactFleet[0];
    const observedAt = printer.sensors[0].lastUpdated;
    const now = Date.parse(observedAt);
    const sampleTimesUtc = [83, 74, 64, 20, 13, 3].map(seconds => new Date(now - seconds * 1_000).toISOString());
    const multiTool = viewport.width === 390;
    const series = [
      { sensorId: 'extruder', displayName: multiTool ? 'Nozzle 1' : 'Nozzle', kind: 'Nozzle', temperatures: [204, 208, 211, 210, 213, 212], target: 215 },
      { sensorId: 'bed', displayName: 'Bed', kind: 'Bed', temperatures: [82, 85, 86, 88, 89, 88], target: 90 },
      { sensorId: 'chamber', displayName: 'Chamber', kind: 'Chamber', temperatures: [30, 32, 33, 39, 40, 42], target: 45 },
    ];
    if (multiTool) {
      series.push(
        { sensorId: 'extruder1', displayName: 'Nozzle 2', kind: 'Nozzle', temperatures: [24, 24, 25, 25, 24, 24], target: 0 },
        { sensorId: 'extruder2', displayName: 'Nozzle 3', kind: 'Nozzle', temperatures: [145, 148, 151, 147, 150, 151], target: 155 },
      );
    }
    let hub!: Awaited<ReturnType<typeof installPrintersHub>>;
    await mountCompactFleet(page, async () => { hub = await installPrintersHub(page); });
    await page.route(`**/api/printers/${printer.id}/temperature-history`, route => route.fulfill({ json: {
      latestSampleAtUtc: sampleTimesUtc.at(-1), sampleIntervalMilliseconds: 0,
      series: series.map(item => ({ ...item, sampleTimesUtc, targets: item.temperatures.map(() => item.target) })),
    } }));
    await expect.poll(hub.isConnected).toBe(true);
    await page.getByRole('link', { name: `${printer.name}, Printing. Open printer` }).click();
    hub.emit('printerupdated', {
      id: printer.id, isOnline: true, state: printer.state, activeExtruderId: 'extruder',
      sensors: series.map(item => ({
        id: item.sensorId, displayName: item.displayName, kind: item.kind, available: true, lastUpdated: observedAt,
        readings: [
          { quantity: 'Temperature', value: item.temperatures.at(-1), unit: 'Celsius' },
          { quantity: 'TargetTemperature', value: item.target, unit: 'Celsius' },
        ],
      })),
    });
    const gauges = page.getByRole('region', { name: 'Temperatures', exact: true });
    await expect(gauges.locator('[data-temperature-state="at"]')).toHaveCount(3);
    if (multiTool) {
      await expect(gauges.locator('[data-temperature-state="heating"]')).toContainText('151.0°/155.0');
    }
    await expect(gauges).toContainText('212.0°/215.0');
    await expect(gauges).toContainText('88.0°/90.0');
    for (const { sensorId } of series.filter(item => item.target > 0)) {
      const paths = page.locator(`[data-series="${sensorId}"] path`);
      await expect(paths).toHaveCount(2);
      await expect(paths.first()).toHaveAttribute('d', /^M.*C/);
    }
    await page.getByRole('button', { name: 'View recorded readings' }).click();
    await expect(page.getByRole('row').filter({ hasText: multiTool ? 'T0' : 'Hotend' }).first()).toBeVisible();
    await expect(page.getByRole('row').filter({ hasText: 'Bed' }).first()).toBeVisible();
    await page.getByRole('button', { name: 'Hide recorded readings' }).click();
    const history = page.getByRole('region', { name: 'Temperature history', exact: true });
    for (const [name, region] of [['gauges', gauges], ['chart', history]] as const) {
      const screenshot = info.outputPath(`focus-pcl-${name}-${viewport.width}.png`);
      await region.screenshot({ path: screenshot, style: hideDevelopmentChrome });
      await info.attach(`focus-pcl-${name}-${viewport.width}`, { path: screenshot, contentType: 'image/png' });
    }
    if (multiTool) {
      const legend = history.getByRole('list', { name: 'Chart legend' });
      await expect(legend.getByText('T2', { exact: true })).toBeVisible();
      await expect(legend.locator('[data-swatch="extruder2"] path')).toHaveAttribute('stroke-dasharray', '8 13');
      await expect(legend.locator('[data-swatch="bed"] path')).toHaveAttribute('stroke-dasharray', '9 5');
      const path = info.outputPath('focus-pcl-chart-390-no-hue.png');
      await history.screenshot({
        path,
        style: `${hideDevelopmentChrome} [data-series], [data-swatch] { color: var(--pf-text-secondary) !important; }`,
      });
      await info.attach('focus-pcl-chart-390-no-hue', { path, contentType: 'image/png' });
    }
  });

  test(`Focus omits the unsupported Emergency Stop note at ${viewport.width}px`, async ({ page }, info) => {
    await page.setViewportSize(viewport);
    const requests = await mountCompactFleet(page);
    const printer = compactFleet[0];
    await page.route('**/api/printers/backend-capabilities', route => route.fulfill({ json: compactFleet.map(item => ({
      printerId: item.id, supportsControlOperations: true, supportsHistory: true, supportsFileList: true,
      supportsEmergencyStop: false,
    })) }));
    await page.reload();
    await page.getByRole('link', { name: `${printer.name}, Printing. Open printer` }).click();
    await expect(page.getByRole('heading', { name: printer.name, exact: true })).toBeVisible();
    const controls = page.getByRole('group', { name: 'Primary printer controls' });
    await expect(controls.getByRole('button', { name: 'Emergency Stop', exact: true })).toHaveCount(0);
    await expect(controls.getByRole('button', { name: 'Cancel print…' })).toBeVisible();
    await expect(page.getByText(/no emergency stop|power switch/i)).toHaveCount(0);
    await expect(page.locator('.tsqd-parent-container')).toHaveCount(1);
    await page.addStyleTag({ content: hideDevelopmentChrome });
    const menuButton = page.getByRole('button', { name: `More actions for ${printer.name}` });
    const menu = page.getByRole('menu', { name: `Actions for ${printer.name}` });
    await menuButton.click();
    await expect(menu).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(menu).toHaveCount(0);
    const screenshot = info.outputPath(`focus-unsupported-stop-${viewport.width}.png`);
    await page.screenshot({ path: screenshot, fullPage: true, style: hideDevelopmentChrome });
    await info.attach(`focus-unsupported-stop-${viewport.width}`, { path: screenshot, contentType: 'image/png' });
    expect(requests.errors).toEqual([]);
    expect(requests.external).toEqual([]);
    expect(requests.writes).toEqual([]);
  });

  test(`Detailed card and details sidebar omit the unsupported Emergency Stop note at ${viewport.width}px`, async ({ page }, info) => {
    await page.setViewportSize(viewport);
    const requests = await mountCompactFleet(page);
    const printer = compactFleet[0];
    await page.route('**/api/printers/backend-capabilities', route => route.fulfill({ json: compactFleet.map(item => ({
      printerId: item.id, supportsControlOperations: true, supportsHistory: true, supportsFileList: true,
      supportsEmergencyStop: false,
    })) }));
    await page.goto('/printers?view=detailed');

    const card = page.locator('article.pf-detailed-printer-card').filter({ hasText: printer.name }).first();
    await expect(card).toBeVisible();
    await expect(card.getByText(/no emergency stop|power switch/i)).toHaveCount(0);
    await expect(card.getByRole('button', { name: 'Emergency Stop', exact: true })).toHaveCount(0);
    const cardScreenshot = info.outputPath(`detailed-card-unsupported-stop-${viewport.width}.png`);
    await card.screenshot({ path: cardScreenshot, style: hideDevelopmentChrome });
    await info.attach(`detailed-card-unsupported-stop-${viewport.width}`, {
      path: cardScreenshot, contentType: 'image/png',
    });

    await page.goto('/printers?view=table');
    await page.getByRole('button', { name: `Open details for ${printer.name}` }).click();
    const sidebar = page.getByRole('complementary', { name: `${printer.name} details` });
    await expect(sidebar).toBeVisible();
    await expect(sidebar.getByText(/no emergency stop|power switch/i)).toHaveCount(0);
    await expect(sidebar.getByRole('button', { name: 'Emergency Stop', exact: true })).toHaveCount(0);
    const sidebarScreenshot = info.outputPath(`details-sidebar-unsupported-stop-${viewport.width}.png`);
    await sidebar.screenshot({ path: sidebarScreenshot, style: hideDevelopmentChrome });
    await info.attach(`details-sidebar-unsupported-stop-${viewport.width}`, {
      path: sidebarScreenshot, contentType: 'image/png',
    });

    expect(requests.errors).toEqual([]);
    expect(requests.external).toEqual([]);
    expect(requests.writes).toEqual([]);
  });

  test(`compact fleet and Focus at ${viewport.width}px`, async ({ page }, info) => {
    await page.setViewportSize(viewport);
    const requests = await mountCompactFleet(page);
    const cards = page.locator('article[data-card-state]');
    await expect(cards).toHaveCount(compactFleet.length);
    await expect(cards.filter({ hasText: 'Rack A-03' })).toHaveAttribute('data-card-state', 'pending-ready');
    const heights = new Map(await cards.evaluateAll(elements => elements.map(el => [
      el.querySelector('[data-focus-link-for]')!.getAttribute('data-focus-link-for')!, el.getBoundingClientRect().height,
    ] as const)));
    // Only the multi-tool fixture grows for its row of extra nozzle gauges; every single-tool card stays compact.
    expect(heights.get(compactFleet[0].id)).toBe(364);
    heights.delete(compactFleet[0].id);
    expect([...new Set(heights.values())]).toEqual([292]);
    const card = cards.filter({ hasText: compactFleet[0].name });
    await expect(card.getByRole('img', { name: /Model preview for/ })).toBeVisible();
    await expect(card).toContainText('Layer 118/281 · 42%');
    const name = card.getByTitle(compactFleet[0].name, { exact: true });
    expect(await name.evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBe(true);
    const extraNozzles = card.getByRole('group', { name: 'Additional nozzle readings' });
    const extraGauge = extraNozzles.getByTestId('temperature-gauge-other-nozzle');
    await expect(extraGauge).toHaveCount(1);
    await expect(extraGauge).toBeVisible();
    await expect(extraGauge).toContainText('Tool 1');
    // The extra row stays inside the card and does not need to scroll for a single additional tool.
    expect(await extraNozzles.evaluate(row => {
      const article = row.closest('article')!.getBoundingClientRect();
      const box = row.getBoundingClientRect();
      return row.scrollWidth <= row.clientWidth + 1 && box.left >= article.left && box.right <= article.right && box.bottom <= article.bottom;
    })).toBe(true);
    await expect(extraNozzles).not.toHaveAttribute('tabindex');
    await expect(card.getByText('Nozzle · active', { exact: true })).toBeVisible();
    const updateIcon = card.getByRole('button', { name: `Review catalog update for ${compactFleet[0].name}` });
    await expect(updateIcon).toBeVisible();
    await expect(updateIcon).toHaveAttribute('title', 'Catalog update available');
    await expect(page.getByRole('menu')).toHaveCount(0);
    await page.screenshot({ path: info.outputPath(`fleet-${viewport.width}.png`), style: hideDevelopmentChrome });
    await card.screenshot({ path: info.outputPath(`card-${viewport.width}.png`), style: hideDevelopmentChrome });
    await updateIcon.click();
    const catalogDialog = page.getByRole('dialog', { name: 'Review catalog update' });
    await expect(catalogDialog.getByRole('button', { name: 'Save choices' })).toBeDisabled();
    await expect(catalogDialog.getByRole('button', { name: 'Use template' })).toHaveAttribute('aria-pressed', 'false');
    await catalogDialog.getByRole('button', { name: 'Cancel' }).click();
    await card.getByRole('button', { name: 'Show camera preview' }).click();
    await expect(card).toContainText('Layer 118/281 · 42%');
    // The camera replaces the gauges, extra nozzles included, so the multi-tool card returns to the compact height.
    await expect(card.getByRole('group', { name: 'Additional nozzle readings' })).toHaveCount(0);
    await expect(card.getByTestId('temperature-gauge-other-nozzle')).toHaveCount(0);
    await expect(card.getByRole('button', { name: 'Maximize camera' })).toBeVisible();
    expect((await card.boundingBox())!.height).toBe(292);
    await card.screenshot({ path: info.outputPath(`camera-${viewport.width}.png`), style: hideDevelopmentChrome });
    await card.getByRole('button', { name: 'Hide camera preview' }).click();
    const link = card.getByRole('link', { name: /Open printer/ });
    await link.focus();
    await page.keyboard.press('Enter');
    await expect(page).toHaveURL(new RegExp(`/printers/${compactFleet[0].id}/focus$`));
    await expect(page.getByRole('heading', { name: compactFleet[0].name, exact: true })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Emergency Stop', exact: true })).toBeInViewport();
    if (viewport.width >= 1024) await expect(page.getByRole('link', { name: 'Printers', exact: true }).filter({ visible: true }).first()).toHaveAttribute('aria-current', 'page');
    await expect(page.getByText('Layer 118/281', { exact: false }).first()).toBeVisible();
    await expect(page.getByRole('complementary', { name: /printer details/i })).toHaveCount(0);
    expect(await page.locator('main[data-main-content]').evaluate(main => main.scrollWidth <= main.clientWidth + 1)).toBe(true);
    await page.screenshot({ path: info.outputPath(`focus-${viewport.width}.png`), style: hideDevelopmentChrome });
    await page.goBack();
    await expect(link).toBeFocused();
    const recovery = cards.filter({ hasText: compactFleet[5].name });
    await expect(recovery.getByRole('button', { name: `Resolve ${compactFleet[5].name}` })).toBeVisible();
    await recovery.screenshot({ path: info.outputPath(`recovery-${viewport.width}.png`), style: hideDevelopmentChrome });
    expect(requests.errors).toEqual([]);
    expect(requests.external).toEqual([]);
    expect(requests.writes).toEqual([]);
  });

  test(`Focus can request Emergency Stop while Pause is unanswered at ${viewport.width}px`, async ({ page }, info) => {
    await page.setViewportSize(viewport);
    const requests = await mountCompactFleet(page);
    const printer = compactFleet[0];
    const commands: string[] = [];
    let acknowledgePause!: () => void;
    let acknowledgeStop!: () => void;
    const pauseReply = new Promise<void>(resolve => { acknowledgePause = resolve; });
    const stopReply = new Promise<void>(resolve => { acknowledgeStop = resolve; });
    for (const [command, reply] of [['pause', pauseReply], ['emergency-stop', stopReply]] as const) {
      await page.route(`**/api/printers/${printer.id}/${command}`, async route => {
        commands.push(`${route.request().method()} ${command}`);
        await reply;
        await route.fulfill({ json: { success: true } });
      });
    }
    await page.getByRole('link', { name: `${printer.name}, Printing. Open printer` }).click();
    const pause = page.getByRole('button', { name: 'Pause print', exact: true });
    const stop = page.getByRole('button', { name: 'Emergency Stop', exact: true });
    try {
      await pause.click();
      await expect.poll(() => commands).toEqual(['POST pause']);
      await expect(pause).toBeDisabled();
      await expect(stop).toBeEnabled();
      await page.screenshot({ path: info.outputPath(`focus-pause-pending-${viewport.width}.png`), style: hideDevelopmentChrome });
      await stop.click();
      await expect.poll(() => commands).toEqual(['POST pause', 'POST emergency-stop']);
      await expect(stop).toBeDisabled();
      await expect(pause).toBeDisabled();
    } finally {
      acknowledgeStop();
      acknowledgePause();
    }
    await expect(pause).toBeEnabled();
    expect(commands).toEqual(['POST pause', 'POST emergency-stop']);
    expect(requests.errors).toEqual([]);
    expect(requests.external).toEqual([]);
    expect(requests.writes).toEqual([]); // Only the two intercepted fixture commands above.
  });
}
