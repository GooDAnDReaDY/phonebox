const { test, expect } = require('@playwright/test');

async function stubConversation(page, { status = 200, reply = null, error = null, errorCode = null, delay = 0, hold = false } = {}) {
  await page.evaluate(({ status, reply, error, errorCode, delay, hold }) => {
    window.__haVoiceReleaseResponse = null;
    const realFetch = window.fetch;
    window.__haVoiceFetches = [];
    window.fetch = (url, init) => {
      const text = String(url);
      if (!text.includes('/conversation/process')) return realFetch(url, init);
      window.__haVoiceFetches.push({
        url: text,
        method: init?.method || 'GET',
        body: init?.body ? JSON.parse(init.body) : null,
        contentType: init?.headers?.['Content-Type'] || null,
        timeout: init?.headers?.['X-PhoneBox-Timeout'] || null,
      });
      const body = error !== null ? { error, ...(errorCode ? { errorCode } : {}) } : { ok: true, reply };
      const respond = () => new Response(JSON.stringify(body), {
        status,
        headers: { 'Content-Type': 'application/json' },
      });
      if (hold) return new Promise((resolve, reject) => {
        init?.signal?.addEventListener('abort', () => {
          window.__haVoiceFetchAborted = true;
          reject(new DOMException('Aborted', 'AbortError'));
        }, { once: true });
        window.__haVoiceReleaseResponse = () => resolve(respond());
      });
      return new Promise((resolve) => setTimeout(() => resolve(respond()), delay));
    };
  }, { status, reply, error, errorCode, delay, hold });
}

async function layout(page, options, extraWidgets = [], size = { w: 12, h: 6 }, native = false) {
  await page.addInitScript(({ native }) => {
    window.__haVoiceListen = [];
    window.__haVoiceTts = [];
    window.__haVoiceStopped = 0;
    window.__haVoiceCancelled = [];
    window.__haVoiceSessionIds = [];
    window.__haVoiceNativeRequests = [];
    window.__haVoiceNativeCancelled = [];
    window.__haVoiceNativeReleases = [];
    window.__haVoiceNativeHold = false;
    window.__haVoiceHoldSpeechFinal = false;
    window.__haVoiceFinalCallback = null;
    window.__haVoiceHold = false;
    let next = 0;
    let activeId = 0;
    window.Android = {
      canListen: () => true,
      listen: (key, lang, offline) => {
        const id = ++next;
        window.__haVoiceListen.push({ lang, offline });
        window.__haVoiceSessionIds.push(id);
        if (activeId) window.Android.cancelListening(key, activeId);
        activeId = id;
        if (!window.__haVoiceHold) {
          setTimeout(() => window.onAndroidSpeech('ready', '', id), 10);
          setTimeout(() => window.onAndroidSpeech('partial', 'turn on the kitchen light', id), 30);
          if (window.__haVoiceHoldSpeechFinal) {
            window.__haVoiceFinalCallback = () => window.onAndroidSpeech('final', 'turn on the kitchen light', id);
          } else {
            setTimeout(() => window.onAndroidSpeech('final', 'turn on the kitchen light', id), 60);
          }
        }
        return id;
      },
      stopListening: () => {},
      cancelListening: (key, id) => {
        window.__haVoiceCancelled.push(id);
        setTimeout(() => window.onAndroidSpeech('error', 'cancelled', id), 5);
      },
      speakHaVoice: (key, text, lang) => {
        window.__haVoiceTts.push({ text, lang });
        window.__haVoiceSpeechActive = true;
        window.onHaVoiceSpeechChanged(true);
        return true;
      },
      stopHaVoice: () => {
        window.__haVoiceStopped += 1;
        window.__haVoiceSpeechActive = false;
        window.onHaVoiceSpeechChanged(false);
        return true;
      },
      finishHaVoiceSpeech: () => {
        window.__haVoiceSpeechActive = false;
        window.onHaVoiceSpeechChanged(false);
      },
    };
    if (native) {
      window.Android.postHaVoice = (key, id, path, body, timeout) => {
        const parsed = JSON.parse(body);
        window.__haVoiceNativeRequests.push({ id, path, body: parsed, timeout });
        const respond = (status = 200, reply = 'The kitchen light is on.') => {
          window.onHaVoiceResult({
            requestId: id,
            status,
            body: JSON.stringify({ ok: true, reply }),
          });
        };
        if (window.__haVoiceNativeHold) window.__haVoiceNativeReleases.push(respond);
        else setTimeout(() => respond(), 10);
        return true;
      };
      window.Android.cancelHaVoice = (key, id) => {
        window.__haVoiceNativeCancelled.push(id);
      };
    }
  }, { native });

  await page.goto('/panel/');
  await page.evaluate(({ options, extraWidgets, size }) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false },
      shortcuts: [],
      pages: [{
        id: 'test', title: 'Test', enabled: true,
        widgets: [{ id: 'hv', type: 'ha-voice', x: 0, y: 0, w: size.w, h: size.h, options: { control: true, ...options } }, ...extraWidgets],
      }],
    }));
  }, { options, extraWidgets, size });
  await page.reload();
  await expect(page.locator('.w.ha-voice')).toBeVisible();
}

