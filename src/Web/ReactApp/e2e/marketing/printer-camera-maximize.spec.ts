import { createHash } from 'node:crypto';
import { createServer } from 'node:http';
import type { AddressInfo } from 'node:net';
import { mdiArrowCollapse, mdiArrowExpand } from '@mdi/js';
import { expect, test } from '@playwright/test';
import type { Browser, BrowserContext, Locator, Page, WebSocketRoute } from '@playwright/test';
import { isolateCapture, printers } from './fixtures';

/**
 * Mocked evidence for the printer camera Maximize / Restore control.
 *
 * Every frame is synthetic and served from a local mock origin (an MJPEG endpoint plus a polled
 * snapshot route), so no real camera, printer or deployment is involved. Each frame carries four
 * coloured corner markers so cropping and rotation are checked on rendered pixels, not only on
 * element geometry. Screenshots land in the test output directory.
 */

const marker = { size: 48, inset: 8 } as const;
const markerCenter = marker.inset + marker.size / 2;
const markerColors = {
  red: [229, 57, 53],
  green: [67, 160, 71],
  blue: [30, 136, 229],
  yellow: [253, 216, 53],
} as const;
type MarkerColor = keyof typeof markerColors;

// Marker seen at the visual top-left, top-right, bottom-right, bottom-left after a clockwise turn.
const markersByRotation: Record<number, readonly [MarkerColor, MarkerColor, MarkerColor, MarkerColor]> = {
  0: ['red', 'green', 'yellow', 'blue'],
  90: ['blue', 'red', 'green', 'yellow'],
  180: ['yellow', 'blue', 'red', 'green'],
  270: ['green', 'yellow', 'blue', 'red'],
};

interface FrameSize {
  width: number;
  height: number;
}

const streamSize: FrameSize = { width: 640, height: 360 };
const snapshotSize: FrameSize = { width: 640, height: 480 };

async function renderFrames(browser: Browser, { width, height }: FrameSize, count: number): Promise<Buffer[]> {
  const context = await browser.newContext();
  try {
    const page = await context.newPage();
    const encoded = await page.evaluate(({ width, height, count, marker }) => {
      return Array.from({ length: count }, (_, index) => {
        const canvas = document.createElement('canvas');
        canvas.width = width;
        canvas.height = height;
        const g = canvas.getContext('2d')!;
        g.fillStyle = `hsl(${(index * 47 + 200) % 360} 35% 22%)`;
        g.fillRect(0, 0, width, height);
        g.strokeStyle = 'rgba(255,255,255,0.18)';
        g.lineWidth = 1;
        for (let x = 0; x <= width; x += 40) { g.beginPath(); g.moveTo(x, 0); g.lineTo(x, height); g.stroke(); }
        for (let y = 0; y <= height; y += 40) { g.beginPath(); g.moveTo(0, y); g.lineTo(width, y); g.stroke(); }
        g.strokeStyle = '#ffffff';
        g.lineWidth = 4;
        g.strokeRect(2, 2, width - 4, height - 4);
        const markers: Array<[string, number, number]> = [
          ['#e53935', marker.inset, marker.inset],
          ['#43a047', width - marker.inset - marker.size, marker.inset],
          ['#1e88e5', marker.inset, height - marker.inset - marker.size],
          ['#fdd835', width - marker.inset - marker.size, height - marker.inset - marker.size],
        ];
        for (const [color, x, y] of markers) { g.fillStyle = color; g.fillRect(x, y, marker.size, marker.size); }
        g.fillStyle = '#ffffff';
        g.beginPath();
        g.moveTo(width / 2, 14);
        g.lineTo(width / 2 - 16, 44);
        g.lineTo(width / 2 + 16, 44);
        g.closePath();
        g.fill();
        g.textAlign = 'center';
        g.font = 'bold 34px sans-serif';
        g.fillText('MOCK CAMERA', width / 2, height / 2 - 6);
        g.font = '22px sans-serif';
        g.fillText(`synthetic frame ${index + 1} of ${count}`, width / 2, height / 2 + 28);
        return canvas.toDataURL('image/jpeg', 0.9).split(',')[1];
      });
    }, { width, height, count, marker });
    return encoded.map(frame => Buffer.from(frame, 'base64'));
  } finally {
    await context.close();
  }
}

async function startCameraMock(browser: Browser) {
  const stream = await renderFrames(browser, streamSize, 6);
  const snapshot = await renderFrames(browser, snapshotSize, 4);
  let streamConnections = 0;
  let openStreams = 0;
  let directSnapshots = 0;
  let polledSnapshots = 0;
  const server = createServer((request, response) => {
    if (request.url?.startsWith('/stream.mjpg')) {
      streamConnections += 1;
      openStreams += 1;
      response.writeHead(200, { 'Content-Type': 'multipart/x-mixed-replace; boundary=frame', 'Cache-Control': 'no-store' });
      let index = 0;
      const timer = setInterval(() => {
        const frame = stream[index++ % stream.length];
        response.write(`--frame\r\nContent-Type: image/jpeg\r\nContent-Length: ${frame.length}\r\n\r\n`);
        response.write(frame);
        response.write('\r\n');
      }, 120);
      request.on('close', () => { clearInterval(timer); openStreams -= 1; });
      return;
    }
    if (request.url?.startsWith('/snapshot.jpg')) {
      response.writeHead(200, { 'Content-Type': 'image/jpeg', 'Cache-Control': 'no-store' });
      response.end(stream[directSnapshots++ % stream.length]);
      return;
    }
    response.writeHead(404);
    response.end();
  });
  await new Promise<void>(resolve => server.listen(0, '127.0.0.1', resolve));
  const origin = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
  return {
    origin,
    snapshotFrames: snapshot,
    nextPolledSnapshot: () => snapshot[polledSnapshots++ % snapshot.length],
    streamConnections: () => streamConnections,
    openStreams: () => openStreams,
    directSnapshots: () => directSnapshots,
    polledSnapshots: () => polledSnapshots,
    close: () => new Promise<void>(resolve => {
      server.closeAllConnections();
      server.close(() => resolve());
    }),
  };
}
type CameraMock = Awaited<ReturnType<typeof startCameraMock>>;

