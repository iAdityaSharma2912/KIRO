const { test, expect } = require('@playwright/test');

// "Level meter: vertical, with peak hold" (#793 step 3): opt-in, the bar stays the default.
async function show(page, options) {
  await page.goto('/panel/style.css');
  await page.evaluate((options) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [],
      pages: [{ id: 'controls', title: 'Controls', widgets: [{ id: 'mixer', type: 'audio-mixer', x: 0, y: 0, w: 12, h: 6, options }] }] }));
  }, options);
  await page.goto('/panel/');
}

test('the peak mark holds, then falls, never below the level', async ({ page }) => {
  await show(page, {});
  const marks = await page.evaluate(async () => {
    const { peakHold } = await import('/panel/widgets/controls.js');
    const a = peakHold(null, 0.8, 0);                 // a peak: the mark is on it
    const b = peakHold(a, 0.2, 1000);                 // within 1.5 s: held
    const c = peakHold(a, 0.2, 2500);                 // 1 s after the hold: fallen half the scale... down to 0.3
    const d = peakHold(a, 0.5, 2500);                 // never below the level
    const e = peakHold(a, 0.9, 2600);                 // a louder peak takes over
    // a peak above the falling mark (but below the old maximum) holds again: 1 at 0, 0.6 at 2.5 s, silence at 2.6 s
    const f1 = peakHold(null, 1, 0), f2 = peakHold(f1, 0.6, 2500), f3 = peakHold(f2, 0, 2600);
    return [a.shown, b.shown, c.shown, d.shown, e.shown, e.at, f2.shown, f3.shown];
  });
  expect(marks[0]).toBe(0.8);
  expect(marks[1]).toBe(0.8);
  expect(marks[2]).toBeCloseTo(0.3, 10);
  expect(marks[3]).toBe(0.5);
  expect(marks.slice(4, 6)).toEqual([0.9, 2600]);
  expect(marks.slice(6)).toEqual([0.6, 0.6]);
});

test('the bar stays the default', async ({ page }) => {
  await show(page, {});
  const meterEl = page.locator('.deck-channel', { hasText: 'Spotify' }).locator('.deck-meter');
  await expect(meterEl).toBeVisible();
  await expect(meterEl).not.toHaveClass(/deck-meter-v/);
});

test('the vertical meter fills upwards and shows its peak mark', async ({ page }) => {
  await show(page, { meterStyle: 'vertical' });
  const channel = page.locator('.deck-channel', { hasText: 'Spotify' });
  await expect(channel).toHaveClass(/deck-vmeter/);
  const bar = channel.locator('.deck-meter-v i');
  await expect(bar).toBeVisible();
  // the demo's Spotify peaks at 0.55: about -5.2 dBFS, 91.3 % of the scale, filled from the bottom
  await expect.poll(() => bar.evaluate((e) => getComputedStyle(e).clipPath)).toMatch(/^inset\(\d+(\.\d+)?% 0px 0px\)$/);
  const top = await bar.evaluate((e) => parseFloat(getComputedStyle(e).clipPath.slice(6)));
  expect(top).toBeLessThan(20);
  const mark = channel.locator('.deck-meter-v b');
  await expect(mark).toBeVisible();
  expect(await mark.evaluate((e) => e.getBoundingClientRect().bottom - e.parentElement.getBoundingClientRect().bottom)).toBeLessThan(-75);
  // a full-scale peak keeps the mark inside the meter
  const inside = await mark.evaluate((e) => { e.style.bottom = 'min(100%, calc(100% - 2px))';
    const m = e.getBoundingClientRect(), p = e.parentElement.getBoundingClientRect(); return m.top >= p.top && m.height > 0; });
  expect(inside).toBe(true);
  const box = await channel.locator('.deck-meter-v').boundingBox();
  expect(box.height).toBeGreaterThan(box.width * 3); // a column, not a bar
});