test('tap to talk sends the Dictation text and shows the HA reply', async ({ page }) => {
  await layout(page, { language: 'en-US', offline: false, tts: false });
  await stubConversation(page, { reply: 'The kitchen light is on.' });

  await page.locator('.dc-mic').click();
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('The kitchen light is on.');
  await expect(page.locator('.dc-mic')).toHaveClass(/success/);
  expect(await page.evaluate(() => window.__haVoiceListen)).toEqual([{ lang: 'en-US', offline: false }]);
  expect(await page.evaluate(() => window.__haVoiceTts)).toEqual([]);
});

test('HA voice sends free text without command mappings', async ({ page }) => {
  await layout(page, { language: 'en-US', offline: false, tts: false });
  await stubConversation(page, { reply: 'The kitchen light is on.' });

  await page.locator('.dc-mic').click();
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('The kitchen light is on.');
});

test('HA voice fits a 1x1 card with no text', async ({ page }) => {
  await layout(page, { language: 'en-US', offline: false, tts: false }, [], { w: 1, h: 1 });

  await expect(page.locator('.w.ha-voice .dc-text')).toBeEmpty();
  await expect(page.locator('.w.ha-voice .dc-note')).toBeEmpty();
  const box = await page.locator('.w.ha-voice').boundingBox();
  const mic = await page.locator('.dc-mic').boundingBox();
  expect(box).not.toBeNull();
  expect(mic).not.toBeNull();
  expect(mic.width).toBe(mic.height);
  expect(mic.x).toBeGreaterThanOrEqual(box.x);
  expect(mic.y).toBeGreaterThanOrEqual(box.y);
  expect(mic.x + mic.width).toBeLessThanOrEqual(box.x + box.width);
  expect(mic.y + mic.height).toBeLessThanOrEqual(box.y + box.height);
});

test('HA voice keeps a long 1x1 response inside the card', async ({ page }) => {
  await layout(page, { language: 'en-US', offline: false, tts: false }, [], { w: 1, h: 1 });
  await stubConversation(page, { reply: 'A very long Home Assistant response. '.repeat(20) });

  await page.locator('.dc-mic').click();
  await expect(page.locator('.w.ha-voice .dc-text')).not.toBeEmpty();

  const box = await page.locator('.w.ha-voice').boundingBox();
  const text = await page.locator('.w.ha-voice .dc-text').boundingBox();
  expect(box).not.toBeNull();
  expect(text).not.toBeNull();
  expect(text.x).toBeGreaterThanOrEqual(box.x);
  expect(text.y).toBeGreaterThanOrEqual(box.y);
  expect(text.x + text.width).toBeLessThanOrEqual(box.x + box.width);
  expect(text.y + text.height).toBeLessThanOrEqual(box.y + box.height);
});

test('HA voice requires the control option before listening or sending', async ({ page }) => {
  await layout(page, { language: 'en-US', offline: false, tts: false, control: false });
  await stubConversation(page, { reply: 'This should not be sent.' });

  await page.locator('.dc-mic').click();
  await expect(page.locator('.w.ha-voice .dc-note')).toContainText('Allow voice requests');
  expect(await page.evaluate(() => window.__haVoiceListen)).toEqual([]);
  expect(await page.evaluate(() => window.__haVoiceFetches.length)).toBe(0);
});

