import { expect, test } from '@playwright/test';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { SELECTABLE_THEMES } from '../src/design-system/themes/registry';

test('Tuning commits native pointer and keyboard slider gestures once on both printer surfaces', async ({ page }) => {
  await page.setViewportSize({ width: 1400, height: 1200 });
  await page.route(url => /^https?:$/.test(url.protocol) && (url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname)),
    route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
  await page.goto('/src/test/fixtures/printer-sensors.html?sidebar-online&tuning');
  const commands = page.locator('[data-fixture-command]');
  let sent = 0;
  for (const surface of ['card', 'sidebar']) {
    const root = page.getByRole('region', { name: surface, exact: true });
    const tuning = root.getByRole('button', { name: /Collapse Tuning/ }).locator('..');
    await expect(tuning.getByRole('spinbutton')).toHaveCount(0);
    await expect(tuning.getByRole('button', { name: /Apply/ })).toHaveCount(0);
    await expect(tuning.getByText('1%', { exact: true })).toHaveCount(2);
    await expect(tuning.getByText('200%', { exact: true })).toHaveCount(2);
    await expect(root.getByTestId('sensor-runout')).toHaveCount(0);
    await expect(tuning.getByText(/Submit access|Observed values are live readback|100% is normal/)).toHaveCount(0);
    const speed = tuning.getByRole('slider', { name: 'Speed %', exact: true });
    await expect(speed).toBeEnabled();
    await speed.scrollIntoViewIfNeeded();
    const bounds = await speed.boundingBox();
    if (!bounds) throw new Error('Speed slider has no rendered bounds');
    await page.mouse.move(bounds.x + bounds.width * 0.65, bounds.y + bounds.height / 2);
    await page.mouse.down();
    await page.mouse.move(bounds.x + bounds.width * 0.8, bounds.y + bounds.height / 2, { steps: 8 });
    const speedPercent = Number(await speed.inputValue());
    await expect(commands).toHaveCount(sent);
    await page.mouse.up();
    await expect(commands).toHaveCount(++sent);
    expect(JSON.parse(await commands.last().textContent() ?? '')).toEqual({
      printerId: surface === 'card' ? 'sensor-poc-card' : 'sensor-poc-sidebar', kind: 'speed', percent: speedPercent,
    });
    await expect(tuning.getByLabel('Observed speed')).toHaveText('Observed: 125%');
    const flow = tuning.getByRole('slider', { name: 'Flow %', exact: true });
    await expect(flow).toBeEnabled();
    await flow.focus();
    await page.keyboard.down('ArrowRight');
    await page.keyboard.down('ArrowRight');
    const flowPercent = Number(await flow.inputValue());
    await expect(commands).toHaveCount(sent);
    await page.keyboard.up('ArrowRight');
    await page.keyboard.press('Tab');
    await expect(commands).toHaveCount(++sent);
    expect(JSON.parse(await commands.last().textContent() ?? '')).toEqual({
      printerId: surface === 'card' ? 'sensor-poc-card' : 'sensor-poc-sidebar', kind: 'flow', percent: flowPercent,
    });
    await expect(tuning.getByLabel('Observed flow')).toHaveText('Observed: 87.5%');
  }
});

test('Tuning is print-only and empty sensor copy stays absent at narrow widths', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.route(url => /^https?:$/.test(url.protocol) && (url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname)),
    route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
  for (const state of ['Idle', 'Paused', 'Starting', 'Completed', 'Printing']) {
    await page.goto(`/src/test/fixtures/printer-sensors.html?sidebar-online&tuning&empty-sensors&tuning-state=${state}`);
    for (const surface of ['card', 'sidebar']) {
      const tuning = page.getByRole('region', { name: surface, exact: true }).getByRole('button', { name: /Collapse Tuning/ }).locator('..');
      for (const label of ['Speed %', 'Flow %']) {
        const slider = tuning.getByRole('slider', { name: label, exact: true });
        if (state === 'Printing') await expect(slider).toBeEnabled();
        else await expect(slider).toBeDisabled();
      }
      expect(await tuning.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
    }
    await expect(page.getByText('No sensors reported.', { exact: true })).toHaveCount(0);
    await expect(page.locator('[data-fixture-command]')).toHaveCount(0);
  }
});

