const { test, expect } = require('@playwright/test');

// #855: the agent streams PC audio only for a Listen to PC audio widget the phone shows, so the panel names the widget
// that asks (widget=<page>/<widget>); and Settings binds the listening switch per system: Linux has its own opt-in
// (controls.linuxListening), so an allowListening turned on for Windows is not taken as consent there.

test('the listen request names the widget as page/widget', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [],
      pages: [{ id: 'deck', title: 'Deck', widgets: [{ id: 'ears', type: 'pc-listen', x: 0, y: 0, w: 6, h: 4, options: {} }] }] }));
  });
  await page.goto('/panel/');
  await page.evaluate(() => {
    window.__listen = [];
    const inner = window.fetch;
    window.fetch = (input, init) => {
      const url = new URL(typeof input === 'string' ? input : input.url, location.href);
      if (url.pathname.endsWith('/api/controls/listen')) {
        window.__listen.push(url.search);
        return Promise.resolve(new Response('', { status: 403 }));
      }
      // the demo agent has listening off; the agent reports the switch for this system as allowListening
      if (url.pathname.endsWith('/api/controls/state')) return inner(input, init).then((r) => r.json()).then((d) =>
        new Response(JSON.stringify({ ...d, allowListening: true }), { headers: { 'Content-Type': 'application/json' } }));
      return inner(input, init);
    };
  });
  await page.getByRole('button', { name: 'Listen', exact: true }).click();
  await expect.poll(() => page.evaluate(() => window.__listen)).toEqual(['?widget=deck%2Fears']);
});

async function settings(page, os, controls) {
  await page.setViewportSize({ width: 1280, height: 860 });
  await page.goto('/panel/style.css');
  await page.evaluate((c) => localStorage.setItem('pb-demo-config', JSON.stringify({
    display: { language: 'en', theme: 'default' }, pages: [], controls: c })), controls);
  await page.goto('/settings/#general');
  await page.evaluate(async (osName) => {
    const real = window.fetch;
    window.fetch = async (input, init) => {
      const r = await real(input, init);
      if (String(input).endsWith('/api/info')) {
        const d = await r.json();
        d.os = osName;
        return new Response(JSON.stringify(d), { headers: { 'Content-Type': 'application/json' } });
      }
      return r;
    };
    await loadInfo();
  }, os);
  return page.locator('#controlSettings').getByRole('checkbox', { name: 'Allow PC audio listening', exact: true });
}

test('on Linux the listening switch is controls.linuxListening, off even with allowListening on', async ({ page }) => {
  const box = await settings(page, 'linux', { allowListening: true, linuxListening: false });
  await expect(box).toHaveCount(1);
  await expect(box).not.toBeChecked();
  await expect(page.locator('#controlSettings')).toContainText('KDE Plasma');
  await box.check();
  expect(await page.evaluate(() => [cfg.controls.linuxListening, cfg.controls.allowListening])).toEqual([true, true]);
  await box.uncheck();
  expect(await page.evaluate(() => [cfg.controls.linuxListening, cfg.controls.allowListening])).toEqual([false, true]);
});

test('on Windows the listening switch is controls.allowListening', async ({ page }) => {
  const box = await settings(page, 'windows', { allowListening: false, linuxListening: true });
  await expect(box).toHaveCount(1);
  await expect(box).not.toBeChecked();
  await box.check();
  expect(await page.evaluate(() => [cfg.controls.allowListening, cfg.controls.linuxListening])).toEqual([true, true]);
});
