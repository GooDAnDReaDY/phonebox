// Settings › Phone connection › Wi-Fi ADB (#1213): pairing sends the address and the code once and clears the code field,
// connecting sends the address alone, every field is disabled until the agent answers, and the agent's kinds of error
// are shown in the page's language (the agent never sends adb's own text).
const { test, expect } = require('@playwright/test');

async function open(page, language = 'en') {
  await page.goto('/panel/style.css');
  await page.evaluate((language) => localStorage.setItem('pb-demo-config',
    JSON.stringify({ display: { language, theme: 'default' }, pages: [] })), language);
  await page.goto('/settings/#s/system/conn');
  await page.evaluate(() => {
    const real = window.fetch;
    window.__sent = [];
    window.__answer = { status: 200, body: { ok: true } };
    window.__hold = null;
    window.fetch = async (input, init) => {
      const url = String(input);
      if (!url.includes('/api/adb/wifi/')) return real(input, init);
      window.__sent.push({ url, body: JSON.parse(init.body) });
      if (window.__hold) await window.__hold;
      const a = window.__answer;
      return new Response(JSON.stringify(a.body), { status: a.status, headers: { 'Content-Type': 'application/json' } });
    };
  });
  await expect(page.locator('#wifiAdbPair')).toBeVisible();
}

test('pairing sends the address and code once, clears the code and starts the connection address off', async ({ page }) => {
  await open(page);
  await expect(page.locator('#wifiAdbCode')).toHaveAttribute('type', 'text');
  await page.fill('#wifiAdbPairAddress', ' 192.168.1.20:37000 ');
  await page.fill('#wifiAdbCode', '246810');
  await page.click('#wifiAdbPair');
  await expect(page.locator('#wifiAdbStatus')).toHaveText(/^Paired\./);
  const sent = await page.evaluate(() => window.__sent);
  expect(sent).toEqual([{ url: '/api/adb/wifi/pair', body: { address: '192.168.1.20:37000', code: '246810' } }]);
  await expect(page.locator('#wifiAdbCode')).toHaveValue('');
  await expect(page.locator('#wifiAdbAddress')).toHaveValue('192.168.1.20:');
});