async function installCameras(context: BrowserContext, mock: CameraMock, { groveSnapshot = false } = {}) {
  let atlasLinked = true;
  await context.route(`${mock.origin}/**`, route => route.continue());
  await context.route(/\/api\/printers\/camera-urls(?:\?.*)?$/, route => route.fulfill({
    json: [
      ...(atlasLinked ? [{
        id: 'demo-1', name: 'Atlas',
        cameraStreamUrl: `${mock.origin}/stream.mjpg`,
        cameraSnapshotUrl: `${mock.origin}/snapshot.jpg`,
        cameraAccessMode: 'StreamAndSnapshot', cameraStreamFormat: 'Mjpeg', cameraSnapshotStrategy: 'DirectUrl',
      }] : []),
      {
        id: 'demo-2', name: 'Birch',
        cameraSnapshotUrl: '/api/printers/demo-2/snapshot',
        cameraAccessMode: 'SnapshotOnly', cameraStreamFormat: 'Unknown', cameraSnapshotStrategy: 'SnapmakerU1MonitorJpeg',
      },
      // A printer far down the list, so the page has to be scrolled to reach its camera.
      ...(groveSnapshot ? [{
        id: 'demo-7', name: 'Grove',
        cameraSnapshotUrl: '/api/printers/demo-7/snapshot',
        cameraAccessMode: 'SnapshotOnly', cameraStreamFormat: 'Unknown', cameraSnapshotStrategy: 'SnapmakerU1MonitorJpeg',
      }] : []),
    ],
  }));
  await context.route(/\/api\/printers\/demo-\d\/snapshot(?:\?.*)?$/, route => route.fulfill({
    contentType: 'image/jpeg',
    body: mock.nextPolledSnapshot(),
  }));
  // The detailed view loads details for every printer; the shared capture fixture only covers demo-1.
  await context.route(/\/api\/printers\/demo-\d\/details(?:\?.*)?$/, route => {
    const printer = printers.find(candidate => route.request().url().includes(`/${candidate.id}/`));
    return route.fulfill({
      json: { id: printer?.id, name: printer?.name, modelName: printer?.modelName, backend: printer?.backend, toolheads: [], supportsPerToolAttribution: false },
    });
  });
  return {
    /** Camera sync unlinking Atlas's camera: the next camera-urls fetch no longer lists it. */
    unlinkAtlas: () => { atlasLinked = false; },
    /** Camera sync linking it again: the next camera-urls fetch lists it once more. */
    relinkAtlas: () => { atlasLinked = true; },
  };
}

/** Replaces the fixture's printers-hub socket so a test can push server events such as `camerasupdated`. */
async function installPrintersHub(context: BrowserContext) {
  let socket: WebSocketRoute | undefined;
  await context.routeWebSocket(/\/hubs\/printers(?:\?|$)/, route => {
    socket = route;
    route.onMessage(message => {
      for (const record of String(message).split('\u001e').filter(Boolean)) {
        const frame = JSON.parse(record);
        if (frame.protocol === 'json') route.send('{}\u001e');
        else if (frame.type === 1 && frame.invocationId) route.send(`${JSON.stringify({ type: 3, invocationId: frame.invocationId })}\u001e`);
      }
    });
  });
  return {
    isConnected: () => socket !== undefined,
    emit(target: string, payload: unknown) {
      if (!socket) throw new Error('The printers hub has not connected yet.');
      socket.send(`${JSON.stringify({ type: 1, target, arguments: [payload] })}\u001e`);
    },
  };
}

async function distinctRenderedFrames(image: Locator, durationMs: number) {
  const seen = new Set<string>();
  const end = Date.now() + durationMs;
  do {
    seen.add(createHash('md5').update(await image.screenshot({ animations: 'allow' })).digest('hex'));
    await image.page().waitForTimeout(40);
  } while (Date.now() < end);
  return seen.size;
}

interface Box { x: number; y: number; width: number; height: number }

const boxOf = (locator: Locator) => locator.evaluate((element): Box => {
  const { x, y, width, height } = element.getBoundingClientRect();
  return { x, y, width, height };
});

/** Resolves once the element's CSS transitions have finished: focus rings fade in, so a capture taken sooner shows none. */
const settled = (locator: Locator) => locator.evaluate(
  element => Promise.all(element.getAnimations().map(animation => animation.finished)).then(() => undefined),
);

/** Asserts the whole frame is visible (uncropped, correctly turned) by sampling the rendered corner markers. */
async function expectWholeFrameVisible(
  page: Page,
  decoder: Page,
  image: Locator,
  container: Locator,
  natural: FrameSize,
  rotation: number,
  pixelRatio: number,
) {
  const imageBox = await boxOf(image);
  const containerBox = await boxOf(container);
  expect(imageBox.x).toBeGreaterThanOrEqual(containerBox.x - 1);
  expect(imageBox.y).toBeGreaterThanOrEqual(containerBox.y - 1);
  expect(imageBox.x + imageBox.width).toBeLessThanOrEqual(containerBox.x + containerBox.width + 1);
  expect(imageBox.y + imageBox.height).toBeLessThanOrEqual(containerBox.y + containerBox.height + 1);

  const visual = rotation % 180 === 0 ? natural : { width: natural.height, height: natural.width };
  const scale = Math.min(imageBox.width / visual.width, imageBox.height / visual.height);
  const drawn = { width: visual.width * scale, height: visual.height * scale };
  const left = imageBox.x + (imageBox.width - drawn.width) / 2;
  const top = imageBox.y + (imageBox.height - drawn.height) / 2;
  const offset = markerCenter * scale;
  const points = [
    [left + offset, top + offset],
    [left + drawn.width - offset, top + offset],
    [left + drawn.width - offset, top + drawn.height - offset],
    [left + offset, top + drawn.height - offset],
  ];
  const png = (await page.screenshot()).toString('base64');
  const sampled = await decoder.evaluate(async ({ png, points, pixelRatio }) => {
    const bitmap = new Image();
    bitmap.src = `data:image/png;base64,${png}`;
    await bitmap.decode();
    const canvas = document.createElement('canvas');
    canvas.width = bitmap.width;
    canvas.height = bitmap.height;
    const g = canvas.getContext('2d')!;
    g.drawImage(bitmap, 0, 0);
    return points.map(([x, y]) => Array.from(g.getImageData(Math.round(x * pixelRatio), Math.round(y * pixelRatio), 1, 1).data.slice(0, 3)));
  }, { png, points, pixelRatio });
  markersByRotation[rotation].forEach((name, corner) => {
    const [r, g, b] = markerColors[name];
    const distance = Math.hypot(sampled[corner][0] - r, sampled[corner][1] - g, sampled[corner][2] - b);
    expect(distance, `visual corner ${corner} should show the ${name} marker, saw rgb(${sampled[corner].join(',')})`).toBeLessThan(90);
  });
  return { drawn, containerBox };
}

