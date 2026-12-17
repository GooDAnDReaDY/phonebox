// The other accounts (a provider, a label, and a key or a folder/file) are edited as rows with add and remove buttons,
// and what the rows hold is what the page saves.
const { test, expect } = require('@playwright/test');

async function seed(page, accounts) {
  await page.goto('/panel/style.css');
  await page.evaluate((c) => localStorage.setItem('pb-demo-config', JSON.stringify(c)), {
    display: { language: 'en', theme: 'default' },
    pages: [],
    quotaAccounts: accounts,
  });
  await page.goto('/settings/#general');
}

test('accounts can be added, edited and removed, and are saved as provider, label and key', async ({ page }) => {
  await seed(page, [{ provider: 'zai', label: 'work', apiKeySet: true }]);
  const rows = page.locator('#quotaAccountList .qacct-row');
  await expect(rows).toHaveCount(1);
  await expect(rows.nth(0).locator('select')).toHaveValue('zai');
  await expect(rows.nth(0).locator('input[type=text]')).toHaveValue('work');
  // the key is write-only: the page shows a placeholder, never the key itself
  await expect(rows.nth(0).locator('input[type=password]')).toHaveValue('');
  await expect(rows.nth(0).locator('input[type=password]')).toHaveAttribute('placeholder', '••••••••');

  await page.locator('#quotaAccountAdd').click();
  await expect(rows).toHaveCount(2);
  await rows.nth(1).locator('select').selectOption('ollama');
  await rows.nth(1).locator('input[type=text]').fill('personal');
  await rows.nth(1).locator('input[type=password]').fill('secret-key');
  await rows.nth(0).getByRole('button').click(); // remove "work"
  await expect(rows).toHaveCount(1);

  await page.evaluate(() => {
    const original = window.fetch;
    window.__savedBodies = [];
    window.fetch = (url, options) => {
      if (String(url).includes('/api/settings') && options?.method === 'PUT') window.__savedBodies.push(options.body);
      return original(url, options);
    };
  });
  await page.locator('#save').click();
  await expect(page.locator('#toast')).toHaveText(/^Saved/);
  const saved = JSON.parse((await page.evaluate(() => window.__savedBodies))[0]);
  expect(saved.quotaAccounts).toEqual([{ provider: 'ollama', label: 'personal', apiKey: 'secret-key' }]);
});

test('changing the provider clears the saved-key placeholder', async ({ page }) => {
  await seed(page, [{ provider: 'zai', label: 'work', apiKeySet: true }]);
  const row = page.locator('#quotaAccountList .qacct-row').first();
  await expect(row.locator('input[type=password]')).toHaveAttribute('placeholder', '••••••••');
  await row.locator('select').selectOption('ollama');
  await expect(page.locator('#quotaAccountList .qacct-row').first().locator('input[type=password]')).toHaveAttribute('placeholder', '');
});

test('changing the provider clears a typed key too', async ({ page }) => {
  await seed(page, [{ provider: 'zai', label: 'work', apiKeySet: true }]);
  const row = page.locator('#quotaAccountList .qacct-row').first();
  await row.locator('input[type=password]').fill('typed-for-zai');
  await expect(row.locator('input[type=password]')).toHaveValue('typed-for-zai');
  await row.locator('select').selectOption('ollama');
  const after = page.locator('#quotaAccountList .qacct-row').first();
  await expect(after.locator('input[type=password]')).toHaveValue('');
  await expect(after.locator('input[type=password]')).toHaveAttribute('placeholder', '');
});

test('a Cline or Command Code account takes a folder or file path instead of a key', async ({ page }) => {
  await seed(page, [{ provider: 'cline', label: 'work', path: 'C:/cline-work/data' }]);
  const rows = page.locator('#quotaAccountList .qacct-row');
  await expect(rows).toHaveCount(1);
  await expect(rows.nth(0).locator('select')).toHaveValue('cline');
  await expect(rows.nth(0).locator('input[type=text]').nth(1)).toHaveValue('C:/cline-work/data');
  await expect(rows.nth(0).locator('input[type=password]')).toHaveCount(0);

  await page.locator('#quotaAccountAdd').click();
  await expect(rows).toHaveCount(2);
  await rows.nth(1).locator('select').selectOption('commandcode');
  await expect(rows.nth(1).locator('input[type=password]')).toHaveCount(0);
  await rows.nth(1).locator('input[type=text]').nth(1).fill('C:/cc/app-state.json');
  // a key provider has the password field again; switching back keeps the path
  await rows.nth(1).locator('select').selectOption('zai');
  await expect(rows.nth(1).locator('input[type=password]')).toHaveCount(1);
  await rows.nth(1).locator('select').selectOption('commandcode');
  await expect(rows.nth(1).locator('input[type=text]').nth(1)).toHaveValue('C:/cc/app-state.json');
});

test('OpenCode Go and Kimi for Coding are offered as key accounts', async ({ page }) => {
  await seed(page, []);
  await page.locator('#quotaAccountAdd').click();
  const row = page.locator('#quotaAccountList .qacct-row').first();
  const options = await row.locator('select option').evaluateAll((all) => all.map((o) => o.value));
  expect(options).toEqual(['zai', 'ollama', 'minimax', 'opencodego', 'kimi', 'cline', 'commandcode']);
  await row.locator('select').selectOption('opencodego');
  await expect(row.locator('input[type=password]')).toHaveCount(1);
  await row.locator('select').selectOption('kimi');
  await expect(row.locator('input[type=password]')).toHaveCount(1);
});

test('without an account the page offers only the button that adds one', async ({ page }) => {
  await seed(page, []);
  await expect(page.locator('#quotaAccountList .qacct-row')).toHaveCount(0);
  await expect(page.locator('#quotaAccountAdd')).toBeVisible();
});
