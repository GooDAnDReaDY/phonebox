// The Gitea widget: the pull requests from /api/gitea (the demo makes up two waiting for a review and two of the
// user's own, with a CI state), the unread notifications, and the titles that only come with the widget's own
// option on.
const { test, expect } = require('@playwright/test');

const config = (options = {}, display = { language: 'en' }) => ({
  night: { enabled: false }, rules: [], shortcuts: [], display, gitea: { enabled: true },
  pages: [{ id: 'one', title: 'One', widgets: [{ id: 'gt', type: 'gitea', x: 0, y: 0, w: 6, h: 6, options }] }],
});

async function open(page, cfg) {
  await page.goto('/panel/');
  await page.evaluate((c) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify(c));
  }, cfg);
  await page.reload();
}

test('the pull requests come from the agent, with their CI state and the unread count', async ({ page }) => {
  await open(page, config());
  const rows = page.locator('.w-gitea .gh-pr');
  await expect(rows).toHaveCount(4);
  await expect(rows.locator('.rp')).toHaveText(['phonebox#1514', 'phonebox#1523', 'phonebox#1', 'phonebox#2']);
  await expect(rows.locator('.tt')).toHaveText([
    'Stabilize the audio meter browser fixture',
    'Add the Gitea widget',
    'Gitea: read the pull requests of your own server',
    'Document the Gitea access token',
  ]);
  // the CI state is only shown for the user's own pull requests
  await expect(rows.nth(0).locator('.ci')).toHaveClass(/none/);
  await expect(rows.nth(2).locator('.ci')).toHaveClass(/SUCCESS/);
  await expect(rows.nth(3).locator('.ci')).toHaveClass(/PENDING/);
  await expect(page.locator('.w-gitea .gh-bell')).toContainText('3');
  await expect(page.locator('.w-gitea .w-sum')).toHaveText('@vadim');
  // the sections carry their own counts: the notifications, the review requests and the own pull requests
  await expect(page.locator('.w-gitea .gh-sec b')).toHaveText(['3', '2', '2']);
});

test('the notification titles only come with the own option of the widget on', async ({ page }) => {
  await open(page, config());
  await expect(page.locator('.w-gitea .gh-pr')).toHaveCount(4);
  await expect(page.locator('.w-gitea .gh-sec').first()).toBeHidden();
  await open(page, config({ notifications: true }));
  await expect(page.locator('.w-gitea .gh-sec').first()).toBeVisible();
  await expect(page.locator('.w-gitea .gh-pr .tt')).toContainText(['Issue #42: the demo server is slow']);
});

test('it speaks the panel language', async ({ page }) => {
  await open(page, config({}, { language: 'de' }));
  await expect(page.locator('.w-gitea .gh-sec').nth(1)).toContainText('Anfragen zur Überprüfung');
  await expect(page.locator('.w-gitea .gh-sec').nth(2)).toContainText('Meine Pull-Anfragen');
});
