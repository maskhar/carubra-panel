const { test, expect } = require('@playwright/test');

async function open(page, nineRouter = { enabled: true, fetchQuotas: true }) {
  await page.goto('/panel/');
  await page.evaluate((settings) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      display: { language: 'en' }, night: { enabled: false }, rules: [], shortcuts: [],
      nineRouter: settings,
      pages: [{ id: 'one', title: 'Quotas', enabled: true, widgets: [
        { id: 'router', type: 'nine-router', x: 0, y: 0, w: 8, h: 5, options: {} },
      ] }],
    }));
  }, nineRouter);
  await page.reload();
}

test('9Router widget lists accounts and quota windows', async ({ page }) => {
  await open(page);
  await expect(page.locator('.nr-account')).toHaveCount(2);
  await expect(page.locator('.nr-account').first()).toContainText('Demo coding account');
  await expect(page.locator('.nr-account').first()).toContainText('68%');
  await expect(page.locator('.nr-account').first()).toContainText('Weekly');
});

test('9Router widget explains consent and login states', async ({ page }) => {
  await open(page, { enabled: true, fetchQuotas: false });
  await expect(page.locator('.nr-account').first()).toContainText('Live quota fetching is off');
  await page.evaluate(async () => {
    const { D, emit } = await import('/panel/main.js');
    D.nineRouter = { configured: true, status: 'login-required', accounts: [] };
    emit('nine-router');
  });
  await expect(page.locator('.w-nine-router')).toContainText('9Router login required');
});

test('9Router widget stays empty when disabled', async ({ page }) => {
  await open(page, { enabled: false, fetchQuotas: false });
  await expect(page.locator('.w-nine-router')).toContainText('Enable 9Router quotas');
});
