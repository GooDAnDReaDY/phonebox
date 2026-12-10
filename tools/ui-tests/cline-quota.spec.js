// Cline quotas are off by default: the shared list leaves Cline out until it is ticked, and a widget shows the
// Cline card only when Cline is among its providers.
const { test, expect } = require('@playwright/test');

const NOW = Date.now();
const QUOTAS = {
  providers: [
    { id: 'claude', name: 'Claude', plan: 'Max', updatedAt: NOW, limits: [{ label: '5 hour', percent: 40, resetsAt: NOW + 3600_000 }] },
    { id: 'cline', name: 'Cline', plan: '$12.40 left', updatedAt: NOW, extra: 'Pro', limits: [] },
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

test('with the default shared list the Cline card stays hidden', async ({ page }) => {
  await panel(page, {}, undefined);
  await expect(cards(page)).toHaveText(['Claude']);
});

test('a widget that picks Cline shows its card', async ({ page }) => {
  await panel(page, { providers: ['cline'] }, ['claude']);
  await expect(cards(page)).toHaveText(['Cline']);
});

test('ticking Cline in the shared list shows its card', async ({ page }) => {
  await panel(page, {}, ['claude', 'cline']);
  await expect(cards(page)).toHaveText(['Claude', 'Cline']);
});

test('the Cline card shows the balance left and the plan', async ({ page }) => {
  await panel(page, { providers: ['cline'] }, ['claude']);
  const card = page.locator('.w-quotas .q-card:not(.q-overview-card)');
  await expect(card.locator('.q-plan')).toHaveText('$12.40 left');
  await expect(card.locator('.q-foot')).toContainText('Pro');
});

test('Settings: Cline is unticked by default, and ticking it adds it to the shared list', async ({ page }) => {
  await page.goto('/settings/');
  await page.waitForFunction(() => typeof cfg === 'object' && cfg && typeof bindCodexBar === 'function');
  await page.evaluate(() => { cfg.codexBar = { providers: ['claude', 'codex', 'antigravity', 'grok'], rotate: true, pageSize: 2, rotateInterval: 8 }; bindCodexBar(); });
  const cline = page.locator('#cb_cline');
  await expect(cline).not.toBeChecked();
  // the AI quotas section may be folded away: tick the box the way a click does, without scrolling to it
  await cline.evaluate((el) => { el.checked = true; el.dispatchEvent(new Event('change')); });
  expect(await page.evaluate(() => cfg.codexBar.providers)).toEqual(['claude', 'codex', 'antigravity', 'grok', 'cline']);
});
