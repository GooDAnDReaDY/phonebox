const { test, expect } = require('@playwright/test');

// A Command Code row sits in the same sessions widget as the other tools' rows: with its own glyph.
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

const commandCodeRow = {
  id: 'commandcode:51b466ee-9e53-4d43-bf8a-98c094de2341', tool: 'commandcode', name: 'phonebox-51b466',
  project: '', status: 'busy', waitingFor: null,
};

// the row of this test, not any other session the panel shows
const row = (page) => page.locator('button.sess', { has: page.locator('.tl.commandcode') });

test('a Command Code row shows its own glyph and its name', async ({ page }) => {
  await load(page);
  await setWork(page, [commandCodeRow]);
  await expect(row(page)).toHaveCount(1);
  await expect(row(page).locator('.tl.commandcode')).toHaveText('⌘');
  await expect(row(page).locator('.nm')).toHaveText('phonebox-51b466');
});

test('the details panel names the tool the row came from', async ({ page }) => {
  await load(page);
  await setWork(page, [commandCodeRow]);
  await expect(row(page)).toHaveCount(1);
  await row(page).click();
  await expect(page.locator('.session-panel-head')).toContainText('Command Code');
});

test('Settings: the Command Code switches are off by default and save where they belong', async ({ page }) => {
  await page.goto('/settings/');
  await page.waitForFunction(() => typeof cfg === 'object' && cfg);
  const sessions = page.locator('input[data-bind="commandCode.sessions"]');
  const titles = page.locator('input[data-bind="commandCode.shareSessionTitles"]');
  await expect(sessions).not.toBeChecked();
  await expect(titles).not.toBeChecked();
  await sessions.evaluate((el) => { el.checked = true; el.dispatchEvent(new Event('change')); });
  await titles.evaluate((el) => { el.checked = true; el.dispatchEvent(new Event('change')); });
  expect(await page.evaluate(() => [cfg.commandCode?.sessions, cfg.commandCode?.shareSessionTitles])).toEqual([true, true]);
});
