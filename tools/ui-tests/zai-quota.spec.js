// Z.ai quotas are off by default: the shared list leaves Z.ai out until it is ticked, and a widget shows the Z.ai
// card only when Z.ai is among its providers.
const { test, expect } = require('@playwright/test');

const NOW = Date.now();
const QUOTAS = {
  providers: [
    { id: 'claude', name: 'Claude', plan: 'Max', updatedAt: NOW, limits: [{ label: '5 hour', percent: 40, resetsAt: NOW + 3600_000 }] },
    { id: 'zai', name: 'Z.ai', plan: 'pro', updatedAt: NOW, extra: null,
      limits: [{ label: '5-hour', percent: 42.5, resetsAt: NOW + 3600_000, windowSec: 18000 },
               { label: 'Weekly', percent: 8.1, resetsAt: NOW + 4 * 86400_000, windowSec: 604800 }] },
  ],
};

/** A panel with one AI quotas widget and the given shared list (`undefined` = no codexBar key at all). */
async function panel(page, options, shared) {
  await page.goto('/panel/style.css');
  await page.evaluate(({ options, shared }) => {
    localStorage.clear();
    const cfg = { night: { enabled: false }, rules: [], shortcuts: [], display: { idleReturnSec: 0 },
      pages: [{ id: 'p', title: 'P', widgets: [{ id: 'w', x: 0, y: 0, w: 12, h: 6, type: 'quotas', options: { rotate: false, pageSize: 0, ...options } }] }] };
    if (shared !== undefined) cfg.codexBar = { providers: shared, rotate: false, pageSize: 0, rotateInterval: 8 };
    localStorage.setItem('pb-demo-config', JSON.stringify(cfg));
  }, { options, shared });
  await page.goto('/panel/');
  await expect(page.locator('.w-quotas')).toHaveCount(1);
  await page.evaluate(async (q) => {
    const { D, emit } = await import('/panel/main.js');
    D.quotas = q;
    emit('quotas');
  }, QUOTAS);
}

const cards = (page) => page.locator('.w-quotas .q-card:not(.q-overview-card) .q-name');

test('with the default shared list the Z.ai card stays hidden', async ({ page }) => {
  await panel(page, {}, undefined);
  await expect(cards(page)).toHaveText(['Claude']);
});

test('a widget that picks Z.ai shows its card', async ({ page }) => {
  await panel(page, { providers: ['zai'] }, ['claude']);
  await expect(cards(page)).toHaveText(['Z.ai']);
});

test('ticking Z.ai in the shared list shows its card', async ({ page }) => {
  await panel(page, {}, ['claude', 'zai']);
  await expect(cards(page)).toHaveText(['Claude', 'Z.ai']);
});

test('the Z.ai card shows the plan level and both windows', async ({ page }) => {
  await panel(page, { providers: ['zai'] }, ['claude']);
  const card = page.locator('.w-quotas .q-card:not(.q-overview-card)');
  await expect(card.locator('.q-plan')).toHaveText('pro');
  await expect(card.locator('.q-label')).toHaveText(['5-hour', 'Weekly']);
});

test('Settings: Z.ai is unticked by default, and ticking it adds it to the shared list', async ({ page }) => {
  await page.goto('/settings/');
  await page.waitForFunction(() => typeof cfg === 'object' && cfg && typeof bindCodexBar === 'function');
  await page.evaluate(() => { cfg.codexBar = { providers: ['claude', 'codex', 'antigravity', 'grok'], rotate: true, pageSize: 2, rotateInterval: 8 }; bindCodexBar(); });
  const zai = page.locator('#cb_zai');
  await expect(zai).not.toBeChecked();
  // the AI quotas section may be folded away: tick the box the way a click does, without scrolling to it
  await zai.evaluate((el) => { el.checked = true; el.dispatchEvent(new Event('change')); });
  expect(await page.evaluate(() => cfg.codexBar.providers)).toEqual(['claude', 'codex', 'antigravity', 'grok', 'zai']);
});