test('Materials and Tuning disclosures work independently on both printer surfaces', async ({ page }) => {
  await page.route(url => /^https?:$/.test(url.protocol) && (url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname)),
    route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
  for (const width of [1400, 390]) {
    await page.setViewportSize({ width, height: 1000 });
    await page.goto('/src/test/fixtures/printer-sensors.html?sidebar-online&tuning&materials');
    for (const surface of ['card', 'sidebar']) {
      const root = page.getByRole('region', { name: surface, exact: true });
      const tuningToggle = root.getByRole('button', { name: /(?:Collapse|Expand) Tuning/ });
      const materialToggle = root.getByRole('button', { name: /(?:Collapse|Expand) Materials/ });
      const speed = root.getByRole('slider', { name: 'Speed %', exact: true });
      const spool = root.getByText(/^Fixture PLA/);
      await expect(speed).toBeEnabled();
      await expect(spool).toBeVisible();
      const materialPanelId = await materialToggle.getAttribute('aria-controls');
      const materialPanel = page.locator(`[id="${materialPanelId}"]`);
      await materialToggle.click();
      await expect(materialToggle).toHaveAttribute('aria-expanded', 'false');
      await expect(materialPanel).toBeHidden();
      await expect(materialPanel).toHaveCount(1);
      await expect(root.getByRole('button', { name: /Change spool/ })).toHaveCount(0);
      await expect(speed).toBeVisible();
      await page.keyboard.press('Enter');
      await expect(materialPanel).toBeVisible();
      await page.keyboard.press('Space');
      await expect(materialPanel).toBeHidden();
      await page.keyboard.press('Enter');
      await expect(spool).toBeVisible();
      const tuningPanelId = await tuningToggle.getAttribute('aria-controls');
      const tuningPanel = page.locator(`[id="${tuningPanelId}"]`);
      await tuningToggle.click();
      await expect(tuningToggle).toHaveAttribute('aria-expanded', 'false');
      await expect(tuningPanel).toBeHidden();
      await expect(tuningPanel).toHaveCount(1);
      await expect(root.getByRole('slider', { name: 'Speed %', exact: true })).toHaveCount(0);
      await expect(spool).toBeVisible();
      await page.keyboard.press('Space');
      await expect(speed).toBeVisible();
      await expect(speed).toHaveValue('125');
      await expect(root.getByLabel('Observed flow')).toHaveText('Observed: 87.5%');
      await expect(materialToggle).toHaveAttribute('aria-expanded', 'true');
      await expect(page.locator('[data-fixture-command]')).toHaveCount(0);
      expect(await root.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
    }
  }
});

test('detailed and sidebar heater glyphs share the reference paths, colors and temperature-driven brightness', async ({ page }) => {
  await page.setViewportSize({ width: 1400, height: 1200 });
  await page.route(url => /^https?:$/.test(url.protocol) && (url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname)),
    route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
  const states = [
    { name: 'hot', query: '', opacity: '1' },
    { name: 'cold', query: '&cold-heaters', opacity: '0.4' },
    { name: 'missing', query: '&missing-heaters', opacity: '0.4' },
    { name: 'offline', query: '&offline-heaters', opacity: '0.4' },
  ];
  const cold: Record<string, { path: string | null; color: string; opacity: string }> = {};
  for (const state of states) {
    await page.goto(`/src/test/fixtures/printer-sensors.html?sidebar-online${state.query}`);
    for (const kind of ['Nozzle', 'Bed']) {
      const selector = `[data-printer-sensor-section="Temperatures"] [data-sensor-glyph="${kind}"] svg`;
      const expected = await page.getByRole('region', { name: 'card', exact: true }).locator(selector).first().evaluate(node => ({
        path: node.querySelector('path')!.getAttribute('d'), color: getComputedStyle(node).color, opacity: getComputedStyle(node).opacity,
      }));
      expect(expected.opacity).toBe(state.opacity);
      if (state.name === 'cold') cold[kind] = expected;
      const actual = await page.getByRole('region', { name: 'sidebar', exact: true }).locator(selector).first().evaluate(node => ({
        path: node.querySelector('path')!.getAttribute('d'), color: getComputedStyle(node).color, opacity: getComputedStyle(node).opacity,
      }));
      expect(actual).toEqual(expected);
    }
    for (const surface of ['card', 'sidebar']) {
      const root = page.getByRole('region', { name: surface, exact: true });
      await root.locator('[data-printer-sensor-section="Temperatures"]').screenshot({ path: test.info().outputPath(`${surface}-glyphs-${state.name}.png`) });
    }
    await expect(page.locator('[data-fixture-command]')).toHaveCount(0);
  }
  await page.goto(pathToFileURL(resolve(process.cwd(), '..', '..', '..', 'docs', 'design', 'printer-sensors-options.html')).href);
  for (const [id, kind] of [['extruder', 'Nozzle'], ['bed', 'Bed']]) {
    const actual = await page.locator(`tr[data-sensor="${id}"] th svg`).evaluate(node => ({
      path: node.querySelector('path')!.getAttribute('d'), color: getComputedStyle(node).color, opacity: getComputedStyle(node).opacity,
    }));
    expect(actual).toEqual(cold[kind]);
  }
  await page.locator('#panels').screenshot({ path: test.info().outputPath('reference-glyphs-cold.png') });
});

test('sensor groups match existing app disclosures and content typography at matched widths', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 1200 });
  await page.route(url => /^https?:$/.test(url.protocol) && (url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname)),
    route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
  const comparisons: object[] = [];
  for (const contentWidth of [335, 560]) {
    await page.goto('/src/test/fixtures/printer-sensors.html?sidebar-online&group-parity');
    const statisticsToggle = page.getByRole('region', { name: 'sidebar', exact: true }).getByRole('img', { name: 'Expand Statistics' }).locator('..');
    await statisticsToggle.click();
    const existingGroupGap = await page.getByRole('region', { name: 'sidebar', exact: true }).evaluate(node => {
      const sectionFor = (title: string) => [...node.querySelectorAll('section')].find(section =>
        section.querySelector(':scope > div > span[id^="section-heading-"]')?.textContent === title)!;
      return sectionFor('Version').getBoundingClientRect().top - sectionFor('Statistics').getBoundingClientRect().bottom;
    });
    const production = [];
    for (const surface of ['card', 'sidebar']) {
      const root = page.getByRole('region', { name: surface, exact: true });
      await expect(root.getByRole('spinbutton', { name: 'Extruder target temperature' })).toBeVisible();
      await root.evaluate((node, width) => {
        (node as HTMLElement).style.width = `${width + 100}px`;
        for (const section of node.querySelectorAll<HTMLElement>('[data-printer-sensor-section]')) {
          section.style.width = `${width}px`;
        }
      }, contentWidth);
      const metrics = await root.evaluate(node => {
        const surface = node.getAttribute('aria-label')!;
        const thermal = node.querySelector('[data-printer-sensor-section="Temperatures"]')!;
        const misc = node.querySelector('[data-printer-sensor-section="Miscellaneous"]')!;
        const table = thermal.querySelector('table')!;
        const rows = [...table.querySelectorAll('[data-thermal-row]')];
        const columns = rows.map(row => [...row.children].map(cell => cell.getBoundingClientRect().left));
        const font = (element: Element) => {
          const style = getComputedStyle(element);
          return { size: style.fontSize, weight: style.fontWeight, family: style.fontFamily, color: style.color,
            spacing: style.letterSpacing, transform: style.textTransform, line: style.lineHeight };
        };
        const sectionFor = (title: string) => [...node.querySelectorAll('section')].find(section =>
          section.querySelector(':scope > div > span[id^="section-heading-"]')?.textContent === title)!;
        const existing = sectionFor(surface === 'sidebar' ? 'Statistics' : 'Objects');
        const frame = (section: Element) => {
          const style = getComputedStyle(section);
          const toggle = section.querySelector(':scope > [role="button"]')!;
          const title = section.querySelector('span[id^="section-heading-"]')!;
          const body = section.querySelector(':scope > [role="region"]')!;
          const bodyStyle = getComputedStyle(body);
          return { border: style.borderWidth, radius: style.borderRadius, background: style.backgroundColor,
            gap: style.gap, padding: style.padding, heading: font(title),
            toggleHeight: toggle.getBoundingClientRect().height, chevron: toggle.querySelector('svg')!.getBoundingClientRect().width,
            glyphCount: toggle.querySelectorAll('svg').length, bodyPadding: bodyStyle.padding, bodyBackground: bodyStyle.backgroundColor };
        };
        const baselineLabel = surface === 'sidebar' ? existing.querySelector('dt')!
          : [...node.querySelectorAll('p')].find(p => p.textContent === 'Fixture maker')!;
        const baselineValue = surface === 'sidebar' ? existing.querySelector('dd')!
          : [...node.querySelectorAll('span')].find(span => span.textContent === 'Printing')!;
        const fan = misc.querySelector('[data-testid="sensor-fan"]')!;
        const heading = thermal.querySelector('span[id^="section-heading-"]')!;
        const humidity = thermal.querySelector('[aria-label*="Humidity:"]')!;
        const humidityRow = humidity.closest('tr')!;
        const extraReading = thermal.querySelector('[aria-label*="Pressure:"]')!.parentElement!;
        const extraName = extraReading.closest('[data-sensor-name]')!;
        const binary = misc.querySelector('[role="switch"]')!;
        const track = binary.querySelector('[aria-hidden="true"]')!;
        const knob = track.firstElementChild!;
        return {
          width: table.getBoundingClientRect().width,
          tables: thermal.querySelectorAll('table').length,
          headings: [...table.querySelectorAll('thead th')].map(th => th.textContent),
          heading: font(heading),
          miscHeading: font(misc.querySelector('span[id^="section-heading-"]')!),
          existingFrame: frame(existing),
          thermalFrame: frame(thermal.querySelector('section')!),
          miscFrame: frame(misc.querySelector('section')!),
          groupGap: misc.getBoundingClientRect().top - thermal.getBoundingClientRect().bottom,
          baselineLabel: font(baselineLabel),
          baselineValue: font(baselineValue),
          thermalLabel: font(rows[0].querySelector('th')!),
          thermalReading: font(rows[0].querySelector('td:nth-child(3)')!),
          fanLabel: font(fan.querySelector('[data-sensor-name]')!),
          fanReading: font(fan.querySelector('input[type="number"]')!),
          rpm: font(fan.querySelector('[aria-label*="RPM:"]')!),
          humidityLabel: font(humidityRow.querySelector('th')!),
          humidityValue: font(humidity),
          input: font(thermal.querySelector('input[type="number"]')!),
          thermalGlyphs: rows.map(row => row.querySelector('[data-sensor-glyph] svg')!.getBoundingClientRect().width),
          fanGlyphs: [...misc.querySelectorAll('[data-testid]')].filter(row => row.querySelector('[data-sensor-glyph="Fan"]'))
            .map(row => row.querySelector('[data-sensor-glyph] svg')!.getBoundingClientRect().width),
          extraReadingIndent: extraReading.getBoundingClientRect().left - extraName.getBoundingClientRect().left,
          binaryTrack: { width: track.getBoundingClientRect().width, height: track.getBoundingClientRect().height },
          binaryKnob: { width: knob.getBoundingClientRect().width, height: knob.getBoundingClientRect().height },
          binaryHit: { width: binary.getBoundingClientRect().width, height: binary.getBoundingClientRect().height },
          stepFont: font(misc.querySelector('[aria-label^="Decrease"]')!),
          columnSpread: [0, 1, 2, 3].map(index => Math.max(...columns.map(row => row[index])) - Math.min(...columns.map(row => row[index]))),
        };
      });
      expect(metrics.tables).toBe(1);
      expect(metrics.headings).toEqual(['Name', 'State', 'Current', 'Target']);
      expect(metrics.width).toBeCloseTo(contentWidth);
      expect(metrics.thermalGlyphs.every(width => width === 18)).toBe(true);
      expect(metrics.fanGlyphs).toEqual([18, 18, 18]);
      expect(metrics.columnSpread.every(spread => spread < 1)).toBe(true);
      expect(metrics.binaryHit.height).toBe(32);
      expect(metrics.thermalFrame).toEqual(metrics.existingFrame);
      expect(metrics.miscFrame).toEqual(metrics.existingFrame);
      expect(metrics.groupGap).toBeCloseTo(existingGroupGap);
      expect(metrics.thermalLabel).toEqual(metrics.baselineLabel);
      expect(metrics.fanLabel).toEqual(metrics.baselineLabel);
      expect(metrics.thermalReading).toEqual(metrics.baselineValue);
      expect(metrics.fanReading).toEqual(metrics.baselineValue);
      expect(metrics.rpm).toEqual(metrics.baselineValue);
      expect(metrics.humidityLabel).toEqual(metrics.baselineLabel);
      expect(metrics.humidityValue).toEqual(metrics.baselineValue);
      expect(metrics.input).toEqual(metrics.baselineValue);
      await expect(root.getByRole('region', { name: 'Miscellaneous', exact: true }).first()).toBeVisible();
      for (const title of ['Filament', 'Other sensors']) {
        await expect(root.locator(`[data-printer-sensor-section="${title}"]`)).toHaveCount(0);
      }
      for (const id of ['automatic', 'runout', 'diagnostic', 'output']) {
        await expect(root.getByTestId(`sensor-${id}`)).toHaveCount(0);
      }
      for (const title of ['Temperatures', 'Miscellaneous']) {
        const section = root.locator(`[data-printer-sensor-section="${title}"]`);
        const toggle = section.locator('section > [role="button"]');
        await toggle.press('Space');
        await expect(section.locator('[data-sensor-body]')).toBeHidden();
        await expect(toggle).toHaveAttribute('aria-expanded', 'false');
        await toggle.press('Enter');
        await expect(section.locator('[data-sensor-body]')).toBeVisible();
      }
      const disclosureFocus = await root.locator('[data-printer-sensor-section="Miscellaneous"] section > [role="button"]').evaluate(toggle => {
        const divider = toggle.querySelector('.border-t')!;
        const before = { outline: getComputedStyle(toggle).outlineStyle, divider: getComputedStyle(divider).borderTopColor };
        (toggle as HTMLElement).blur();
        const after = { outline: getComputedStyle(toggle).outlineStyle, divider: getComputedStyle(divider).borderTopColor };
        return { before, after };
      });
      expect(disclosureFocus.after.divider).toBe(disclosureFocus.before.divider);
      expect(disclosureFocus.after.outline).toBe('none');
      await test.info().attach(`${surface}-${contentWidth}px-disclosure-focus.json`, { body: JSON.stringify(disclosureFocus), contentType: 'application/json' });
      for (const title of ['Temperatures', 'Miscellaneous']) {
        await root.locator(`[data-printer-sensor-section="${title}"]`).screenshot({ path: test.info().outputPath(`${surface}-${title}-${contentWidth}px.png`) });
      }
      if (contentWidth === 335) {
        for (const title of surface === 'sidebar' ? ['Statistics', 'Version'] : ['Objects']) {
          const existing = root.locator('section').filter({ has: page.locator(`:scope > div > span[id^="section-heading-"]`, { hasText: new RegExp(`^${title}$`) }) });
          await expect(existing).toHaveCount(1);
          await existing.evaluate(node => { (node as HTMLElement).style.width = '335px'; });
          await existing.screenshot({ path: test.info().outputPath(`${surface}-existing-${title}-335px.png`) });
        }
      }
      production.push({ surface, metrics });
    }
    await expect(page.locator('[data-fixture-command]')).toHaveCount(0);
    await page.goto(pathToFileURL(resolve(process.cwd(), '..', '..', '..', 'docs', 'design', 'printer-sensors-options.html')).href);
    await page.locator('.preview').evaluate((node, width) => {
      const element = node as HTMLElement;
      element.style.width = `${width}px`;
      element.style.maxWidth = 'none';
    }, contentWidth);
    const reference = await page.locator('#panels').evaluate(node => {
      const font = (element: Element) => {
        const style = getComputedStyle(element);
        return { size: style.fontSize, weight: style.fontWeight, family: style.fontFamily, color: style.color,
          spacing: style.letterSpacing, transform: style.textTransform, line: style.lineHeight };
      };
      const thermal = node.querySelector('.panel')!;
      const misc = node.querySelectorAll('.panel')[1];
      const fan = misc.querySelector('[data-sensor="cooling"]')!;
      const extraReading = thermal.querySelector('.extra-reading')!;
      const track = misc.querySelector('.toggle-track')!;
      const knob = getComputedStyle(track, '::after');
      const panelStyle = getComputedStyle(thermal);
      const bodyStyle = getComputedStyle(thermal.querySelector('.panel-body')!);
      return {
        width: thermal.querySelector('table')!.getBoundingClientRect().width,
        heading: font(thermal.querySelector('.panel-title')!),
        miscHeading: font(misc.querySelector('.panel-title')!),
        thermalLabel: font(thermal.querySelector('tbody th')!),
        thermalReading: font(thermal.querySelector('.current-cell')!),
        fanLabel: font(fan.querySelector('.output-name')!),
        fanReading: font(fan.querySelector('input[type="number"]')!),
        rpm: font(fan.querySelector('.rpm')!),
        thermalGlyph: thermal.querySelector('.sensor-name svg')!.getBoundingClientRect().width,
        fanGlyph: fan.querySelector('.output-name svg')!.getBoundingClientRect().width,
        extraReadingIndent: extraReading.getBoundingClientRect().left - extraReading.closest('.sensor-name')!.getBoundingClientRect().left,
        binaryTrack: { width: track.getBoundingClientRect().width, height: track.getBoundingClientRect().height },
        binaryKnob: { width: parseFloat(knob.width), height: parseFloat(knob.height) },
        stepFont: font(misc.querySelector('.step-control')!),
        frame: {
          border: panelStyle.borderWidth, radius: panelStyle.borderRadius, background: panelStyle.backgroundColor,
          gap: panelStyle.gap, padding: panelStyle.padding, heading: font(thermal.querySelector('.panel-title')!),
          toggleHeight: thermal.querySelector('.panel-heading button')!.getBoundingClientRect().height,
          chevron: thermal.querySelector('.panel-heading svg')!.getBoundingClientRect().width,
          glyphCount: thermal.querySelectorAll('.panel-heading svg').length,
          bodyPadding: bodyStyle.padding, bodyBackground: bodyStyle.backgroundColor,
        },
      };
    });
    expect(reference.width).toBeCloseTo(contentWidth);
    expect(reference.thermalGlyph).toBe(18);
    expect(reference.fanGlyph).toBe(18);
    await expect(page.getByRole('button', { name: 'Collapse Miscellaneous', exact: true })).toBeVisible();
    for (const { metrics } of production) {
      expect(metrics.heading).toEqual(reference.heading);
      expect(metrics.existingFrame).toEqual(reference.frame);
      expect(metrics.miscHeading).toEqual(reference.miscHeading);
      expect(metrics.thermalLabel).toEqual(reference.thermalLabel);
      expect(metrics.thermalReading).toEqual(reference.thermalReading);
      expect(metrics.fanLabel).toEqual(reference.fanLabel);
      expect(metrics.fanReading).toEqual(reference.fanReading);
      expect(metrics.rpm).toEqual(reference.rpm);
      expect(metrics.extraReadingIndent).toBeCloseTo(reference.extraReadingIndent);
      expect(metrics.binaryTrack).toEqual(reference.binaryTrack);
      expect(metrics.binaryKnob).toEqual(reference.binaryKnob);
      expect(metrics.stepFont).toEqual(reference.stepFont);
    }
    await page.locator('#panels').screenshot({ path: test.info().outputPath(`reference-${contentWidth}px.png`) });
    comparisons.push({ contentWidth, production, reference });
  }
  await test.info().attach('whole-section-parity.json', { body: JSON.stringify(comparisons, null, 2), contentType: 'application/json' });
});