const viewports: ReadonlyArray<{
  name: string;
  width: number;
  height: number;
  touch: boolean;
  pixelRatio: number;
  /** Limit the run to these scenarios; the landscape phone only needs the vertically tightest ones. */
  only?: readonly string[];
}> = [
  { name: 'desktop', width: 1440, height: 1000, touch: false, pixelRatio: 1 },
  { name: 'mobile', width: 390, height: 844, touch: true, pixelRatio: 2 },
  { name: 'landscape', width: 844, height: 390, touch: true, pixelRatio: 2, only: ['compact-snapshot-rotated', 'detailed-stream'] },
];

const scenarios = [
  { id: 'compact-snapshot', view: 'collapsed', printerId: 'demo-2', name: 'Birch', feed: 'snapshot', natural: snapshotSize, rotation: 0, polling: true },
  { id: 'compact-snapshot-rotated', view: 'collapsed', printerId: 'demo-2', name: 'Birch', feed: 'snapshot', natural: snapshotSize, rotation: 90, polling: false },
  { id: 'detailed-stream', view: 'detailed', printerId: 'demo-1', name: 'Atlas', feed: 'stream', natural: streamSize, rotation: 0, polling: false },
  { id: 'detailed-stream-rotated', view: 'detailed', printerId: 'demo-1', name: 'Atlas', feed: 'stream', natural: streamSize, rotation: 270, polling: false },
] as const;

