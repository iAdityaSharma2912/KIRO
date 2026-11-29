const { test, expect } = require('@playwright/test');

// The meters move between state requests with /api/controls/levels (#793): about ten times a second while a meter
// widget is on the page on screen, never for a deck widget without meters, and the bar follows the answer by id.
async function show(page, widgets) {
  await page.goto('/panel/style.css');
  await page.evaluate((widgets) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [],
      pages: [{ id: 'controls', title: 'Controls', widgets }] }));
  }, widgets);
  await page.goto('/panel/');
  await page.evaluate(() => {
    window.__levels = 0;
    window.__levelsAnswer = null;
    const inner = window.fetch;
    window.fetch = async (input, init) => {
      const url = new URL(typeof input === 'string' ? input : input.url, location.href);
      if (url.pathname.endsWith('/api/controls/levels')) {
        window.__levels++;
        if (window.__levelsAnswer) return new Response(JSON.stringify(window.__levelsAnswer), { headers: { 'Content-Type': 'application/json' } });
      }
      return inner(input, init);
    };
  });
}

test('a meter widget asks for levels several times a second and its bar follows them', async ({ page }) => {
  await show(page, [{ id: 'mixer', type: 'audio-mixer', x: 0, y: 0, w: 12, h: 6, options: {} }]);
  await expect.poll(() => page.evaluate(() => window.__levels), { timeout: 10000 }).toBeGreaterThan(5);
  // a peak for one session, by the id the state used: its bar is clipped to it (0.1 = -20 dBFS: two thirds)
  const id = await page.locator('.deck-channel', { hasText: 'Spotify' }).locator('.deck-meter').getAttribute('data-level');
  expect(id).toMatch(/^s:/);
  await page.evaluate((id) => { window.__levelsAnswer = { devices: [], sessions: [{ id: id.slice(2), peak: 0.1 }] }; }, id);
  const bar = page.locator('.deck-channel', { hasText: 'Spotify' }).locator('.deck-meter i');
  await expect.poll(() => bar.evaluate((e) => getComputedStyle(e).clipPath)).toBe('inset(0px 33.3% 0px 0px)');
});

test('a deck widget without meters never asks for levels', async ({ page }) => {
  await show(page, [{ id: 'remote', type: 'media-remote', x: 0, y: 0, w: 12, h: 6, options: {} }]);
  await page.waitForTimeout(2500);
  expect(await page.evaluate(() => window.__levels)).toBe(0);
});

test('levels stop while the app is in the background', async ({ page }) => {
  await show(page, [{ id: 'mixer', type: 'audio-mixer', x: 0, y: 0, w: 12, h: 6, options: {} }]);
  await expect.poll(() => page.evaluate(() => window.__levels), { timeout: 10000 }).toBeGreaterThan(3);
  await page.evaluate(() => { Object.defineProperty(document, 'hidden', { configurable: true, get: () => true }); document.dispatchEvent(new Event('visibilitychange')); });
  await page.waitForTimeout(400); // a request already on its way may still land
  const before = await page.evaluate(() => window.__levels);
  await page.waitForTimeout(2000);
  expect(await page.evaluate(() => window.__levels)).toBe(before);
});

test('only one levels request is on its way at a time, however slow it is', async ({ page }) => {
  await show(page, [{ id: 'mixer', type: 'audio-mixer', x: 0, y: 0, w: 12, h: 6, options: {} },
    { id: 'meter', type: 'audio-meter', x: 0, y: 6, w: 12, h: 3, options: {} }]);
  await page.evaluate(() => {
    window.__inFlight = 0; window.__maxInFlight = 0;
    const inner = window.fetch;
    window.fetch = async (input, init) => {
      const url = new URL(typeof input === 'string' ? input : input.url, location.href);
      if (!url.pathname.endsWith('/api/controls/levels')) return inner(input, init);
      window.__inFlight++; window.__maxInFlight = Math.max(window.__maxInFlight, window.__inFlight);
      try {
        await new Promise((r) => setTimeout(r, 700)); // slower than the 100 ms between polls and the 1 s ticks
        return await inner(input, init);
      } finally { window.__inFlight--; } // the whole request, the real fetch included
    };
  });
  await page.waitForTimeout(4000);
  expect(await page.evaluate(() => window.__maxInFlight)).toBe(1);
});

test('a meter in a Smart Stack card that is not shown asks for no levels', async ({ page }) => {
  await show(page, [{ id: 'stack', type: 'stack', x: 0, y: 0, w: 12, h: 6, options: { widgets: [
    { id: 'clock', type: 'clock', options: {} }, { id: 'mixer', type: 'audio-mixer', options: {} }] } }]);
  await page.waitForTimeout(2500);
  expect(await page.evaluate(() => window.__levels)).toBe(0);
});

test('the same mixer shown as a Smart Stack card does ask', async ({ page }) => {
  await show(page, [{ id: 'stack', type: 'stack', x: 0, y: 0, w: 12, h: 6, options: { widgets: [
    { id: 'mixer', type: 'audio-mixer', options: {} }, { id: 'clock', type: 'clock', options: {} }] } }]);
  await expect.poll(() => page.evaluate(() => window.__levels), { timeout: 10000 }).toBeGreaterThan(3);
});