test('connecting sends the address alone, and every field waits for the answer', async ({ page }) => {
  await open(page);
  await page.fill('#wifiAdbCode', '135799');
  await page.fill('#wifiAdbAddress', '192.168.1.20:41000');
  await page.check('#wifiAdbRemember'); // remembering is opt-in
  await page.evaluate(() => { window.__hold = new Promise((resolve) => { window.__release = resolve; }); });
  await page.click('#wifiAdbConnect');
  await expect(page.locator('#wifiAdbStatus')).toHaveText('Waiting for ADB…');
  for (const id of ['wifiAdbPairAddress', 'wifiAdbCode', 'wifiAdbPair', 'wifiAdbAddress', 'wifiAdbConnect'])
    await expect(page.locator('#' + id)).toBeDisabled();
  // Enter in a disabled field does nothing either: one request at a time
  await page.evaluate(() => document.getElementById('wifiAdbAddress').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' })));
  await page.evaluate(() => window.__release());
  await expect(page.locator('#wifiAdbStatus')).toHaveText(/^Connected\./);
  for (const id of ['wifiAdbPairAddress', 'wifiAdbCode', 'wifiAdbPair', 'wifiAdbAddress', 'wifiAdbConnect'])
    await expect(page.locator('#' + id)).toBeEnabled();
  const sent = await page.evaluate(() => window.__sent);
  expect(sent).toEqual([{ url: '/api/adb/wifi/connect', body: { address: '192.168.1.20:41000', remember: true } }]);
  await expect(page.locator('#wifiAdbCode')).toHaveValue('135799'); // a connect leaves a typed code alone
});

test('the agent\'s kinds of error read as short messages, and anything else as a plain failure', async ({ page }) => {
  await open(page);
  const cases = [
    ['pair', 'wrongCode', /^Wrong code, or the pairing dialog was closed\./],
    ['pair', 'unreachable', /^The phone did not answer at that address\./],
    ['pair', 'code', /^Enter the six-digit pairing code/],
    ['connect', 'notPaired', /^The phone refused the connection\. Pair this computer first\./],
    ['connect', 'busy', /^Another Wi-Fi ADB request is still running\./],
    ['connect', 'adb', /^ADB is unavailable\./],
    ['pair', '<img src=x>', /^Pairing failed\./],
    ['connect', undefined, /^Connection failed\./],
  ];
  for (const [action, errorKind, text] of cases) {
    await page.evaluate((errorKind) => { window.__answer = { status: 400, body: { ok: false, errorKind, error: 'adb said: 246810' } }; }, errorKind);
    await page.fill('#wifiAdbPairAddress', '192.168.1.20:37000');
    await page.fill('#wifiAdbCode', '246810');
    await page.fill('#wifiAdbAddress', '192.168.1.20:41000');
    await page.click(action === 'pair' ? '#wifiAdbPair' : '#wifiAdbConnect');
    await expect(page.locator('#wifiAdbStatus')).toHaveText(text);
    await expect(page.locator('#wifiAdbStatus')).not.toContainText('246810');
  }
  await page.evaluate(() => { window.fetch = () => Promise.reject(new TypeError('offline')); });
  await page.click('#wifiAdbConnect');
  await expect(page.locator('#wifiAdbStatus')).toHaveText('Could not reach the agent.');
});

test('the section and its messages are translated', async ({ page }) => {
  await open(page, 'de');
  await expect(page.locator('[data-i18n="s.conn.wifiAdb"]')).toHaveText('ADB über WLAN');
  await expect(page.locator('#wifiAdbPair')).toHaveText('Koppeln');
  await page.evaluate(() => { window.__answer = { status: 400, body: { ok: false, errorKind: 'wrongCode' } }; });
  await page.fill('#wifiAdbPairAddress', '192.168.1.20:37000');
  await page.fill('#wifiAdbCode', '246810');
  await page.click('#wifiAdbPair');
  await expect(page.locator('#wifiAdbStatus')).toHaveText(/^Falscher Code/);
});

// Wi-Fi ADB auto-connect: the remembered phones from /api/info, each with its status, its switch, its USB / Wi-Fi choice,
// Disconnect and Forget; a device that hasn't allowed this computer is named; Phone to use offers a remembered serial number.
test('remembered phones show how they are doing and send their changes', async ({ page }) => {
  await open(page);
  await page.evaluate(() => {
    const before = window.fetch;
    window.fetch = async (input, init) => {
      const url = String(input);
      if (!url.endsWith('/api/info')) return before(input, init);
      const info = await (await before(input, init)).json();
      info.unauthorized = ['R5CT0XYZ'];
      info.wifiAdb = { autoConnect: true, phones: [
        { hwSerial: 'R58M12345', name: 'Pixel <b>8</b>', endpoint: '192.168.1.20:41555', autoConnect: true, prefer: 'auto',
          state: 'reconnecting', via: null, suppressed: false, errorKind: 'unreachable', retryInSeconds: 20 },
        { hwSerial: 'TAB777', name: null, endpoint: '192.168.1.30:5555', autoConnect: false, prefer: 'wifi',
          state: 'connected', via: 'Wi-Fi', suppressed: false, errorKind: null, retryInSeconds: 0 },
      ] };
      return new Response(JSON.stringify(info), { status: 200, headers: { 'Content-Type': 'application/json' } });
    };
  });
  await page.evaluate(() => loadInfo());
  const rows = page.locator('#wifiAdbPhones > div');
  await expect(rows).toHaveCount(2);
  await expect(rows.nth(0)).toContainText('Pixel <b>8</b>'); // text, never markup
  await expect(rows.nth(0)).toContainText('Reconnecting…');
  await expect(rows.nth(0)).toContainText('next try in 20 s');
  await expect(rows.nth(1)).toContainText('TAB777');
  await expect(rows.nth(1)).toContainText('Connected · Wi-Fi');
  await expect(rows.nth(1).locator('select')).toHaveValue('wifi');
  await expect(rows.nth(1).locator('input[type=checkbox]')).not.toBeChecked();
  await expect(page.locator('#adbUnauthorized')).toContainText('R5CT0XYZ');
  await expect(page.locator('#serial option[value="R58M12345"]')).toHaveText('Pixel <b>8</b> · R58M12345');

  await rows.nth(0).locator('select').selectOption('usb');
  await rows.nth(1).locator('label.switch').click(); // the switch draws the box; the input itself is off screen
  await rows.nth(0).getByRole('button', { name: 'Disconnect' }).click();
  await rows.nth(1).getByRole('button', { name: 'Forget' }).click();
  await expect.poll(() => page.evaluate(() => window.__sent.length)).toBe(4);
  expect(await page.evaluate(() => window.__sent)).toEqual([
    { url: '/api/adb/wifi/phone', body: { hwSerial: 'R58M12345', prefer: 'usb' } },
    { url: '/api/adb/wifi/phone', body: { hwSerial: 'TAB777', autoConnect: true } },
    { url: '/api/adb/wifi/disconnect', body: { hwSerial: 'R58M12345' } },
    { url: '/api/adb/wifi/forget', body: { hwSerial: 'TAB777' } },
  ]);
});

test('connect asks to remember the phone only when that is ticked, and says which it did', async ({ page }) => {
  await open(page);
  await expect(page.locator('#wifiAdbRemember')).not.toBeChecked(); // off by default
  await page.fill('#wifiAdbAddress', '192.168.1.20:41000');
  await page.check('#wifiAdbRemember');
  await page.evaluate(() => { window.__answer = { status: 200, body: { ok: true, remembered: true } }; });
  await page.click('#wifiAdbConnect');
  await expect(page.locator('#wifiAdbStatus')).toHaveText(/^Connected\. It is remembered/);
  await page.uncheck('#wifiAdbRemember');
  await page.evaluate(() => { window.__answer = { status: 200, body: { ok: true, remembered: false } }; });
  await page.click('#wifiAdbConnect');
  await expect(page.locator('#wifiAdbStatus')).toHaveText(/^Connected\. It is not remembered/);
  expect(await page.evaluate(() => window.__sent.map((s) => s.body))).toEqual([
    { address: '192.168.1.20:41000', remember: true },
    { address: '192.168.1.20:41000', remember: false },
  ]);
});
