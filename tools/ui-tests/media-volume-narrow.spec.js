const { test, expect } = require('@playwright/test');

// #858: on a small phone in landscape (592x360 CSS px: 640 less a navigation bar) the Now Playing card on the Home page
// is 278px wide. Its own default inner padding left less than 250px of content, so the volume row was hidden, while a
// smaller "Widget inner padding" kept it. The row drops the number first and keeps the slider while there is room for it.
const home = (mediaW) => [{ id: 'home', title: 'Home', icon: '', enabled: true, widgets: [
  { id: 'clock', type: 'clock', x: 0, y: 0, w: 12 - mediaW, h: 4, options: {} },
  { id: 'media', type: 'media', x: 12 - mediaW, y: 0, w: mediaW, h: 4, options: {} },
  { id: 'cpu', type: 'stat', x: 0, y: 4, w: 6, h: 2, options: { metric: 'cpu' } },
  { id: 'ram', type: 'stat', x: 6, y: 4, w: 6, h: 2, options: { metric: 'ram' } },
] }];

async function open(page, { width, height, padding, mediaW = 6 }) {
  await page.setViewportSize({ width, height });
  await page.goto('/panel/');
  await page.evaluate(({ pages, padding }) => {
    const cfg = JSON.parse(localStorage.getItem('pb-demo-config') || 'null') || {};
    const display = { ...(cfg.display || {}) };
    if (padding == null) delete display.appearance; else display.appearance = { padding };
    localStorage.setItem('pb-demo-config', JSON.stringify({ ...cfg, display, pages, rules: [], shortcuts: cfg.shortcuts || [] }));
  }, { pages: home(mediaW), padding });
  await page.reload();
  await expect(page.locator('.w-media .m-controls')).toBeVisible();
}

/** The volume row's slider width and whether the row stays inside the card. */
const measure = (page) => page.locator('.w-media').evaluate((w) => {
  const box = w.getBoundingClientRect(), vol = w.querySelector('.vol'), slider = w.querySelector('.volr');
  return { slider: slider.getBoundingClientRect().width, volRight: vol.getBoundingClientRect().right, boxRight: box.right };
});

for (const padding of [undefined, 12]) {
  test(`a small phone in landscape shows the volume slider (inner padding ${padding ?? 'default'})`, async ({ page }) => {
    await open(page, { width: 592, height: 360, padding });
    await expect(page.locator('.w-media .vol')).toBeVisible();
    await expect(page.locator('.w-media .volr')).toBeVisible();
    const m = await measure(page);
    expect(m.slider).toBeGreaterThanOrEqual(32);
    expect(m.volRight).toBeLessThanOrEqual(m.boxRight);
  });
}

test('a roomy card keeps the volume number next to the slider', async ({ page }) => {
  await open(page, { width: 780, height: 360 });
  await expect(page.locator('.w-media .volr')).toBeVisible();
  await expect(page.locator('.w-media .vol-val')).toBeVisible();
});

test('a card too narrow for a usable slider still hides the volume row', async ({ page }) => {
  await open(page, { width: 592, height: 360, mediaW: 4 });
  await expect(page.locator('.w-media .m-controls .play')).toBeVisible();
  await expect(page.locator('.w-media .vol')).toBeHidden();
});