test('optional TTS speaks only when enabled', async ({ page }) => {
  await layout(page, { language: 'pt-BR', offline: true, tts: true });
  await stubConversation(page, { reply: 'A luz está acesa.' });

  await page.locator('.dc-mic').click();
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('A luz está acesa.');
  await expect.poll(() => page.evaluate(() => window.__haVoiceTts)).toEqual([{ text: 'A luz está acesa.', lang: 'pt-BR' }]);
  expect(await page.evaluate(() => window.__haVoiceListen)).toEqual([{ lang: 'pt-BR', offline: true }]);
});

test('HA voice clears a response after six seconds without TTS', async ({ page }) => {
  await page.clock.install();
  await layout(page, { language: 'en-US', offline: false, tts: false });
  await page.evaluate(() => { window.__haVoiceHoldSpeechFinal = true; });
  await stubConversation(page, { reply: 'The kitchen light is on.', hold: true });

  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await page.evaluate(() => window.__haVoiceReleaseResponse?.());
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('The kitchen light is on.');

  await page.clock.fastForward(5900);
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('The kitchen light is on.');
  await page.clock.fastForward(100);
  await expect(page.locator('.w.ha-voice .dc-text')).toBeEmpty();
  await expect(page.locator('.w.ha-voice .dc-note')).toBeEmpty();
});

test('HA voice keeps TTS response until speech finishes and clears three seconds later', async ({ page }) => {
  await page.clock.install();
  await layout(page, { language: 'pt-BR', offline: true, tts: true });
  await page.evaluate(() => { window.__haVoiceHoldSpeechFinal = true; });
  await stubConversation(page, { reply: 'A luz está acesa.', hold: true });

  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await page.evaluate(() => window.__haVoiceReleaseResponse?.());
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('A luz está acesa.');

  await page.clock.fastForward(10_000);
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('A luz está acesa.');

  await page.evaluate(() => window.Android.finishHaVoiceSpeech());
  await page.clock.fastForward(2900);
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('A luz está acesa.');
  await page.clock.fastForward(100);
  await expect(page.locator('.w.ha-voice .dc-text')).toBeEmpty();
});

test('HA voice sends the exact payload and shows listening, processing and reply states', async ({ page }) => {
  await layout(page, { language: 'en-US', offline: false, tts: false });
  await page.evaluate(() => { window.__haVoiceHoldSpeechFinal = true; });
  await stubConversation(page, { reply: 'The kitchen light is on.', hold: true });

  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await page.evaluate(() => window.__haVoiceReleaseResponse?.());
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('The kitchen light is on.');

  const conversationRequest = await page.evaluate(() => window.__haVoiceFetches[0]);
  expect(conversationRequest).not.toBeUndefined();
  const url = new URL(conversationRequest.url, 'http://127.0.0.1:8781');
  expect(url.pathname).toBe('/agent/api/conversation/process');
  expect(url.searchParams.get('widget')).toBe('test/hv');
  expect(url.searchParams.has('text')).toBe(false);
  expect(conversationRequest.body).toEqual({ text: 'turn on the kitchen light' });
  expect(conversationRequest.method).toBe('POST');
  expect(conversationRequest.contentType).toBe('application/json');
  expect(conversationRequest.timeout).toBe('40000');
});

test('the native bridge keeps the WebView responsive and delivers the matching request', async ({ page }) => {
  await layout(page, { language: 'en-US', offline: false, tts: false }, [], { w: 12, h: 6 }, true);
  await page.evaluate(() => {
    window.__haVoiceNativeHold = true;
    window.__haVoiceHoldSpeechFinal = true;
  });

  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await expect(page.locator('.dc-mic')).toHaveClass(/processing/);

  await page.evaluate(() => { window.__haVoiceResponsiveMarker = 'drawn'; });
  await expect(page.locator('.dc-mic')).toHaveAttribute('aria-busy', 'true');
  expect(await page.evaluate(() => window.__haVoiceResponsiveMarker)).toBe('drawn');

  const request = await page.evaluate(() => window.__haVoiceNativeRequests[0]);
  expect(request.body).toEqual({ text: 'turn on the kitchen light' });
  expect(request.timeout).toBe(40000);
  await page.evaluate(() => window.__haVoiceNativeReleases[0]?.());

  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('The kitchen light is on.');
  await expect(page.locator('.dc-mic')).not.toHaveClass(/processing/);
  await expect(page.locator('.dc-mic')).not.toHaveAttribute('aria-busy', 'true');
});