test('humidity glyphs and readings align with the shared Current column without type subtitles', async ({ page }) => {
  await page.route(url => /^https?:$/.test(url.protocol) && (url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname)),
    route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
  for (const width of [1100, 360, 320]) {
    await page.setViewportSize({ width, height: 1200 });
    await page.goto('/src/test/fixtures/printer-sensors.html?sidebar-online');
    for (const surface of ['card', 'sidebar']) {
      const root = page.getByRole('region', { name: surface, exact: true });
      const thermal = root.locator('[data-printer-sensor-section="Temperatures"]');
      const humidity = thermal.getByLabel('Heater Box1 Humidity: 0%', { exact: true });
      await expect(humidity).toBeVisible();
      const row = humidity.locator('xpath=ancestor::tr');
      await expect(row.getByRole('rowheader', { name: 'Heater Box1 Humidity', exact: true })).toHaveText('Humidity');
      await expect(row.locator('td').nth(0)).toBeEmpty();
      await expect(row.locator('td').nth(1)).toHaveText('0%');
      await expect(row.locator('td').nth(2)).toBeEmpty();
      await expect(row.locator('[data-sensor-glyph="Humidity"] svg')).toBeVisible();
      await expect(thermal.getByText('Sensor', { exact: true })).toHaveCount(0);
      await expect(thermal.getByText('Heater', { exact: true })).toHaveCount(0);
      const geometry = await row.evaluate(node => {
        const rect = (element: Element) => element.getBoundingClientRect();
        const value = node.querySelector('[aria-label*="Humidity:"]')!;
        const glyph = node.querySelector('[data-sensor-glyph="Humidity"] svg')!;
        const parent = node.previousElementSibling!.previousElementSibling!;
        const parentGlyph = parent.querySelector('[data-sensor-glyph] svg')!;
        const header = node.closest('table')!.querySelectorAll('thead th')[2];
        return { currentX: rect(node.children[2]).left, headerX: rect(header).left,
          glyphRight: rect(glyph).right, valueLeft: rect(value).left,
          glyphWidth: rect(glyph).width, indent: rect(glyph).left - rect(parentGlyph).left,
          immediatelyAfterParent: parent.getAttribute('data-testid') === 'sensor-temperature_sensor box1',
          sourceId: node.querySelector('[data-sensor-parent]')!.getAttribute('data-sensor-parent'),
          valueRight: rect(value).right,
          currentRight: rect(node.children[2]).right };
      });
      expect(geometry.currentX).toBeCloseTo(geometry.headerX);
      expect(geometry.glyphWidth).toBeCloseTo(18, 3);
      expect(geometry.indent).toBeCloseTo(16, 3);
      expect(geometry.immediatelyAfterParent).toBe(true);
      expect(geometry.sourceId).toBe('temperature_sensor box1');
      expect(geometry.glyphRight).toBeLessThan(geometry.valueLeft);
      expect(geometry.valueRight).toBeLessThanOrEqual(geometry.currentRight);
      await thermal.screenshot({ path: test.info().outputPath(`${surface}-humidity-${width}px.png`) });
    }
    await expect(page.locator('[data-fixture-command]')).toHaveCount(0);
  }
});

