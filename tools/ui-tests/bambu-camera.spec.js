// The Bambu Lab printer widget with its camera: the picture the agent pulls from the printer's stream (the demo draws
// one), the option that turns it off, and the states the agent answers with instead of a picture.
const { test, expect } = require('@playwright/test');

const config = (options = {}, display = { language: 'en' }) => ({
  night: { enabled: false }, rules: [], shortcuts: [], display,
  pages: [{ id: 'one', title: 'One', widgets: [{ id: 'bb', type: 'bambu', x: 0, y: 0, w: 6, h: 6, options }] }],
});

async function open(page, cfg) {
  await page.goto('/panel/');
  await page.evaluate((c) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify(c));
  }, cfg);
  await page.reload();
  // the panel starts in night mode when the clock is in the night hours, and no camera is pulled then
  await page.waitForFunction(() => !document.body.classList.contains('night'), null, { timeout: 20000 }).catch(() => {});
}

const cards = (page) => page.locator('.w-bambu .bb-card');
const pictures = (page) => page.locator('.w-bambu .bb-cam img');

test('with the camera on, the printer the widget names gets its picture', async ({ page }) => {
  await open(page, config({ camera: 'snapshot', printer: 'X2D' }));
  await expect(cards(page)).toHaveCount(1);
  await expect(pictures(page)).toHaveCount(1);
  // the picture the demo draws is decoded and shown
  await expect(pictures(page).first()).toHaveAttribute('src', /^blob:/, { timeout: 20000 });
  await expect(pictures(page).first()).toHaveClass(/on/, { timeout: 20000 });
  // and nothing is said about it
  await expect(page.locator('.w-bambu .bb-cam-note:visible')).toHaveCount(0);
});

test('a widget that names no printer shows no camera', async ({ page }) => {
  await open(page, config({ camera: 'snapshot' }));
  await expect(cards(page)).toHaveCount(2);
  await expect(page.locator('.w-bambu .bb-cam')).toHaveCount(0);
});

test('the camera is off by default', async ({ page }) => {
  await open(page, config());
  await expect(cards(page)).toHaveCount(2);
  await expect(page.locator('.w-bambu .bb-cam')).toHaveCount(0);
});

test('the widget asks the agent for the picture of each printer', async ({ page }) => {
  await page.addInitScript(() => {
    const native = window.fetch.bind(window);
    let demo = null;
    const wrapped = (input, init) => {
      const u = new URL(String(input), location.href);
      if (u.pathname.endsWith('/api/bambu/camera')) window.__bambuCam = (window.__bambuCam || []).concat(u.search);
      return demo(input, init);
    };
    Object.defineProperty(window, 'fetch', { configurable: true, get: () => (demo ? wrapped : native), set: (f) => { demo = f; } });
  });
  await open(page, config({ camera: 'live', printer: 'X2D' }));
  await expect(pictures(page)).toHaveCount(1, { timeout: 20000 });
  await expect.poll(() => page.evaluate(() => (window.__bambuCam || []).length), { timeout: 20000 }).toBeGreaterThan(0);
  const asked = await page.evaluate(() => window.__bambuCam || []);
  expect(asked.length).toBeGreaterThan(0);
  expect(asked[0]).toContain('printer=X2D');
  expect(asked[0]).toContain('widget=one%2Fbb');
});

test('a state instead of a picture is shown as its own line', async ({ page }) => {
  await page.addInitScript(() => {
    const native = window.fetch.bind(window);
    let demo = null;
    const wrapped = (input, init) => {
      const u = new URL(String(input), location.href);
      if (u.pathname.endsWith('/api/bambu/camera'))
        return Promise.resolve(new Response(JSON.stringify({ state: 'liveview' }), { status: 503, headers: { 'Content-Type': 'application/json' } }));
      return demo(input, init);
    };
    Object.defineProperty(window, 'fetch', { configurable: true, get: () => (demo ? wrapped : native), set: (f) => { demo = f; } });
  });
  await open(page, config({ camera: 'snapshot', printer: 'X2D' }));
  const note = page.locator('.w-bambu .bb-cam-note').first();
  await expect(note).toBeVisible({ timeout: 20000 });
  await expect(note).toHaveText("The printer's camera is off. Turn on LAN Mode Liveview on the printer (Settings › Network).");
});

test('it speaks the panel language', async ({ page }) => {
  await open(page, config({ camera: 'snapshot', printer: 'X2D' }, { language: 'de' }));
  await expect(cards(page).nth(0).locator('.bb-status')).toHaveText('Druckt · 42%');
  await expect(pictures(page)).toHaveCount(1);
});
