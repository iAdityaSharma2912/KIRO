const { test, expect } = require('@playwright/test');

// Only a widget that draws level meters asks the agent for levels (?levels=true; a typed bool rejects "1"): on Linux
// that starts the parec meters, so the other deck widgets must not ask (#792).
async function show(page, widgets) {
  await page.goto('/panel/style.css');
  await page.evaluate((widgets) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [],
      pages: [{ id: 'controls', title: 'Controls', widgets }] }));
  }, widgets);
  await page.goto('/panel/');
  await page.evaluate(() => {
    window.__stateQueries = [];
    const inner = window.fetch;
    window.fetch = (input, init) => {
      const url = new URL(typeof input === 'string' ? input : input.url, location.href);
      if (url.pathname.endsWith('/api/controls/state')) window.__stateQueries.push(url.search);
      return inner(input, init);
    };
  });
}

test('a meter widget asks for levels with ?levels=true', async ({ page }) => {
  await show(page, [{ id: 'mixer', type: 'audio-mixer', x: 0, y: 0, w: 12, h: 6, options: {} }]);
  await expect.poll(() => page.evaluate(() => window.__stateQueries.length), { timeout: 10000 }).toBeGreaterThan(0);
  const queries = await page.evaluate(() => window.__stateQueries);
  expect(new Set(queries)).toEqual(new Set(['?levels=true']));
});

test('a deck widget without meters does not ask for levels', async ({ page }) => {
  await show(page, [{ id: 'remote', type: 'media-remote', x: 0, y: 0, w: 12, h: 6, options: {} }]);
  await expect.poll(() => page.evaluate(() => window.__stateQueries.length), { timeout: 10000 }).toBeGreaterThan(0);
  const queries = await page.evaluate(() => window.__stateQueries);
  expect(new Set(queries)).toEqual(new Set(['']));
});

test('a meter widget on another page asks for no levels', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [], pages: [
      { id: 'first', title: 'First', widgets: [{ id: 'remote', type: 'media-remote', x: 0, y: 0, w: 12, h: 6, options: {} }] },
      { id: 'second', title: 'Second', widgets: [{ id: 'mixer', type: 'audio-mixer', x: 0, y: 0, w: 12, h: 6, options: {} }] },
    ] }));
  });
  await page.goto('/panel/');
  await page.evaluate(() => {
    window.__stateQueries = [];
    const inner = window.fetch;
    window.fetch = (input, init) => {
      const url = new URL(typeof input === 'string' ? input : input.url, location.href);
      if (url.pathname.endsWith('/api/controls/state') || url.pathname.endsWith('/api/controls/levels')) window.__stateQueries.push(url.pathname.split('/').pop() + url.search);
      return inner(input, init);
    };
  });
  await expect.poll(() => page.evaluate(() => window.__stateQueries.length), { timeout: 10000 }).toBeGreaterThan(1);
  await page.waitForTimeout(1500);
  const queries = await page.evaluate(() => window.__stateQueries);
  expect(queries.filter((q) => q !== 'state')).toEqual([]); // the neighbour page's mixer ticks too, without levels
});
