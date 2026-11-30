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

test('9Router account emails remain visible as names in the account list and quota ring', async ({ page }) => {
  const account = 'codex.personal@example.test';
  await page.goto('/panel/');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      display: { language: 'en' }, night: { enabled: false }, rules: [], shortcuts: [],
      nineRouter: { enabled: true, fetchQuotas: true },
      pages: [{ id: 'one', title: 'Quotas', enabled: true, widgets: [
        { id: 'router', type: 'nine-router', x: 0, y: 0, w: 8, h: 5, options: {} },
        { id: 'ring', type: 'quotaring', x: 8, y: 0, w: 4, h: 3,
          options: { provider: 'nine-router@aaaaaaaaaaaaaaaaaaaaaaaa', limit: '9r:bbbbbbbbbbbbbbbbbbbbbbbb' } },
      ] }],
    }));
  });
  await page.reload();
  await page.evaluate(async (name) => {
    const { D, emit } = await import('/panel/main.js');
    D.nineRouter = { configured: true, status: 'ready', accounts: [{
      key: 'aaaaaaaaaaaaaaaaaaaaaaaa', provider: 'Codex', name, active: true,
      quotas: [{ key: 'bbbbbbbbbbbbbbbbbbbbbbbb', name: 'Session', remainingPercent: 61, resetsAt: Date.now() + 3600_000 }],
    }] };
    emit('nine-router');
  }, account);
  await expect(page.locator('.w-nine-router .nr-head > strong')).toHaveText(account);
  await expect(page.locator('.w-quotaring .g-label')).toContainText(account);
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

test('9Router dashboard password has a separate masked field and never enters settings JSON', async ({ page }) => {
  await page.goto('/settings/#general');
  await page.evaluate(async () => {
    const original = window.fetch;
    window.__credentialRequest = null;
    window.fetch = (url, options) => String(url).startsWith('/api/nine-router/credential')
      ? options?.method === 'PUT'
        ? (window.__credentialRequest = JSON.parse(options.body), Promise.resolve(Response.json({ status: 'ready' })))
        : Promise.resolve(Response.json({ supported: true, passwordSet: !!window.__credentialRequest }))
      : original(url, options);
    await refreshNineRouterCredential();
  });
  const password = page.getByLabel('9Router dashboard password');
  await expect(password).toBeVisible();
  await expect(password).toHaveAttribute('type', 'password');
  await expect(page.getByRole('button', { name: 'Show password' })).toBeVisible();
  await password.fill('ui-test-password-not-a-real-secret');
  expect(await page.evaluate(() => JSON.stringify(cfg))).not.toContain('ui-test-password-not-a-real-secret');
  await page.getByRole('button', { name: 'Show password' }).click();
  await expect(password).toHaveAttribute('type', 'text');
  await expect(page.getByRole('button', { name: 'Hide password' })).toHaveAttribute('aria-pressed', 'true');
  await page.locator('#langSel').selectOption('id');
  await expect(page.getByRole('button', { name: 'Sembunyikan password' })).toBeVisible();
  await page.locator('#langSel').selectOption('en');
  await expect(page.getByRole('button', { name: 'Hide password' })).toBeVisible();
  await page.getByRole('button', { name: 'Save password & connect' }).click();
  await expect(page.locator('#nineRouterCredentialState')).toContainText('Connected to 9Router');
  expect(await page.evaluate(() => window.__credentialRequest)).toEqual({ port: 20128, password: 'ui-test-password-not-a-real-secret' });
  expect(await page.evaluate(() => JSON.stringify(cfg))).not.toContain('ui-test-password-not-a-real-secret');
  await expect(password).toBeEmpty();
});

test('9Router widget stays empty when disabled', async ({ page }) => {
  await open(page, { enabled: false, fetchQuotas: false });
  await expect(page.locator('.w-nine-router')).toContainText('Enable 9Router quotas');
});

const accounts = [
  ...['Work', 'Personal', 'Team', 'Second Codex', 'Claude', 'Gemini', 'Cursor', 'Backup 1', 'Backup 2', 'Backup 3'].map((name, i) => ({
    key: (i + 1).toString(16).repeat(24), provider: i < 4 ? 'Codex' : name.split(' ')[0], name, plan: 'Pro', active: i < 4,
    quotas: i < 4 ? [{ key: (i + 1).toString(16).repeat(24), name: 'Weekly', remainingPercent: 75 - i * 10, resetsAt: Date.now() + 86400_000 }] : [],
  })),
];