for (const viewport of viewports) {
  test.describe(`printer camera maximize at ${viewport.width}px`, () => {
    test.use({
      viewport: { width: viewport.width, height: viewport.height },
      hasTouch: viewport.touch,
      deviceScaleFactor: viewport.pixelRatio,
    });

    for (const scenario of scenarios) {
      if (viewport.only && !viewport.only.includes(scenario.id)) continue;
      test(`${scenario.id}: expands in the tab and restores without reloading the feed`, async ({ page, context, browser }, testInfo) => {
        test.setTimeout(90_000);
        const isolation = await isolateCapture(context);
        const mock = await startCameraMock(browser);
        const decoderContext = await browser.newContext();
        try {
          const decoder = await decoderContext.newPage();
          await installCameras(context, mock);
          await context.addInitScript(({ view, printerId, rotation }) => {
            localStorage.setItem('printerViewMode', view);
            localStorage.setItem(`printfarmer-camera-rotation:printer:${printerId}`, String(rotation));
          }, scenario);
          await page.goto('/printers');
          // The dev-only TanStack Query launcher floats at z-index 100000 over the bottom-right corner;
          // production builds do not render it.
          await page.addStyleTag({ content: '.tsqd-open-btn-container { display: none !important; }' });

          const card = page.locator('article[data-pf-card]').filter({ hasText: scenario.name }).first();
          await card.getByRole('button', { name: 'Show camera preview' }).click();
          const alt = scenario.feed === 'stream' ? `${scenario.name} live camera feed` : `${scenario.name} camera preview`;
          const image = page.getByAltText(alt);
          const slot = card.locator('[class*="aspect-video"]').first();
          // Offscreen previews pause by design, so bring the frame into view before expecting media.
          await slot.scrollIntoViewIfNeeded();
          await expect(image).toHaveCount(1);
          await expect.poll(() => image.evaluate(element => (element as HTMLImageElement).naturalWidth), { message: 'first frame decoded' }).toBeGreaterThan(0);
          const shot = (step: string) => testInfo.outputPath(`${viewport.name}-${scenario.id}-${step}.png`);

          // Ordinary state
          const maximize = page.getByRole('button', { name: 'Maximize camera' });
          await expect(maximize).toBeVisible();
          await expect(maximize).toHaveAttribute('title', 'Maximize camera');
          await expect(maximize.locator('svg path')).toHaveAttribute('d', mdiArrowExpand);
          expect(await maximize.evaluate(button => button.parentElement!.lastElementChild === button), 'Maximize is the last control in the toolbar').toBe(true);
          const toolbarBox = await boxOf(maximize.locator('xpath=ancestor::div[contains(@class,"overflow-x-auto")][1]'));
          const maximizeBox = await boxOf(maximize);
          expect(maximizeBox.x + maximizeBox.width).toBeGreaterThan(toolbarBox.x + toolbarBox.width - 20);
          if (viewport.touch) {
            expect(maximizeBox.width).toBeGreaterThanOrEqual(44);
            expect(maximizeBox.height).toBeGreaterThanOrEqual(44);
          }
          await image.evaluate(element => { (window as unknown as { __cameraImage?: Element }).__cameraImage = element; });
          const cardBefore = await boxOf(card);
          const ordinary = await expectWholeFrameVisible(page, decoder, image, slot, scenario.natural, scenario.rotation, viewport.pixelRatio);
          await page.screenshot({ path: shot('1-ordinary') });

          const polledBefore = mock.polledSnapshots();
          if (scenario.feed === 'stream') {
            expect(mock.streamConnections()).toBe(1);
            expect(await distinctRenderedFrames(image, 900)).toBeGreaterThanOrEqual(3);
          }
          const modePressed = scenario.feed === 'stream'
            ? await page.getByRole('button', { name: 'Stream mode' }).getAttribute('aria-pressed')
            : null;

          // Maximize
          if (viewport.touch) await maximize.tap(); else await maximize.click();
          const overlay = page.getByRole('dialog', { name: `${scenario.name} camera` });
          await expect(overlay).toBeVisible();
          await expect(overlay).toHaveAttribute('aria-modal', 'true');
          await expect(overlay).toHaveAttribute('data-printer-id', scenario.printerId);
          const restore = overlay.getByRole('button', { name: 'Restore camera' });
          await expect(restore).toBeFocused();
          await expect(restore).toHaveAttribute('title', 'Restore camera');
          await expect(restore.locator('svg path')).toHaveAttribute('d', mdiArrowCollapse);
          expect(await boxOf(overlay)).toEqual({ x: 0, y: 0, width: viewport.width, height: viewport.height });
          expect(
            await page.evaluate(() => (window as unknown as { __cameraImage?: Element }).__cameraImage === document.querySelector('[data-pf-camera-overlay] img')),
            'the same <img> element is shown, not a remounted copy',
          ).toBe(true);
          await expect(overlay.getByText(scenario.name, { exact: true })).toBeVisible();
          const restoreBox = await boxOf(restore);
          expect(restoreBox.x + restoreBox.width).toBeLessThanOrEqual(viewport.width);
          expect(restoreBox.y + restoreBox.height).toBeLessThanOrEqual(viewport.height);
          const restoreHit = await restore.evaluate(button => {
            const { x, y, width, height } = button.getBoundingClientRect();
            const hit = document.elementFromPoint(x + width / 2, y + height / 2);
            if (button.contains(hit)) return null;
            const chain: string[] = [];
            for (let element = hit; element && element !== document.body; element = element.parentElement) {
              const style = getComputedStyle(element);
              chain.push(`${element.tagName.toLowerCase()}#${element.id}.${String(element.getAttribute('class')).slice(0, 60)}[${style.position}/z${style.zIndex}]`);
            }
            return chain.join(' < ');
          });
          expect(restoreHit, 'Restore is not covered by anything').toBeNull();
          if (viewport.touch) {
            expect(restoreBox.width).toBeGreaterThanOrEqual(44);
            expect(restoreBox.height).toBeGreaterThanOrEqual(44);
          }
          await expect(overlay.getByRole('button', { name: 'Rotate camera clockwise' })).toBeVisible();
          if (modePressed !== null) {
            await expect(overlay.getByRole('button', { name: 'Stream mode' })).toHaveAttribute('aria-pressed', modePressed);
          }
          const expanded = await expectWholeFrameVisible(
            page, decoder, image, overlay.locator('[class*="container-type"]'), scenario.natural, scenario.rotation, viewport.pixelRatio,
          );
          const limit = Math.max(expanded.drawn.width / expanded.containerBox.width, expanded.drawn.height / expanded.containerBox.height);
          expect(limit, 'the frame fills the available area on its limiting axis').toBeGreaterThan(0.97);
          expect(expanded.drawn.width * expanded.drawn.height).toBeGreaterThan(ordinary.drawn.width * ordinary.drawn.height);
          await page.screenshot({ path: shot('2-expanded') });

          if (scenario.feed === 'stream') {
            expect(mock.streamConnections(), 'maximizing must not open a second stream connection').toBe(1);
            expect(mock.openStreams()).toBe(1);
            expect(await distinctRenderedFrames(image, 900), 'live frames keep flowing while expanded').toBeGreaterThanOrEqual(3);
          } else if (scenario.polling) {
            expect(mock.polledSnapshots(), 'maximizing must not trigger an extra snapshot request').toBe(polledBefore);
            const sourceBefore = await image.getAttribute('src');
            await expect.poll(() => mock.polledSnapshots(), { timeout: 8_000 }).toBeGreaterThan(polledBefore);
            await expect.poll(() => image.getAttribute('src'), { timeout: 3_000 }).not.toBe(sourceBefore);
          }

          // Restore with Escape; focus returns to the toggle and the card does not shift.
          await page.keyboard.press('Escape');
          await expect(overlay).toHaveCount(0);
          await expect(maximize).toBeFocused();
          await expect(maximize.locator('svg path')).toHaveAttribute('d', mdiArrowExpand);
          await expect(card.getByAltText(alt)).toHaveCount(1);
          expect(
            await page.evaluate(() => (window as unknown as { __cameraImage?: Element }).__cameraImage === document.querySelector('article[data-pf-card] img[alt$="camera feed"], article[data-pf-card] img[alt$="camera preview"]')),
            'the same <img> element returns to the card',
          ).toBe(true);
          const cardAfter = await boxOf(card);
          expect(Math.abs(cardAfter.height - cardBefore.height)).toBeLessThanOrEqual(1);
          expect(Math.abs(cardAfter.y - cardBefore.y)).toBeLessThanOrEqual(1);
          if (modePressed !== null) {
            await expect(page.getByRole('button', { name: 'Stream mode' })).toHaveAttribute('aria-pressed', modePressed);
          }
          const restored = await expectWholeFrameVisible(page, decoder, image, slot, scenario.natural, scenario.rotation, viewport.pixelRatio);
          expect(Math.abs(restored.drawn.width - ordinary.drawn.width)).toBeLessThanOrEqual(1);
          await page.screenshot({ path: shot('3-restored') });

          // Keyboard: Enter opens, Tab stays inside, Enter on Restore closes.
          await maximize.focus();
          await page.keyboard.press('Enter');
          await expect(overlay).toBeVisible();
          for (let presses = 0; presses < 8; presses += 1) {
            await page.keyboard.press(presses % 2 === 0 ? 'Tab' : 'Shift+Tab');
            expect(await overlay.evaluate(root => root.contains(document.activeElement))).toBe(true);
          }
          await page.keyboard.press('Tab');
          await restore.focus();
          await page.keyboard.press('Enter');
          await expect(overlay).toHaveCount(0);
          await expect(maximize).toBeFocused();

          if (scenario.feed === 'stream') {
            expect(mock.streamConnections(), 'two maximize/restore cycles still use the one original connection').toBe(1);
            expect(await distinctRenderedFrames(image, 900), 'live frames keep flowing after restore').toBeGreaterThanOrEqual(3);
          } else if (scenario.polling) {
            const polledAtRestore = mock.polledSnapshots();
            await page.waitForTimeout(600);
            expect(mock.polledSnapshots(), 'restoring must not trigger an extra snapshot request').toBe(polledAtRestore);
            await expect.poll(() => mock.polledSnapshots(), { timeout: 8_000 }).toBeGreaterThan(polledAtRestore);
          }
          expect(isolation.violations).toEqual([]);
        } finally {
          await decoderContext.close();
          await mock.close();
        }
      });
    }
  });
}