test('opened preset menu is bounded, viewport-safe and keyboard dismissible without applying a command', async ({ page }) => {
  await page.route(url => url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname),
    route => route.fulfill({ status: 503, json: { message: 'Hardware access blocked' } }));
  const measurements: object[] = [];
  for (const [width, height] of [[1242, 801], [360, 640], [320, 480]]) {
    await page.setViewportSize({ width, height });
    await page.goto('/src/test/fixtures/printer-sensors.html?sidebar-online');
    for (const surface of ['card', 'sidebar']) {
      const scope = page.getByRole('region', { name: surface, exact: true });
      const trigger = scope.getByRole('button', { name: 'Apply temperature preset' });
      const triggerStyle = await trigger.evaluate(node => ({
        height: node.getBoundingClientRect().height, paddingTop: getComputedStyle(node).paddingTop,
        paddingBottom: getComputedStyle(node).paddingBottom, font: getComputedStyle(node).fontSize,
      }));
      const size = width < 768 ? 44 : 32;
      expect(triggerStyle).toEqual({ height: size, paddingTop: '0px', paddingBottom: '0px', font: '12px' });
      const cooldown = await scope.getByRole('button', { name: 'Cooldown' }).boundingBox();
      expect(cooldown).toMatchObject({ height: size, width: size });
      if (width < 768) {
        const preset = await trigger.boundingBox();
        if (!preset || !cooldown) throw new Error('Heater toolbar is not visible');
        expect(preset.x - cooldown.x - cooldown.width).toBeGreaterThanOrEqual(8);
      }
      await trigger.click();
      const menu = page.getByRole('menu', { name: 'Temperature presets' });
      await expect(menu).toBeVisible();
      await expect(menu.getByRole('menuitem')).toHaveCount(15);
      const bounds = await menu.evaluate(node => ({
        x: node.getBoundingClientRect().x, y: node.getBoundingClientRect().y,
        width: node.getBoundingClientRect().width, height: node.getBoundingClientRect().height,
        client: node.clientHeight, scroll: node.scrollHeight,
        itemHeights: [...node.querySelectorAll('[role="menuitem"]')].map(item => item.getBoundingClientRect().height),
      }));
      expect(bounds.height).toBeLessThanOrEqual(240);
      expect(bounds.scroll).toBeGreaterThan(bounds.client);
      expect(bounds.y).toBeGreaterThanOrEqual(8);
      expect(bounds.y + bounds.height).toBeLessThanOrEqual(height - 8);
      expect(bounds.x).toBeGreaterThanOrEqual(8);
      expect(bounds.x + bounds.width).toBeLessThanOrEqual(width - 8);
      expect(bounds.itemHeights.every(value => value === (width < 768 ? 44 : 28))).toBe(true);
      if (width < 768) {
        const gaps = await menu.getByRole('menuitem').evaluateAll(items =>
          items.slice(1).map((item, index) => item.getBoundingClientRect().top - items[index].getBoundingClientRect().bottom));
        expect(Math.min(...gaps)).toBeGreaterThanOrEqual(8);
      }
      await page.keyboard.press('End');
      await expect(menu.getByRole('menuitem', { name: /^Heater Bed Cooldown,/ })).toBeFocused();
      await page.keyboard.press('Home');
      await expect(menu.getByRole('menuitem', { name: /^Both heaters ABS,/ })).toBeFocused();
      await expect(page.locator('[data-fixture-command]')).toHaveCount(0);
      await menu.screenshot({ path: test.info().outputPath(`${surface}-presets-${width}px.png`) });
      await page.keyboard.press('Escape');
      await expect(menu).toHaveCount(0);
      await expect(trigger).toBeFocused();
      await trigger.press('ArrowUp');
      await expect(page.getByRole('menuitem', { name: /^Heater Bed Cooldown,/ })).toBeFocused();
      await page.keyboard.press('Tab');
      await expect(menu).toHaveCount(0);
      await expect(page.locator('[data-fixture-command]')).toHaveCount(0);
      measurements.push({ width, height, surface, trigger: triggerStyle, menu: bounds });
    }
  }
  await test.info().attach('opened-preset-geometry.json', { body: JSON.stringify(measurements, null, 2), contentType: 'application/json' });
});

