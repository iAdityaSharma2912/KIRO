// AOD (#859): the night screen turned on from the page overview and kept until it is turned off, with a weather line.
const { test, expect } = require('@playwright/test');

const FORECAST = {
  current: { temperature_2m: 12.4, apparent_temperature: 10.2, weather_code: 0, is_day: 0 },
  hourly: { time: [], temperature_2m: [], weather_code: [], precipitation_probability: [], is_day: [] },
  daily: { time: ['2026-01-01'], weather_code: [0], temperature_2m_max: [15], temperature_2m_min: [5] },
};

// A page with no weather widget on it, the night schedule off and the clock at noon: only AOD can bring the night
// screen up, and only AOD asks for the weather.
async function open(page, weather = { city: 'Testville', lat: 1.5, lon: 2.5, unit: 'celsius', model: '' }, extra = []) {
  await page.clock.install({ time: new Date('2026-01-01T12:00:00Z') });
  page.weatherAsked = 0;
  await page.route('https://api.open-meteo.com/**', (route) => { page.weatherAsked++; return route.fulfill({ json: FORECAST }); });
  await page.goto('/panel/style.css');
  await page.evaluate(([weather, extra]) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], weather, display: { idleReturnSec: 0 },
      pages: [{ id: 'one', title: 'One', widgets: [{ id: 'n1', type: 'note', x: 0, y: 0, w: 6, h: 6, options: { text: 'Page one' } }, ...extra] }],
    }));
  }, [weather, extra]);
  await page.goto('/panel/');
  await expect(page.locator('.w-note').first()).toBeVisible();
  await expect(page.locator('body')).not.toHaveClass(/(^|\s)night($|\s)/);
}

const night = (page) => page.locator('body');
const NIGHT = /(^|\s)night($|\s)/;

async function turnOn(page) {
  await page.keyboard.press('o');
  await expect(page.locator('#overview')).toBeVisible();
  await expect(page.locator('#ovAod')).toHaveText('AOD');
  await page.locator('#ovAod').click();
  await expect(night(page)).toHaveClass(NIGHT);
}

test('AOD shows the night screen with the weather, and a tap does not leave it', async ({ page }) => {
  await open(page);
  expect(page.weatherAsked).toBe(0); // no widget on the page shows the weather
  await turnOn(page);
  await expect(page.locator('#overview')).toBeHidden();
  await expect(page.locator('#nWx')).toBeVisible();
  await expect(page.locator('#nWx')).toContainText('12°');
  await expect(page.locator('#nWx')).toContainText('Testville');

  // a tap shows the way out instead of the page, and the night screen stays
  await page.mouse.click(200, 200);
  await expect(page.locator('#nAodExit')).toBeVisible();
  await expect(night(page)).toHaveClass(NIGHT);
  await page.clock.runFor(6_000);
  await expect(page.locator('#nAodExit')).toBeHidden();
  // it doesn't follow the schedule or end by itself
  await page.clock.runFor(120_000);
  await expect(night(page)).toHaveClass(NIGHT);
});

test('Exit AOD brings the page back and stays off', async ({ page }) => {
  await open(page);
  await turnOn(page);
  await page.mouse.click(200, 200);
  await page.locator('#nAodExit').click();
  await expect(night(page)).not.toHaveClass(NIGHT);
  await expect(page.locator('.w-note').first()).toBeVisible();
  await page.clock.runFor(60_000);
  await expect(night(page)).not.toHaveClass(NIGHT);
  expect(await page.evaluate(() => localStorage.getItem('aod'))).toBe('false');
});

test('AOD is kept across a reload of the panel', async ({ page }) => {
  await open(page);
  await turnOn(page);
  await page.reload();
  await expect(page.locator('.w-note').first()).toBeAttached();
  await expect(night(page)).toHaveClass(NIGHT);
  await expect(page.locator('#nWx')).toContainText('Testville');
});

test('an alert lights the screen, then AOD comes back', async ({ page }) => {
  await open(page);
  await turnOn(page);
  await page.evaluate(async () => {
    const panel = await import('/panel/main.js');
    panel.handleNotify({ title: 'Deploy', text: 'Production is live', wake: true });
  });
  await expect(night(page)).not.toHaveClass(NIGHT);
  await page.clock.runFor(32_000);
  await expect(night(page)).toHaveClass(NIGHT);
});

test('with no place set there is no weather line and no request', async ({ page }) => {
  await open(page, { city: '', unit: 'celsius', model: '' });
  await turnOn(page);
  await expect(page.locator('#nWx')).toBeHidden();
  await page.clock.runFor(2_000);
  expect(page.weatherAsked).toBe(0);
});

test('a storage that cannot be read means AOD is off', async ({ page }) => {
  await open(page);
  await turnOn(page);
  await page.addInitScript(() => {
    const read = Storage.prototype.getItem;
    Storage.prototype.getItem = function (key) { if (key === 'aod') throw new Error('blocked'); return read.call(this, key); };
  });
  await page.reload();
  await expect(page.locator('.w-note').first()).toBeAttached();
  await expect(night(page)).not.toHaveClass(NIGHT);
});

test('a timer that ends under AOD lights the screen, then AOD comes back', async ({ page }) => {
  await open(page, undefined, [{ id: 't1', type: 'timer', x: 6, y: 0, w: 6, h: 6, options: { presets: '1' } }]);
  await page.locator('.chip-btn', { hasText: '1m' }).click();
  await turnOn(page);
  await page.clock.runFor(62_000);
  await expect(night(page)).not.toHaveClass(NIGHT);
  await expect(page.locator('#toast')).toContainText('Time is up');
  await page.clock.runFor(62_000);
  await expect(night(page)).toHaveClass(NIGHT);
});

test('an alarm that goes off while an earlier one has lit the screen gets its own minute', async ({ page }) => {
  await open(page);
  await turnOn(page);
  await page.evaluate(async () => { (await import('/panel/main.js')).alarmWake(); });
  await expect(night(page)).not.toHaveClass(NIGHT);
  await page.clock.runFor(50_000);
  await page.evaluate(async () => { (await import('/panel/main.js')).alarmWake(); });
  await page.clock.runFor(30_000); // 80 s after the first alarm, 30 s after the second
  await expect(night(page)).not.toHaveClass(NIGHT);
  await page.clock.runFor(32_000);
  await expect(night(page)).toHaveClass(NIGHT);
});