/** Scroll offsets of the page's real scroll container (the main region) and of the window. */
const scrollOffsets = (page: Page) => page.evaluate(() => ({
  main: document.getElementById('main-content')?.scrollTop ?? -1,
  window: window.scrollY,
}));

/** Whether the app shell is currently hidden from assistive technology and unreachable, and whether body scroll is locked. */
const shellIsolation = (page: Page) => page.evaluate(() => {
  const shell = document.getElementById('main-content');
  return {
    inert: !!shell?.closest('[inert]'),
    hidden: !!shell?.closest('[aria-hidden="true"]'),
    bodyOverflow: document.body.style.overflow,
  };
});

const openShell = { inert: false, hidden: false, bodyOverflow: '' };
const isolatedShell = { inert: true, hidden: true, bodyOverflow: 'hidden' };

/** The command palette loads its settings index when it opens, which the shared capture fixture does not cover. */
async function installSettingsIndex(context: BrowserContext) {
  await context.route(/\/api\/settings\/(?:metadata|groups)(?:\?.*)?$/, route => route.fulfill({ json: [] }));
}

/** Opens the detailed printer view with Atlas's live camera maximized and focus on Restore. */
async function maximizeAtlasCamera(page: Page, context: BrowserContext, mock: CameraMock, touch: boolean) {
  const cameras = await installCameras(context, mock);
  const hub = await installPrintersHub(context);
  await context.addInitScript(() => localStorage.setItem('printerViewMode', 'detailed'));
  await page.goto('/printers');
  await page.addStyleTag({ content: '.tsqd-open-btn-container { display: none !important; }' });

  const card = page.locator('article[data-pf-card]').filter({ hasText: 'Atlas' }).first();
  await card.getByRole('button', { name: 'Show camera preview' }).click();
  const image = page.getByAltText('Atlas live camera feed');
  await expect.poll(() => image.evaluate(element => (element as HTMLImageElement).naturalWidth), { message: 'first frame decoded' }).toBeGreaterThan(0);
  const maximize = card.getByRole('button', { name: 'Maximize camera' });
  await maximize.scrollIntoViewIfNeeded();
  if (touch) await maximize.tap(); else await maximize.click();
  const overlay = page.getByRole('dialog', { name: 'Atlas camera' });
  await expect(overlay.getByRole('button', { name: 'Restore camera' })).toBeFocused();
  return { card, overlay, cameras, hub, before: await scrollOffsets(page) };
}

/** Camera sync unlinks Atlas's camera: the hub event makes the app refetch camera-urls, which no longer lists it. */
async function unlinkAtlasCamera({ cameras, hub }: Pick<Awaited<ReturnType<typeof maximizeAtlasCamera>>, 'cameras' | 'hub'>) {
  await expect.poll(() => hub.isConnected(), { message: 'printers hub connected' }).toBe(true);
  cameras.unlinkAtlas();
  hub.emit('camerasupdated', { printerId: 'demo-1', cameraIds: [] });
}

/** Camera sync links Atlas's camera again: the same hub event makes the app refetch camera-urls, which lists it once more. */
async function relinkAtlasCamera({ cameras, hub }: Pick<Awaited<ReturnType<typeof maximizeAtlasCamera>>, 'cameras' | 'hub'>) {
  await expect.poll(() => hub.isConnected(), { message: 'printers hub connected' }).toBe(true);
  cameras.relinkAtlas();
  hub.emit('camerasupdated', { printerId: 'demo-1', cameraIds: ['demo-1-camera'] });
}