test('reference and production heater and fan targets are compact on desktop and touch-sized on mobile', async ({ browser, baseURL }) => {
  const measurements: object[] = [];
  for (const width of [1100, 390, 360, 320]) {
    const fieldHeight = width < 768 ? 44 : 28;
    const fieldGap = width < 768 ? 8 : 4;
    const context = await browser.newContext({ baseURL, viewport: { width, height: 1200 } });
    try {
      const page = await context.newPage();
      await page.route(url => /^https?:$/.test(url.protocol) && (url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname)),
        route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
      await page.goto('/src/test/fixtures/printer-sensors.html?sidebar-online&tuning');
      const input = page.getByRole('region', { name: 'card', exact: true }).getByRole('spinbutton', { name: 'Extruder target temperature' });
      await expect(input).toBeVisible();
      const production = await input.evaluate(node => ({
        visible: node.getBoundingClientRect().height,
        field: node.closest('[data-value-field]')!.getBoundingClientRect().height,
        font: getComputedStyle(node).fontSize,
        padding: getComputedStyle(node).paddingTop,
        paddingLeft: getComputedStyle(node).paddingLeft,
        paddingRight: getComputedStyle(node).paddingRight,
      }));
      const gaps = [];
      for (const surface of ['card', 'sidebar']) {
        const root = page.getByRole('region', { name: surface, exact: true });
        const hotend = await root.getByRole('spinbutton', { name: 'Extruder target temperature' }).boundingBox();
        const bed = await root.getByRole('spinbutton', { name: 'Heater Bed target temperature' }).boundingBox();
        if (!hotend || !bed) throw new Error(`${surface} stacked targets are not visible`);
        const gap = bed.y - hotend.y - hotend.height;
        expect(gap).toBeCloseTo(fieldGap);
        expect(hotend.height).toBe(fieldHeight);
        expect(bed.height).toBe(fieldHeight);
        const fan = root.getByTestId('sensor-fan');
        const targets = await fan.locator('input, button[data-value-action]').evaluateAll(nodes =>
          nodes.map(node => {
            const { width, height, left, right, top, bottom } = node.getBoundingClientRect();
            return { width, height, left, right, top, bottom };
          }));
        expect(targets).toHaveLength(5);
        if (width < 768) {
          for (const [index, rect] of targets.entries()) {
            expect(Math.min(rect.width, rect.height)).toBeGreaterThanOrEqual(44);
            for (const other of targets.slice(index + 1)) {
              expect(Math.max(other.left - rect.right, rect.left - other.right,
                other.top - rect.bottom, rect.top - other.bottom)).toBeGreaterThanOrEqual(8);
            }
          }
        }
        for (const label of ['Speed %', 'Flow %']) {
          const slider = await root.getByRole('slider', { name: label, exact: true }).boundingBox();
          expect(slider?.height).toBe(width < 768 ? 44 : 32);
        }
        await expect.poll(() => root.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
        gaps.push({ surface, gap });
      }
      const area = input.locator('..');
      await area.scrollIntoViewIfNeeded();
      const bounds = await area.boundingBox();
      if (!bounds) throw new Error('Numeric hit area is not visible');
      await page.mouse.click(bounds.x + bounds.width / 2, bounds.y + 1);
      await expect(input).toBeFocused();
      await input.press('Escape');
      await input.press('Tab');
      await expect(input).not.toBeFocused();
      await page.goto(pathToFileURL(resolve(process.cwd(), '..', '..', '..', 'docs', 'design', 'printer-sensors-options.html')).href);
      const reference = await page.locator('.number-field').first().evaluate(node => ({
        visible: node.getBoundingClientRect().height,
        field: node.closest('[data-value-field]')!.getBoundingClientRect().height,
        font: getComputedStyle(node.querySelector('input')!).fontSize,
        padding: getComputedStyle(node.querySelector('input')!).paddingTop,
      }));
      expect(production.visible).toBe(fieldHeight);
      expect(reference.visible).toBe(production.visible);
      expect(production.field).toBe(fieldHeight);
      expect(reference.field).toBe(fieldHeight);
      expect(production.paddingLeft).toBe('2px');
      expect(production.paddingRight).toBe('20px');
      expect(production.font).toBe('12px');
      expect(reference.font).toBe(production.font);
      expect(production.padding).toBe('0px');
      expect(reference.padding).toBe(production.padding);
      expect(await page.locator('.number-field').evaluateAll((nodes, size) => nodes.every(node => node.getBoundingClientRect().height === size), fieldHeight)).toBe(true);
      const referenceGap = await page.locator('.number-field').evaluateAll(nodes => {
        const first = nodes[0].getBoundingClientRect();
        return nodes[1].getBoundingClientRect().top - first.bottom;
      });
      expect(referenceGap).toBeCloseTo(fieldGap);
      const referenceInput = page.locator('input[type="number"]').first();
      const referenceArea = referenceInput.locator('xpath=ancestor::label');
      await referenceArea.scrollIntoViewIfNeeded();
      const referenceBounds = await referenceArea.boundingBox();
      if (!referenceBounds) throw new Error('Reference numeric hit area is not visible');
      await page.mouse.click(referenceBounds.x + referenceBounds.width / 2, referenceBounds.y + 1);
      await expect(referenceInput).toBeFocused();
      measurements.push({ width, production, reference, gaps, referenceGap });
    } finally { await context.close(); }
  }
  await test.info().attach('numeric-geometry.json', { body: JSON.stringify(measurements, null, 2), contentType: 'application/json' });
});

test('both surfaces reject over-limit presets atomically and retain valid, unknown-limit and cooldown actions', async ({ page }) => {
  await page.route(url => url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname),
    route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
  for (const unknown of [false, true]) {
    await page.goto(`/src/test/fixtures/printer-sensors.html?sidebar-online${unknown ? '&unknown-limits' : ''}`);
    const commands = page.locator('[data-fixture-command]');
    let count = 0;
    for (const surface of ['card', 'sidebar']) {
      const scope = page.getByRole('region', { name: surface, exact: true });
      const presets = scope.getByRole('button', { name: 'Apply temperature preset' });
      const choosePreset = async (value: string) => {
        await presets.click();
        await page.locator(`[role="menuitem"][data-temperature-preset="${value}"]`).click();
      };
      if (!unknown) {
        for (const preset of ['PC', 'hotend:PC', 'bed:PC']) {
          await choosePreset(preset);
          await expect(commands).toHaveCount(count);
        }
        await expect(page.getByText(/exceeds maximum.*Nothing sent/).first()).toBeVisible();
      }
      for (const [preset, targets] of unknown ? [
        ['PC', { hotend: 280, bed: 110 }], ['hotend:PC', { hotend: 280 }], ['bed:PC', { bed: 110 }],
      ] as const : [
        ['PLA', { hotend: 210, bed: 60 }], ['hotend:PLA', { hotend: 210 }], ['bed:PLA', { bed: 60 }],
      ] as const) {
        await choosePreset(preset);
        await expect(commands).toHaveCount(++count);
        await expect(commands.last()).toHaveText(JSON.stringify({ printerId: `sensor-poc-${surface}`, ...targets }));
      }
      await scope.getByRole('button', { name: 'Cooldown' }).click();
      await expect(commands).toHaveCount(++count);
      await expect(commands.last()).toHaveText(JSON.stringify({ printerId: `sensor-poc-${surface}`, hotend: 0, bed: 0 }));
    }
  }
});

test('unknown heater limits warn accessibly while allowing integer entry on both surfaces', async ({ page }) => {
  await page.route(url => url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname),
    route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
  await page.goto('/src/test/fixtures/printer-sensors.html?sidebar-online&unknown-limits');
  const commands = page.locator('[data-fixture-command]');
  let count = 0;
  for (const surface of ['card', 'sidebar']) {
    const scope = page.getByRole('region', { name: surface, exact: true });
    await expect(scope.getByRole('button', { name: 'Cooldown' })).toBeEnabled();
    for (const [name, heater] of [['Extruder', 'hotend'], ['Heater Bed', 'bed']] as const) {
      const input = scope.getByRole('spinbutton', { name: `${name} target temperature` });
      await expect(input).toBeEnabled();
      await expect(input).not.toHaveAttribute('max');
      await expect(input).toHaveAccessibleDescription(new RegExp(`${name} maximum temperature unknown.*firmware limits.*does not enforce an upper bound`));
      await expect(scope.getByRole('button', { name: `${name} temperature limit` })).toBeVisible();
      await expect(scope.locator('[data-sensor-name]').filter({ hasText: name }).getByText('Max unknown', { exact: true })).toBeVisible();
      await input.fill('65.5');
      await input.press('Enter');
      await input.press('Tab');
      await expect(commands).toHaveCount(count);
      await input.fill('65');
      await input.press('Enter');
      await input.press('Tab');
      await expect(commands).toHaveCount(++count);
      await expect(commands.last()).toHaveText(JSON.stringify({ printerId: `sensor-poc-${surface}`, [heater]: 65 }));
      await expect(input).toHaveAccessibleDescription(/maximum temperature unknown/);
    }
  }
  await page.setViewportSize({ width: 320, height: 1000 });
  await expect.poll(() => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});

test('both production surfaces enforce persisted heater limits and integer commands without descriptors', async ({ page }) => {
  await page.route(url => url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname),
    route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
  await page.goto('/src/test/fixtures/printer-sensors.html?sidebar-online');
  const commands = page.locator('[data-fixture-command]');
  let count = 0;
  for (const surface of ['card', 'sidebar']) {
    const scope = page.getByRole('region', { name: surface, exact: true });
    for (const [name, maximum, fractional, integer, heater] of [
      ['Extruder', 250, '210.5', '220', 'hotend'],
      ['Heater Bed', 100, '60.5', '65', 'bed'],
    ] as const) {
      const input = scope.getByRole('spinbutton', { name: `${name} target temperature` });
      await expect(input).toBeEnabled();
      await expect(input).toHaveAttribute('max', String(maximum));
      await expect(input).toHaveAttribute('step', '1');
      for (const invalid of [String(maximum + 1), '2100', fractional]) {
        await input.fill(invalid);
        await input.press('Enter');
        await input.press('Tab');
        await expect(input).toHaveAttribute('aria-invalid', 'true');
        await expect(commands).toHaveCount(count);
      }
      await input.fill(integer);
      await input.press('Enter');
      await input.press('Tab');
      await expect(commands).toHaveCount(++count);
      await expect(commands.last()).toHaveText(JSON.stringify({ printerId: `sensor-poc-${surface}`, [heater]: Number(integer) }));
    }
  }
});

test('sensor target text and boundaries remain legible in every shipping theme', async ({ page }) => {
  await page.route(url => url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname),
    route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
  await page.goto('/src/test/fixtures/printer-sensors.html');
  const input = page.getByRole('region', { name: 'card', exact: true }).getByRole('spinbutton', { name: 'Set Part Cooling Speed' });
  await expect(input).toBeVisible();
  await page.addStyleTag({ content: '* { transition: none !important; animation: none !important; }' });
  for (const theme of SELECTABLE_THEMES) {
    await page.evaluate(value => { document.documentElement.dataset.theme = value; }, theme);
    const contrast = await input.evaluate(element => {
      const context = document.createElement('canvas').getContext('2d');
      if (!context) throw new Error('Canvas color conversion unavailable');
      const luminance = (color: string) => {
        context.clearRect(0, 0, 1, 1);
        context.fillStyle = color;
        context.fillRect(0, 0, 1, 1);
        const [red, green, blue] = Array.from(context.getImageData(0, 0, 1, 1).data).slice(0, 3).map(channel => {
          const normalized = channel / 255;
          return normalized <= 0.04045 ? normalized / 12.92 : ((normalized + 0.055) / 1.055) ** 2.4;
        });
        return red * 0.2126 + green * 0.7152 + blue * 0.0722;
      };
      const ratio = (first: string, second: string) => {
        const values = [luminance(first), luminance(second)];
        return (Math.max(...values) + 0.05) / (Math.min(...values) + 0.05);
      };
      const style = getComputedStyle(element);
      return { text: ratio(style.color, style.backgroundColor), boundary: ratio(style.borderColor, style.backgroundColor) };
    });
    expect(contrast.text, `${theme} target text`).toBeGreaterThanOrEqual(4.5);
    expect(contrast.boundary, `${theme} target boundary`).toBeGreaterThanOrEqual(3);
  }
});

test('sensor controls fit card and sidebar widths on desktop and mobile without hardware access', async ({ page }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.route(url => url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname),
    route => route.fulfill({ status: 503, json: { message: 'Isolated sensor fixture: hardware access blocked' } }));
  await page.goto('/src/test/fixtures/printer-sensors.html');
  const card = page.getByRole('region', { name: 'card', exact: true });
  const sidebar = page.getByRole('region', { name: 'sidebar', exact: true });
  await expect(card.getByText('Second Nozzle', { exact: true })).toBeVisible();
  await expect(page.getByText('Primary Nozzle', { exact: true })).toHaveCount(0);
  await expect(card.getByRole('spinbutton', { name: 'Set Part Cooling Speed' })).toBeEnabled();
  await expect(sidebar.getByRole('spinbutton', { name: 'Set Part Cooling Speed' })).toBeDisabled();
  await expect(card.getByTestId('sensor-controller')).toContainText('Unavailable');
  await expect(card.getByRole('spinbutton', { name: 'Set Controller Fan Speed' })).toBeEnabled();
  await expect(card.getByRole('spinbutton', { name: 'X absolute target' })).toBeEnabled();
  await expect(card.getByRole('spinbutton', { name: 'Z absolute target' })).toBeEnabled();
  await expect(sidebar.getByRole('spinbutton', { name: 'X absolute target' })).toBeDisabled();
  await expect(page.getByRole('button', { name: /GO/ })).toHaveCount(0);
  for (const [name, width, height] of [['desktop', 1100, 1300], ['mobile', 360, 1000], ['narrow', 320, 1000]] as const) {
    await page.setViewportSize({ width, height });
    await card.getByRole('spinbutton', { name: 'Set Part Cooling Speed' }).fill('65');
    await expect(card.getByRole('spinbutton', { name: 'Set Heater Box1 Target' })).toBeEnabled();
    await expect(card.getByRole('button', { name: /^Apply Set/ })).toHaveCount(0);
    await expect(card.getByRole('region', { name: 'Miscellaneous', exact: true }).first()).toBeVisible();
    await expect(card.getByRole('slider', { name: 'Set Part Cooling Speed slider' })).toBeEnabled();
    await expect(sidebar.getByRole('slider', { name: 'Set Part Cooling Speed slider' })).toBeDisabled();
    await expect(card.getByRole('switch', { name: 'Set Case Light Power' })).toBeEnabled();
    await expect(card.getByTestId('sensor-filter')).not.toContainText('RPM');
    for (const root of [card, sidebar]) {
      for (const id of ['automatic', 'runout', 'diagnostic', 'output']) {
        await expect(root.getByTestId(`sensor-${id}`)).toHaveCount(0);
      }
      for (const title of ['Filament', 'Other sensors']) {
        await expect(root.locator(`[data-printer-sensor-section="${title}"]`)).toHaveCount(0);
      }
    }
    await expect.poll(() => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
    const undersized = await card.locator('input[type="number"], input[type="range"], button[role="switch"], button[data-value-action]').evaluateAll(elements =>
      elements.filter(element => /^(Set |Extruder target|Heater Bed target|Reset |Increase |Decrease )/.test(element.getAttribute('aria-label') ?? '')).filter(element => {
        const rect = element.getBoundingClientRect();
        return rect.height < 24 || rect.width < 24;
      }).map(element => element.getAttribute('aria-label')));
    expect(undersized).toEqual([]);
    const numericHeights = await card.locator('[data-value-field] input[type="number"]').evaluateAll(elements =>
      elements.map(element => element.getBoundingClientRect().height));
    expect(numericHeights.every(height => height === (width < 768 ? 44 : 28))).toBe(true);
    const clippedCells = await card.locator('table td').evaluateAll(cells =>
      cells.filter(cell => cell.scrollWidth > cell.clientWidth + 1).map(cell => cell.textContent));
    expect(clippedCells).toEqual([]);
    const rowBorders = await card.locator('table tbody tr').evaluateAll(rows =>
      rows.map(row => getComputedStyle(row).borderBottomWidth));
    expect(rowBorders.every(border => border === '0px')).toBe(true);
    await page.screenshot({ path: test.info().outputPath(`sensors-${name}.png`), fullPage: true });
    await card.getByRole('spinbutton', { name: 'Set Part Cooling Speed' }).press('Escape');
    for (const [surface, scope] of [['card', card], ['sidebar', sidebar]] as const) {
      for (const section of ['Move', 'Temperatures', 'Miscellaneous']) {
        const region = section === 'Move' ? scope.locator('[data-printer-coordinate-row]')
          : scope.getByRole('region', { name: section, exact: true }).first();
        await region.scrollIntoViewIfNeeded();
        await region.screenshot({ path: test.info().outputPath(`${surface}-${section.toLowerCase().replaceAll(' ', '-')}-${name}.png`) });
      }
    }
    await card.getByRole('button', { name: 'Relative', exact: true }).click();
    await expect(card.getByRole('spinbutton', { name: 'Z movement amount' })).toBeEnabled();
    await card.locator('[data-printer-coordinate-row]').screenshot({ path: test.info().outputPath(`card-relative-${name}.png`) });
    await card.getByRole('button', { name: 'Absolute', exact: true }).click();
  }
  expect(errors).toEqual([]);
});

test('real sensor controls submit direct actions once and never send stale same-row drafts', async ({ page }) => {
  await page.route(url => url.pathname.startsWith('/api/') || !['localhost', '127.0.0.1'].includes(url.hostname),
    route => route.fulfill({ status: 503, json: { message: 'Isolated fixture: hardware access blocked' } }));
  await page.goto('/src/test/fixtures/printer-sensors.html');
  const card = page.getByRole('region', { name: 'card', exact: true });
  const commands = page.locator('[data-fixture-command]');
  const input = card.getByRole('spinbutton', { name: 'Set Part Cooling Speed' });
  await input.fill('65');
  await card.getByRole('button', { name: 'Reset Part Cooling Speed to 0%' }).click();
  await expect(commands).toHaveCount(1);
  await expect(commands.last()).toContainText('"value":0');
  await input.fill('65');
  await card.getByRole('button', { name: 'Increase Part Cooling Speed' }).click();
  await expect(commands).toHaveCount(2);
  await expect(commands.last()).toContainText('"value":66');
  await input.fill('72');
  await input.press('Enter');
  await input.press('Tab');
  await expect(commands).toHaveCount(3);
  await expect(commands.last()).toContainText('"value":72');
  await input.fill('63');
  await input.press('Tab');
  await expect(commands).toHaveCount(4);
  await expect(commands.last()).toContainText('"value":63');

  await input.fill('95');
  const slider = card.getByRole('slider', { name: 'Set Part Cooling Speed slider' });
  await slider.scrollIntoViewIfNeeded();
  const bounds = await slider.boundingBox();
  expect(bounds).not.toBeNull();
  await page.mouse.move(bounds!.x + bounds!.width * 0.3, bounds!.y + bounds!.height / 2);
  await page.mouse.down();
  await page.mouse.move(bounds!.x + bounds!.width * 0.6, bounds!.y + bounds!.height / 2);
  await expect(commands).toHaveCount(4);
  const finalValue = Number(await slider.inputValue());
  await page.mouse.up();
  await expect(commands).toHaveCount(5);
  await expect(commands.last()).toContainText(`"value":${finalValue}`);
  expect(finalValue).not.toBe(95);
  await slider.focus();
  await slider.press('ArrowRight');
  await expect(commands).toHaveCount(6);

  const target = card.getByRole('spinbutton', { name: 'Extruder target temperature' });
  await target.fill('220');
  await target.press('Enter');
  await target.press('Tab');
  await expect(commands).toHaveCount(7);
  await expect(commands.last()).toHaveText('{"printerId":"sensor-poc-card","hotend":220}');
  await expect(card.getByText('205.0°C', { exact: true })).toBeVisible();
  await card.getByRole('switch', { name: 'Set Case Light Power' }).click();
  await expect(commands).toHaveCount(8);
  await expect(commands.last()).toContainText('"sensorId":"light","quantity":"Power","value":1');
});