test('a native request is replaced by a new capture instead of submitted twice', async ({ page }) => {
  await layout(page, { language: 'en-US', offline: false, tts: false }, [], { w: 12, h: 6 }, true);
  await page.evaluate(() => {
    window.__haVoiceNativeHold = true;
    window.__haVoiceHoldSpeechFinal = true;
  });

  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await page.locator('.dc-mic').click();
  await expect(page.locator('.dc-mic')).toHaveClass(/on/);
  expect(await page.evaluate(() => window.__haVoiceNativeRequests.length)).toBe(1);
});

test('HA voice cancels the previous response timer on a new request', async ({ page }) => {
  await page.clock.install();
  await layout(page, { language: 'en-US', offline: false, tts: false });
  await page.evaluate(() => { window.__haVoiceHoldSpeechFinal = true; });
  await stubConversation(page, { reply: 'First response.', hold: true });

  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await page.evaluate(() => window.__haVoiceReleaseResponse?.());
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('First response.');
  await page.clock.fastForward(5000);

  await stubConversation(page, { reply: 'Second response.', hold: true });
  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await page.evaluate(() => window.__haVoiceReleaseResponse?.());
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('Second response.');

  await page.clock.fastForward(5900);
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('Second response.');
  await page.clock.fastForward(100);
  await expect(page.locator('.w.ha-voice .dc-text')).toBeEmpty();
});

test('an old held response cannot overwrite a newer response', async ({ page }) => {
  await layout(page, { language: 'en-US', offline: false, tts: false });
  await page.evaluate(() => { window.__haVoiceHoldSpeechFinal = true; });
  await page.evaluate(() => {
    let count = 0;
    window.__haVoiceResolveOld = null;
    window.fetch = (url, init) => {
      if (!String(url).includes('/conversation/process')) return fetch(url, init);
      count++;
      if (count === 1) {
        return new Promise((resolve, reject) => {
          init?.signal?.addEventListener('abort', () => reject(new DOMException('Aborted', 'AbortError')), { once: true });
          window.__haVoiceResolveOld = () => resolve(new Response(JSON.stringify({ reply: 'Old response.' }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }));
        });
      }
      return Promise.resolve(new Response(JSON.stringify({ reply: 'New response.' }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      }));
    };
  });

  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('New response.');

  await page.evaluate(() => window.__haVoiceResolveOld?.());
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('New response.');
});

test('HA voice accepts a response before the forty-second widget deadline', async ({ page }) => {
  await page.clock.install();
  await layout(page, { language: 'en-US', offline: false, tts: false });
  await page.evaluate(() => { window.__haVoiceHoldSpeechFinal = true; });
  await stubConversation(page, { reply: 'The kitchen light is on.', hold: true });

  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await page.clock.fastForward(35_000);
  await page.evaluate(() => window.__haVoiceReleaseResponse?.());

  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('The kitchen light is on.');
  await expect(page.locator('.dc-mic')).toHaveClass(/success/);
  expect(await page.evaluate(() => window.__haVoiceFetchAborted)).not.toBe(true);
});

test('HA voice cancels a request when the forty-second widget deadline expires', async ({ page }) => {
  await page.clock.install();
  await layout(page, { language: 'en-US', offline: false, tts: false });
  await page.evaluate(() => { window.__haVoiceHoldSpeechFinal = true; });
  await stubConversation(page, { reply: 'Too late.', hold: true });

  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await page.clock.fastForward(40_000);

  await expect(page.locator('.w.ha-voice .dc-note')).toHaveText('Home Assistant did not answer in time');
  await expect.poll(() => page.evaluate(() => window.__haVoiceFetchAborted)).toBe(true);
  await page.clock.fastForward(5900);
  await expect(page.locator('.w.ha-voice .dc-note')).toHaveText('Home Assistant did not answer in time');
  await page.clock.fastForward(100);
  await expect(page.locator('.w.ha-voice .dc-note')).toBeEmpty();
});

