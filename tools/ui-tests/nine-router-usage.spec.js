const { test, expect } = require('@playwright/test');

test('9Router usage has independent summary, trend, breakdown and recent-request widgets', async ({ page }, testInfo) => {
  await page.goto('/panel/');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      display: { language: 'en' }, night: { enabled: false }, rules: [], shortcuts: [],
      nineRouter: { enabled: true, fetchQuotas: false },
      pages: [{ id: 'usage', title: '9Router usage', enabled: true, widgets: [
        { id: 'summary', type: 'nine-router-usage', x: 0, y: 0, w: 6, h: 3, options: { section: 'summary', period: '7d' } },
        { id: 'trend', type: 'nine-router-usage', x: 6, y: 0, w: 6, h: 3, options: { section: 'trend', metric: 'tokens', period: '24h' } },
        { id: 'breakdown', type: 'nine-router-usage', x: 0, y: 3, w: 6, h: 3, options: { section: 'breakdown', dimension: 'account', period: '7d' } },
        { id: 'recent', type: 'nine-router-usage', x: 6, y: 3, w: 6, h: 3, options: { section: 'recent', period: '7d' } },
      ] }],
    }));
  });
  await page.reload();
  const widgets = page.locator('.w-nine-router-usage');
  await expect(widgets).toHaveCount(4);
  await expect(widgets.nth(0)).toContainText('Requests');
  await expect(widgets.nth(0)).toContainText('Estimated cost');
  await expect(widgets.nth(1)).toContainText('Last 24 hours');
  await expect(widgets.nth(1).locator('svg[aria-label]')).toBeVisible();
  await expect(widgets.nth(1).locator('details summary')).toHaveText('Show exact values');
  await widgets.nth(1).locator('details summary').click();
  await expect(widgets.nth(1).locator('.nru-row')).toHaveCount(7);
  await widgets.nth(1).locator('details summary').focus();
  await page.evaluate(async () => {
    const { D, emit } = await import('/panel/main.js');
    D.nineRouterUsage['24h'] = { ...D.nineRouterUsage['24h'], updatedAt: Date.now() };
    emit('nine-router-usage');
  });
  await expect(widgets.nth(1).locator('details')).toHaveAttribute('open', '');
  await expect(widgets.nth(1).locator('details summary')).toBeFocused();
  await expect(widgets.nth(2)).toContainText('Demo coding account');
  await expect(widgets.nth(3)).toContainText('gpt-demo');
  await expect(widgets.nth(3)).toContainText('Codex');
  expect((await widgets.allTextContents()).join(' ')).not.toContain('remaining quota');

  await page.setViewportSize({ width: 375, height: 812 });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  await page.screenshot({ path: testInfo.outputPath('usage-phone.png') });
  await page.setViewportSize({ width: 812, height: 375 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  await page.setViewportSize({ width: 1280, height: 800 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  await page.screenshot({ path: testInfo.outputPath('usage-tablet.png') });
});

test('9Router usage shows disabled and login-required states without exposing router credentials', async ({ page }) => {
  await page.goto('/panel/');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ display: { language: 'id' }, night: { enabled: false },
      nineRouter: { enabled: false }, pages: [{ id: 'usage', enabled: true, widgets: [
        { id: 'summary', type: 'nine-router-usage', x: 0, y: 0, w: 6, h: 4, options: {} },
      ] }] }));
  });
  await page.reload();
  const widget = page.locator('.w-nine-router-usage');
  await expect(widget).toContainText('Aktifkan 9Router');
  await page.evaluate(async () => {
    const { D, emit } = await import('/panel/main.js');
    D.nineRouterUsage['7d'] = { configured: true, status: 'login-required', period: '7d' };
    emit('nine-router-usage');
  });
  await expect(widget).toContainText('Periksa password dashboard');
  await expect(widget.getByRole('button', { name: 'Coba lagi' })).toBeVisible();
  await page.evaluate(async () => {
    const { D, emit } = await import('/panel/main.js');
    D.nineRouterUsage['7d'] = { configured: true, status: 'invalid-password', period: '7d' };
    emit('nine-router-usage');
  });
  await expect(widget).toContainText('Password dashboard ditolak');
  await expect(widget.getByRole('button', { name: 'Coba lagi' })).toHaveCount(0);
  expect((await widget.textContent())).not.toContain('auth_token');
});

test('9Router usage widget exposes four sections and period choices in Settings', async ({ page }) => {
  await page.goto('/settings/#pages');
  const definition = await page.waitForFunction(() => typeof widgetDef === 'function' && widgetDef('nine-router-usage'));
  expect(await definition.jsonValue()).toMatchObject({ name: '9Router usage' });
  expect(await page.evaluate(() => widgetDef('nine-router-usage').options.map((o) => o.key))).toEqual(['section', 'period', 'metric', 'dimension']);
  expect(await page.evaluate(() => widgetDef('nine-router-usage').options[0].choices.map((o) => o[0])))
    .toEqual(['summary', 'trend', 'breakdown', 'recent']);
  expect(await page.evaluate(() => widgetDef('nine-router-usage').options[1].choices.map((o) => o[0])))
    .toEqual(['today', '24h', '7d', '30d', '60d', 'all']);
});

test('9Router usage inside Smart Stack loads its own period without a standalone widget', async ({ page }) => {
  await page.goto('/panel/');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ display: { language: 'en' }, night: { enabled: false },
      nineRouter: { enabled: true, fetchQuotas: false }, pages: [{ id: 'usage', enabled: true, widgets: [
        { id: 'usage-stack', type: 'stack', x: 0, y: 0, w: 6, h: 4, options: {
          widgets: [{ type: 'nine-router-usage', options: { period: '30d', section: 'summary' } }],
        } },
      ] }] }));
  });
  await page.reload();
  await expect(page.locator('.w-stack .w-nine-router-usage')).toContainText('148');
  expect(await page.evaluate(async () => (await import('/panel/main.js')).D.nineRouterUsage['30d']?.status)).toBe('ready');
});
