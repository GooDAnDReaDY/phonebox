const { test, expect } = require('@playwright/test');

// zcode and MiniMax Code rows sit in the same sessions widget as the other tools' rows: each with its own glyph.
async function load(page) {
  await page.goto('/panel/');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], display: { language: 'en' },
      pages: [{ id: 'one', title: 'One', widgets: [{ id: 's', type: 'sessions', x: 0, y: 0, w: 7, h: 6, options: {} }] }],
    }));
  });
  await page.reload();
}

const setWork = (page, sessions) => page.evaluate(async (list) => {
  const { D, emit, agentClock } = await import('/panel/main.js');
  const now = agentClock();
  D.work = {
    sessions: list.map((s) => ({ ...s, since: now - 60_000, startedAt: now - 120_000 })),
    github: { user: null, notifications: 0, reviewRequests: [], myPrs: [], error: null },
    workbuddy: { installed: false, approvals: false, sessions: false },
  };
  emit('work');
}, sessions);

const zcodeRow = {
  id: 'zcode:sess_abc', tool: 'zcode', name: 'phonebox-abcdef', project: '', status: 'busy', waitingFor: null,
};
const minimaxRow = {
  id: 'minimax-code:mvs_abc', tool: 'minimax-code', name: 'MiniMax-M3.1-Flash-mvs_ab', project: '', status: 'idle',
  waitingFor: null, model: 'MiniMax-M3.1-Flash',
};

test('a zcode row shows its own glyph and its name', async ({ page }) => {
  await load(page);
  await setWork(page, [zcodeRow]);
  await expect(page.locator('button.sess')).toHaveCount(1);
  await expect(page.locator('.tl.zcode')).toHaveText('⬡');
  await expect(page.locator('.sess .nm')).toHaveText('phonebox-abcdef');
});

test('a MiniMax Code row shows its own glyph and its model', async ({ page }) => {
  await load(page);
  await setWork(page, [minimaxRow]);
  await expect(page.locator('button.sess')).toHaveCount(1);
  await expect(page.locator('.tl.minimax-code')).toHaveText('✻');
  await expect(page.locator('.sess-meta')).toContainText('MiniMax-M3.1-Flash');
});

test('the details panel names the tool the row came from', async ({ page }) => {
  await load(page);
  await setWork(page, [zcodeRow, minimaxRow]);
  await page.locator('button.sess').first().click();
  await expect(page.locator('.session-panel-head')).toContainText('zcode');
});

test('Settings: both session switches are off by default and save where they belong', async ({ page }) => {
  await page.goto('/settings/');
  await page.waitForFunction(() => typeof cfg === 'object' && cfg);
  const zcode = page.locator('input[data-bind="zcode.sessions"]');
  const minimax = page.locator('input[data-bind="minimaxCode.sessions"]');
  await expect(zcode).not.toBeChecked();
  await expect(minimax).not.toBeChecked();
  await zcode.evaluate((el) => { el.checked = true; el.dispatchEvent(new Event('change')); });
  await minimax.evaluate((el) => { el.checked = true; el.dispatchEvent(new Event('change')); });
  expect(await page.evaluate(() => [cfg.zcode?.sessions, cfg.minimaxCode?.sessions])).toEqual([true, true]);
});