test('late speech events from a previous capture cannot change a new capture', async ({ page }) => {
  await layout(page, { language: 'en-US', offline: false, tts: false });
  await stubConversation(page, { reply: 'The kitchen light is off.' });
  await page.evaluate(() => { window.__haVoiceHold = true; });

  await page.locator('.dc-mic').click();
  await expect(page.locator('.dc-mic')).toHaveClass(/on/);
  const firstId = await page.evaluate(() => window.__haVoiceSessionIds.at(-1));

  await page.evaluate((id) => window.onAndroidSpeech('error', 'cancelled', id), firstId);
  await expect(page.locator('.dc-mic')).not.toHaveClass(/on/);

  await page.locator('.dc-mic').click();
  await expect(page.locator('.dc-mic')).toHaveClass(/on/);
  const secondId = await page.evaluate(() => window.__haVoiceSessionIds.at(-1));

  await page.evaluate((id) => window.onAndroidSpeech('final', 'old delayed transcript', id), firstId);
  expect(await page.evaluate(() => window.__haVoiceFetches.length)).toBe(0);
  await expect(page.locator('.dc-mic')).toHaveClass(/on/);

  await page.evaluate(({ id, text }) => window.onAndroidSpeech('final', text, id),
    { id: secondId, text: 'turn off the kitchen light' });
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('The kitchen light is off.');

  const conversationRequest = await page.evaluate(() => window.__haVoiceFetches[0]);
  expect(conversationRequest.body).toEqual({ text: 'turn off the kitchen light' });
});

test('HA voice cancellation stops the active Dictation and TTS on page leave', async ({ page }) => {
  await layout(page, { language: 'en-US', offline: false, tts: true }, [{ id: 'dc', type: 'dictate', x: 0, y: 0, w: 6, h: 6, options: { control: true } }]);

  await page.evaluate(() => { window.__haVoiceHold = true; });
  await page.locator('.w.ha-voice .dc-mic').click();
  await expect(page.locator('.w.ha-voice .dc-mic')).toHaveClass(/on/);

  const nightBaseline = await page.evaluate(() => ({
    sessionId: window.__haVoiceSessionIds.at(-1),
    cancelled: [...window.__haVoiceCancelled],
  }));
  await page.evaluate(() => document.body.classList.add('night'));
  await page.waitForFunction(({ sessionId, cancelled }) =>
    window.__haVoiceCancelled.some((id) => id === sessionId && !cancelled.includes(id)),
    nightBaseline);
  await expect(page.locator('.w.ha-voice .dc-mic')).not.toHaveClass(/on/);

  await page.evaluate(() => document.body.classList.remove('night'));
  await page.evaluate(() => { window.__haVoiceHold = false; });
  await stubConversation(page, { reply: 'A luz está acesa.' });
  await page.locator('.w.ha-voice .dc-mic').click();
  await expect(page.locator('.w.ha-voice .dc-text')).toHaveText('A luz está acesa.');
  await expect.poll(() => page.evaluate(() => window.__haVoiceSpeechActive)).toBe(true);

  await page.evaluate(() => document.body.classList.add('night'));
  await page.waitForFunction(() => window.__haVoiceSpeechActive === false);
  await expect(page.locator('.w.ha-voice .dc-mic')).not.toHaveClass(/on/);
  await expect(page.locator('.w.ha-voice .dc-text')).toBeEmpty();
});

test('HA voice shows an Agent error without exposing a reply', async ({ page }) => {
  await page.clock.install();
  await layout(page, { tts: false });
  await page.evaluate(() => { window.__haVoiceHoldSpeechFinal = true; });
  await stubConversation(page, { status: 502, error: 'Home Assistant did not answer', errorCode: 'upstream', hold: true });

  await page.locator('.dc-mic').click();
  await page.evaluate(() => window.__haVoiceFinalCallback?.());
  await page.evaluate(() => window.__haVoiceReleaseResponse?.());
  await expect(page.locator('.w.ha-voice .dc-note')).toHaveText('Home Assistant did not answer');
  await expect(page.locator('.dc-mic')).not.toHaveClass(/success/);
  expect(await page.evaluate(() => window.__haVoiceTts)).toEqual([]);
  await page.clock.fastForward(5900);
  await expect(page.locator('.w.ha-voice .dc-note')).toHaveText('Home Assistant did not answer');
  await page.clock.fastForward(100);
  await expect(page.locator('.w.ha-voice .dc-note')).toBeEmpty();
});

test('HA voice maps a Home Assistant timeout response', async ({ page }) => {
  await layout(page, { tts: false });
  await stubConversation(page, {
    status: 504,
    error: 'Home Assistant did not answer',
    errorCode: 'timeout',
  });

  await page.locator('.dc-mic').click();
  await expect(page.locator('.w.ha-voice .dc-note')).toHaveText('Home Assistant did not answer in time');
  await expect(page.locator('.dc-mic')).not.toHaveClass(/success/);
});