for (const viewport of viewports.filter(candidate => !candidate.only)) {
  test.describe(`printer camera maximize as a modal at ${viewport.width}px`, () => {
    test.use({
      viewport: { width: viewport.width, height: viewport.height },
      hasTouch: viewport.touch,
      deviceScaleFactor: viewport.pixelRatio,
    });

    test('keeps the page behind it inert and where it was, then gives it back', async ({ page, context, browser }, testInfo) => {
      test.setTimeout(90_000);
      const isolation = await isolateCapture(context);
      const mock = await startCameraMock(browser);
      try {
        await installCameras(context, mock, { groveSnapshot: true });
        await context.addInitScript(() => localStorage.setItem('printerViewMode', 'detailed'));
        await page.goto('/printers');
        await page.addStyleTag({ content: '.tsqd-open-btn-container { display: none !important; }' });

        const card = page.locator('article[data-pf-card]').filter({ hasText: 'Grove' }).first();
        await card.getByRole('button', { name: 'Show camera preview' }).click();
        const maximize = card.getByRole('button', { name: 'Maximize camera' });
        // Snapshots are only polled while the preview is on screen, so bring it into view before waiting for a frame.
        await maximize.scrollIntoViewIfNeeded();
        const image = page.getByAltText('Grove camera preview');
        await expect.poll(() => image.evaluate(element => (element as HTMLImageElement).naturalWidth), { message: 'first frame decoded', timeout: 15_000 }).toBeGreaterThan(0);
        await maximize.scrollIntoViewIfNeeded();
        const before = await scrollOffsets(page);
        expect(before.main, 'the printer list has to be scrolled to reach Grove for this check to mean anything').toBeGreaterThan(0);
        const cardBefore = await boxOf(card);
        expect(await shellIsolation(page)).toEqual(openShell);
        await page.screenshot({ path: testInfo.outputPath(`${viewport.name}-scroll-1-before.png`) });

        if (viewport.touch) await maximize.tap(); else await maximize.click();
        const overlay = page.getByRole('dialog', { name: 'Grove camera' });
        const restore = overlay.getByRole('button', { name: 'Restore camera' });
        await expect(restore).toBeFocused();

        // Wheel and key scrolling must not move the page away from the printer behind the dialog.
        await page.mouse.move(viewport.width / 2, viewport.height / 2);
        await page.mouse.wheel(0, 900);
        await page.keyboard.press('PageDown');
        await page.keyboard.press('End');
        await page.waitForTimeout(400);
        await page.screenshot({ path: testInfo.outputPath(`${viewport.name}-scroll-2-maximized.png`) });
        expect.soft(await scrollOffsets(page), 'wheel and keys do not scroll the page behind the dialog').toEqual(before);

        // aria-modal is only true if the rest of the page is hidden from assistive technology and cannot take focus.
        expect.soft(await shellIsolation(page), 'the page behind the dialog is inert and body scroll is locked').toEqual(isolatedShell);
        const backgroundTookFocus = await page.evaluate(() => {
          const control = document.querySelector<HTMLElement>('#main-content button:not([disabled])');
          control?.focus();
          return control !== null && document.activeElement === control;
        });
        expect.soft(backgroundTookFocus, 'a control behind the dialog must not take focus').toBe(false);
        expect.soft(await scrollOffsets(page), 'focusing into the page behind the dialog does not scroll it away from the printer').toEqual(before);
        await restore.focus();

        await page.keyboard.press('Escape');
        await expect(overlay).toHaveCount(0);
        await expect(maximize, 'focus is back on the button once the page is interactive again').toBeFocused();
        await settled(maximize);
        expect(await shellIsolation(page)).toEqual(openShell);
        expect(await scrollOffsets(page)).toEqual(before);
        const cardAfter = await boxOf(card);
        expect(Math.abs(cardAfter.y - cardBefore.y)).toBeLessThanOrEqual(1);
        expect(Math.abs(cardAfter.height - cardBefore.height)).toBeLessThanOrEqual(1);
        await page.screenshot({ path: testInfo.outputPath(`${viewport.name}-scroll-3-restored.png`) });
        expect(isolation.violations).toEqual([]);
      } finally {
        await mock.close();
      }
    });

    test('puts focus back on the printer when the camera loses its media while maximized', async ({ page, context, browser }, testInfo) => {
      test.setTimeout(90_000);
      const isolation = await isolateCapture(context);
      const mock = await startCameraMock(browser);
      try {
        const cameras = await installCameras(context, mock);
        const hub = await installPrintersHub(context);
        await context.addInitScript(() => localStorage.setItem('printerViewMode', 'detailed'));
        await page.goto('/printers');
        await page.addStyleTag({ content: '.tsqd-open-btn-container { display: none !important; }' });

        const card = page.locator('article[data-pf-card]').filter({ hasText: 'Atlas' }).first();
        await card.getByRole('button', { name: 'Show camera preview' }).click();
        const image = page.getByAltText('Atlas live camera feed');
        await expect.poll(() => image.evaluate(element => (element as HTMLImageElement).naturalWidth), { message: 'first frame decoded' }).toBeGreaterThan(0);
        const maximize = card.getByRole('button', { name: 'Maximize camera' });
        await maximize.scrollIntoViewIfNeeded();
        // Keyboard users are the ones who need to be told where focus went. Browsers draw focus rings only for
        // focus that follows keyboard use, so reach the button with real Shift+Tab and Tab presses.
        await maximize.focus();
        await page.keyboard.press('Shift+Tab');
        await page.keyboard.press('Tab');
        await expect(maximize).toBeFocused();
        await page.keyboard.press('Enter');
        const overlay = page.getByRole('dialog', { name: 'Atlas camera' });
        const restore = overlay.getByRole('button', { name: 'Restore camera' });
        await expect(restore).toBeFocused();
        await expect(restore, 'a keyboard user sees where focus is').not.toHaveCSS('box-shadow', 'none');
        await settled(restore);
        expect(mock.streamConnections()).toBe(1);
        const before = await scrollOffsets(page);
        await page.screenshot({ path: testInfo.outputPath(`${viewport.name}-media-loss-1-maximized.png`) });

        // Camera sync unlinks the camera: the hub event makes the app refetch camera-urls, which no longer lists it.
        await expect.poll(() => hub.isConnected(), { message: 'printers hub connected' }).toBe(true);
        cameras.unlinkAtlas();
        hub.emit('camerasupdated', { printerId: 'demo-1', cameraIds: [] });

        await expect(overlay).toHaveCount(0);
        const unavailable = card.getByRole('status').filter({ hasText: 'No linked camera configured' });
        await expect(unavailable, 'focus lands on the printer, not on the document').toBeFocused();
        // The message clips overflow, so its focus indicator has to be drawn inside it to be seen.
        await expect(unavailable).toHaveCSS('outline-style', 'solid');
        await expect(unavailable).toHaveCSS('outline-width', '2px');
        await expect(unavailable).toHaveCSS('outline-offset', '-2px');
        await page.screenshot({ path: testInfo.outputPath(`${viewport.name}-media-loss-2-message-focused.png`) });
        expect(await shellIsolation(page)).toEqual(openShell);
        expect(await scrollOffsets(page)).toEqual(before);
        expect(mock.streamConnections(), 'losing the camera never opens another connection').toBe(1);
        expect(isolation.violations).toEqual([]);
      } finally {
        await mock.close();
      }
    });

    test('leaves focus in a dialog opened above it, then gives it to the printer once that dialog closes', async ({ page, context, browser }) => {
      test.setTimeout(90_000);
      const isolation = await isolateCapture(context);
      const mock = await startCameraMock(browser);
      try {
        const maximized = await maximizeAtlasCamera(page, context, mock, viewport.touch);
        const { card, before } = maximized;
        // Role queries skip aria-hidden content, which the camera becomes once a dialog sits above it.
        const cameraOverlay = page.locator('[data-pf-camera-overlay]');

        // The printers page opens its discovery modal on Ctrl/Cmd+D, whatever has focus.
        await page.keyboard.press('Control+d');
        const discovery = page.getByRole('dialog', { name: 'Discover Printers' });
        await expect(discovery).toBeVisible();
        const focusIsInDiscovery = () => discovery.evaluate(root => root.contains(document.activeElement));
        await expect.poll(focusIsInDiscovery, { message: 'the discovery modal takes focus' }).toBe(true);
        await expect(cameraOverlay, 'the modal on top takes the page over').toHaveAttribute('inert', '');

        await unlinkAtlasCamera(maximized);

        await expect(cameraOverlay).toHaveCount(0);
        // The page is aria-hidden while the modal is open, so a role query would not find the message yet.
        const unavailable = card.locator('[role="status"]').filter({ hasText: 'No linked camera configured' });
        await expect(unavailable).toBeAttached();
        expect(await focusIsInDiscovery(), 'the modal on top keeps focus while it is open').toBe(true);
        await expect(unavailable).not.toBeFocused();
        expect(await shellIsolation(page)).toEqual(isolatedShell);

        await page.keyboard.press('Escape');
        await expect(discovery).toHaveCount(0);
        await expect(unavailable, 'focus lands on the printer, not on the document').toBeFocused();
        await expect.poll(() => shellIsolation(page), { message: 'the page is interactive again' }).toEqual(openShell);
        expect(await scrollOffsets(page)).toEqual(before);
        expect(isolation.violations).toEqual([]);
      } finally {
        await mock.close();
      }
    });

    test('gives focus to the Maximize button once a dialog opened from the printer message closes, if the camera came back meanwhile', async ({ page, context, browser }) => {
      test.setTimeout(90_000);
      const isolation = await isolateCapture(context);
      const mock = await startCameraMock(browser);
      try {
        const maximized = await maximizeAtlasCamera(page, context, mock, viewport.touch);
        const { card, before } = maximized;
        // Role queries skip aria-hidden content, which the page becomes once a dialog sits above it.
        const unavailable = card.locator('[role="status"]').filter({ hasText: 'No linked camera configured' });
        const maximize = card.locator('button[aria-label="Maximize camera"]');

        await unlinkAtlasCamera(maximized);
        await expect(unavailable, 'focus lands on the printer, not on the document').toBeFocused();

        // The discovery modal opens on Ctrl/Cmd+D from wherever focus is, here the message, and takes focus from it.
        await page.keyboard.press('Control+d');
        const discovery = page.getByRole('dialog', { name: 'Discover Printers' });
        await expect(discovery).toBeVisible();
        const focusIsInDiscovery = () => discovery.evaluate(root => root.contains(document.activeElement));
        await expect.poll(focusIsInDiscovery, { message: 'the discovery modal takes focus' }).toBe(true);

        await relinkAtlasCamera(maximized);

        // The message is replaced by the preview and its toggle, behind the modal that holds the page.
        await expect(maximize).toBeAttached();
        await expect(unavailable).toHaveCount(0);
        expect(await focusIsInDiscovery(), 'the modal on top keeps focus while it is open').toBe(true);
        await expect(maximize).not.toBeFocused();

        await page.keyboard.press('Escape');
        await expect(discovery).toHaveCount(0);
        await expect(maximize, 'focus lands on the Maximize button, not on the document').toBeFocused();
        await expect.poll(() => shellIsolation(page), { message: 'the page is interactive again' }).toEqual(openShell);
        expect(await scrollOffsets(page)).toEqual(before);
        expect(isolation.violations).toEqual([]);
      } finally {
        await mock.close();
      }
    });

    test('gives focus to the Maximize button as the command palette opened from the printer message closes, if the camera came back meanwhile', async ({ page, context, browser }) => {
      test.setTimeout(90_000);
      const isolation = await isolateCapture(context);
      const mock = await startCameraMock(browser);
      try {
        await installSettingsIndex(context);
        const maximized = await maximizeAtlasCamera(page, context, mock, viewport.touch);
        const { card, before } = maximized;
        const unavailable = card.locator('[role="status"]').filter({ hasText: 'No linked camera configured' });
        const maximize = card.locator('button[aria-label="Maximize camera"]');

        await unlinkAtlasCamera(maximized);
        await expect(unavailable, 'focus lands on the printer, not on the document').toBeFocused();

        // Ctrl/Cmd+K opens the command palette from wherever focus is, here the message, and takes focus from it. The
        // pointer is parked first, so that no result row sits under it taking the hover highlight.
        await page.mouse.move(0, 0);
        await page.keyboard.press('Control+k');
        const palette = page.getByRole('dialog', { name: 'Command palette' });
        const search = palette.getByRole('combobox', { name: 'Search settings command palette' });
        await expect(search).toBeFocused();

        await relinkAtlasCamera(maximized);

        await expect(maximize).toBeAttached();
        await expect(unavailable).toHaveCount(0);
        await expect(search, 'the palette on top keeps focus while it is open').toBeFocused();
        await expect(maximize).not.toBeFocused();

        await page.keyboard.press('Escape');
        await expect(palette).toHaveCount(0);
        await expect(maximize, 'focus lands on the Maximize button, not on the document').toBeFocused();
        // The palette keeps body scroll locked while it fades out, a moment after focus has moved on.
        await expect.poll(() => shellIsolation(page), { message: 'the page is interactive again' }).toEqual(openShell);
        expect(await scrollOffsets(page)).toEqual(before);
        expect(isolation.violations).toEqual([]);
      } finally {
        await mock.close();
      }
    });

    test('leaves focus in the command palette opened above it, then gives it to the printer once the palette closes', async ({ page, context, browser }, testInfo) => {
      test.setTimeout(90_000);
      const isolation = await isolateCapture(context);
      const mock = await startCameraMock(browser);
      try {
        await installSettingsIndex(context);
        const maximized = await maximizeAtlasCamera(page, context, mock, viewport.touch);
        const { card, before } = maximized;
        const cameraOverlay = page.locator('[data-pf-camera-overlay]');
        const shot = (step: string) => testInfo.outputPath(`${viewport.name}-palette-over-camera-${step}.png`);

        // Ctrl/Cmd+K opens the command palette from anywhere in the app. The pointer is parked first, so that no result
        // row sits under it taking the hover highlight and scrolling the list to itself.
        await page.mouse.move(0, 0);
        await page.keyboard.press('Control+k');
        const palette = page.getByRole('dialog', { name: 'Command palette' });
        const search = palette.getByRole('combobox', { name: 'Search settings command palette' });
        await expect(search).toBeFocused();
        await expect(cameraOverlay, 'the palette on top takes the page over').toHaveAttribute('inert', '');
        // The palette fades in and its search box draws its focus ring with a transition: capture them finished.
        await settled(palette);
        await settled(search);
        await page.screenshot({ path: shot('1-open') });

        await unlinkAtlasCamera(maximized);

        await expect(cameraOverlay).toHaveCount(0);
        const unavailable = card.locator('[role="status"]').filter({ hasText: 'No linked camera configured' });
        await expect(unavailable).toBeAttached();
        await expect(search, 'the palette on top keeps focus while it is open').toBeFocused();
        await expect(unavailable).not.toBeFocused();
        expect(await shellIsolation(page)).toEqual(isolatedShell);
        await page.screenshot({ path: shot('2-camera-unlinked') });

        await page.keyboard.press('Escape');
        await expect(palette).toHaveCount(0);
        await expect(unavailable, 'focus lands on the printer, not on the document').toBeFocused();
        // The palette keeps body scroll locked while it fades out, a moment after focus has moved on.
        await expect.poll(() => shellIsolation(page), { message: 'the page is interactive again' }).toEqual(openShell);
        expect(await scrollOffsets(page)).toEqual(before);
        await page.screenshot({ path: shot('3-closed') });
        expect(isolation.violations).toEqual([]);
      } finally {
        await mock.close();
      }
    });

    test('returns focus to Restore after a command palette action that runs in place, then lets Escape restore the camera', async ({ page, context, browser }) => {
      test.setTimeout(90_000);
      const isolation = await isolateCapture(context);
      const mock = await startCameraMock(browser);
      try {
        await installSettingsIndex(context);
        const { card, overlay } = await maximizeAtlasCamera(page, context, mock, viewport.touch);
        const restore = overlay.getByRole('button', { name: 'Restore camera' });

        await page.keyboard.press('Control+k');
        const palette = page.getByRole('dialog', { name: 'Command palette' });
        await expect(palette.getByRole('combobox', { name: 'Search settings command palette' })).toBeFocused();

        // Switching the theme runs where the user is: there is no page to open and nothing to confirm.
        await palette.getByRole('option', { name: /Switch to (?:light|dark) theme/ }).click();

        await expect(restore, 'focus goes back to where the palette was opened, not to the document').toBeFocused();

        // The palette is still fading out, or has only just gone, and Escape belongs to the camera again either way.
        await page.keyboard.press('Escape');
        await expect(overlay).toHaveCount(0);
        await expect(card.getByRole('button', { name: 'Maximize camera' })).toBeFocused();
        await expect(palette).toHaveCount(0);
        expect(isolation.violations).toEqual([]);
      } finally {
        await mock.close();
      }
    });

    test('takes the layers off one Escape at a time: the command palette, then the dialog under it, then the camera', async ({ page, context, browser }) => {
      test.setTimeout(90_000);
      const isolation = await isolateCapture(context);
      const mock = await startCameraMock(browser);
      try {
        await installSettingsIndex(context);
        const { card, overlay } = await maximizeAtlasCamera(page, context, mock, viewport.touch);
        const restore = overlay.getByRole('button', { name: 'Restore camera' });
        const cameraOverlay = page.locator('[data-pf-camera-overlay]');

        await page.keyboard.press('Control+d');
        const discovery = page.getByRole('dialog', { name: 'Discover Printers' });
        await expect(discovery).toBeVisible();
        const focusIsInDiscovery = () => discovery.evaluate(root => root.contains(document.activeElement));
        await expect.poll(focusIsInDiscovery, { message: 'the discovery modal takes focus' }).toBe(true);

        await page.keyboard.press('Control+k');
        const palette = page.getByRole('dialog', { name: 'Command palette' });
        await expect(palette.getByRole('combobox', { name: 'Search settings command palette' })).toBeFocused();

        // A browser renders the closing palette before the same keypress reaches the document listeners of the dialogs
        // under it, so those only stay open if the palette consumes the press.
        await page.keyboard.press('Escape');
        await expect(palette).toHaveCount(0);
        await expect(discovery, 'the first Escape closes the palette and nothing else').toBeVisible();
        await expect(cameraOverlay).toHaveCount(1);
        await expect.poll(focusIsInDiscovery, { message: 'focus goes back into the dialog the palette was opened over' }).toBe(true);

        await page.keyboard.press('Escape');
        await expect(discovery, 'the second Escape closes the discovery modal and not the camera').toHaveCount(0);
        await expect(cameraOverlay).toHaveCount(1);
        await expect(restore).toBeFocused();

        await page.keyboard.press('Escape');
        await expect(overlay).toHaveCount(0);
        await expect(card.getByRole('button', { name: 'Maximize camera' })).toBeFocused();
        expect(isolation.violations).toEqual([]);
      } finally {
        await mock.close();
      }
    });

    test('keeps every control on screen when the printer name is very long', async ({ page, context, browser }, testInfo) => {
      test.setTimeout(90_000);
      const isolation = await isolateCapture(context);
      const mock = await startCameraMock(browser);
      try {
        const { overlay } = await maximizeAtlasCamera(page, context, mock, viewport.touch);
        // Only the rendered text changes: the layout is what is under test, and it is the same for any long name.
        const label = overlay.locator('span[title="Atlas"]');
        await label.evaluate(element => { element.textContent = `Atlas-${'X'.repeat(160)}`; });
        await expect(label).toContainText('XXXXXXXXXXXXXXXXXXXX');
        await page.screenshot({ path: testInfo.outputPath(`${viewport.name}-long-name-maximized.png`) });

        const layout = await label.evaluate(element => {
          const toolbar = element.parentElement!;
          const lineHeight = parseFloat(getComputedStyle(element).lineHeight);
          return {
            viewportWidth: window.innerWidth,
            toolbarOverflow: toolbar.scrollWidth - toolbar.clientWidth,
            labelOverflow: element.scrollWidth - element.clientWidth,
            labelLines: element.getBoundingClientRect().height / lineHeight,
            controls: [...toolbar.querySelectorAll('button, a')].map(control => {
              const { left, right, width } = control.getBoundingClientRect();
              return { name: control.getAttribute('aria-label'), left, right, width };
            }),
          };
        });
        expect(layout.controls.map(control => control.name)).toContain('Restore camera');
        for (const control of layout.controls) {
          expect(control.width, `${control.name} keeps its size`).toBeGreaterThan(0);
          expect(control.left, `${control.name} starts on screen`).toBeGreaterThanOrEqual(0);
          expect(control.right, `${control.name} ends on screen`).toBeLessThanOrEqual(layout.viewportWidth);
        }
        expect(layout.toolbarOverflow, 'the toolbar never has to scroll sideways').toBeLessThanOrEqual(0);
        expect(layout.labelOverflow, 'the name wraps inside its box').toBeLessThanOrEqual(1);
        expect(layout.labelLines, 'the name is clamped to two lines').toBeLessThanOrEqual(2.05);
        expect(isolation.violations).toEqual([]);
      } finally {
        await mock.close();
      }
    });
  });
}