test('AI quotas displays each active 9Router account separately and omits inactive accounts', async ({ page }) => {
  await page.goto('/panel/');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      display: { language: 'en' }, night: { enabled: false }, rules: [], shortcuts: [],
      nineRouter: { enabled: true, fetchQuotas: true },
      pages: [{ id: 'one', title: 'Quotas', enabled: true, widgets: [
        { id: 'quotas', type: 'quotas', x: 0, y: 0, w: 12, h: 6, options: { rotate: false, pageSize: 0 } },
      ] }],
    }));
  });
  await page.reload();
  await page.evaluate(async (list) => {
    const { D, emit } = await import('/panel/main.js');
    D.nineRouter = { configured: true, status: 'ready', accounts: list };
    emit('nine-router');
  }, accounts);
  const cards = page.locator('.w-quotas .q-name').filter({ hasText: '9Router · Codex ·' });
  await expect(cards).toHaveCount(4);
  await expect(page.locator('.w-quotas')).toContainText('Work');
  await expect(page.locator('.w-quotas')).toContainText('Second Codex');
  await expect(page.locator('.w-quotas')).not.toContainText('Backup 1');
  await page.setViewportSize({ width: 375, height: 812 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  await page.evaluate(async () => {
    const { D, emit } = await import('/panel/main.js');
    D.nineRouter = { configured: true, status: 'login-required', accounts: [] };
    emit('nine-router');
  });
  await expect(page.locator('.w-quotas .q-router-status')).toContainText('9Router login required');
  await expect(page.locator('.w-quotas .q-name').filter({ hasText: '9Router · Codex ·' })).toHaveCount(0);
});

test('Quota ring pins one account/window and reports that account as inactive without fallback', async ({ page }) => {
  await page.goto('/panel/');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      display: { language: 'en' }, night: { enabled: false }, rules: [], shortcuts: [],
      nineRouter: { enabled: true, fetchQuotas: true },
      pages: [{ id: 'one', title: 'Ring', enabled: true, widgets: [
        { id: 'ring', type: 'quotaring', x: 0, y: 0, w: 3, h: 3,
          options: { provider: 'nine-router@222222222222222222222222', limit: '9r:aaaaaaaaaaaaaaaaaaaaaaaa' } },
      ] }],
    }));
  });
  await page.reload();
  const ring = page.locator('.w-quotaring');
  await page.evaluate(async () => {
    const { D, emit } = await import('/panel/main.js');
    D.nineRouter = { configured: true, status: 'ready', accounts: [
      { key: '222222222222222222222222', provider: 'Codex', name: 'Personal', active: true,
        quotas: [{ key: 'aaaaaaaaaaaaaaaaaaaaaaaa', name: 'Weekly', remainingPercent: 42, resetsAt: Date.now() + 86400_000 },
          { key: 'cccccccccccccccccccccccc', name: '5h', remainingPercent: 60, resetsAt: Date.now() + 3600_000 }] },
      { key: '333333333333333333333333', provider: 'Codex', name: 'Work', active: true,
        quotas: [{ key: 'bbbbbbbbbbbbbbbbbbbbbbbb', name: 'Weekly', remainingPercent: 88, resetsAt: Date.now() + 86400_000 }] },
    ] };
    emit('nine-router');
  });
  await expect(ring.locator('.g-label')).toContainText('Personal · Weekly');
  await page.evaluate(async () => {
    const { D, emit } = await import('/panel/main.js');
    D.nineRouter.accounts[0].quotas.reverse();
    emit('nine-router');
  });
  await expect(ring.locator('.g-label')).toContainText('Personal · Weekly');
  await page.evaluate(async () => {
    const { D, emit } = await import('/panel/main.js');
    D.nineRouter.accounts[0].active = false;
    D.nineRouter.accounts[0].quotas = [];
    emit('nine-router');
  });
  await expect(ring).toContainText('Account inactive');
  await expect(ring.locator('.g-label')).toContainText('Personal');
  await expect(ring.locator('.g-label')).not.toContainText('Work');
});

test('Quota ring account picker shows local active accounts and their real quota-window labels', async ({ page }) => {
  await page.goto('/settings/#pages');
  await page.waitForFunction(() => typeof cfg === 'object' && typeof optionField === 'function' && widgetDef('quotaring'));
  await page.evaluate((list) => {
    const original = window.fetch;
    window.fetch = (url, opts) => String(url).endsWith('/api/nine-router/quotas')
      ? Promise.resolve(Response.json({ status: 'ready', accounts: list }))
      : String(url).endsWith('/api/quotas')
        ? Promise.resolve(Response.json({ providers: [] })) : original(url, opts);
  }, accounts);
  await page.evaluate(() => {
    window.__w = { type: 'quotaring', options: { provider: 'claude', limit: '0' } };
    const box = document.createElement('div'); box.id = 'probe';
    box.append(optionField(window.__w, widgetDef('quotaring').options.find((o) => o.key === 'provider')));
    document.body.prepend(box);
  });
  const provider = page.locator('#probe select');
  await expect(provider.locator('option').filter({ hasText: '9Router · Codex · Work' })).toHaveCount(1);
  await provider.selectOption('nine-router@111111111111111111111111');
  await expect.poll(() => page.evaluate(() => window.__w.options.provider)).toBe('nine-router@111111111111111111111111');
  await page.evaluate(() => {
    const box = document.querySelector('#probe');
    box.replaceChildren(optionField(window.__w, widgetDef('quotaring').options.find((o) => o.key === 'limit')));
  });
  await expect(page.locator('#probe option').filter({ hasText: 'Weekly' })).toHaveCount(1);
});
